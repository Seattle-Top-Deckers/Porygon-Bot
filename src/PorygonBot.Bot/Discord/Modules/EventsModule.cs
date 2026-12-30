using System.Text;
using Discord;
using Discord.Interactions;
using PorygonBot.Application.Community;
using PorygonBot.Application.Providers;
using PorygonBot.Application.Queries;
using PorygonBot.Application.Rsvps;
using PorygonBot.Bot.Workers;
using PorygonBot.Domain;

namespace PorygonBot.Bot.Discord.Modules;

[Group("events", "Pokémon events in this server")]
[CommandContextType(InteractionContextType.Guild)]
public sealed partial class EventsModule(
    EventQueryService queries,
    NearbyEventSearchService nearby,
    RsvpService rsvps,
    UserCooldown cooldown,
    CommunityEventService communityEvents,
    SyncTrigger syncTrigger)
    : InteractionModuleBase<SocketInteractionContext>
{
    /// <summary>Name of the event type filter option on upcoming, mine and near.</summary>
    public const string TypeOption = "type";

    private const int ListLimit = 15;
    private static readonly TimeSpan NearCooldown = TimeSpan.FromSeconds(30);

    [SlashCommand("upcoming", "Show upcoming events the bot knows about")]
    public async Task UpcomingAsync([Summary(TypeOption, "Cups, Challenges or Community (default all)")] EventTypeFilter type = EventTypeFilter.All)
    {
        var events = await queries.GetUpcomingAsync(Context.Guild.Id, ListLimit, type);
        if (events.Count == 0)
        {
            await RespondAsync($"No upcoming {Plural(type)} yet.", ephemeral: true);
            return;
        }

        await RespondAsync(embed: BuildList($"Upcoming {Plural(type)}", events), ephemeral: true);
    }

    [SlashCommand("mine", "Show events you're interested in or going to")]
    public async Task MineAsync([Summary(TypeOption, "Cups, Challenges or Community (default all)")] EventTypeFilter type = EventTypeFilter.All)
    {
        var events = await queries.GetUserEventsAsync(Context.Guild.Id, Context.User.Id, ListLimit, type);
        if (events.Count == 0)
        {
            await RespondAsync($"You haven't marked any upcoming {Plural(type)} as Interested or Going.", ephemeral: true);
            return;
        }

        await RespondAsync(embed: BuildList($"Your {Plural(type)}", events), ephemeral: true);
    }

    [SlashCommand("details", "Show an event's details and who's going")]
    public async Task DetailsAsync(
        [Summary("event", "Pick an upcoming event, or type to search all events")][Autocomplete(typeof(EventAutocompleteHandler))] string eventId)
    {
        // The value comes from autocomplete, but users can also type free text: validate it.
        var listing = Guid.TryParseExact(eventId, "N", out var id)
            ? await queries.GetPostedAsync(Context.Guild.Id, id)
            : null;
        if (listing is null)
        {
            await RespondAsync("Pick an event from the list that appears as you type.", ephemeral: true);
            return;
        }

        var summary = await rsvps.GetSummaryAsync(id, Context.Guild.Id);
        var attendees = await rsvps.GetAttendeesAsync(id, Context.Guild.Id);
        // Posts are deleted after the event day; only link to one that still exists.
        var header = listing.Message.DeletedAt is null
            ? $"**Who's going** · [View post]({EventEmbedBuilder.MessageLink(listing.Message)})"
            : "**Who's going**";

        await RespondAsync(
            EventEmbedBuilder.BuildAttendeeList(header, attendees),
            // The full list is in the message text, so the embed shows only the counts.
            embed: EventEmbedBuilder.BuildEmbed(
                listing.Event, summary with { Attendees = [] }, listing.Message.GetRegistration()),
            ephemeral: true,
            allowedMentions: AllowedMentions.None);
    }

    [SlashCommand("near", "Search for League Challenges, Cups and community events near a place")]
    public async Task NearAsync(
        [Summary("location", "City, postcode or address, e.g. Austin, TX")][MinLength(2)][MaxLength(100)] string location,
        [Summary("radius", "Search radius (default 50)")][MinValue(1)][MaxValue(500)] double radius = 50,
        [Summary("unit", "Radius unit (default miles)")] DistanceUnit unit = DistanceUnit.Miles,
        [Summary("days", "How many days ahead to look (default 30)")][MinValue(1)][MaxValue(120)] int days = 30,
        [Summary(TypeOption, "Cups, Challenges or Community (default all)")] EventTypeFilter type = EventTypeFilter.All)
    {
        if (!cooldown.TryStart("events-near", Context.User.Id, NearCooldown, out var remaining))
        {
            await RespondAsync($"Please wait {Math.Ceiling(remaining.TotalSeconds):0}s before searching again.", ephemeral: true);
            return;
        }

        // Geocoding plus PokéData can exceed Discord's 3-second response window.
        await DeferAsync(ephemeral: true);

        NearbyEventSearchResult? result;
        try
        {
            result = await nearby.SearchAsync(Context.Guild.Id, location, radius, unit, days, type);
        }
        catch (GeocodingException)
        {
            await FollowupAsync("Location search is unavailable right now. Try again later.", ephemeral: true);
            return;
        }
        catch (EventProviderException)
        {
            await FollowupAsync("PokéData isn't responding right now. Try again later.", ephemeral: true);
            return;
        }

        if (result is null)
        {
            await FollowupAsync($"Couldn't find \"{Format.Sanitize(location)}\". Try a city and state, or a postcode.", ephemeral: true);
            return;
        }

        await FollowupAsync(embed: EventEmbedBuilder.BuildNearbyList(result, radius, unit, days, ListLimit, type), ephemeral: true);
    }

    private static string Plural(EventTypeFilter type) => type switch
    {
        EventTypeFilter.Cups => "League Cups",
        EventTypeFilter.Challenges => "League Challenges",
        EventTypeFilter.Community => "community events",
        _ => "events",
    };

    private static Embed BuildList(string title, IReadOnlyList<GuildEventListing> events)
    {
        var lines = new StringBuilder();
        foreach (var (ev, message, userStatus) in events)
        {
            var status = userStatus switch
            {
                RsvpStatus.Going => "✅ ",
                RsvpStatus.Interested => "👀 ",
                _ => "",
            };
            var place = ev.City is null ? "" : $" · {Format.Sanitize(ev.City)}";
            var cancelled = ev.Status == EventStatus.Cancelled ? "**Cancelled:** " : "";
            lines.AppendLine(
                $"{status}{cancelled}{EventEmbedBuilder.Timestamp(ev.StartDateTime, 'f')} — " +
                $"[{Format.Sanitize(EventEmbedBuilder.ShortName(ev))}]({EventEmbedBuilder.MessageLink(message)}){place}");
        }

        return new EmbedBuilder()
            .WithTitle(title)
            .WithDescription(lines.ToString())
            .WithFooter(EventEmbedBuilder.Disclaimer(events.Select(e => e.Event)))
            .Build();
    }
}
