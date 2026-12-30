using System.Collections.Concurrent;
using GeoTimeZone;
using PorygonBot.Application.Providers;

namespace PorygonBot.Infrastructure.TimeZones;

/// <summary>Offline coordinate-to-IANA-zone lookup.</summary>
public sealed class GeoTimeZoneResolver : ITimeZoneResolver
{
    private readonly ConcurrentDictionary<string, TimeZoneInfo?> _zones = new();

    public TimeZoneInfo? Resolve(double latitude, double longitude)
    {
        var ianaId = TimeZoneLookup.GetTimeZone(latitude, longitude).Result;
        if (string.IsNullOrEmpty(ianaId)) return null;

        return _zones.GetOrAdd(ianaId, static id =>
            TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) ? zone : null);
    }
}
