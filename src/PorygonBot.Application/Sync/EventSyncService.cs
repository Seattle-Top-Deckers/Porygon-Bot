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

    /// <summary>Posts deleted from a previous event channel and posted again in the configured one.</summary>
    public int MessagesMoved { get; set; }

    /// <summary>Posts edited to show a different event so the channel stays in date order.</summary>
    public int MessagesReordered { get; set; }
}

/// <summary>
/// Posts cached events to every enabled guild, edits posts whose event changed since they were last rendered or whose
/// RSVPs closed, and deletes posts once their event day is over. Moves posts left in another channel to the guild's
/// configured event channel, so a guild's posts are only ever in one channel. Keeps each channel's posts in date order, latest at the
/// top and soonest at the bottom, by editing posts to move events between them.
/// Reads only the shared event cache; it never calls the event source (see <see cref="EventCacheService"/>).
/// Idempotent: re-running with an unchanged cache changes nothing and posts nothing.
/// </summary>
public class EventSyncService(
    IApplicationDbContext db,
    CachedEventReader cachedEvents,
    IEventMessagePublisher publisher,
    RsvpService rsvpService,
    IKeyedLock locks,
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

        // Last, so new posts and changed start times are both in place before the order is worked out.
        await ReorderMessagesAsync(runStartedAt, result, cancellationToken);

        logger.LogInformation(
            "Guild synchronization completed: {GuildsSynced} guild(s) synced, {GuildsFailed} failed, {EventsMatched} cached events matched, " +
            "{MessagesCreated} messages created, {MessagesUpdated} messages updated, {MessagesDeleted} messages deleted, " +
            "{MessagesMoved} messages moved to a new channel, {MessagesReordered} messages reordered",
            result.GuildsSynced, result.GuildsFailed, result.EventsMatched, result.MessagesCreated, result.MessagesUpdated,
            result.MessagesDeleted, result.MessagesMoved, result.MessagesReordered);

        return result;
    }

    private async Task SyncGuildAsync(
        GuildConfiguration guild, DateTime runStartedAt, SyncResult result, CancellationToken cancellationToken)
    {
        var events = await cachedEvents.GetMatchingAsync(guild, runStartedAt, cancellationToken);
        result.EventsMatched += events.Count;
        logger.LogDebug("{EventCount} cached event(s) match guild {GuildId}", events.Count, guild.GuildId);

        // Move old posts before adding new ones. If the channel can't be posted in, new events would fail too.
        if (await MoveStrayMessagesAsync(guild, runStartedAt, result, cancellationToken))
        {
            await PostNewEventsAsync(guild, events, runStartedAt, result, cancellationToken);
        }

        guild.LastSyncedAt = runStartedAt;
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Moves every live post that is not in the guild's configured event channel into it: deletes the old post, then
    /// posts the event again with its current RSVPs. The channel is compared per post, so nothing happens when the
    /// guild is reconfigured with the same channel, and posts already spread over several channels are gathered too.
    /// </summary>
    /// <remarks>
    /// The row keeps pointing at the old post until the new one exists, so an interrupted or failed move is picked up
    /// by the next sync: it finds the old post already gone and only posts the new one. Posts are moved one at a time,
    /// stopping at the first that can't be posted, so a channel the bot can't post in costs at most one post.
    /// A post that can't be deleted stays where it is and is retried on later runs. After
    /// <see cref="MaxDeleteAttempts"/> attempts it is left behind and the event is posted in the new channel anyway.
    /// Posts whose event day is over are left out: they are deleted, not moved.
    /// </remarks>
    /// <returns><c>false</c> if posting to the configured channel failed.</returns>
    private async Task<bool> MoveStrayMessagesAsync(
        GuildConfiguration guild, DateTime now, SyncResult result, CancellationToken cancellationToken)
    {
        var channelId = guild.EventChannelId!.Value;
        var candidates = await db.GuildEventMessages
            .Include(m => m.Event)
            .Where(m => m.GuildId == guild.GuildId && m.DeletedAt == null && m.ChannelId != channelId)
            .ToListAsync(cancellationToken);

        // Latest first, so the moved posts are already in date order.
        var strays = candidates
            .Where(m => m.Event.GetPostExpiresAt() > now)
            .OrderByDescending(m => m.Event.StartDateTime)
            .ThenBy(m => m.MessageId)
            .ToList();
        if (strays.Count == 0) return true;

        logger.LogInformation(
            "Moving {PostCount} event post(s) to channel {ChannelId} in guild {GuildId}",
            strays.Count, channelId, guild.GuildId);

        foreach (var message in strays)
        {
            using var postLock = await locks.AcquireEventPostsAsync(guild.GuildId, cancellationToken);

            if (!await TryDeleteStrayAsync(message, cancellationToken)) continue;

            ulong messageId;
            try
            {
                // A member may have added registration details since the rows were loaded.
                (await db.GetCurrentPostAsync(message.Id, cancellationToken))?.CopyTo(message);
                var summary = await rsvpService.GetSummaryAsync(message.EventId, guild.GuildId, cancellationToken);
                messageId = await publisher.PostAsync(guild.GuildId, channelId, message.Event, summary, message.GetRegistration(), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex,
                    "Failed to move event {EventId} to channel {ChannelId} in guild {GuildId}; remaining posts deferred",
                    message.EventId, channelId, guild.GuildId);
                return false;
            }

            message.ChannelId = channelId;
            message.MessageId = messageId;
            message.CreatedAt = now;
            message.LastUpdatedAt = now;
            message.LayoutVersion = publisher.LayoutVersion;
            message.DeleteAttempts = 0;

            // Not cancellable: the new post exists, and losing its ID would post the event a second time.
            await db.SaveChangesAsync(CancellationToken.None);
            result.MessagesMoved++;
        }

        return true;
    }

    /// <summary>Deletes a post from a channel that is no longer the event channel. Call while holding the post lock.</summary>
    /// <returns><c>true</c> if the event can be posted again: the old post is gone, or the bot gave up deleting it.</returns>
    private async Task<bool> TryDeleteStrayAsync(GuildEventMessage message, CancellationToken cancellationToken)
    {
        // Already given up, but the event couldn't be posted in the new channel at the time.
        if (message.DeleteAttempts >= MaxDeleteAttempts) return true;

        try
        {
            await publisher.DeleteAsync(message, cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            message.DeleteAttempts++;
            await db.SaveChangesAsync(cancellationToken);

            if (message.DeleteAttempts < MaxDeleteAttempts)
            {
                logger.LogError(ex,
                    "Failed to delete Discord message {MessageId} from previous channel {ChannelId} in guild {GuildId} for event {EventId}; will retry",
                    message.MessageId, message.ChannelId, message.GuildId, message.EventId);
                return false;
            }

            logger.LogWarning(ex,
                "Giving up deleting Discord message {MessageId} from previous channel {ChannelId} in guild {GuildId} for event {EventId} after {Attempts} attempts",
                message.MessageId, message.ChannelId, message.GuildId, message.EventId, message.DeleteAttempts);
            return true;
        }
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
            using var postLock = await locks.AcquireEventPostsAsync(message.GuildId, cancellationToken);

            // A reorder or a channel change may have moved the event to another post since the rows were loaded.
            var currentPost = await db.GetCurrentPostAsync(message.Id, cancellationToken);
            if (currentPost is null) continue;
            currentPost.CopyTo(message);

            if (await TryRenderAsync(message, cancellationToken)) updated++;

            // Stamp even on failure: one attempt per change, so a deleted message is not retried every run.
            message.LastUpdatedAt = now;
            message.LayoutVersion = layoutVersion;
            await db.SaveChangesAsync(cancellationToken);
        }

        return updated;
    }

    /// <summary>Renders the message's event, with current RSVPs, into its post. Call while holding the post lock.</summary>
    /// <returns><c>true</c> if the post was edited; <c>false</c> if the edit failed (logged).</returns>
    private async Task<bool> TryRenderAsync(GuildEventMessage message, CancellationToken cancellationToken)
    {
        try
        {
            var summary = await rsvpService.GetSummaryAsync(message.EventId, message.GuildId, cancellationToken);
            await publisher.UpdateAsync(message, message.Event, summary, cancellationToken);

            logger.LogInformation(
                "Discord event message updated: message {MessageId} in guild {GuildId} for event {EventId}",
                message.MessageId, message.GuildId, message.EventId);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex,
                "Failed to update Discord message {MessageId} in guild {GuildId} for event {EventId}",
                message.MessageId, message.GuildId, message.EventId);
            return false;
        }
    }

    /// <summary>
    /// Keeps each channel's posts in date order: latest event in the top (oldest) post, soonest event in the bottom
    /// (newest) post, so members find what's coming up next without scrolling. Discord can't insert a message above
    /// others, so new events are posted at the bottom and the events are then moved between the existing posts by
    /// editing them. Only posts that change event are edited; a channel already in order costs no Discord calls.
    /// RSVPs belong to the event, not the post, so they move with it.
    /// </summary>
    /// <remarks>
    /// Each event's new post is saved first, under the guild's post lock, and the posts are then edited one at a time,
    /// each under the lock. Until a post is edited it still shows its old event, whose buttons are rejected because
    /// that event now belongs to another post, so a click can never land on the wrong event.
    /// Posts whose event day is over are left out: they are deleted, not moved.
    /// </remarks>
    private async Task ReorderMessagesAsync(DateTime now, SyncResult result, CancellationToken cancellationToken)
    {
        var live = await db.GuildEventMessages
            .Include(m => m.Event)
            .Where(m => m.DeletedAt == null)
            .ToListAsync(cancellationToken);

        var channels = live
            .Where(m => m.Event.GetPostExpiresAt() > now)
            .GroupBy(m => (m.GuildId, m.ChannelId));

        foreach (var channel in channels)
        {
            try
            {
                result.MessagesReordered += await ReorderChannelAsync(channel.Key.GuildId, channel.ToList(), now, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Failed to reorder event posts in channel {ChannelId} in guild {GuildId}",
                    channel.Key.ChannelId, channel.Key.GuildId);
            }
        }
    }

    private async Task<int> ReorderChannelAsync(
        ulong guildId, IReadOnlyList<GuildEventMessage> messages, DateTime now, CancellationToken cancellationToken)
    {
        var moved = AssignInDateOrder(messages);
        if (moved.Count == 0) return 0;

        // Mark moved posts as never rendered until they are edited below. If the run stops part way (shutdown), the
        // next full sync sees them as changed and redraws them, instead of leaving a post showing its old event.
        foreach (var message in moved) message.LastUpdatedAt = DateTime.MinValue;

        using (await locks.AcquireEventPostsAsync(guildId, cancellationToken))
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        logger.LogInformation(
            "Reordering {MovedCount} of {PostCount} event post(s) in channel {ChannelId} in guild {GuildId}",
            moved.Count, messages.Count, messages[0].ChannelId, guildId);

        var reordered = 0;
        var layoutVersion = publisher.LayoutVersion;

        // Bottom first: the soonest events, the ones members look for, are in place soonest.
        foreach (var message in moved.OrderByDescending(m => m.MessageId))
        {
            using var postLock = await locks.AcquireEventPostsAsync(guildId, cancellationToken);

            // A member may have added registration details since the rows were loaded.
            (await db.GetCurrentPostAsync(message.Id, cancellationToken))?.CopyTo(message);

            if (await TryRenderAsync(message, cancellationToken)) reordered++;

            message.LastUpdatedAt = now;
            message.LayoutVersion = layoutVersion;
            await db.SaveChangesAsync(cancellationToken);
        }

        return reordered;
    }

    /// <summary>
    /// Reassigns the channel's posts so that, top to bottom, they hold the events from latest to soonest.
    /// Discord message IDs increase over time, so the lowest ID is the top post. Events that start at the same time
    /// keep their current order, so a tie never causes an edit.
    /// </summary>
    /// <returns>The messages that now point at a different post and must be re-rendered.</returns>
    internal static IReadOnlyList<GuildEventMessage> AssignInDateOrder(IReadOnlyList<GuildEventMessage> messages)
    {
        var postsTopToBottom = messages.Select(m => m.MessageId).Order().ToList();
        var eventsLatestFirst = messages
            .OrderByDescending(m => m.Event.StartDateTime)
            .ThenBy(m => m.MessageId)
            .ToList();

        var moved = new List<GuildEventMessage>();
        for (var i = 0; i < eventsLatestFirst.Count; i++)
        {
            var message = eventsLatestFirst[i];
            if (message.MessageId == postsTopToBottom[i]) continue;

            message.MessageId = postsTopToBottom[i];
            moved.Add(message);
        }

        return moved;
    }

    private async Task PostNewEventsAsync(
        GuildConfiguration guild, IReadOnlyList<PokemonEvent> events, DateTime now, SyncResult result, CancellationToken cancellationToken)
    {
        var alreadyPosted = await db.GuildEventMessages
            .Where(m => m.GuildId == guild.GuildId)
            .Select(m => m.EventId)
            .ToHashSetAsync(cancellationToken);

        // Latest first, so a batch of new posts is already in date order (latest at the top) and needs no reordering.
        var toPost = events
            .Where(e => !alreadyPosted.Contains(e.Id))
            .OrderByDescending(e => e.StartDateTime)
            .ToList();

        foreach (var pokemonEvent in toPost)
        {
            ulong messageId;
            try
            {
                messageId = await publisher.PostAsync(
                    guild.GuildId, guild.EventChannelId!.Value, pokemonEvent, RsvpSummary.Empty, RegistrationDetails.None, cancellationToken);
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
