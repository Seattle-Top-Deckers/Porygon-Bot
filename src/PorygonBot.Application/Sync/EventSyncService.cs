using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PorygonBot.Application.Caching;
using PorygonBot.Application.Persistence;
using PorygonBot.Application.Publishing;
using PorygonBot.Application.Rsvps;
using PorygonBot.Domain;

namespace PorygonBot.Application.Sync;

public sealed record SyncResult
{
    public int GuildsSynced { get; set; }
    public int GuildsFailed { get; set; }
    public int EventsMatched { get; set; }
    public int MessagesCreated { get; set; }
    public int MessagesUpdated { get; set; }
    public int MessagesDeleted { get; set; }
}

/// <summary>
/// Posts cached events to every enabled guild, edits posts whose event changed since they were last rendered or whose
/// RSVPs closed, and deletes posts once their event day is over.
/// Reads only the shared event cache; it never calls the event source (see <see cref="EventCacheService"/>).
/// Idempotent: re-running with an unchanged cache changes nothing and posts nothing.
/// </summary>
public class EventSyncService(
    IApplicationDbContext db,
    CachedEventReader cachedEvents,
    IEventMessagePublisher publisher,
    RsvpService rsvpService,
    TimeProvider clock,
    ILogger<EventSyncService> logger)
{
    /// <summary>Failed attempts after which the bot stops trying to delete a post.</summary>
    public const int MaxDeleteAttempts = 5;

    public async Task<SyncResult> SyncAllAsync(CancellationToken cancellationToken = default)
    {
        var runStartedAt = clock.GetUtcNow().UtcDateTime;
        var result = new SyncResult();

        var guilds = await db.GuildConfigurations
            .Where(g => g.Enabled)
            .ToListAsync(cancellationToken);

        logger.LogInformation("Guild synchronization started for {GuildCount} enabled guild(s)", guilds.Count);

        // Delete finished events' posts first so they are not edited just before being deleted.
        await DeleteExpiredMessagesAsync(runStartedAt, result, cancellationToken);

        // Edit existing posts before posting so a changed event is never posted again before its old post is updated.
        await UpdateChangedMessagesAsync(runStartedAt, result, cancellationToken);

        foreach (var guild in guilds)
        {
            var blocker = guild.GetSyncBlocker();
            if (blocker is not null)
            {
                logger.LogWarning("Skipping guild {GuildId}: {Reason}", guild.GuildId, blocker);
                continue;
            }

            try
            {
                await SyncGuildAsync(guild, runStartedAt, result, cancellationToken);
                result.GuildsSynced++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Guild synchronization failed for guild {GuildId}", guild.GuildId);
                result.GuildsFailed++;
            }
        }

        logger.LogInformation(
            "Guild synchronization completed: {GuildsSynced} guild(s) synced, {GuildsFailed} failed, {EventsMatched} cached events matched, " +
            "{MessagesCreated} messages created, {MessagesUpdated} messages updated, {MessagesDeleted} messages deleted",
            result.GuildsSynced, result.GuildsFailed, result.EventsMatched, result.MessagesCreated, result.MessagesUpdated,
            result.MessagesDeleted);

        return result;
    }

    private async Task SyncGuildAsync(
        GuildConfiguration guild, DateTime runStartedAt, SyncResult result, CancellationToken cancellationToken)
    {
        var events = await cachedEvents.GetMatchingAsync(guild, runStartedAt, cancellationToken);
        result.EventsMatched += events.Count;
        logger.LogDebug("{EventCount} cached event(s) match guild {GuildId}", events.Count, guild.GuildId);

        await PostNewEventsAsync(guild, events, runStartedAt, result, cancellationToken);

        guild.LastSyncedAt = runStartedAt;
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Deletes the posts of events whose day is over (<see cref="PokemonEvent.GetPostExpiresAt"/>), in every guild,
    /// including disabled ones. Rows are kept with <see cref="GuildEventMessage.DeletedAt"/> set, so attendee lists
    /// still work and the event is never posted again. Posts that fail to delete are retried on later runs, up to
    /// <see cref="MaxDeleteAttempts"/> attempts.
    /// </summary>
    private async Task DeleteExpiredMessagesAsync(DateTime now, SyncResult result, CancellationToken cancellationToken)
    {
        // Narrow in SQL to started events; the exact cutoff depends on the venue's time zone.
        var candidates = await db.GuildEventMessages
            .Include(m => m.Event)
            .Where(m => m.DeletedAt == null && m.DeleteAttempts < MaxDeleteAttempts && m.Event.StartDateTime < now)
            .ToListAsync(cancellationToken);

        foreach (var message in candidates.Where(m => m.Event.GetPostExpiresAt() <= now))
        {
            try
            {
                if (await publisher.DeleteAsync(message, cancellationToken))
                {
                    result.MessagesDeleted++;
                    logger.LogInformation(
                        "Discord event message deleted after the event: message {MessageId} in guild {GuildId} for event {EventId}",
                        message.MessageId, message.GuildId, message.EventId);
                }
                else
                {
                    logger.LogInformation(
                        "Discord event message {MessageId} in guild {GuildId} for event {EventId} was already deleted",
                        message.MessageId, message.GuildId, message.EventId);
                }

                message.DeletedAt = now;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                message.DeleteAttempts++;
                if (message.DeleteAttempts >= MaxDeleteAttempts)
                {
                    logger.LogWarning(ex,
                        "Giving up deleting Discord message {MessageId} in guild {GuildId} for event {EventId} after {Attempts} attempts",
                        message.MessageId, message.GuildId, message.EventId, message.DeleteAttempts);
                }
                else
                {
                    logger.LogError(ex,
                        "Failed to delete Discord message {MessageId} in guild {GuildId} for event {EventId}; will retry",
                        message.MessageId, message.GuildId, message.EventId);
                }
            }

            await db.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Re-renders every post whose event changed materially (including removal) after the post was last rendered,
    /// every post rendered with an older layout version, and every post whose RSVPs closed since it was last rendered,
    /// so its RSVP buttons are greyed out. Deleted posts are skipped.
    /// </summary>
    private async Task UpdateChangedMessagesAsync(DateTime now, SyncResult result, CancellationToken cancellationToken)
    {
        var layoutVersion = publisher.LayoutVersion;
        var candidates = await db.GuildEventMessages
            .Include(m => m.Event)
            .Where(m => m.DeletedAt == null
                        && (m.Event.LastModifiedAt > m.LastUpdatedAt
                            || m.LayoutVersion < layoutVersion
                            || m.Event.StartDateTime <= now))
            .ToListAsync(cancellationToken);

        // Started events are narrowed here: the RSVP close time depends on the venue's time zone.
        var messages = candidates
            .Where(m => m.Event.LastModifiedAt > m.LastUpdatedAt
                        || m.LayoutVersion < layoutVersion
                        || RsvpsClosedSinceRender(m, now))
            .ToList();

        result.MessagesUpdated += await RerenderAsync(messages, now, cancellationToken);
    }

    /// <summary>
    /// Re-renders only the posts whose RSVPs closed since they were last rendered, so their RSVP buttons are greyed
    /// out. Database reads only, plus one Discord edit per closed post; never calls the event source. Run every few
    /// minutes by the closure worker, so buttons grey out soon after RSVPs close instead of at the next full sync.
    /// </summary>
    /// <returns>The number of posts edited.</returns>
    public async Task<int> RerenderClosedRsvpsAsync(CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var started = await db.GuildEventMessages
            .Include(m => m.Event)
            .Where(m => m.DeletedAt == null && m.Event.StartDateTime <= now)
            .ToListAsync(cancellationToken);

        return await RerenderAsync(started.Where(m => RsvpsClosedSinceRender(m, now)).ToList(), now, cancellationToken);
    }

    private static bool RsvpsClosedSinceRender(GuildEventMessage message, DateTime now)
    {
        var closesAt = message.Event.GetRsvpClosesAt();
        return closesAt <= now && message.LastUpdatedAt < closesAt;
    }

    private async Task<int> RerenderAsync(IReadOnlyList<GuildEventMessage> messages, DateTime now, CancellationToken cancellationToken)
    {
        var layoutVersion = publisher.LayoutVersion;
        var updated = 0;

        foreach (var message in messages)
        {
            try
            {
                var summary = await rsvpService.GetSummaryAsync(message.EventId, message.GuildId, cancellationToken);
                await publisher.UpdateAsync(message, message.Event, summary, cancellationToken);
                updated++;

                logger.LogInformation(
                    "Discord event message updated: message {MessageId} in guild {GuildId} for event {EventId}",
                    message.MessageId, message.GuildId, message.EventId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex,
                    "Failed to update Discord message {MessageId} in guild {GuildId} for event {EventId}",
                    message.MessageId, message.GuildId, message.EventId);
            }

            // Stamp even on failure: one attempt per change, so a deleted message is not retried every run.
            message.LastUpdatedAt = now;
            message.LayoutVersion = layoutVersion;
            await db.SaveChangesAsync(cancellationToken);
        }

        return updated;
    }

    private async Task PostNewEventsAsync(
        GuildConfiguration guild, IReadOnlyList<PokemonEvent> events, DateTime now, SyncResult result, CancellationToken cancellationToken)
    {
        var alreadyPosted = await db.GuildEventMessages
            .Where(m => m.GuildId == guild.GuildId)
            .Select(m => m.EventId)
            .ToHashSetAsync(cancellationToken);

        var toPost = events.Where(e => !alreadyPosted.Contains(e.Id)).ToList();

        foreach (var pokemonEvent in toPost)
        {
            ulong messageId;
            try
            {
                messageId = await publisher.PostAsync(
                    guild.GuildId, guild.EventChannelId!.Value, pokemonEvent, RsvpSummary.Empty, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Stop for this guild; the next scheduled run retries the remaining events.
                logger.LogError(ex,
                    "Failed to post event {EventId} to channel {ChannelId} in guild {GuildId}; remaining events deferred",
                    pokemonEvent.Id, guild.EventChannelId, guild.GuildId);
                return;
            }

            // Save each mapping immediately so an interrupted run cannot re-post on the next run.
            db.GuildEventMessages.Add(new GuildEventMessage
            {
                GuildId = guild.GuildId,
                EventId = pokemonEvent.Id,
                ChannelId = guild.EventChannelId!.Value,
                MessageId = messageId,
                CreatedAt = now,
                LastUpdatedAt = now,
                LayoutVersion = publisher.LayoutVersion,
            });
            await db.SaveChangesAsync(cancellationToken);
            result.MessagesCreated++;

            logger.LogInformation(
                "Discord event message created: message {MessageId} in guild {GuildId} for event {EventId}",
                messageId, guild.GuildId, pokemonEvent.Id);
        }
    }
}
