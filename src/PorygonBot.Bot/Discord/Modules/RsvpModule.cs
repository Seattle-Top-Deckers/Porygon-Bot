using Discord;
using Discord.Interactions;
using Discord.WebSocket;
using PorygonBot.Application.Caching;
using PorygonBot.Application.Publishing;
using PorygonBot.Application.Queries;
using PorygonBot.Application.Rsvps;

namespace PorygonBot.Bot.Discord.Modules;

public sealed class RsvpModule(
    RsvpService rsvpService, EventQueryService queries, IKeyedLock locks, TimeProvider clock, ILogger<RsvpModule> logger)
    : InteractionModuleBase<SocketInteractionContext>
{
    /// <summary>
    /// How long a click waits for a reorder to release the guild's posts. Discord needs a response within 3 seconds.
    /// </summary>
    private static readonly TimeSpan PostLockTimeout = TimeSpan.FromSeconds(2);

    private SocketMessageComponent Component => (SocketMessageComponent)Context.Interaction;

    [ComponentInteraction(RsvpButtonId.Prefix + ":*:*", ignoreGroupNames: true)]
    public async Task HandleAsync(string eventToken, string statusToken)
    {
        if (Context.Guild is null)
        {
            await RespondAsync("RSVPs only work inside a server.", ephemeral: true);
            return;
        }

        // Custom IDs come from the client: parse strictly and verify against the database.
        if (!RsvpButtonId.TryParseEventId(eventToken, out var eventId)
            || !RsvpButtonId.TryParseStatus(statusToken, out var status))
        {
            logger.LogWarning("Rejected malformed RSVP custom ID {CustomId}", Component.Data.CustomId);
            await RespondAsync("That button isn't valid anymore.", ephemeral: true);
            return;
        }

        // Hold the guild's post lock from the check to the edit, so a reorder can't move the event out of this post
        // in between and have this response write it back.
        IDisposable postLock;
        try
        {
            using var timeout = new CancellationTokenSource(PostLockTimeout);
            postLock = await locks.AcquireEventPostsAsync(Context.Guild.Id, timeout.Token);
        }
        catch (OperationCanceledException)
        {
            await RespondAsync(RsvpService.MovedError, ephemeral: true);
            return;
        }

        using var heldPostLock = postLock;

        var displayName = (Context.User as SocketGuildUser)?.DisplayName ?? Context.User.GlobalName ?? Context.User.Username;
        var result = await rsvpService.SetRsvpAsync(
            Context.Guild.Id, Component.Message.Id, Context.User.Id, eventId, status, displayName);

        if (result is { Succeeded: false, RsvpsClosed: true })
        {
            // The post may still show active buttons until the next closure check; grey them out now.
            await Component.UpdateAsync(m =>
                m.Components = EventEmbedBuilder.BuildComponents(result.Event!, clock.GetUtcNow().UtcDateTime));
            await FollowupAsync(result.Error, ephemeral: true);
            return;
        }

        if (!result.Succeeded)
        {
            await RespondAsync(result.Error, ephemeral: true);
            return;
        }

        // Refresh counts on the original post, then confirm privately to the user.
        await Component.UpdateAsync(m =>
        {
            m.Embed = EventEmbedBuilder.BuildEmbed(result.Event!, result.Summary!, result.Message!.GetRegistration());
            m.Components = EventEmbedBuilder.BuildComponents(result.Event!, clock.GetUtcNow().UtcDateTime);
        });

        await FollowupAsync(
            $"You're marked as **{EventEmbedBuilder.StatusLabel(status)}** for {EventEmbedBuilder.ShortName(result.Event!)}.",
            ephemeral: true);
    }

    [ComponentInteraction(AttendeesButtonId.Prefix + ":*", ignoreGroupNames: true)]
    public async Task ShowAttendeesAsync(string eventToken)
    {
        if (Context.Guild is null)
        {
            await RespondAsync("Attendee lists only work inside a server.", ephemeral: true);
            return;
        }

        var listing = RsvpButtonId.TryParseEventId(eventToken, out var eventId)
            ? await queries.GetPostedAsync(Context.Guild.Id, eventId)
            : null;
        if (listing is null)
        {
            logger.LogWarning("Rejected attendee list request {CustomId}", Component.Data.CustomId);
            await RespondAsync("This event isn't tracked in this server.", ephemeral: true);
            return;
        }

        var attendees = await rsvpService.GetAttendeesAsync(eventId, Context.Guild.Id);
        var header = $"**Who's going to {Format.Sanitize(EventEmbedBuilder.ShortName(listing.Event))}**";

        await RespondAsync(
            EventEmbedBuilder.BuildAttendeeList(header, attendees),
            ephemeral: true,
            allowedMentions: AllowedMentions.None);
    }
}
