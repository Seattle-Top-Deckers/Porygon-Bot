using Microsoft.Extensions.DependencyInjection;
using PorygonBot.Application.Caching;
using PorygonBot.Application.Community;
using PorygonBot.Application.Guilds;
using PorygonBot.Application.Members;
using PorygonBot.Application.Providers;
using PorygonBot.Application.Queries;
using PorygonBot.Application.Rsvps;
using PorygonBot.Application.Sync;

namespace PorygonBot.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddMemoryCache();

        services.AddOptions<EventCacheOptions>()
            .Validate(o => o.RefreshInterval >= TimeSpan.FromMinutes(15), "PokeData:RefreshInterval must be at least 00:15:00.")
            .Validate(o => o.FailureRetryBase > TimeSpan.Zero && o.FailureRetryMax >= o.FailureRetryBase,
                "PokeData:FailureRetryBase must be positive and no greater than PokeData:FailureRetryMax.")
            .Validate(o => o.MissingEventThreshold >= 1, "PokeData:MissingEventThreshold must be at least 1.")
            .Validate(o => o.JitterMinutes >= 0, "PokeData:JitterMinutes must not be negative.")
            .Validate(o => o.CheckInterval >= TimeSpan.FromSeconds(10), "PokeData:CheckInterval must be at least 00:00:10.")
            .ValidateOnStart();
        services.AddSingleton<IKeyedLock, InProcessKeyedLock>();
        services.AddSingleton<EventCacheStatistics>();
        services.AddScoped<EventCacheService>();
        services.AddScoped<CachedEventReader>();
        services.AddScoped<EventCacheDiagnosticsService>();

        services.AddScoped<EventSyncService>();
        services.AddScoped<RsvpService>();
        services.AddScoped<GuildMemberService>();
        services.AddScoped<EventQueryService>();
        services.AddScoped<CachedGeocoder>();
        services.AddScoped<NearbyEventSearchService>();
        services.AddScoped<CommunityEventService>();
        services.AddScoped<GuildConfigurationService>();
        return services;
    }
}
