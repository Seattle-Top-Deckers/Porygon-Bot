using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using PorygonBot.Application.Caching;
using PorygonBot.Application.Persistence;
using PorygonBot.Application.Providers;
using PorygonBot.Domain;

namespace PorygonBot.Application.Queries;

public sealed record NearbyEvent(PokemonEvent Event, double? Distance);

public sealed record NearbyEventSearchResult(GeocodedLocation Location, IReadOnlyList<NearbyEvent> Events);

/// <summary>
/// Live lookup of events around a user-supplied place, plus the guild's own community events there. Nothing is stored
/// in the database.
/// Geocoding and provider results are cached in memory to limit load on both services.
/// This is the only user-triggered event-source request; the shared cache only covers configured areas.
/// </summary>
public class NearbyEventSearchService(
    IApplicationDbContext db, CachedGeocoder geocoder, IEventProvider provider, IMemoryCache cache, TimeProvider clock)
{
    private static readonly IReadOnlyCollection<PokemonEventType> EventTypes = [PokemonEventType.Challenge, PokemonEventType.Cup];

    private static readonly TimeSpan EventCacheDuration = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Upcoming events within the radius, soonest first. Returns null when the place is not found.
    /// <paramref name="type"/> filters the results locally, so every type shares one cached source request.
    /// <see cref="EventTypeFilter.Community"/> needs no source request.
    /// </summary>
    public async Task<NearbyEventSearchResult?> SearchAsync(
        ulong guildId, string place, double radius, DistanceUnit unit, int lookAheadDays, EventTypeFilter type = EventTypeFilter.All,
        CancellationToken cancellationToken = default)
    {
        var location = await geocoder.GeocodeAsync(place, cancellationToken);
        if (location is null) return null;

        var now = clock.GetUtcNow().UtcDateTime;
        var today = DateOnly.FromDateTime(now);

        // Round the centre (~1 km) so searches for the same area share cache entries.
        // Start a day early: the source filters on venue-local dates, which may lag UTC.
        var criteria = new EventSearchCriteria
        {
            Game = PokemonGame.TCG,
            EventTypes = EventTypes,
            Latitude = Math.Round(location.Latitude, 2),
            Longitude = Math.Round(location.Longitude, 2),
            Radius = radius,
            RadiusUnit = unit,
            StartDate = today.AddDays(-1),
            EndDate = today.AddDays(lookAheadDays),
        };

        IEnumerable<PokemonEvent> events = type == EventTypeFilter.Community ? [] : await GetEventsAsync(criteria, cancellationToken);
        var community = await GetCommunityEventsAsync(guildId, location, radius, unit, now, lookAheadDays, cancellationToken);

        var nearby = events
            .Concat(community)
            .Where(e => e.Status == EventStatus.Active && !e.HasStarted(now) && type.Matches(e.EventType))
            .Select(e => new NearbyEvent(e, Distance(location, e, unit)))
            .OrderBy(e => e.Event.StartDateTime)
            .ThenBy(e => e.Distance)
            .ToList();

        return new NearbyEventSearchResult(location, nearby);
    }

    /// <summary>
    /// Upcoming community events added in the guild that are inside the radius. Read from the database, not cached,
    /// and never shown in other guilds.
    /// </summary>
    private async Task<IReadOnlyList<PokemonEvent>> GetCommunityEventsAsync(
        ulong guildId, GeocodedLocation location, double radius, DistanceUnit unit, DateTime now, int lookAheadDays,
        CancellationToken cancellationToken)
    {
        // Include the whole last look-ahead day at the venue, as for source events.
        var windowEnd = DateOnly.FromDateTime(now).AddDays(lookAheadDays + 1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        var events = await db.Events
            .AsNoTracking()
            .Where(e => e.OwnerGuildId == guildId && e.StartDateTime > now && e.StartDateTime < windowEnd)
            .WithinBox(GeoDistance.BoundingBox(location.Latitude, location.Longitude, radius, unit))
            .ToListAsync(cancellationToken);

        return events.Where(e => Distance(location, e, unit) <= radius).ToList();
    }

    private async Task<IReadOnlyCollection<PokemonEvent>> GetEventsAsync(EventSearchCriteria criteria, CancellationToken cancellationToken)
    {
        var key = new EventsKey(criteria.Latitude!.Value, criteria.Longitude!.Value, criteria.Radius!.Value,
            criteria.RadiusUnit, criteria.StartDate, criteria.EndDate);
        if (cache.TryGetValue(key, out IReadOnlyCollection<PokemonEvent>? cached) && cached is not null) return cached;

        var events = await provider.GetEventsAsync(criteria, cancellationToken);
        cache.Set(key, events, EventCacheDuration);
        return events;
    }

    /// <summary>Great-circle distance from the searched place, or null when the event has no coordinates.</summary>
    public static double? Distance(GeocodedLocation from, PokemonEvent to, DistanceUnit unit) =>
        to.Latitude is { } lat && to.Longitude is { } lng
            ? GeoDistance.Between(from.Latitude, from.Longitude, lat, lng, unit)
            : null;

    private readonly record struct EventsKey(
        double Latitude, double Longitude, double Radius, DistanceUnit Unit, DateOnly StartDate, DateOnly EndDate);
}
