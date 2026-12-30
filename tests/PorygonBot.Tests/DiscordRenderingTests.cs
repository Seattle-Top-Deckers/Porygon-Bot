using PorygonBot.Application.Rsvps;
using PorygonBot.Bot.Discord;
using PorygonBot.Domain;

namespace PorygonBot.Tests;

public class DiscordRenderingTests
{
    private static PokemonEvent Event(EventStatus status = EventStatus.Active) => new()
    {
        Source = "pokedata",
        SourceEventId = "26-10-001183",
        Name = "Wirth Collecting League Cup Q3 2026",
        Game = PokemonGame.TCG,
        EventType = PokemonEventType.Cup,
        Status = status,
        StartDateTime = new DateTime(2026, 10, 9, 23, 0, 0, DateTimeKind.Utc),
        VenueName = "WIRTH COLLECTING",
        City = "Waxahachie",
        Region = "Texas",
        RegistrationUrl = "https://www.pokemon.com/us/pokemon-trainer-club/play-pokemon-tournaments/26-10-001183/",
        SourceUrl = "https://pokedata.ovh/events2/",
    };

    [Theory]
    [InlineData(RsvpStatus.Interested)]
    [InlineData(RsvpStatus.Going)]
    [InlineData(RsvpStatus.NotGoing)]
    public void Button_ids_round_trip(RsvpStatus status)
    {
        var eventId = Guid.NewGuid();
        var parts = RsvpButtonId.Create(eventId, status).Split(':');

        Assert.Equal(RsvpButtonId.Prefix, parts[0]);
        Assert.True(RsvpButtonId.TryParseEventId(parts[1], out var parsedId));
        Assert.True(RsvpButtonId.TryParseStatus(parts[2], out var parsedStatus));
        Assert.Equal(eventId, parsedId);
        Assert.Equal(status, parsedStatus);
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("")]
    [InlineData("00000000-0000-0000-0000-000000000000; DROP")]
    public void Malformed_event_ids_are_rejected(string token) =>
        Assert.False(RsvpButtonId.TryParseEventId(token, out _));

    [Fact]
    public void Embed_shows_details_counts_and_disclaimer()
    {
        var embed = EventEmbedBuilder.BuildEmbed(Event(), new RsvpSummary(4, 3, 1));

        Assert.Equal("League Cup — WIRTH COLLECTING", embed.Title);
        Assert.Contains("<t:1791586800:F>", embed.Description);
        Assert.Contains("WIRTH COLLECTING — Waxahachie, Texas", embed.Description);
        Assert.Contains("👀 4 Interested", embed.Description);
        Assert.Contains("✅ 3 Going", embed.Description);
        Assert.Equal(EventEmbedBuilder.SourceDisclaimer, embed.Footer?.Text);
        Assert.Equal(Event().RegistrationUrl, embed.Url);
    }

    [Fact]
    public void Removed_event_is_flagged_and_rsvp_buttons_disabled()
    {
        var ev = Event(EventStatus.Removed);

        var embed = EventEmbedBuilder.BuildEmbed(ev, RsvpSummary.Empty);
        var components = EventEmbedBuilder.BuildComponents(ev, ev.StartDateTime.AddDays(-1));

        Assert.StartsWith("[Possibly cancelled]", embed.Title);
        Assert.Contains("may be cancelled", embed.Description);
        var buttons = components.Components.SelectMany(row => ((Discord.ActionRowComponent)row).Components)
            .Cast<Discord.ButtonComponent>().ToList();
        Assert.Equal(4, buttons.Count);
        Assert.All(buttons.Where(b => b.CustomId.StartsWith(RsvpButtonId.Prefix)), b => Assert.True(b.IsDisabled));

        // Viewing attendees stays possible on a possibly cancelled event.
        var attendees = Assert.Single(buttons, b => b.CustomId == AttendeesButtonId.Create(ev.Id));
        Assert.False(attendees.IsDisabled);
        Assert.Equal("Who's going?", attendees.Label);
    }

    [Fact]
    public void Rsvp_buttons_are_greyed_out_once_rsvps_close_but_whos_going_stays_enabled()
    {
        var ev = Event();
        List<Discord.ButtonComponent> Buttons(DateTime now) => EventEmbedBuilder.BuildComponents(ev, now).Components
            .SelectMany(row => ((Discord.ActionRowComponent)row).Components).Cast<Discord.ButtonComponent>().ToList();

        Assert.All(Buttons(ev.StartDateTime), b => Assert.False(b.IsDisabled));

        var closed = Buttons(ev.GetRsvpClosesAt());
        Assert.All(closed.Where(b => b.CustomId.StartsWith(RsvpButtonId.Prefix)), b => Assert.True(b.IsDisabled));
        Assert.False(Assert.Single(closed, b => b.CustomId == AttendeesButtonId.Create(ev.Id)).IsDisabled);
    }

    [Fact]
    public void Embed_links_the_official_page_but_not_pokedata()
    {
        var embed = EventEmbedBuilder.BuildEmbed(Event(), RsvpSummary.Empty);

        Assert.Contains($"[Play Pokémon Page]({Event().RegistrationUrl})", embed.Description);
        Assert.DoesNotContain("pokedata.ovh", embed.Description);
        Assert.DoesNotContain("[Event Page]", embed.Description);
        Assert.DoesNotContain("📋", embed.Description);
    }

    [Fact]
    public void Registration_details_show_next_to_the_official_link()
    {
        var embed = EventEmbedBuilder.BuildEmbed(Event(), RsvpSummary.Empty,
            new RegistrationDetails("https://example.com/cup", 64, RegistrationStatus.Accepting));

        Assert.Contains("📋 Accepting Registrations · Max 64 players", embed.Description);
        Assert.Contains(
            $"[Event Page](https://example.com/cup) · [Play Pokémon Page]({Event().RegistrationUrl})", embed.Description);
        Assert.Equal("https://example.com/cup", embed.Url);
    }

    [Fact]
    public void Entry_fee_and_details_show_on_a_pokedata_event()
    {
        var lines = EventEmbedBuilder.BuildEmbed(Event(), RsvpSummary.Empty, new RegistrationDetails(EntryFee: "$5", Details: "Bring *sleeves*"))
            .Description.ReplaceLineEndings("\n").Split('\n');

        Assert.Contains("🎟️ Entry: $5", lines);
        Assert.Contains("📝 Bring \\*sleeves\\*", lines);
    }

    [Theory]
    [InlineData(null, RegistrationStatus.NotAccepting, "📋 Not Accepting Registrations")]
    [InlineData(32, null, "📋 Max 32 players")]
    public void Registration_line_shows_only_what_is_known(int? capacity, RegistrationStatus? status, string expected)
    {
        var lines = EventEmbedBuilder.BuildEmbed(Community(), RsvpSummary.Empty, new RegistrationDetails(null, capacity, status))
            .Description.ReplaceLineEndings("\n").Split('\n');

        Assert.Contains(expected, lines);
    }

    [Fact]
    public void Attendee_list_mentions_members_and_names_departed_members_in_plain_text()
    {
        var text = EventEmbedBuilder.BuildAttendeeList("**Header**",
        [
            new Attendee(1, RsvpStatus.Going, "Ash", HasLeft: false),
            new Attendee(2, RsvpStatus.Going, "Brock_*", HasLeft: true),
            new Attendee(3, RsvpStatus.Interested, null, HasLeft: false),
        ]);

        Assert.StartsWith("**Header**", text);
        Assert.Contains("✅ **Going (2)**", text);
        Assert.Contains("<@1> · Brock\\_\\*", text);
        Assert.Contains("👀 **Interested (1)**\n<@3>", text.ReplaceLineEndings("\n"));
        Assert.True(text.IndexOf("Going", StringComparison.Ordinal) < text.IndexOf("Interested", StringComparison.Ordinal));
    }

    [Fact]
    public void Embed_names_going_then_interested_with_departed_members_in_plain_text()
    {
        var summary = new RsvpSummary(1, 2, 0)
        {
            Attendees =
            [
                new Attendee(1, RsvpStatus.Going, "Ash", HasLeft: false),
                new Attendee(2, RsvpStatus.Going, "Brock_*", HasLeft: true),
                new Attendee(3, RsvpStatus.Interested, "Misty", HasLeft: false),
            ],
        };

        var description = EventEmbedBuilder.BuildEmbed(Event(), summary).Description;

        Assert.Contains("✅ 2 Going: <@1> · Brock\\_\\*", description);
        Assert.Contains("👀 1 Interested: <@3>", description);
        Assert.DoesNotContain("more", description);
        Assert.True(description.IndexOf("Going", StringComparison.Ordinal) < description.IndexOf("Interested", StringComparison.Ordinal));
    }

    [Fact]
    public void Embed_caps_names_per_status_and_counts_the_rest()
    {
        var attendees = Enumerable.Range(1, 11).Select(i => new Attendee((ulong)i, RsvpStatus.Interested, $"P{i:00}", false))
            .Append(new Attendee(99, RsvpStatus.Going, "Ash", false))
            .ToList();

        var description = EventEmbedBuilder.BuildEmbed(Event(), new RsvpSummary(11, 1, 0) { Attendees = attendees }).Description;

        var interested = description.ReplaceLineEndings("\n").Split('\n').Single(l => l.StartsWith("👀"));
        Assert.Equal(EventEmbedBuilder.MaxInlineNames, interested.Split(" · ").Length);
        Assert.Contains("<@8>", interested);
        Assert.DoesNotContain("<@9>", interested);
        Assert.EndsWith(" +3 more", interested);
        Assert.Contains("✅ 1 Going: <@99>", description);
    }

    [Fact]
    public void Embed_without_rsvps_shows_plain_counts()
    {
        var description = EventEmbedBuilder.BuildEmbed(Event(), RsvpSummary.Empty).Description;

        Assert.Contains("✅ 0 Going\n", description.ReplaceLineEndings("\n"));
        Assert.Contains("👀 0 Interested\n", description.ReplaceLineEndings("\n"));
    }

    private static PokemonEvent Community(CommunityEventCategory category = CommunityEventCategory.Tournament) => new()
    {
        Source = PokemonEvent.ManualSource,
        SourceEventId = "1",
        Name = "Emerald City 2K",
        EventType = PokemonEventType.Community,
        StartDateTime = new DateTime(2027, 1, 16, 19, 0, 0, DateTimeKind.Utc),
        VenueName = "Tabletop Village",
        Address = "123 Main St, Seattle",
        Category = category,
        Format = EventFormat.Retro,
        Prizes = "$2,000 pool",
        EntryFee = "$30",
        Details = "Max 64 players",
        RegistrationUrl = "https://example.com/2k",
        CreatedByName = "Ash",
    };

    [Fact]
    public void Community_event_shows_its_own_name_details_and_author()
    {
        var embed = EventEmbedBuilder.BuildEmbed(Community(), RsvpSummary.Empty);

        Assert.Equal("Tournament — Emerald City 2K", embed.Title);
        Assert.Contains("📍 Tabletop Village — 123 Main St, Seattle", embed.Description);
        Assert.Contains("🏆 Tournament · Retro · $2,000 pool", embed.Description);
        Assert.Contains("Entry: $30", embed.Description);
        Assert.Contains("Max 64 players", embed.Description);
        Assert.Contains("[Event Page](https://example.com/2k)", embed.Description);
        Assert.Equal("Added by @Ash", embed.Footer?.Text);
    }

    [Fact]
    public void Cancelled_community_event_is_greyed_out_but_whos_going_stays_enabled()
    {
        var ev = Community();
        ev.Status = EventStatus.Cancelled;

        var embed = EventEmbedBuilder.BuildEmbed(ev, RsvpSummary.Empty);
        var buttons = EventEmbedBuilder.BuildComponents(ev, ev.StartDateTime.AddDays(-1)).Components
            .SelectMany(row => ((Discord.ActionRowComponent)row).Components).Cast<Discord.ButtonComponent>().ToList();

        Assert.Equal("[Cancelled] Tournament — Emerald City 2K", embed.Title);
        Assert.Equal(0x606060u, embed.Color!.Value.RawValue);
        Assert.All(buttons.Where(b => b.CustomId.StartsWith(RsvpButtonId.Prefix)), b => Assert.True(b.IsDisabled));
        Assert.False(Assert.Single(buttons, b => b.CustomId == AttendeesButtonId.Create(ev.Id)).IsDisabled);
        Assert.EndsWith("(cancelled)", EventEmbedBuilder.AutocompleteLabel(ev));
    }

    [Theory]
    [InlineData(PokemonEventType.Challenge, null, 0x1E88E5)]
    [InlineData(PokemonEventType.Cup, null, 0xEC407A)]
    [InlineData(PokemonEventType.Regional, null, 0xC77C02)]
    [InlineData(PokemonEventType.International, null, 0xC77C02)]
    [InlineData(PokemonEventType.SpecialEvent, null, 0xC77C02)]
    [InlineData(PokemonEventType.Prerelease, null, 0x009E73)]
    [InlineData(PokemonEventType.Community, CommunityEventCategory.Release, 0x009E73)]
    [InlineData(PokemonEventType.Community, CommunityEventCategory.Tournament, 0x9575CD)]
    [InlineData(PokemonEventType.Community, CommunityEventCategory.Other, 0x9575CD)]
    [InlineData(PokemonEventType.Friendly, null, 0x878D99)]
    [InlineData(PokemonEventType.Other, null, 0x878D99)]
    public void Colors_follow_the_palette(PokemonEventType type, CommunityEventCategory? category, int color)
    {
        var ev = Event();
        ev.EventType = type;
        ev.Category = category;

        Assert.Equal((uint)color, EventEmbedBuilder.BuildEmbed(ev, RsvpSummary.Empty).Color!.Value.RawValue);
    }

    [Fact]
    public void Attendee_list_with_nobody_says_so()
    {
        var text = EventEmbedBuilder.BuildAttendeeList("**Header**", []);

        Assert.Contains("Nobody has marked themselves Going or Interested yet.", text);
        Assert.DoesNotContain("Going (", text);
    }

    [Fact]
    public void Long_attendee_list_fits_in_a_discord_message()
    {
        var attendees = Enumerable.Range(1, 200)
            .Select(i => new Attendee(100_000_000_000_000_000UL + (ulong)i, i % 2 == 0 ? RsvpStatus.Going : RsvpStatus.Interested, $"Player {i}", false))
            .ToList();

        var text = EventEmbedBuilder.BuildAttendeeList("**Header**", attendees);

        Assert.True(text.Length <= 2000, $"Length {text.Length}");
        Assert.Contains("more.", text);
        Assert.Contains("✅ **Going (100)**", text);
        Assert.Contains("👀 **Interested (100)**", text);
    }

    [Fact]
    public void Autocomplete_label_uses_venue_local_date()
    {
        // 23:00 UTC on Oct 9 is 4 PM on Friday Oct 9 in Texas.
        var ev = Event();
        ev.TimeZoneId = "America/Chicago";
        Assert.Equal("Fri Oct 9 · WIRTH COLLECTING League Cup", EventEmbedBuilder.AutocompleteLabel(ev));

        // 03:00 UTC on Oct 10 is still Friday Oct 9 in Texas.
        ev.StartDateTime = new DateTime(2026, 10, 10, 3, 0, 0, DateTimeKind.Utc);
        Assert.StartsWith("Fri Oct 9 ·", EventEmbedBuilder.AutocompleteLabel(ev));

        var removed = Event(EventStatus.Removed);
        Assert.EndsWith("(possibly cancelled)", EventEmbedBuilder.AutocompleteLabel(removed));
    }
}
