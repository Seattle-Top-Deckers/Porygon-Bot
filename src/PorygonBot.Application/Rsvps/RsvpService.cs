using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using PorygonBot.Application.Members;
using PorygonBot.Application.Persistence;
using PorygonBot.Domain;

namespace PorygonBot.Application.Rsvps;

/// <param name="RsvpsClosed">
/// The RSVP was rejected because RSVPs closed. <see cref="Event"/> is set so the caller can grey out the buttons.
/// </param>
public sealed record RsvpResult(
    bool Succeeded,
    string? Error,
    PokemonEvent? Event = null,
    GuildEventMessage? Message = null,
    RsvpSummary? Summary = null,
    bool RsvpsClosed = false)
{
    public static RsvpResult Fail(string error) => new(false, error);
}

public class RsvpService(IApplicationDbContext db, TimeProvider clock, ILogger<RsvpService> logger)
{
    /// <summary>Shown when a click lands on a post that is being reordered and no longer holds the event.</summary>
    public const string MovedError = "The event posts are being put in date order. Please try again in a few seconds.";

    /// <summary>
    /// Sets the user's RSVP for an event in a guild, replacing any existing status.
    /// The event must have been posted in that guild as <paramref name="messageId"/>.
    /// <paramref name="displayName"/> is the member's server nickname, stored for attendee lists.
    /// </summary>
    public async Task<RsvpResult> SetRsvpAsync(
        ulong guildId,
        ulong messageId,
        ulong userId,
        Guid eventId,
        RsvpStatus status,
        string? displayName = null,
        CancellationToken cancellationToken = default)
    {
        var message = await db.GuildEventMessages
            .Include(m => m.Event)
            .SingleOrDefaultAsync(m => m.GuildId == guildId && m.EventId == eventId, cancellationToken);

        if (message is not null && message.DeletedAt is null && message.MessageId != messageId)
        {
            // The post is being reordered: it still shows this event, which has already moved to another post.
            logger.LogInformation(
                "Rejected RSVP for event {EventId} in guild {GuildId} on message {MessageId}; the event moved to message {CurrentMessageId}",
                eventId, guildId, messageId, message.MessageId);
            return RsvpResult.Fail(MovedError);
        }

        if (message is null || message.MessageId != messageId)
        {
            logger.LogWarning(
                "Rejected RSVP for unknown event {EventId} in guild {GuildId}, message {MessageId}",
                eventId, guildId, messageId);
            return RsvpResult.Fail("This event isn't tracked in this server.");
        }

        var pokemonEvent = message.Event;
        var now = clock.GetUtcNow().UtcDateTime;

        if (pokemonEvent.Status == EventStatus.Removed)
        {
            return RsvpResult.Fail("This event is no longer listed and may have been cancelled.");
        }

        if (pokemonEvent.Status == EventStatus.Cancelled)
        {
            return RsvpResult.Fail("This event was cancelled.");
        }

        if (!pokemonEvent.IsRsvpOpen(now))
        {
            return new RsvpResult(false, "RSVPs for this event are closed.", pokemonEvent, message, RsvpsClosed: true);
        }

        // A concurrent click from the same user can race the unique index; retry once.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await UpsertAsync(guildId, userId, eventId, status, now, cancellationToken);
                if (displayName is not null
                    && await GuildMemberService.UpsertAsync(db, guildId, userId, displayName, now, createIfMissing: true, cancellationToken))
                {
                    await db.SaveChangesAsync(cancellationToken);
                }

                break;
            }
            catch (DbUpdateException) when (attempt == 1)
            {
                db.ChangeTracker.Clear();
            }
        }

        var summary = await GetSummaryAsync(eventId, guildId, cancellationToken);
        return new RsvpResult(true, null, pokemonEvent, message, summary);
    }

    /// <summary>Counts per status, and the Going and Interested members shown by name on the post.</summary>
    public async Task<RsvpSummary> GetSummaryAsync(Guid eventId, ulong guildId, CancellationToken cancellationToken = default)
    {
        var counts = await db.EventRsvps
            .Where(r => r.EventId == eventId && r.GuildId == guildId)
            .GroupBy(r => r.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        int CountOf(RsvpStatus s) => counts.SingleOrDefault(c => c.Status == s)?.Count ?? 0;

        return new RsvpSummary(CountOf(RsvpStatus.Interested), CountOf(RsvpStatus.Going), CountOf(RsvpStatus.NotGoing))
        {
            Attendees = await GetAttendeesAsync(eventId, guildId, cancellationToken),
        };
    }

    /// <summary>
    /// Members marked Going or Interested for an event in a guild: Going first, then Interested,
    /// each sorted by stored name (members with no stored name last).
    /// </summary>
    public async Task<IReadOnlyList<Attendee>> GetAttendeesAsync(Guid eventId, ulong guildId, CancellationToken cancellationToken = default)
    {
        var rows = await (
                from r in db.EventRsvps.AsNoTracking()
                where r.EventId == eventId
                      && r.GuildId == guildId
                      && (r.Status == RsvpStatus.Going || r.Status == RsvpStatus.Interested)
                join m in db.GuildMembers.AsNoTracking()
                    on new { r.GuildId, r.DiscordUserId } equals new { m.GuildId, m.DiscordUserId } into names
                from m in names.DefaultIfEmpty()
                select new { r.DiscordUserId, r.Status, Name = m == null ? null : m.DisplayName, LeftAt = m == null ? null : m.LeftAt })
            .ToListAsync(cancellationToken);

        return rows
            .Select(x => new Attendee(x.DiscordUserId, x.Status, x.Name, x.LeftAt is not null))
            .OrderBy(a => a.Status == RsvpStatus.Going ? 0 : 1)
            .ThenBy(a => a.DisplayName is null ? 1 : 0)
            .ThenBy(a => a.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(a => a.UserId)
            .ToList();
    }

    private async Task UpsertAsync(
        ulong guildId, ulong userId, Guid eventId, RsvpStatus status, DateTime now, CancellationToken cancellationToken)
    {
        var rsvp = await db.EventRsvps.SingleOrDefaultAsync(
            r => r.EventId == eventId && r.GuildId == guildId && r.DiscordUserId == userId,
            cancellationToken);

        if (rsvp is null)
        {
            db.EventRsvps.Add(new EventRsvp
            {
                EventId = eventId,
                GuildId = guildId,
                DiscordUserId = userId,
                Status = status,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }
        else if (rsvp.Status == status)
        {
            return;
        }
        else
        {
            rsvp.Status = status;
            rsvp.UpdatedAt = now;
        }

        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "RSVP updated: user {UserId} is {RsvpStatus} for event {EventId} in guild {GuildId}",
            userId, status, eventId, guildId);
    }
}
