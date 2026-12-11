using Microsoft.EntityFrameworkCore;
using PorygonBot.Application.Persistence;
using PorygonBot.Domain;

namespace PorygonBot.Application.Queries;

public sealed record GuildEventListing(PokemonEvent Event, GuildEventMessage Message, RsvpStatus? UserStatus = null);

public class EventQueryService(IApplicationDbContext db, TimeProvider clock)
{
    /// <summary>Upcoming active events posted in the guild, soonest first.</summary>
    public async Task<IReadOnlyList<GuildEventListing>> GetUpcomingAsync(
        ulong guildId, int limit, EventTypeFilter type = EventTypeFilter.All, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;

        var messages = await OfType(db.GuildEventMessages
            .AsNoTracking()
            .Include(m => m.Event)
            .Where(m => m.GuildId == guildId
                        && m.Event.Status == EventStatus.Active
                        && m.Event.StartDateTime >= now), type)
            .OrderBy(m => m.Event.StartDateTime)
            .Take(limit)
            .ToListAsync(cancellationToken);

        return messages.Select(m => new GuildEventListing(m.Event, m)).ToList();
    }

    /// <summary>Upcoming events the user marked Interested or Going in the guild, soonest first.</summary>
    public async Task<IReadOnlyList<GuildEventListing>> GetUserEventsAsync(
        ulong guildId, ulong userId, int limit, EventTypeFilter type = EventTypeFilter.All, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var only = type.EventType();

        var rows = await (
                from r in db.EventRsvps.AsNoTracking()
                join m in db.GuildEventMessages on new { r.EventId, r.GuildId } equals new { m.EventId, m.GuildId }
                where r.GuildId == guildId
                      && r.DiscordUserId == userId
                      && (r.Status == RsvpStatus.Interested || r.Status == RsvpStatus.Going)
                      && r.Event.StartDateTime >= now
                      && (only == null || r.Event.EventType == only)
                orderby r.Event.StartDateTime
                select new { r.Status, Message = m, r.Event })
            .Take(limit)
            .ToListAsync(cancellationToken);

        return rows.Select(x => new GuildEventListing(x.Event, x.Message, x.Status)).ToList();
    }

    /// <summary>
    /// Events posted in the guild, for the <c>/events details</c> picker. Includes events marked possibly cancelled.
    /// With no <paramref name="text"/>: upcoming events, soonest first. With text: every event whose name, venue or
    /// city contains it (case-insensitive), upcoming soonest first, then past events newest first.
    /// </summary>
    public async Task<IReadOnlyList<GuildEventListing>> SearchPostedAsync(
        ulong guildId, string? text, int limit, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;

        var query = db.GuildEventMessages
            .AsNoTracking()
            .Include(m => m.Event)
            .Where(m => m.GuildId == guildId);

        var searching = !string.IsNullOrWhiteSpace(text);
        if (searching)
        {
            var pattern = $"%{EscapeLike(text!.Trim())}%";
            query = query.Where(m =>
                EF.Functions.Like(m.Event.Name, pattern, LikeEscape)
                || EF.Functions.Like(m.Event.VenueName!, pattern, LikeEscape)
                || EF.Functions.Like(m.Event.City!, pattern, LikeEscape));
        }

        var messages = await query
            .Where(m => m.Event.StartDateTime >= now)
            .OrderBy(m => m.Event.StartDateTime)
            .Take(limit)
            .ToListAsync(cancellationToken);

        if (searching && messages.Count < limit)
        {
            messages.AddRange(await query
                .Where(m => m.Event.StartDateTime < now)
                .OrderByDescending(m => m.Event.StartDateTime)
                .Take(limit - messages.Count)
                .ToListAsync(cancellationToken));
        }

        return messages.Select(m => new GuildEventListing(m.Event, m)).ToList();
    }

    /// <summary>An event posted in the guild, or null if it was never posted there.</summary>
    public async Task<GuildEventListing?> GetPostedAsync(ulong guildId, Guid eventId, CancellationToken cancellationToken = default)
    {
        var message = await db.GuildEventMessages
            .AsNoTracking()
            .Include(m => m.Event)
            .SingleOrDefaultAsync(m => m.GuildId == guildId && m.EventId == eventId, cancellationToken);

        return message is null ? null : new GuildEventListing(message.Event, message);
    }

    private static IQueryable<GuildEventMessage> OfType(IQueryable<GuildEventMessage> query, EventTypeFilter type) =>
        type.EventType() is { } only ? query.Where(m => m.Event.EventType == only) : query;

    private const string LikeEscape = "\\";

    private static string EscapeLike(string text) =>
        text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
