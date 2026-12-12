using Microsoft.EntityFrameworkCore;
using PorygonBot.Application.Members;
using PorygonBot.Application.Queries;
using PorygonBot.Domain;

namespace PorygonBot.Tests;

public class AttendeeTests : IDisposable
{
    private readonly TestHarness _h = new();

    public void Dispose() => _h.Dispose();

    private async Task<Guid> PostEventAsync(string id = "26-10-000001", DateTime? start = null)
    {
        _h.Provider.Events.Add(_h.SourceEvent(id, start));
        await _h.SyncAsync();
        await using var db = _h.Database.CreateContext();
        return (await db.Events.SingleAsync(e => e.SourceEventId == id)).Id;
    }

    private async Task<GuildMember?> GetMemberAsync(ulong userId)
    {
        await using var db = _h.Database.CreateContext();
        return await db.GuildMembers.SingleOrDefaultAsync(m => m.GuildId == TestHarness.GuildId && m.DiscordUserId == userId);
    }

    [Fact]
    public async Task Attendees_list_going_then_interested_alphabetically_without_not_going()
    {
        var eventId = await PostEventAsync();

        await _h.RsvpAsync(1, eventId, RsvpStatus.Interested, displayName: "zoe");
        await _h.RsvpAsync(2, eventId, RsvpStatus.Going, displayName: "Misty");
        await _h.RsvpAsync(3, eventId, RsvpStatus.Going, displayName: "ash");
        await _h.RsvpAsync(4, eventId, RsvpStatus.NotGoing, displayName: "Gary");
        await _h.RsvpAsync(5, eventId, RsvpStatus.Interested, displayName: "Brock");
        await _h.RsvpAsync(6, eventId, RsvpStatus.Interested); // no stored name: last in its group

        var attendees = await _h.GetAttendeesAsync(eventId);

        Assert.Equal([3UL, 2UL, 5UL, 1UL, 6UL], attendees.Select(a => a.UserId));
        Assert.Equal(
            [RsvpStatus.Going, RsvpStatus.Going, RsvpStatus.Interested, RsvpStatus.Interested, RsvpStatus.Interested],
            attendees.Select(a => a.Status));
    }

    [Fact]
    public async Task Attendees_are_per_guild()
    {
        var eventId = await PostEventAsync();
        await _h.RsvpAsync(1, eventId, RsvpStatus.Going, displayName: "Ash");

        Assert.Empty(await _h.GetAttendeesAsync(eventId, guildId: 999));
    }

    [Fact]
    public async Task Rsvp_stores_and_refreshes_the_members_nickname()
    {
        var eventId = await PostEventAsync();

        await _h.RsvpAsync(1, eventId, RsvpStatus.Interested, displayName: "Ash");
        Assert.Equal("Ash", (await GetMemberAsync(1))!.DisplayName);

        // Same status again still refreshes the name.
        await _h.RsvpAsync(1, eventId, RsvpStatus.Interested, displayName: "Ash Ketchum");
        Assert.Equal("Ash Ketchum", (await GetMemberAsync(1))!.DisplayName);
    }

    [Fact]
    public async Task Nickname_changes_update_only_tracked_members()
    {
        var eventId = await PostEventAsync();
        await _h.RsvpAsync(1, eventId, RsvpStatus.Going, displayName: "Ash");

        await _h.WithMembersAsync(m => m.UpdateIfTrackedAsync(TestHarness.GuildId, 1, "Red"));
        await _h.WithMembersAsync(m => m.UpdateIfTrackedAsync(TestHarness.GuildId, 2, "Stranger"));

        Assert.Equal("Red", (await GetMemberAsync(1))!.DisplayName);
        Assert.Null(await GetMemberAsync(2));
    }

    [Fact]
    public async Task Leaving_removes_upcoming_rsvps_keeps_past_ones_and_refreshes_posts()
    {
        var past = await PostEventAsync("26-10-000001", _h.Now.AddDays(1));
        var upcoming = await PostEventAsync("26-10-000002", _h.Now.AddDays(5));
        await _h.RsvpAsync(1, past, RsvpStatus.Going, displayName: "Ash");
        await _h.RsvpAsync(1, upcoming, RsvpStatus.Going, displayName: "Ash");
        await _h.RsvpAsync(2, upcoming, RsvpStatus.Interested, displayName: "Misty");

        _h.Clock.Advance(TimeSpan.FromDays(2));
        _h.Publisher.Updates.Clear();
        await _h.WithMembersAsync(m => m.MemberLeftAsync(TestHarness.GuildId, 1, "Ash global"));

        var pastAttendee = Assert.Single(await _h.GetAttendeesAsync(past));
        Assert.True(pastAttendee.HasLeft);
        Assert.Equal("Ash", pastAttendee.DisplayName); // stored nickname wins over the fallback

        Assert.Equal([2UL], (await _h.GetAttendeesAsync(upcoming)).Select(a => a.UserId));

        var update = Assert.Single(_h.Publisher.Updates);
        Assert.Equal(upcoming, update.EventId);
        Assert.Equal(new(1, 0, 0), update.Rsvps with { Attendees = [] });
        Assert.Equal([2UL], update.Rsvps.Attendees.Select(a => a.UserId)); // the post names only who is left
    }

    [Fact]
    public async Task Rejoining_and_rsvping_clears_the_departure()
    {
        var eventId = await PostEventAsync();
        await _h.RsvpAsync(1, eventId, RsvpStatus.Going, displayName: "Ash");
        await _h.WithMembersAsync(m => m.MemberLeftAsync(TestHarness.GuildId, 1, null));
        Assert.NotNull((await GetMemberAsync(1))!.LeftAt);

        await _h.RsvpAsync(1, eventId, RsvpStatus.Going, displayName: "Ash");

        Assert.Null((await GetMemberAsync(1))!.LeftAt);
        Assert.False(Assert.Single(await _h.GetAttendeesAsync(eventId)).HasLeft);
    }

    [Fact]
    public async Task Leaving_without_rsvps_stores_nothing()
    {
        await _h.WithMembersAsync(m => m.MemberLeftAsync(TestHarness.GuildId, 42, "Someone"));

        Assert.Null(await GetMemberAsync(42));
    }

    [Fact]
    public async Task Catch_up_updates_names_fills_missing_ones_and_applies_the_leave_rule()
    {
        var eventId = await PostEventAsync();
        await _h.RsvpAsync(1, eventId, RsvpStatus.Going, displayName: "Ash");
        await _h.RsvpAsync(2, eventId, RsvpStatus.Going); // RSVPed before names were stored
        await _h.RsvpAsync(3, eventId, RsvpStatus.Interested, displayName: "Gary");
        await _h.RsvpAsync(4, eventId, RsvpStatus.Interested); // left, name never stored
        _h.Publisher.Updates.Clear();

        var current = new Dictionary<ulong, string> { [1] = "Red", [2] = "Misty", [99] = "Not tracked" };
        var result = await _h.WithMembersAsync(m => m.ReconcileGuildAsync(TestHarness.GuildId, current));

        Assert.Equal(2, result.Updated);
        Assert.Equal(2, result.Departed);
        Assert.Equal(1, result.PostsUpdated);
        Assert.Equal("Red", (await GetMemberAsync(1))!.DisplayName);
        Assert.Equal("Misty", (await GetMemberAsync(2))!.DisplayName);
        Assert.NotNull((await GetMemberAsync(3))!.LeftAt);
        Assert.Equal(GuildMemberService.FormerMemberName, (await GetMemberAsync(4))!.DisplayName);
        Assert.Null(await GetMemberAsync(99));
        Assert.Equal([2UL, 1UL], (await _h.GetAttendeesAsync(eventId)).Select(a => a.UserId));
        var rerendered = Assert.Single(_h.Publisher.Updates).Rsvps;
        Assert.Equal(new(0, 2, 0), rerendered with { Attendees = [] });
        Assert.Equal([2UL, 1UL], rerendered.Attendees.Select(a => a.UserId));

        // Running it again changes nothing.
        _h.Publisher.Updates.Clear();
        var again = await _h.WithMembersAsync(m => m.ReconcileGuildAsync(TestHarness.GuildId, current));
        Assert.Equal((0, 0, 0), (again.Updated, again.Departed, again.PostsUpdated));
        Assert.Empty(_h.Publisher.Updates);
    }

    [Fact]
    public async Task Sync_rerenders_posts_from_an_older_layout_once()
    {
        await PostEventAsync("26-10-000001");
        await PostEventAsync("26-10-000002");
        Assert.Empty(_h.Publisher.Updates);

        _h.Publisher.LayoutVersion = 2;
        await _h.GuildSyncAsync();
        Assert.Equal(2, _h.Publisher.Updates.Count);

        await _h.GuildSyncAsync();
        Assert.Equal(2, _h.Publisher.Updates.Count);
    }

    [Fact]
    public async Task Picker_lists_upcoming_until_the_user_types_then_searches_past_events_too()
    {
        await PostEventAsync("26-10-000001", _h.Now.AddDays(1));
        await PostEventAsync("26-10-000002", _h.Now.AddDays(2));
        await PostEventAsync("26-10-000003", _h.Now.AddDays(6));
        await PostEventAsync("26-10-000004", _h.Now.AddDays(5));
        _h.Clock.Advance(TimeSpan.FromDays(3));

        await using var db = _h.Database.CreateContext();
        var queries = new EventQueryService(db, _h.Clock);
        string[] Ids(IEnumerable<GuildEventListing> l) => l.Select(x => x.Event.SourceEventId).ToArray();

        // Nothing typed: upcoming only, soonest first.
        Assert.Equal(["26-10-000004", "26-10-000003"], Ids(await queries.SearchPostedAsync(TestHarness.GuildId, null, 25)));
        Assert.Equal(["26-10-000004", "26-10-000003"], Ids(await queries.SearchPostedAsync(TestHarness.GuildId, "  ", 25)));

        // Typed: upcoming soonest first, then past newest first.
        Assert.Equal(
            ["26-10-000004", "26-10-000003", "26-10-000002", "26-10-000001"],
            Ids(await queries.SearchPostedAsync(TestHarness.GuildId, "league", 25)));
        Assert.Equal(["26-10-000004", "26-10-000003", "26-10-000002"], Ids(await queries.SearchPostedAsync(TestHarness.GuildId, "league", 3)));
        Assert.Equal(["26-10-000001"], Ids(await queries.SearchPostedAsync(TestHarness.GuildId, "000001", 25)));

        Assert.Empty(await queries.SearchPostedAsync(999, "league", 25));
    }

    [Fact]
    public async Task Search_matches_name_venue_or_city_case_insensitively()
    {
        await PostEventAsync("26-10-000001");

        await using var db = _h.Database.CreateContext();
        var queries = new EventQueryService(db, _h.Clock);

        Assert.Single(await queries.SearchPostedAsync(TestHarness.GuildId, "example GAMES", 25)); // venue
        Assert.Single(await queries.SearchPostedAsync(TestHarness.GuildId, "dall", 25)); // city
        Assert.Single(await queries.SearchPostedAsync(TestHarness.GuildId, "000001", 25)); // name
        Assert.Empty(await queries.SearchPostedAsync(TestHarness.GuildId, "brick", 25));
        Assert.Empty(await queries.SearchPostedAsync(TestHarness.GuildId, "%", 25)); // wildcards are literal
    }

    [Fact]
    public async Task Type_filter_applies_to_upcoming_and_mine()
    {
        _h.Provider.Events.Add(_h.SourceEvent("26-10-000001", type: PokemonEventType.Cup));
        _h.Provider.Events.Add(_h.SourceEvent("26-10-000002", type: PokemonEventType.Challenge));
        await _h.SyncAsync();
        await using (var setup = _h.Database.CreateContext())
        {
            foreach (var ev in await setup.Events.ToListAsync()) await _h.RsvpAsync(1, ev.Id, RsvpStatus.Going);
        }

        await using var db = _h.Database.CreateContext();
        var queries = new EventQueryService(db, _h.Clock);
        string[] Ids(IEnumerable<GuildEventListing> l) => l.Select(x => x.Event.SourceEventId).Order().ToArray();
        const ulong guild = TestHarness.GuildId;

        Assert.Equal(["26-10-000001", "26-10-000002"], Ids(await queries.GetUpcomingAsync(guild, 15)));
        Assert.Equal(["26-10-000001"], Ids(await queries.GetUpcomingAsync(guild, 15, EventTypeFilter.Cups)));
        Assert.Equal(["26-10-000002"], Ids(await queries.GetUpcomingAsync(guild, 15, EventTypeFilter.Challenges)));

        Assert.Equal(["26-10-000001", "26-10-000002"], Ids(await queries.GetUserEventsAsync(guild, 1, 15)));
        Assert.Equal(["26-10-000001"], Ids(await queries.GetUserEventsAsync(guild, 1, 15, EventTypeFilter.Cups)));
        Assert.Equal(["26-10-000002"], Ids(await queries.GetUserEventsAsync(guild, 1, 15, EventTypeFilter.Challenges)));
    }

    [Theory]
    [InlineData(EventTypeFilter.All, PokemonEventType.Cup, true)]
    [InlineData(EventTypeFilter.All, PokemonEventType.Challenge, true)]
    [InlineData(EventTypeFilter.Cups, PokemonEventType.Cup, true)]
    [InlineData(EventTypeFilter.Cups, PokemonEventType.Challenge, false)]
    [InlineData(EventTypeFilter.Challenges, PokemonEventType.Challenge, true)]
    [InlineData(EventTypeFilter.Challenges, PokemonEventType.Cup, false)]
    public void Type_filter_matches(EventTypeFilter filter, PokemonEventType type, bool expected) =>
        Assert.Equal(expected, filter.Matches(type));
}
