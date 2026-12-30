using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using PorygonBot.Application.Community;
using PorygonBot.Application.Providers;
using PorygonBot.Application.Rsvps;
using PorygonBot.Domain;
using PorygonBot.Infrastructure.TimeZones;

namespace PorygonBot.Tests;

public sealed class CommunityEventTests : IDisposable
{
    private const ulong RadiusGuild = 333;
    private const ulong Author = 1;
    private const ulong SomeoneElse = 2;

    private readonly TestHarness _h = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly StubGeocoder _geocoder = new();

    public CommunityEventTests() => _h.AddGuild(RadiusGuild, g =>
    {
        g.Country = null;
        (g.Latitude, g.Longitude, g.Radius) = (47.59, -122.35, 50);
    });

    public void Dispose() => _h.Dispose();

    private static CommunityEventInput Input(string name = "Emerald City 2K", string date = "2026-10-17", string venue = "Tabletop Village") => new()
    {
        Name = name,
        Category = CommunityEventCategory.Tournament,
        Date = date,
        Time = "11:00 AM",
        Venue = venue,
    };

    private async Task<T> WithServiceAsync<T>(Func<CommunityEventService, Task<T>> action)
    {
        await using var db = _h.Database.CreateContext();
        return await action(new CommunityEventService(
            db, _h.Publisher, new RsvpService(db, _h.Clock, NullLogger<RsvpService>.Instance), new CachedGeocoder(_geocoder, _cache),
            new GeoTimeZoneResolver(), _h.Locks, _cache, _h.Clock, NullLogger<CommunityEventService>.Instance));
    }

    private Task<CommunityEventResult> AddAsync(CommunityEventInput? input = null, ulong guildId = RadiusGuild, ulong userId = Author) =>
        WithServiceAsync(s => s.AddAsync(guildId, userId, "Ash", input ?? Input()));

    private Task<CommunityEventResult> EditAsync(Guid id, CommunityEventInput input, ulong userId = Author, bool canManageAll = false) =>
        WithServiceAsync(s => s.EditAsync(RadiusGuild, userId, canManageAll, id, input));

    private Task<CommunityEventResult> CancelAsync(Guid id, ulong userId = Author, bool canManageAll = false) =>
        WithServiceAsync(s => s.CancelAsync(RadiusGuild, userId, canManageAll, id));

    private async Task<PokemonEvent> StoredAsync(Guid id)
    {
        await using var db = _h.Database.CreateContext();
        return await db.Events.SingleAsync(e => e.Id == id);
    }

    [Fact]
    public async Task Adding_posts_right_away_beyond_the_look_ahead_and_records_the_owner()
    {
        var result = await AddAsync(Input(date: "2027-01-16"));

        Assert.Equal(CommunityEventOutcome.Succeeded, result.Outcome);
        var post = Assert.Single(_h.Publisher.Posts);
        var stored = await StoredAsync(post.EventId);
        Assert.Equal(PokemonEvent.ManualSource, stored.Source);
        Assert.Equal((RadiusGuild, Author, "Ash"), (stored.OwnerGuildId, stored.CreatedByUserId, stored.CreatedByName));
        // 11 AM in Seattle, from the server's own location.
        Assert.Equal("America/Los_Angeles", stored.TimeZoneId);
        Assert.Equal(new DateTime(2027, 1, 16, 19, 0, 0, DateTimeKind.Utc), stored.StartDateTime);
    }

    [Fact]
    public async Task Syncs_never_repost_it_or_share_it_with_other_servers_or_flag_it_missing()
    {
        await AddAsync();
        _h.Provider.Events = [_h.SourceEvent("26-10-000001")];

        await _h.SyncAsync();
        await _h.SyncAsync();
        await _h.SyncAsync();

        var post = Assert.Single(_h.Publisher.Posts, p => p.GuildId == RadiusGuild);
        Assert.DoesNotContain(_h.Publisher.Posts, p => p.GuildId == TestHarness.GuildId && p.EventId == post.EventId);
        Assert.Equal(EventStatus.Active, (await StoredAsync(post.EventId)).Status);
    }

    [Fact]
    public async Task Address_sets_the_time_zone_and_coordinates()
    {
        _geocoder.Location = new GeocodedLocation(40.71, -74.0, "New York");

        var ev = (await AddAsync(Input() with { Address = "1 Broadway, New York" })).Listing!.Event;

        Assert.Equal("America/New_York", ev.TimeZoneId);
        Assert.Equal(new DateTime(2026, 10, 17, 15, 0, 0, DateTimeKind.Utc), ev.StartDateTime);
        Assert.Equal(40.71, ev.Latitude);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Address_that_cannot_be_looked_up_falls_back_to_the_servers_time_zone(bool serviceDown)
    {
        _geocoder.Failure = serviceDown ? new GeocodingException("down") : null;

        var result = await AddAsync(Input() with { Address = "Nowhere" });

        Assert.True(result.AddressNotFound);
        Assert.Equal("America/Los_Angeles", result.Listing!.Event.TimeZoneId);
        Assert.Equal("Nowhere", result.Listing.Event.Address);
    }

    [Fact]
    public async Task Region_server_uses_its_regions_time_zone_only_when_there_is_exactly_one()
    {
        async Task CacheAsync(string id, string region, string zone)
        {
            await using var db = _h.Database.CreateContext();
            var ev = _h.SourceEvent(id, region: region);
            ev.TimeZoneId = zone;
            db.Events.Add(ev);
            await db.SaveChangesAsync();
        }

        var unknown = await AddAsync(guildId: TestHarness.GuildId);
        Assert.Contains("time zone", unknown.Error);

        await CacheAsync("a", "texas", "America/Chicago");
        await CacheAsync("b", "Oregon", "America/Los_Angeles");
        var known = await AddAsync(guildId: TestHarness.GuildId);
        Assert.Equal("America/Chicago", known.Listing!.Event.TimeZoneId);

        await CacheAsync("c", "Texas", "America/Denver");
        var ambiguous = await AddAsync(Input("Another", "2026-10-20", "Elsewhere"), TestHarness.GuildId);
        Assert.Contains("time zone", ambiguous.Error);
        Assert.Single(_h.Publisher.Posts);
    }

    [Fact]
    public async Task Bad_input_is_rejected_without_posting()
    {
        async Task RejectsAsync(string expected, CommunityEventInput input) =>
            Assert.Contains(expected, (await AddAsync(input)).Error);

        await RejectsAsync("in the past", Input(date: "2026-09-30"));
        await RejectsAsync("more than a year", Input(date: "2027-10-02"));
        await RejectsAsync("read that date", Input(date: "10/17/2026"));
        await RejectsAsync("read that time", Input() with { Time = "noonish" });
        await RejectsAsync("https://", Input() with { Link = "http://example.com" });
        await RejectsAsync("https://", Input() with { Link = "javascript:alert(1)" });
        await RejectsAsync("needs a name", Input(name: "  "));
        Assert.Empty(_h.Publisher.Posts);
    }

    [Fact]
    public async Task Server_without_a_channel_or_with_posting_off_is_refused()
    {
        _h.AddGuild(444, g => g.EventChannelId = null);
        _h.AddGuild(555, g => g.Enabled = false);

        Assert.Contains("no events channel", (await AddAsync(guildId: 444)).Error);
        Assert.Contains("no events channel", (await AddAsync(guildId: 666)).Error);
        Assert.Contains("turned off", (await AddAsync(guildId: 555)).Error);
    }

    [Fact]
    public async Task Failed_post_saves_nothing()
    {
        _h.Publisher.PostFailure = new InvalidOperationException("no access");

        Assert.Equal(CommunityEventOutcome.Failed, (await AddAsync()).Outcome);

        await using var db = _h.Database.CreateContext();
        Assert.Empty(await db.Events.ToListAsync());
    }

    [Fact]
    public async Task Duplicate_waits_for_its_author_and_a_double_click_posts_it_once()
    {
        var first = await AddAsync();

        var second = await AddAsync(Input(name: "emerald city 2k!", venue: "Somewhere"), userId: SomeoneElse);
        Assert.Equal(CommunityEventOutcome.LooksLikeDuplicate, second.Outcome);
        Assert.Equal(first.Listing!.Event.Id, second.Duplicate!.Event.Id);
        Assert.Single(_h.Publisher.Posts);

        Task<CommunityEventResult> Confirm(ulong user) => WithServiceAsync(s => s.ConfirmAsync(RadiusGuild, user, second.PendingId));
        Assert.Equal(CommunityEventOutcome.Failed, (await Confirm(Author)).Outcome);
        Assert.Equal(CommunityEventOutcome.Succeeded, (await Confirm(SomeoneElse)).Outcome);
        Assert.Equal(CommunityEventOutcome.Failed, (await Confirm(SomeoneElse)).Outcome);
        Assert.Equal(2, _h.Publisher.Posts.Count);
    }

    [Fact]
    public async Task Discarded_duplicate_cannot_be_posted()
    {
        await AddAsync();
        var second = await AddAsync();

        Assert.True(await WithServiceAsync(s => s.DiscardAsync(RadiusGuild, Author, second.PendingId)));
        Assert.Equal(CommunityEventOutcome.Failed,
            (await WithServiceAsync(s => s.ConfirmAsync(RadiusGuild, Author, second.PendingId))).Outcome);
        Assert.Single(_h.Publisher.Posts);
    }

    [Fact]
    public async Task Duplicates_need_the_same_date_or_link_and_an_active_event()
    {
        var first = await AddAsync(Input() with { Link = "https://example.com/2k" });

        Assert.Equal(CommunityEventOutcome.Succeeded, (await AddAsync(Input(date: "2026-10-18"))).Outcome);
        Assert.Equal(CommunityEventOutcome.Succeeded, (await AddAsync(Input("Trade night", venue: "Library"))).Outcome);
        Assert.Equal(CommunityEventOutcome.LooksLikeDuplicate,
            (await AddAsync(Input("Other", "2026-10-25", "Library") with { Link = "https://EXAMPLE.com/2k/" })).Outcome);

        await CancelAsync(first.Listing!.Event.Id);
        Assert.Equal(CommunityEventOutcome.Succeeded, (await AddAsync()).Outcome);
    }

    [Fact]
    public async Task Two_adds_at_the_same_moment_post_once_and_warn_once()
    {
        using var h = new TestHarness(fileBackedDatabase: true);
        h.AddGuild(RadiusGuild, g => (g.Latitude, g.Longitude, g.Radius) = (47.59, -122.35, 50));

        async Task<CommunityEventOutcome> Add(ulong user)
        {
            await using var db = h.Database.CreateContext();
            var service = new CommunityEventService(
                db, h.Publisher, new RsvpService(db, h.Clock, NullLogger<RsvpService>.Instance), new CachedGeocoder(_geocoder, _cache),
                new GeoTimeZoneResolver(), h.Locks, _cache, h.Clock, NullLogger<CommunityEventService>.Instance);
            return (await service.AddAsync(RadiusGuild, user, "Ash", Input())).Outcome;
        }

        var outcomes = await Task.WhenAll(Task.Run(() => Add(1)), Task.Run(() => Add(2)));

        Assert.Equal([CommunityEventOutcome.Succeeded, CommunityEventOutcome.LooksLikeDuplicate], outcomes.Order());
        Assert.Single(h.Publisher.Posts);
    }

    [Fact]
    public async Task Editing_redraws_the_post_keeps_other_fields_and_clears_with_none()
    {
        var id = (await AddAsync(Input() with { Prizes = "$2,000", EntryFee = "$30" })).Listing!.Event.Id;
        await _h.RsvpAsync(7, id, RsvpStatus.Going, guildId: RadiusGuild);

        var result = await EditAsync(id, new CommunityEventInput { Time = "13:30", EntryFee = "None" });

        Assert.Equal(CommunityEventOutcome.Succeeded, result.Outcome);
        var stored = await StoredAsync(id);
        // Still October 17, now 1:30 PM in Seattle.
        Assert.Equal(new DateTime(2026, 10, 17, 20, 30, 0, DateTimeKind.Utc), stored.StartDateTime);
        Assert.Equal("$2,000", stored.Prizes);
        Assert.Null(stored.EntryFee);
        Assert.Equal(1, Assert.Single(_h.Publisher.Updates).Rsvps.Going);

        await _h.GuildSyncAsync();
        Assert.Single(_h.Publisher.Updates); // already drawn
    }

    [Fact]
    public async Task Correcting_the_address_keeps_the_local_start_time()
    {
        var id = (await AddAsync()).Listing!.Event.Id;
        _geocoder.Location = new GeocodedLocation(40.71, -74.0, "New York");

        await EditAsync(id, new CommunityEventInput { Address = "1 Broadway, New York" });

        Assert.Equal(new DateTime(2026, 10, 17, 11, 0, 0), (await StoredAsync(id)).GetLocalStart());
        Assert.Equal("America/New_York", (await StoredAsync(id)).TimeZoneId);
    }

    [Fact]
    public async Task Rejected_edit_changes_nothing()
    {
        var id = (await AddAsync()).Listing!.Event.Id;

        Assert.NotNull((await EditAsync(id, new CommunityEventInput { Name = "New", Date = "2020-01-01" })).Error);
        Assert.NotNull((await EditAsync(id, new CommunityEventInput())).Error);

        Assert.Equal("Emerald City 2K", (await StoredAsync(id)).Name);
        Assert.Empty(_h.Publisher.Updates);
    }

    [Fact]
    public async Task Edit_that_discord_refuses_is_redrawn_by_the_next_sync()
    {
        var id = (await AddAsync()).Listing!.Event.Id;
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        _h.Publisher.UpdateFailure = new InvalidOperationException("down");
        Assert.Equal(CommunityEventOutcome.SavedButNotRedrawn, (await EditAsync(id, new CommunityEventInput { Name = "New" })).Outcome);

        _h.Publisher.UpdateFailure = null;
        await _h.GuildSyncAsync();

        Assert.Equal(id, Assert.Single(_h.Publisher.Updates).EventId);
    }

    [Fact]
    public async Task Only_the_author_or_a_manager_can_change_an_event()
    {
        var id = (await AddAsync()).Listing!.Event.Id;
        var change = new CommunityEventInput { Name = "New" };

        Assert.Contains("Only the person", (await EditAsync(id, change, SomeoneElse)).Error);
        Assert.Contains("Only the person", (await CancelAsync(id, SomeoneElse)).Error);
        Assert.Empty(await WithServiceAsync(s => s.GetCancellableAsync(RadiusGuild, SomeoneElse, false, null, 25)));
        Assert.Empty(await WithServiceAsync(s => s.GetCancellableAsync(TestHarness.GuildId, Author, true, null, 25)));
        Assert.NotNull((await WithServiceAsync(s => s.CancelAsync(TestHarness.GuildId, Author, true, id))).Error);

        Assert.Single(await WithServiceAsync(s => s.GetCancellableAsync(RadiusGuild, SomeoneElse, true, "emerald", 25)));
        Assert.Equal(CommunityEventOutcome.Succeeded, (await EditAsync(id, change, SomeoneElse, canManageAll: true)).Outcome);
    }

    [Fact]
    public async Task PokeData_events_cannot_be_cancelled_or_have_source_fields_edited()
    {
        var id = await PostPokeDataEventAsync();

        foreach (var input in new CommunityEventInput[]
                 {
                     new() { Name = "New", Capacity = 64 },
                     new() { Prizes = "$500", EntryFee = "$5" },
                     new() { Date = "2026-10-20" },
                     new() { Address = "1 Main St" },
                     new() { Format = EventFormat.Standard },
                 })
        {
            Assert.Contains("comes from PokéData", (await EditPokeDataAsync(id, input)).Error);
        }

        Assert.Empty(_h.Publisher.Updates);
        Assert.Empty(await WithServiceAsync(s => s.GetCancellableAsync(TestHarness.GuildId, Author, true, null, 25)));
        Assert.NotNull((await WithServiceAsync(s => s.CancelAsync(TestHarness.GuildId, Author, true, id))).Error);
        Assert.Equal(EventStatus.Active, (await StoredAsync(id)).Status);
    }

    private async Task<Guid> PostPokeDataEventAsync()
    {
        _h.Provider.Events = [_h.SourceEvent("26-10-000001")];
        await _h.SyncAsync();
        return (await _h.GetEventAsync("26-10-000001")).Id;
    }

    private Task<CommunityEventResult> EditPokeDataAsync(Guid id, CommunityEventInput input, ulong guildId = TestHarness.GuildId) =>
        WithServiceAsync(s => s.EditAsync(guildId, SomeoneElse, false, id, input));

    private static readonly CommunityEventInput Registration = new()
    {
        Link = "https://example.com/cup",
        Capacity = 64,
        Registration = RegistrationStatus.Accepting,
    };

    /// <summary>Everything anyone may set on a PokéData event.</summary>
    private static readonly CommunityEventInput SourceEventDetails = Registration with { EntryFee = " $5 ", Details = "Bring a deck list" };

    private static readonly RegistrationDetails ExpectedOnSourceEvent =
        new("https://example.com/cup", 64, RegistrationStatus.Accepting, "$5", "Bring a deck list");

    private static readonly RegistrationDetails Expected = new("https://example.com/cup", 64, RegistrationStatus.Accepting);

    [Fact]
    public async Task Anyone_can_add_registration_details_to_a_pokedata_event_and_refreshes_keep_them()
    {
        var id = await PostPokeDataEventAsync();
        var officialLink = (await StoredAsync(id)).RegistrationUrl;
        Assert.Equal(id, Assert.Single(await WithServiceAsync(s => s.GetEditableAsync(TestHarness.GuildId, null, 25))).Id);

        var result = await EditPokeDataAsync(id, Registration);

        Assert.Equal(CommunityEventOutcome.Succeeded, result.Outcome);
        Assert.Equal(Expected, result.Listing!.Message.GetRegistration());
        Assert.Equal(Expected, _h.Publisher.Drawn[id]);

        await _h.RefreshAsync();
        await _h.GuildSyncAsync();
        Assert.Single(_h.Publisher.Updates); // already drawn
        Assert.Equal(officialLink, (await StoredAsync(id)).RegistrationUrl);
        await using var db = _h.Database.CreateContext();
        Assert.Equal(Expected, (await db.GuildEventMessages.SingleAsync(m => m.EventId == id)).GetRegistration());
    }

    [Fact]
    public async Task Anyone_can_add_an_entry_fee_and_details_to_a_pokedata_event_and_clear_them()
    {
        var id = await PostPokeDataEventAsync();

        Assert.Equal(CommunityEventOutcome.Succeeded, (await EditPokeDataAsync(id, SourceEventDetails)).Outcome);
        Assert.Equal(ExpectedOnSourceEvent, _h.Publisher.Drawn[id]);

        await _h.RefreshAsync();
        _h.Publisher.LayoutVersion++;
        await _h.GuildSyncAsync();
        Assert.Equal(ExpectedOnSourceEvent, _h.Publisher.Drawn[id]);

        await EditPokeDataAsync(id, new CommunityEventInput { EntryFee = "none", Details = "None" });
        Assert.Equal(Expected, _h.Publisher.Drawn[id]);

        // Not on the shared event, which other servers show too.
        var stored = await StoredAsync(id);
        Assert.Equal((null, null), (stored.EntryFee, stored.Details));
    }

    [Fact]
    public async Task Registration_details_stay_in_the_server_they_were_added_in()
    {
        const ulong otherGuild = 444;
        _h.AddGuild(otherGuild, g => g.Regions = ["Texas"]);
        var id = await PostPokeDataEventAsync();

        await EditPokeDataAsync(id, Registration);
        await _h.GuildSyncAsync();

        Assert.Single(_h.Publisher.Updates);
        await using var db = _h.Database.CreateContext();
        var other = await db.GuildEventMessages.SingleAsync(m => m.EventId == id && m.GuildId == otherGuild);
        Assert.Equal(RegistrationDetails.None, other.GetRegistration());
        Assert.NotNull((await EditPokeDataAsync(id, Registration, guildId: 555)).Error); // never posted there
    }

    [Fact]
    public async Task Registration_details_change_one_at_a_time_and_can_be_cleared()
    {
        var id = await PostPokeDataEventAsync();
        await EditPokeDataAsync(id, Registration);

        await EditPokeDataAsync(id, new CommunityEventInput { Registration = RegistrationStatus.NotAccepting });
        Assert.Equal(Expected with { Status = RegistrationStatus.NotAccepting }, _h.Publisher.Drawn[id]);

        Assert.Contains("https://", (await EditPokeDataAsync(id, new CommunityEventInput { Link = "example.com", Capacity = 8 })).Error);
        await EditPokeDataAsync(id, new CommunityEventInput { Link = "none", Capacity = 0, Registration = RegistrationStatus.Unknown });
        Assert.Equal(RegistrationDetails.None, _h.Publisher.Drawn[id]);
    }

    [Fact]
    public async Task Anyone_can_add_registration_details_to_someone_elses_community_event_but_nothing_else()
    {
        var id = (await AddAsync()).Listing!.Event.Id;

        Assert.Equal(CommunityEventOutcome.Succeeded, (await EditAsync(id, Registration, SomeoneElse)).Outcome);
        Assert.Contains("Only the person", (await EditAsync(id, Registration with { Prizes = "$1" }, SomeoneElse)).Error);
        Assert.Contains("Only the person", (await EditAsync(id, new CommunityEventInput { EntryFee = "$1" }, SomeoneElse)).Error);
        Assert.Contains("Only the person", (await EditAsync(id, new CommunityEventInput { Details = "Hi" }, SomeoneElse)).Error);

        Assert.Equal("https://example.com/cup", (await StoredAsync(id)).RegistrationUrl);
        Assert.Equal(Expected with { EventPageUrl = null }, _h.Publisher.Drawn[id]);
    }

    [Fact]
    public async Task Registration_details_that_discord_refuses_are_drawn_by_the_next_sync()
    {
        var id = await PostPokeDataEventAsync();
        _h.Publisher.UpdateFailure = new InvalidOperationException("down");
        Assert.Equal(CommunityEventOutcome.SavedButNotRedrawn, (await EditPokeDataAsync(id, Registration)).Outcome);

        _h.Publisher.UpdateFailure = null;
        await _h.GuildSyncAsync();

        Assert.Equal(Expected, _h.Publisher.Drawn[id]);
    }

    [Fact]
    public async Task Registration_details_move_with_the_post_to_a_new_channel()
    {
        var id = await PostPokeDataEventAsync();
        await EditPokeDataAsync(id, SourceEventDetails);
        await using (var db = _h.Database.CreateContext())
        {
            (await db.GuildConfigurations.SingleAsync(g => g.GuildId == TestHarness.GuildId)).EventChannelId = 999;
            await db.SaveChangesAsync();
        }

        _h.Publisher.Drawn.Clear();
        await _h.GuildSyncAsync();

        Assert.Equal(999UL, _h.Publisher.Posts[^1].ChannelId);
        Assert.Equal(ExpectedOnSourceEvent, _h.Publisher.Drawn[id]);
    }

    [Fact]
    public async Task Sync_that_started_before_an_edit_does_not_draw_over_it()
    {
        _h.Provider.Events = [_h.SourceEvent("26-10-000001"), _h.SourceEvent("26-10-000002")];
        await _h.SyncAsync();
        var ids = new[] { (await _h.GetEventAsync("26-10-000001")).Id, (await _h.GetEventAsync("26-10-000002")).Id };

        // The sync has loaded both posts and is drawing the first when a member's edit to the other is saved.
        Guid? edited = null;
        _h.Publisher.LayoutVersion++;
        _h.Publisher.OnUpdate = async drawing =>
        {
            if (edited is not null) return;
            edited = ids.Single(i => i != drawing);
            await using var db = _h.Database.CreateContext();
            (await db.GuildEventMessages.SingleAsync(m => m.EventId == edited)).RegistrationCapacity = 64;
            await db.SaveChangesAsync();
        };
        await _h.GuildSyncAsync();

        Assert.Equal(64, _h.Publisher.Drawn[edited!.Value].Capacity);
    }

    [Fact]
    public async Task Adding_an_event_whose_link_is_already_on_a_pokedata_event_warns()
    {
        var id = await PostPokeDataEventAsync();
        await EditPokeDataAsync(id, Registration);
        _geocoder.Location = new GeocodedLocation(32.78, -96.8, "Dallas");

        var result = await AddAsync(Input() with { Address = "Dallas", Link = "https://example.com/cup/" }, TestHarness.GuildId);

        Assert.Equal(CommunityEventOutcome.LooksLikeDuplicate, result.Outcome);
        Assert.Equal(id, result.Duplicate!.Event.Id);
    }

    [Fact]
    public async Task Cancelling_redraws_the_post_closes_rsvps_and_still_cleans_up()
    {
        var id = (await AddAsync()).Listing!.Event.Id;

        Assert.Equal(CommunityEventOutcome.Succeeded, (await CancelAsync(id)).Outcome);

        Assert.Equal(EventStatus.Cancelled, Assert.Single(_h.Publisher.Updates).Status);
        Assert.Equal("This event was cancelled.", (await _h.RsvpAsync(7, id, RsvpStatus.Going, guildId: RadiusGuild)).Error);
        Assert.Contains("already cancelled", (await CancelAsync(id)).Error);

        _h.Clock.Advance(TimeSpan.FromDays(20));
        await _h.GuildSyncAsync();
        Assert.Single(_h.Publisher.Deletes);
    }

    [Fact]
    public async Task Reply_links_the_post_the_event_ends_up_in_after_the_reorder()
    {
        var sooner = await AddAsync(Input("Sooner", "2026-10-10", "One"));
        var later = await AddAsync(Input("Later", "2026-10-20", "Two"));

        await _h.GuildSyncAsync();

        await using var db = _h.Database.CreateContext();
        var actual = await db.GuildEventMessages.SingleAsync(m => m.EventId == later.Listing!.Event.Id);
        Assert.Equal(actual.MessageId, later.Listing!.Message.MessageId);
        Assert.Equal(sooner.Listing!.Message.MessageId, actual.MessageId); // moved up into the older post
    }

    [Theory]
    [InlineData("11:00 AM", 11, 0)]
    [InlineData("1:30pm", 13, 30)]
    [InlineData("7 PM", 19, 0)]
    [InlineData("18:15", 18, 15)]
    public void Times_are_read(string text, int hour, int minute)
    {
        Assert.True(CommunityEventText.TryParseTime(text, out var time));
        Assert.Equal(new TimeOnly(hour, minute), time);
    }

    [Theory]
    [InlineData("Tabletop Village", "TABLETOP VILLAGE LLC", true)]
    [InlineData("Pokémon Night", "pokemon-night", true)]
    [InlineData("Emerald City 2K", "Emrald City 2K", true)]
    [InlineData("TCG", "TCG Weekly", false)]
    [InlineData("Mox Boarding House", "Tabletop Village", false)]
    [InlineData("", "", false)]
    public void Names_match_closely(string a, string b, bool expected) =>
        Assert.Equal(expected, CommunityEventText.CloselyMatches(a, b));

    [Fact]
    public void Link_cannot_break_out_of_the_markdown_around_it()
    {
        Assert.True(CommunityEventText.TryParseLink("https://example.com/a)[x](b", out var link));
        Assert.DoesNotContain(')', link);
    }

    private sealed class StubGeocoder : IGeocoder
    {
        public GeocodedLocation? Location { get; set; }
        public Exception? Failure { get; set; }

        public Task<GeocodedLocation?> GeocodeAsync(string query, CancellationToken cancellationToken = default) =>
            Failure is not null ? throw Failure : Task.FromResult(Location);
    }
}
