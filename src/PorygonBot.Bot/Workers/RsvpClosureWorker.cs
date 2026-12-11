using PorygonBot.Application.Sync;
using PorygonBot.Bot.Discord;

namespace PorygonBot.Bot.Workers;

/// <summary>
/// Every <see cref="CheckInterval"/>, greys out the RSVP buttons on posts whose RSVPs have just closed, so they do
/// not wait for the next full sync (<c>EVENT_SYNC_INTERVAL</c>). Each check is a local database read; Discord is only
/// called for posts that closed. Never calls PokéData. RSVPs are enforced on every click regardless.
/// </summary>
public sealed class RsvpClosureWorker(
    IServiceScopeFactory scopeFactory,
    DiscordReadySignal discordReady,
    TimeProvider clock,
    ILogger<RsvpClosureWorker> logger) : BackgroundService
{
    public static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await discordReady.WaitAsync(stoppingToken);
        logger.LogInformation("RSVP closure checks started; interval {CheckInterval}", CheckInterval);

        using var timer = new PeriodicTimer(CheckInterval, clock);
        do
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var sync = scope.ServiceProvider.GetRequiredService<EventSyncService>();
                var updated = await sync.RerenderClosedRsvpsAsync(stoppingToken);
                if (updated > 0)
                {
                    logger.LogInformation("RSVP closure check greyed out RSVP buttons on {MessageCount} post(s)", updated);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Never let a failed check stop the bot; the next check retries.
                logger.LogError(ex, "RSVP closure check failed");
            }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
