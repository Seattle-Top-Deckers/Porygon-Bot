using Microsoft.EntityFrameworkCore;
using PorygonBot.Application.Caching;
using PorygonBot.Application.Persistence;

namespace PorygonBot.Application.Publishing;

/// <summary>
/// Serializes edits to one guild's event posts. Reordering moves events between posts, and a channel change replaces
/// them, so every edit that renders an event into a post (reordering, RSVP clicks, re-renders) holds this lock, reads the event's current post while
/// holding it, and saves before releasing it. That way no edit can write an event into a post it was moved out of.
/// </summary>
public static class EventPostLock
{
    public static string Key(ulong guildId) => $"event-posts:{guildId}";

    public static Task<IDisposable> AcquireEventPostsAsync(
        this IKeyedLock locks, ulong guildId, CancellationToken cancellationToken = default) =>
        locks.AcquireAsync(Key(guildId), cancellationToken);

    /// <summary>
    /// The post an event is in right now, or null once the post is deleted. Call while holding the lock: the
    /// tracked row may be stale if a reorder or a channel change moved the event since it was loaded.
    /// </summary>
    public static async Task<EventPostLocation?> GetCurrentPostAsync(
        this IApplicationDbContext db, Guid messageRowId, CancellationToken cancellationToken = default)
    {
        var row = await db.GuildEventMessages
            .AsNoTracking()
            .Where(m => m.Id == messageRowId)
            .Select(m => new { m.ChannelId, m.MessageId, m.DeletedAt })
            .SingleOrDefaultAsync(cancellationToken);

        return row is null || row.DeletedAt is not null ? null : new EventPostLocation(row.ChannelId, row.MessageId);
    }
}

/// <summary>Where an event's post is in Discord.</summary>
public sealed record EventPostLocation(ulong ChannelId, ulong MessageId);
