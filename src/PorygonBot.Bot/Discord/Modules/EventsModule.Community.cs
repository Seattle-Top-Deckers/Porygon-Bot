using System.Text;
using Discord;
using Discord.Interactions;
using PorygonBot.Application.Community;
using PorygonBot.Application.Rsvps;
using PorygonBot.Domain;

namespace PorygonBot.Bot.Discord.Modules;

/// <summary>The commands that add and cancel events that members enter by hand, and edit the details of any event.</summary>
/// <remarks>
/// Open to everyone. Anyone can edit any event's registration details, and the entry fee and details of PokéData events,
/// but members can cancel, or edit the other fields of, only the events they added, unless they have Manage Server. In the same module as the
/// other <c>/events</c> commands because Discord needs all subcommands registered under one command.
/// </remarks>
public sealed partial class EventsModule
{
    private const string ConfirmPrefix = "community-event-post";
    private const string DiscardPrefix = "community-event-discard";

    private const int MaxNameLength = 100;
    private const int MaxAddressLength = 200;
    private const int MaxLinkLength = 500;
    private const int MaxDetailsLength = 300;
    private const int MaxCapacity = 10_000;

    [SlashCommand("add", "Add a community event and post it right away")]
    public async Task AddAsync(
        [Summary("name", "Event name, e.g. Emerald City 2K")][MaxLength(MaxNameLength)] string name,
        [Summary("category", "What kind of event it is")] CommunityEventCategory category,
        [Summary("date", "Date as year-month-day, e.g. 2027-01-16")] string date,
        [Summary("time", "Start time at the venue, e.g. 11:00 AM")] string time,
        [Summary("venue", "Venue name, e.g. Tabletop Village")][MaxLength(MaxNameLength)] string venue,
        [Summary("address", "Street and city. Also sets the time zone")][MaxLength(MaxAddressLength)] string? address = null,
        [Summary("format", "Game format. Limited means draft or sealed")] EventFormat? format = null,
        [Summary("link", "Registration or info page, starting with https://")][MaxLength(MaxLinkLength)] string? link = null,
        [Summary("entry_fee", "e.g. $30")][MaxLength(MaxNameLength)] string? entryFee = null,
        [Summary("prizes", "e.g. $2,000 pool + product")][MaxLength(MaxNameLength)] string? prizes = null,
        [Summary("details", "Anything else, e.g. max players or deck registration")][MaxLength(MaxDetailsLength)] string? details = null)
    {
        // Looking up the address can exceed Discord's 3-second response window.
        await DeferAsync(ephemeral: true);

        var userName = (Context.User as IGuildUser)?.DisplayName ?? Context.User.GlobalName ?? Context.User.Username;
        var result = await communityEvents.AddAsync(Context.Guild.Id, Context.User.Id, userName, new CommunityEventInput
        {
            Name = name,
            Category = category,
            Date = date,
            Time = time,
            Venue = venue,
            Address = address,
            Format = format,
            Link = link,
            EntryFee = entryFee,
            Prizes = prizes,
            Details = details,
        });

        if (result.Outcome == CommunityEventOutcome.LooksLikeDuplicate)
        {
            var (ev, message, _) = result.Duplicate!;
            var id = result.PendingId.ToString("N");
            await FollowupAsync(
                $"This looks like it's already posted: [{Format.Sanitize(EventEmbedBuilder.ShortName(ev))}]" +
                $"({EventEmbedBuilder.MessageLink(message)}), {EventEmbedBuilder.Timestamp(ev.StartDateTime, 'F')}.",
                components: new ComponentBuilder()
                    .WithButton("Post anyway", $"{ConfirmPrefix}:{id}", ButtonStyle.Primary)
                    .WithButton("Cancel", $"{DiscardPrefix}:{id}", ButtonStyle.Secondary)
                    .Build(),
                ephemeral: true,
                allowedMentions: AllowedMentions.None);
            return;
        }

        await FollowupAsync(Describe(result, "Posted"), embed: Preview(result), ephemeral: true, allowedMentions: AllowedMentions.None);
    }

    [ComponentInteraction(ConfirmPrefix + ":*", ignoreGroupNames: true)]
    public async Task ConfirmAsync(string pendingToken)
    {
        await DeferAsync(ephemeral: true);

        var result = Guid.TryParseExact(pendingToken, "N", out var id)
            ? await communityEvents.ConfirmAsync(Context.Guild.Id, Context.User.Id, id)
            : CommunityEventResult.Fail(CommunityEventService.PendingExpiredError);
        await ReplaceWarningAsync(Describe(result, "Posted"), Preview(result));
    }

    [ComponentInteraction(DiscardPrefix + ":*", ignoreGroupNames: true)]
    public async Task DiscardAsync(string pendingToken)
    {
        await DeferAsync(ephemeral: true);

        var discarded = Guid.TryParseExact(pendingToken, "N", out var id)
                        && await communityEvents.DiscardAsync(Context.Guild.Id, Context.User.Id, id);
        await ReplaceWarningAsync(discarded ? "OK, nothing was posted." : CommunityEventService.PendingExpiredError, embed: null);
    }

    [SlashCommand("edit", "Add a link, capacity, entry fee or other details to an event, or fix one you added")]
    public async Task EditAsync(
        [Summary("event", "The event to change")][Autocomplete(typeof(EditableEventAutocompleteHandler))] string eventId,
        [Summary("link", "Event page starting with https://, or none to clear")][MaxLength(MaxLinkLength)] string? link = null,
        [Summary("capacity", "Most players who can register, or 0 to clear")][MinValue(0)][MaxValue(MaxCapacity)] int? capacity = null,
        [Summary("registration", "Whether the event still accepts registrations")] RegistrationChoice? registration = null,
        [Summary("name", "Event name")][MaxLength(MaxNameLength)] string? name = null,
        [Summary("category", "What kind of event it is")] CommunityEventCategory? category = null,
        [Summary("date", "Date as year-month-day, e.g. 2027-01-16")] string? date = null,
        [Summary("time", "Start time at the venue, e.g. 11:00 AM")] string? time = null,
        [Summary("venue", "Venue name")][MaxLength(MaxNameLength)] string? venue = null,
        [Summary("address", "Street and city, or none to clear")][MaxLength(MaxAddressLength)] string? address = null,
        [Summary("format", "Game format. Limited means draft or sealed")] EventFormat? format = null,
        [Summary("entry_fee", "e.g. $30, or none to clear")][MaxLength(MaxNameLength)] string? entryFee = null,
        [Summary("prizes", "e.g. $2,000 pool + product, or none to clear")][MaxLength(MaxNameLength)] string? prizes = null,
        [Summary("details", "Anything else, or none to clear")][MaxLength(MaxDetailsLength)] string? details = null)
    {
        await DeferAsync(ephemeral: true);

        var result = await communityEvents.EditAsync(
            Context.Guild.Id, Context.User.Id, CommunityEventAutocompleteHandler.CanManageAll(Context.User), ParseEventId(eventId),
            new CommunityEventInput
            {
                Name = name,
                Category = category,
                Date = date,
                Time = time,
                Venue = venue,
                Address = address,
                Format = format,
                Link = link,
                EntryFee = entryFee,
                Prizes = prizes,
                Details = details,
                Capacity = capacity,
                Registration = registration switch
                {
                    RegistrationChoice.Accepting => RegistrationStatus.Accepting,
                    RegistrationChoice.NotAccepting => RegistrationStatus.NotAccepting,
                    RegistrationChoice.Unknown => RegistrationStatus.Unknown,
                    _ => null,
                },
            });

        await FollowupAsync(Describe(result, "Updated"), embed: Preview(result), ephemeral: true, allowedMentions: AllowedMentions.None);
    }

    [SlashCommand("cancel", "Mark a community event as cancelled")]
    public async Task CancelAsync(
        [Summary("event", "The event to cancel")][Autocomplete(typeof(CommunityEventAutocompleteHandler))] string eventId)
    {
        await DeferAsync(ephemeral: true);

        var result = await communityEvents.CancelAsync(
            Context.Guild.Id, Context.User.Id, CommunityEventAutocompleteHandler.CanManageAll(Context.User), ParseEventId(eventId));

        await FollowupAsync(
            Describe(result, "Marked as cancelled"), embed: Preview(result), ephemeral: true, allowedMentions: AllowedMentions.None);
    }

    /// <summary>The value comes from autocomplete, but members can also type free text. An empty ID matches no event.</summary>
    private static Guid ParseEventId(string value) => Guid.TryParseExact(value, "N", out var id) ? id : Guid.Empty;

    private Task ReplaceWarningAsync(string text, Embed? embed) =>
        ModifyOriginalResponseAsync(m =>
        {
            m.Content = text;
            m.Embed = embed;
            m.Components = new ComponentBuilder().Build();
            m.AllowedMentions = AllowedMentions.None;
        });

    /// <summary>The reply for a finished action. Also queues a sync, which puts the channel back in date order.</summary>
    private string Describe(CommunityEventResult result, string done)
    {
        if (result.Outcome == CommunityEventOutcome.Failed) return result.Error!;

        syncTrigger.Trigger();

        var (ev, message, _) = result.Listing!;
        var text = new StringBuilder($"{done}: {EventEmbedBuilder.MessageLink(message)}").AppendLine();
        // Only community events have a start that a member typed and should double-check.
        if (ev.IsCommunity) text.AppendLine($"Starts {EventEmbedBuilder.Timestamp(ev.StartDateTime, 'F')} in your time zone. Venue time zone: `{ev.TimeZoneId}`.");
        if (result.MatchedAddress is not null)
        {
            text.AppendLine($"Address matched to: {Format.Sanitize(result.MatchedAddress)} (© OpenStreetMap contributors)");
        }

        if (result.AddressNotFound)
        {
            text.AppendLine("⚠️ I couldn't look up that address, so I used the time zone above. Check that the start time is right.");
        }

        if (result.Outcome == CommunityEventOutcome.SavedButNotRedrawn)
        {
            text.AppendLine("⚠️ Discord didn't let me edit the post just now. I'll try again shortly.");
        }

        return text.ToString();
    }

    private static Embed? Preview(CommunityEventResult result) =>
        result.Listing is { } listing ? EventEmbedBuilder.BuildEmbed(listing.Event, RsvpSummary.Empty, listing.Message.GetRegistration()) : null;
}

/// <summary>The choices of the <c>registration</c> option.</summary>
public enum RegistrationChoice
{
    [ChoiceDisplay("Accepting Registrations")]
    Accepting,

    [ChoiceDisplay("Not Accepting Registrations")]
    NotAccepting,

    [ChoiceDisplay("Unknown (clear)")]
    Unknown,
}
