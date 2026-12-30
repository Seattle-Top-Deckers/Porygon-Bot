using System.Globalization;
using System.Text;
using Discord;
using PorygonBot.Application.Queries;
using PorygonBot.Application.Rsvps;
using PorygonBot.Domain;

namespace PorygonBot.Bot.Discord;

/// <summary>Renders an event as a Discord embed with RSVP buttons.</summary>
public static class EventEmbedBuilder
{
    public const string SourceDisclaimer = "Event data from PokéData. Verify details with the tournament organizer.";

    /// <summary>For lists that include events members added.</summary>
    public const string MixedDisclaimer = "Event data from PokéData and members of this server. Verify details with the organizer.";

    /// <summary>
    /// Version of the post layout from <see cref="BuildEmbed"/> and <see cref="BuildComponents"/>. Bump it whenever
    /// either changes so the next sync re-renders existing posts. 1: added the "Who's going?" button.
    /// 2: removed the PokéData link. 3: Going and Interested names on the post. 4: new colors.
    /// 5: registration details, and "Play Pokémon Page" for the official link.
    /// </summary>
    public const int LayoutVersion = 5;

    /// <summary>Most names shown per status on the post; the rest are summed up as "+N more".</summary>
    public const int MaxInlineNames = 8;

    /// <summary>Discord's limit for plain message content.</summary>
    private const int MaxContentLength = 2000;

    // Every color except the faded grey has at least 3:1 contrast against Discord's light (#FFFFFF) and dark (#313338)
    // backgrounds. Color is only a second cue: titles always name the event type and say when an event is cancelled.
    private static readonly Color ChallengeColor = new(0x1E, 0x88, 0xE5);
    private static readonly Color CupColor = new(0xEC, 0x40, 0x7A);
    private static readonly Color MajorColor = new(0xC7, 0x7C, 0x02);
    private static readonly Color ReleaseColor = new(0x00, 0x9E, 0x73);
    private static readonly Color CommunityColor = new(0x95, 0x75, 0xCD);
    private static readonly Color OtherColor = new(0x87, 0x8D, 0x99);
    private static readonly Color CancelledColor = new(0x60, 0x60, 0x60);

    public static Embed BuildEmbed(PokemonEvent ev, RsvpSummary rsvps, RegistrationDetails? registration = null)
    {
        registration ??= RegistrationDetails.None;
        var removed = ev.Status == EventStatus.Removed;
        var cancelled = ev.Status == EventStatus.Cancelled;
        var typeLabel = TypeLabel(ev);
        var title = $"{typeLabel} — {(ev.IsCommunity ? ev.Name : ev.VenueName ?? ev.Name)}";

        var description = new StringBuilder();
        if (removed)
        {
            description.AppendLine("⚠️ **No longer listed on PokéData — this event may be cancelled. Check with the organizer.**");
            description.AppendLine();
        }
        else if (cancelled)
        {
            description.AppendLine("⚠️ **This event was cancelled.**");
            description.AppendLine();
        }

        // Community events already have their name in the title.
        if (!ev.IsCommunity && !string.Equals(ev.Name, ev.VenueName, StringComparison.OrdinalIgnoreCase))
        {
            description.AppendLine($"*{Escape(ev.Name)}*");
            description.AppendLine();
        }

        description.AppendLine($"📅 {Timestamp(ev.StartDateTime, 'F')} ({Timestamp(ev.StartDateTime, 'R')})");

        var location = Location(ev);
        if (location is not null) description.AppendLine($"📍 {Escape(location)}");

        if (ev.IsCommunity)
        {
            var facts = new[] { typeLabel, ev.Format is { } format ? FormatLabel(format) : null, ev.Prizes };
            description.AppendLine($"🏆 {string.Join(" · ", facts.OfType<string>().Select(Escape))}");
        }
        else
        {
            description.AppendLine($"🏆 Pokémon {GameLabel(ev.Game)} {typeLabel}");
        }

        // Community events have their own; members add them to PokéData events.
        var (entryFee, details) = ev.IsCommunity ? (ev.EntryFee, ev.Details) : (registration.EntryFee, registration.Details);
        if (entryFee is not null) description.AppendLine($"🎟️ Entry: {Escape(entryFee)}");
        if (details is not null) description.AppendLine($"📝 {Escape(details)}");

        var registrationFacts = new[]
        {
            registration.Status is { } registrationStatus ? RegistrationLabel(registrationStatus) : null,
            registration.Capacity is { } capacity ? $"Max {capacity} players" : null,
        };
        var registrationLine = string.Join(" · ", registrationFacts.OfType<string>());
        if (registrationLine.Length > 0) description.AppendLine($"📋 {registrationLine}");

        description.AppendLine();
        description.AppendLine(InlineAttendees("✅", rsvps.Going, "Going", rsvps.Attendees, RsvpStatus.Going));
        description.AppendLine(InlineAttendees("👀", rsvps.Interested, "Interested", rsvps.Attendees, RsvpStatus.Interested));

        // A community event's own link is its event page. A PokéData event's own link is the official Play! Pokémon page.
        var eventPageUrl = ev.IsCommunity ? ev.RegistrationUrl : registration.EventPageUrl;
        var links = new List<string>();
        if (eventPageUrl is not null) links.Add($"[Event Page]({eventPageUrl})");
        if (!ev.IsCommunity && ev.RegistrationUrl is not null) links.Add($"[Play Pokémon Page]({ev.RegistrationUrl})");
        if (links.Count > 0)
        {
            description.AppendLine();
            description.AppendLine(string.Join(" · ", links));
        }

        var embed = new EmbedBuilder()
            .WithTitle(Truncate(cancelled ? $"[Cancelled] {title}" : removed ? $"[Possibly cancelled] {title}" : title, EmbedBuilder.MaxTitleLength))
            .WithDescription(description.ToString())
            .WithColor(removed || cancelled ? CancelledColor : ColorFor(ev))
            // Footers can't show mentions, so this is the member's name when they added the event.
            .WithFooter(ev.IsCommunity ? $"Added by @{ev.CreatedByName}" : SourceDisclaimer);

        if ((eventPageUrl ?? ev.RegistrationUrl) is { } titleUrl) embed.WithUrl(titleUrl);

        return embed.Build();
    }

    /// <summary>
    /// One status line for the post, e.g. "✅ 3 Going: @Ash · @Brock · @Misty". Shows at most
    /// <see cref="MaxInlineNames"/> names, then "+N more". Mentions in embeds never ping anyone.
    /// </summary>
    private static string InlineAttendees(
        string emoji, int count, string label, IReadOnlyList<Attendee> attendees, RsvpStatus status)
    {
        var line = $"{emoji} {count} {label}";
        var group = attendees.Where(a => a.Status == status).ToList();
        if (group.Count == 0) return line;

        line += ": " + string.Join(" · ", group.Take(MaxInlineNames).Select(AttendeeName));

        // The count can include members whose names were not loaded; "more" covers everyone not named.
        var more = Math.Max(count, group.Count) - Math.Min(group.Count, MaxInlineNames);
        return more > 0 ? $"{line} +{more} more" : line;
    }

    /// <summary>
    /// RSVP buttons, greyed out once RSVPs close or when the event is or may be cancelled, and the "Who's going?" button.
    /// </summary>
    public static MessageComponent BuildComponents(PokemonEvent ev, DateTime utcNow)
    {
        var disabled = ev.Status != EventStatus.Active || !ev.IsRsvpOpen(utcNow);

        return new ComponentBuilder()
            .WithButton("Interested", RsvpButtonId.Create(ev.Id, RsvpStatus.Interested), ButtonStyle.Secondary, new Emoji("👀"), disabled: disabled)
            .WithButton("Going", RsvpButtonId.Create(ev.Id, RsvpStatus.Going), ButtonStyle.Success, new Emoji("✅"), disabled: disabled)
            .WithButton("Not Going", RsvpButtonId.Create(ev.Id, RsvpStatus.NotGoing), ButtonStyle.Danger, new Emoji("❌"), disabled: disabled)
            // Viewing attendees is always allowed, even when RSVPs are closed or the event may be cancelled.
            .WithButton("Who's going?", AttendeesButtonId.Create(ev.Id), ButtonStyle.Primary, new Emoji("👥"))
            .Build();
    }

    /// <summary>
    /// Renders the attendee list as message content: Going, then Interested. Current members are mentions, so viewers
    /// see current nicknames; send with <see cref="AllowedMentions.None"/> so nobody is pinged. Members who left the
    /// server show their last known nickname as plain text.
    /// </summary>
    public static string BuildAttendeeList(string header, IReadOnlyList<Attendee> attendees)
    {
        var text = new StringBuilder(header).AppendLine();

        if (attendees.Count == 0)
        {
            text.AppendLine();
            text.Append("Nobody has marked themselves Going or Interested yet.");
            return text.ToString();
        }

        var going = attendees.Where(a => a.Status == RsvpStatus.Going).ToList();
        var interested = attendees.Where(a => a.Status == RsvpStatus.Interested).ToList();

        // Reserve room for every section heading and a possible "…and N more" line.
        var budget = MaxContentLength - text.Length - 120;
        var hidden = 0;
        foreach (var (emoji, label, group) in new[] { ("✅", "Going", going), ("👀", "Interested", interested) })
        {
            if (group.Count == 0) continue;

            text.AppendLine();
            text.AppendLine($"{emoji} **{label} ({group.Count})**");

            var names = new List<string>();
            var used = 0;
            foreach (var attendee in group)
            {
                var name = AttendeeName(attendee);
                var cost = name.Length + 3;
                if (used + cost > budget)
                {
                    hidden++;
                    continue;
                }

                names.Add(name);
                used += cost;
            }

            budget -= used;
            if (names.Count > 0) text.AppendLine(string.Join(" · ", names));
        }

        if (hidden > 0)
        {
            text.AppendLine();
            text.AppendLine($"…and {hidden} more.");
        }

        return text.ToString().TrimEnd();
    }

    private static string AttendeeName(Attendee attendee) =>
        attendee is { HasLeft: true, DisplayName: not null }
            ? Escape(attendee.DisplayName)
            : MentionUtils.MentionUser(attendee.UserId);

    /// <summary>
    /// One-line autocomplete label in the venue's local date, e.g. "Sat Jan 10 · Over the Brick League Cup".
    /// </summary>
    public static string AutocompleteLabel(PokemonEvent ev)
    {
        var local = ev.GetLocalStart();
        var label = $"{local.ToString("ddd MMM d", CultureInfo.InvariantCulture)} · {ShortName(ev)}";
        if (ev.Status == EventStatus.Removed) label += " (possibly cancelled)";
        if (ev.Status == EventStatus.Cancelled) label += " (cancelled)";
        return Truncate(label, 100);
    }

    /// <summary>Renders a live nearby search. Always shows the resolved place so users can spot a wrong match.</summary>
    public static Embed BuildNearbyList(
        NearbyEventSearchResult result, double radius, DistanceUnit unit, int lookAheadDays, int limit,
        EventTypeFilter type = EventTypeFilter.All)
    {
        var unitLabel = unit == DistanceUnit.Kilometers ? "km" : "mi";
        var scope = string.Create(CultureInfo.InvariantCulture, $"within {radius:0.#} {unitLabel}, next {lookAheadDays} days");

        var description = new StringBuilder();
        description.AppendLine($"📍 {Escape(result.Location.DisplayName)}");
        var kinds = type switch
        {
            EventTypeFilter.Cups => "League Cups",
            EventTypeFilter.Challenges => "League Challenges",
            EventTypeFilter.Community => "Community events",
            _ => "League Challenges, Cups and community events",
        };
        description.AppendLine($"*{kinds} {scope}*");
        description.AppendLine();

        if (result.Events.Count == 0)
        {
            description.AppendLine("No events found. Try a larger radius or more days.");
        }

        var shown = 0;
        foreach (var (ev, distance) in result.Events.Take(limit))
        {
            var name = Escape(ShortName(ev));
            var link = ev.RegistrationUrl is null ? $"**{name}**" : $"[{name}]({ev.RegistrationUrl})";
            var place = ev.City is null ? "" : $" · {Escape(ev.City)}";
            var away = distance is null ? "" : string.Create(CultureInfo.InvariantCulture, $" · {distance:0} {unitLabel}");
            var line = $"{Timestamp(ev.StartDateTime, 'f')} — {link}{place}{away}";

            // Leave room for the "more" line below.
            if (description.Length + line.Length > EmbedBuilder.MaxDescriptionLength - 100) break;
            description.AppendLine(line);
            shown++;
        }

        if (shown < result.Events.Count)
        {
            description.AppendLine();
            description.AppendLine($"…and {result.Events.Count - shown} more. Narrow the radius or days to see them.");
        }

        return new EmbedBuilder()
            .WithTitle("Events near you")
            .WithDescription(description.ToString())
            .WithColor(OtherColor)
            .WithFooter($"{Disclaimer(result.Events.Select(e => e.Event))} Location search © OpenStreetMap contributors.")
            .Build();
    }

    /// <summary>The footer for a list of events.</summary>
    public static string Disclaimer(IEnumerable<PokemonEvent> events) =>
        events.Any(e => e.IsCommunity) ? MixedDisclaimer : SourceDisclaimer;

    /// <summary>Short one-line name, e.g. "Example Games League Cup", or a community event's own name.</summary>
    public static string ShortName(PokemonEvent ev) =>
        ev.IsCommunity ? ev.Name : $"{ev.VenueName ?? ev.Name} {TypeLabel(ev)}";

    public static string TypeLabel(PokemonEvent ev) => ev.EventType switch
    {
        PokemonEventType.Community when ev.Category is { } category and not CommunityEventCategory.Other => category.ToString(),
        PokemonEventType.Community => "Community Event",
        PokemonEventType.Cup => "League Cup",
        PokemonEventType.Challenge => "League Challenge",
        PokemonEventType.Prerelease => "Prerelease",
        PokemonEventType.Friendly => "Friendly",
        PokemonEventType.Regional => "Regional Championship",
        PokemonEventType.International => "International Championship",
        PokemonEventType.SpecialEvent => "Special Event",
        _ => "Event",
    };

    private static string? RegistrationLabel(RegistrationStatus status) => status switch
    {
        RegistrationStatus.Accepting => "Accepting Registrations",
        RegistrationStatus.NotAccepting => "Not Accepting Registrations",
        _ => null,
    };

    public static string StatusLabel(RsvpStatus status) => status switch
    {
        RsvpStatus.Interested => "Interested",
        RsvpStatus.Going => "Going",
        RsvpStatus.NotGoing => "Not Going",
        _ => status.ToString(),
    };

    public static string Timestamp(DateTime utc, char style) =>
        $"<t:{new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds()}:{style}>";

    public static string MessageLink(GuildEventMessage message) =>
        $"https://discord.com/channels/{message.GuildId}/{message.ChannelId}/{message.MessageId}";

    private static string? Location(PokemonEvent ev)
    {
        // Community events have the address as typed; PokéData events have a city and region.
        var place = ev.Address ?? string.Join(", ", new[] { ev.City, ev.Region }.Where(s => !string.IsNullOrWhiteSpace(s)));
        return (ev.VenueName, place) switch
        {
            (null, "") => null,
            (null, _) => place,
            (_, "") => ev.VenueName,
            _ => $"{ev.VenueName} — {place}",
        };
    }

    private static string GameLabel(PokemonGame game) => game switch
    {
        PokemonGame.TCG => "TCG",
        PokemonGame.VG => "VGC",
        PokemonGame.GO => "GO",
        _ => game.ToString(),
    };

    private static string FormatLabel(EventFormat format) => format switch
    {
        EventFormat.Limited => "Limited (draft/sealed)",
        EventFormat.Other => "Other format",
        _ => format.ToString(),
    };

    private static Color ColorFor(PokemonEvent ev) => ev.EventType switch
    {
        PokemonEventType.Challenge => ChallengeColor,
        PokemonEventType.Cup => CupColor,
        PokemonEventType.Regional or PokemonEventType.International or PokemonEventType.SpecialEvent => MajorColor,
        PokemonEventType.Prerelease => ReleaseColor,
        PokemonEventType.Community => ev.Category == CommunityEventCategory.Release ? ReleaseColor : CommunityColor,
        _ => OtherColor,
    };

    private static string Escape(string text) => Format.Sanitize(text);

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
