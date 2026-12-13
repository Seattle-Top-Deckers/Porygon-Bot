using Microsoft.EntityFrameworkCore;
using PorygonBot.Application.Rsvps;
using PorygonBot.Domain;

namespace PorygonBot.Tests;

/// <summary>Event posts stay in date order: latest at the top of the channel, soonest at the bottom.</summary>
public class PostOrderTests : IDisposable
{
    private readonly TestHarness _h = new();

    public void Dispose() => _h.Dispose();

    private PokemonEvent InDays(string id, int days) => _h.SourceEvent(id, start: _h.Now.AddDays(days));

    /// <summary>Source event IDs from the top post to the bottom post.</summary>
    private async Task<List<string>> ChannelTopToBottomAsync()
    {
        await using var db = _h.Database.CreateContext();
        return await db.GuildEventMessages
            .Where(m => m.DeletedAt == null)
            .OrderBy(m => m.MessageId)
            .Select(m => m.Event.SourceEventId)
            .ToListAsync();
    }

    private async Task<ulong> MessageIdOfAsync(string sourceEventId)
    {
        await using var db = _h.Database.CreateContext();
        return await db.GuildEventMessages
            .Where(m => m.Event.SourceEventId == sourceEventId)
            .Select(m => m.MessageId)
            .SingleAsync();
    }

    [Fact]
    public async Task First_batch_is_posted_latest_first_and_needs_no_reordering()
    {
        _h.Provider.Events = [InDays("soon", 3), InDays("later", 20), InDays("middle", 10)];

        var sync = await _h.SyncAsync();

        Assert.Equal(["later", "middle", "soon"], await ChannelTopToBottomAsync());
        Assert.Equal(0, sync.MessagesReordered);
        Assert.Empty(_h.Publisher.Updates);
    }

    [Fact]
    public async Task New_later_event_is_moved_to_the_top_by_editing_posts()
    {
        _h.Provider.Events = [InDays("soon", 3), InDays("middle", 10)];
        await _h.SyncAsync();
        var top = await MessageIdOfAsync("middle");
        var bottom = await MessageIdOfAsync("soon");

        // Found a day later, 25 days out: Discord can only post it at the bottom.
        _h.Clock.Advance(TimeSpan.FromDays(1));
        _h.Provider.Events.Add(InDays("latest", 25));
        var sync = await _h.SyncAsync();

        Assert.Equal(1, sync.MessagesCreated);
        Assert.Equal(3, sync.MessagesReordered);
        Assert.Equal(["latest", "middle", "soon"], await ChannelTopToBottomAsync());
        Assert.Equal(top, await MessageIdOfAsync("latest"));
        Assert.Equal(bottom + 1, await MessageIdOfAsync("soon"));

        // Every moved post was redrawn with its new event, bottom first.
        var latest = await _h.GetEventAsync("latest");
        var soon = await _h.GetEventAsync("soon");
        Assert.Equal(3, _h.Publisher.Updates.Count);
        Assert.Equal((bottom + 1, soon.Id), (_h.Publisher.Updates[0].MessageId, _h.Publisher.Updates[0].EventId));
        Assert.Contains(_h.Publisher.Updates, u => u.MessageId == top && u.EventId == latest.Id);

        // Already in order: the next sync edits nothing.
        _h.Publisher.Updates.Clear();
        var again = await _h.GuildSyncAsync();
        Assert.Equal(0, again.MessagesReordered);
        Assert.Empty(_h.Publisher.Updates);
    }

    [Fact]
    public async Task New_soonest_event_lands_at_the_bottom_without_edits()
    {
        _h.Provider.Events = [InDays("middle", 10), InDays("later", 20)];
        await _h.SyncAsync();

        _h.Provider.Events.Add(InDays("soonest", 2));
        var sync = await _h.SyncAsync();

        Assert.Equal(["later", "middle", "soonest"], await ChannelTopToBottomAsync());
        Assert.Equal(0, sync.MessagesReordered);
        Assert.Empty(_h.Publisher.Updates);
    }

    [Fact]
    public async Task Rescheduled_event_moves_to_its_new_place()
    {
        _h.Provider.Events = [InDays("a", 3), InDays("b", 10), InDays("c", 20)];
        await _h.SyncAsync();

        // "a" moves from 3 days out to 15 days out.
        _h.Clock.Advance(TimeSpan.FromHours(6));
        _h.Provider.Events = [_h.SourceEvent("a", start: _h.Now.AddDays(15)), InDays("b", 10), InDays("c", 20)];
        await _h.SyncAsync();

        Assert.Equal(["c", "a", "b"], await ChannelTopToBottomAsync());
    }

    [Fact]
    public async Task Rsvps_move_with_their_event_and_clicks_on_the_old_post_are_rejected()
    {
        _h.Provider.Events = [InDays("soon", 3)];
        await _h.SyncAsync();
        var soon = await _h.GetEventAsync("soon");
        var oldPost = await MessageIdOfAsync("soon");
        Assert.True((await _h.RsvpAsync(1, soon.Id, RsvpStatus.Going, displayName: "Ash")).Succeeded);

        _h.Provider.Events.Add(InDays("later", 20));
        await _h.SyncAsync();

        Assert.NotEqual(oldPost, await MessageIdOfAsync("soon"));
        Assert.Equal("Ash", Assert.Single(await _h.GetAttendeesAsync(soon.Id)).DisplayName);

        // A click on the old post's buttons, before it was redrawn, is turned away instead of landing on another event.
        var stale = await _h.RsvpAsync(2, soon.Id, RsvpStatus.Going, messageId: oldPost);
        Assert.False(stale.Succeeded);
        Assert.Equal(RsvpService.MovedError, stale.Error);

        // The event's new post works as usual.
        Assert.True((await _h.RsvpAsync(2, soon.Id, RsvpStatus.Going, displayName: "Brock")).Succeeded);
        Assert.Equal(2, (await _h.GetAttendeesAsync(soon.Id)).Count);
    }

    [Fact]
    public async Task Each_guild_is_ordered_on_its_own()
    {
        const ulong otherGuild = 333;
        _h.AddGuild(otherGuild, g => g.Regions = ["Texas"]);
        _h.Provider.Events = [InDays("soon", 3)];
        await _h.SyncAsync();

        _h.Provider.Events.Add(InDays("later", 20));
        var sync = await _h.SyncAsync();

        Assert.Equal(4, sync.MessagesReordered);
        await using var db = _h.Database.CreateContext();
        foreach (var guildId in new[] { TestHarness.GuildId, otherGuild })
        {
            var order = await db.GuildEventMessages
                .Where(m => m.GuildId == guildId)
                .OrderBy(m => m.MessageId)
                .Select(m => m.Event.SourceEventId)
                .ToListAsync();
            Assert.Equal(["later", "soon"], order);
        }
    }
}
