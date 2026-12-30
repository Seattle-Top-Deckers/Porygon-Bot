using Microsoft.Extensions.Caching.Memory;

namespace PorygonBot.Application.Providers;

/// <summary>Remembers geocoded places in memory, so repeated lookups don't load the geocoding service.</summary>
public class CachedGeocoder(IGeocoder geocoder, IMemoryCache cache)
{
    private static readonly TimeSpan CacheDuration = TimeSpan.FromDays(7);
    private static readonly TimeSpan MissCacheDuration = TimeSpan.FromHours(1);

    /// <inheritdoc cref="IGeocoder.GeocodeAsync"/>
    public async Task<GeocodedLocation?> GeocodeAsync(string place, CancellationToken cancellationToken = default)
    {
        place = place.Trim();
        var key = new GeocodeKey(place.ToLowerInvariant());
        if (cache.TryGetValue(key, out GeocodedLocation? cached)) return cached;

        var location = await geocoder.GeocodeAsync(place, cancellationToken);
        cache.Set(key, location, location is null ? MissCacheDuration : CacheDuration);
        return location;
    }

    private readonly record struct GeocodeKey(string Query);
}
