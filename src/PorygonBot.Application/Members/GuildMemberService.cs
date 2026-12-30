using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PorygonBot.Application.Caching;
using PorygonBot.Application.Persistence;
using PorygonBot.Application.Publishing;
using PorygonBot.Application.Rsvps;
using PorygonBot.Domain;

namespace PorygonBot.Application.Members;

/// <summary>
/// Keeps <see cref="GuildMember"/> names current and applies the leave rule. Only members who have RSVPed in a
/// guild are tracked; everyone else in the server is ignored.
/// </summary>
public class GuildMemberService(
    IApplicationDbContext db,
    RsvpService rsvps,
    IEventMessagePublisher publisher,
    IKeyedLock locks,
    TimeProvider clock,
    ILogger<GuildMemberService> logger)
{
    /// <summary>Name shown for a departed member whose name was never stored.</summary>
    public const string FormerMemberName = "Former member";

    /// <summary>Updates a tracked member's name (nickname change, or rejoining the server). Untracked members are ignored.</summary>
    public async Task UpdateIfTrackedAsync(ulong guildId, ulong userId, string displayName, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (await UpsertAsync(db, guildId, userId, displayName, now, createIfMissing: false, cancellationToken))
        {
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// A member left the server: removes their RSVPs to upcoming events, re-renders those posts, and keeps their
    /// last known name for past events. <paramref name="fallbackName"/> is used only when no name is stored yet.
    /// </summary>
    public async Task MemberLeftAsync(ulong guildId, ulong userId, string? fallbackName, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var hasRsvps = await db.EventRsvps.AnyAsync(r => r.GuildId == guildId && r.DiscordUserId == userId, cancellationToken);
        var member = await db.GuildMembers.FindAsync([guildId, userId], cancellationToken);
        if (!hasRsvps && member is null) return;

        var affected = await MarkLeftAsync(guildId, userId, member, fallbackName, now, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await RerenderAsync(guildId, affected, cancellationToken);
    }

    /// <summary>
    /// Catches up on changes missed while the bot was offline. <paramref name="currentMembers"/> must be the
    /// complete member list of the guild (user ID to display name); a partial list would wrongly treat members as gone.
    /// </summary>
    public async Task<MemberReconcileResult> ReconcileGuildAsync(
        ulong guildId, IReadOnlyDictionary<ulong, string> currentMembers, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow().UtcDateTime;

        var tracked = await GetTrackedUserIdsAsync(guildId, cancellationToken);
        var members = await db.GuildMembers
            .Where(m => m.GuildId == guildId)
            .ToDictionaryAsync(m => m.DiscordUserId, cancellationToken);

        var result = new MemberReconcileResult();
        var affected = new HashSet<Guid>();

        foreach (var userId in tracked)
        {
            members.TryGetValue(userId, out var member);
            if (currentMembers.TryGetValue(userId, out var name))
            {
                if (await UpsertAsync(db, guildId, userId, name, now, createIfMissing: true, cancellationToken)) result.Updated++;
            }
            else if (member?.LeftAt is null)
            {
                affected.UnionWith(await MarkLeftAsync(guildId, userId, member, fallbackName: null, now, cancellationToken));
                result.Departed++;
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await RerenderAsync(guildId, affected, cancellationToken);

        result.PostsUpdated = affected.Count;
        return result;
    }

    /// <summary>Users with an RSVP or a stored name in the guild.</summary>
    public async Task<IReadOnlySet<ulong>> GetTrackedUserIdsAsync(ulong guildId, CancellationToken cancellationToken = default)
    {
        var fromRsvps = await db.EventRsvps
            .Where(r => r.GuildId == guildId)
            .Select(r => r.DiscordUserId)
            .Distinct()
            .ToListAsync(cancellationToken);
        var fromMembers = await db.GuildMembers
            .Where(m => m.GuildId == guildId)
            .Select(m => m.DiscordUserId)
            .ToListAsync(cancellationToken);

        return fromRsvps.Concat(fromMembers).ToHashSet();
    }

    /// <summary>
    /// Stores or refreshes a member's name and clears any departure. Does not save.
    /// </summary>
    /// <returns>True when a row was added or changed.</returns>
    internal static async Task<bool> UpsertAsync(
        IApplicationDbContext db, ulong guildId, ulong userId, string displayName, DateTime now, bool createIfMissing,
        CancellationToken cancellationToken)
    {
        displayName = Clean(displayName);
        var member = await db.GuildMembers.FindAsync([guildId, userId], cancellationToken);

        if (member is null)
        {
            if (!createIfMissing) return false;
            db.GuildMembers.Add(new GuildMember { GuildId = guildId, DiscordUserId = userId, DisplayName = displayName, UpdatedAt = now });
            return true;
        }

        if (member.DisplayName == displayName && member.LeftAt is null) return false;

        member.DisplayName = displayName;
        member.LeftAt = null;
        member.UpdatedAt = now;
        return true;
    }

    private async Task<IReadOnlyCollection<Guid>> MarkLeftAsync(
        ulong guildId, ulong userId, GuildMember? member, string? fallbackName, DateTime now, CancellationToken cancellationToken)
    {
        if (member is not null)
        {
            member.LeftAt ??= now;
        }
        else
        {
            // Left before their name was ever stored (e.g. RSVPed before names were tracked).
            db.GuildMembers.Add(new GuildMember
            {
                GuildId = guildId,
                DiscordUserId = userId,
                DisplayName = Clean(string.IsNullOrWhiteSpace(fallbackName) ? FormerMemberName : fallbackName),
                UpdatedAt = now,
                LeftAt = now,
            });
        }

        // Upcoming = not started yet. RSVPs to past events stay as history.
        var upcoming = await db.EventRsvps
            .Where(r => r.GuildId == guildId && r.DiscordUserId == userId && r.Event.StartDateTime >= now)
            .ToListAsync(cancellationToken);
        db.EventRsvps.RemoveRange(upcoming);

        logger.LogInformation(
            "Member {UserId} left guild {GuildId}; removed {RsvpCount} upcoming RSVP(s)", userId, guildId, upcoming.Count);

        return upcoming.Select(r => r.EventId).ToList();
    }

    private async Task RerenderAsync(ulong guildId, IEnumerable<Guid> eventIds, CancellationToken cancellationToken)
    {
        var ids = eventIds.Distinct().ToList();
        if (ids.Count == 0) return;

        var messages = await db.GuildEventMessages
            .Include(m => m.Event)
            .Where(m => m.GuildId == guildId && ids.Contains(m.EventId) && m.DeletedAt == null)
            .ToListAsync(cancellationToken);

        foreach (var message in messages)
        {
            using var postLock = await locks.AcquireEventPostsAsync(guildId, cancellationToken);

            // A reorder or a channel change may have moved the event to another post since the rows were loaded.
            var currentPost = await db.GetCurrentPostAsync(message.Id, cancellationToken);
            if (currentPost is null) continue;
            message.ChannelId = currentPost.ChannelId;
            message.MessageId = currentPost.MessageId;

            try
            {
                var summary = await rsvps.GetSummaryAsync(message.EventId, guildId, cancellationToken);
                await publisher.UpdateAsync(message, message.Event, summary, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex,
                    "Failed to refresh RSVP counts on message {MessageId} in guild {GuildId}", message.MessageId, guildId);
            }
        }
    }

    private static string Clean(string name)
    {
        name = name.Trim();
        return name.Length <= GuildMember.MaxDisplayNameLength ? name : name[..GuildMember.MaxDisplayNameLength];
    }
}

public sealed class MemberReconcileResult
{
    public int Updated { get; set; }
    public int Departed { get; set; }
    public int PostsUpdated { get; set; }
}
