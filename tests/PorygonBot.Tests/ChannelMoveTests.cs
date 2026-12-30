using Microsoft.EntityFrameworkCore;
using PorygonBot.Application.Caching;
using PorygonBot.Application.Sync;
using PorygonBot.Domain;

namespace PorygonBot.Tests;

/// <summary>A guild's event posts are only ever in its configured channel, and move when the channel changes.</summary>
public class ChannelMoveTests : IDisposable
{
    private const ulong NewChannel = 444;

    private readonly TestHarness _h = new();

    public void Dispose() => _h.Dispose();

    private PokemonEvent InDays(string id, int days) => _h.SourceEvent(id, start: _h.Now.AddDays(days));

    private async Task ConfigureAsync(Action<GuildConfiguration> update)
    {
        await using var db = _h.Database.CreateContext();
        update(await db.GuildConfigurations.SingleAsync(g => g.GuildId == TestHarness.GuildId));
        await db.SaveChangesAsync();
    }

    private Task SetChannelAsync(ulong channelId) => ConfigureAsync(g => g.EventChannelId = channelId);

    /// <summary>Live posts from top to bottom.</summary>
    private async Task<List<GuildEventMessage>> PostsAsync(ulong guildId = TestHarness.GuildId)
    {
        await using var db = _h.Database.CreateContext();
        return await db.GuildEventMessages
            .Include(m => m.Event)
            .Where(m => m.GuildId == guildId && m.DeletedAt == null)
            .OrderBy(m => m.MessageId)
            .ToListAsync();
    }

    [Fact]
    public async Task Changing_the_channel_moves_every_post_in_date_order()
    {
        _h.Provider.Events = [InDays("soon", 3), InDays("later", 20), InDays("middle", 10)];
        await _h.SyncAsync();
        var oldIds = (await PostsAsync()).Select(m => m.MessageId).ToList();

        await SetChannelAsync(NewChannel);
        var sync = await _h.GuildSyncAsync();

        Assert.Equal(3, sync.MessagesMoved);
        Assert.Equal(0, sync.MessagesCreated);
        Assert.Equal(0, sync.MessagesReordered);
        Assert.Equal(oldIds.Order(), _h.Publisher.Deletes.Order());

        var posts = await PostsAsync();
        Assert.Equal(["later", "middle", "soon"], posts.Select(m => m.Event.SourceEventId));
        Assert.All(posts, m => Assert.Equal(NewChannel, m.ChannelId));

        // Nothing left to move.
        var again = await _h.GuildSyncAsync();
        Assert.Equal(0, again.MessagesMoved);
        Assert.Equal(6, _h.Publisher.Posts.Count);
    }

    [Fact]
    public async Task Reconfiguring_with_the_same_channel_moves_nothing()
    {
        _h.Provider.Events = [InDays("a", 3), InDays("b", 10)];
        await _h.SyncAsync();

        await ConfigureAsync(g => { g.EventChannelId = TestHarness.ChannelId; g.LookAheadDays = 60; });
        var sync = await _h.GuildSyncAsync();

        Assert.Equal(0, sync.MessagesMoved);
        Assert.Empty(_h.Publisher.Deletes);
        Assert.Equal(2, _h.Publisher.Posts.Count);
    }

    /// <summary>The situation in issue 20: a longer look-ahead posted new events to the wrong channel.</summary>
    [Fact]
    public async Task Posts_already_spread_over_two_channels_are_gathered_into_the_configured_one()
    {
        _h.Provider.Events = [InDays("soon", 3), InDays("far", 50)];
        await _h.SyncAsync();
        await using (var db = _h.Database.CreateContext())
        {
            // Posted elsewhere by a version of the bot that didn't move posts.
            db.GuildEventMessages.Add(new GuildEventMessage
            {
                GuildId = TestHarness.GuildId,
                EventId = (await db.Events.SingleAsync(e => e.SourceEventId == "far")).Id,
                ChannelId = NewChannel,
                MessageId = 5,
                CreatedAt = _h.Now,
                LastUpdatedAt = _h.Now,
                LayoutVersion = 1,
            });
            await db.SaveChangesAsync();
        }

        var sync = await _h.GuildSyncAsync();

        Assert.Equal(1, sync.MessagesMoved);
        Assert.Equal([5UL], _h.Publisher.Deletes);
        var posts = await PostsAsync();
        Assert.Equal(["far", "soon"], posts.Select(m => m.Event.SourceEventId));
        Assert.All(posts, m => Assert.Equal(TestHarness.ChannelId, m.ChannelId));
    }

    [Fact]
    public async Task Moved_post_keeps_its_rsvps_and_accepts_new_ones()
    {
        _h.Provider.Events = [InDays("a", 3)];
        await _h.SyncAsync();
        var eventId = (await _h.GetEventAsync("a")).Id;
        await _h.RsvpAsync(1, eventId, RsvpStatus.Going, displayName: "Ash");

        await SetChannelAsync(NewChannel);
        await _h.GuildSyncAsync();

        var post = Assert.Single(await PostsAsync());
        Assert.Equal("Ash", Assert.Single(_h.Publisher.PostedRsvps[post.MessageId].Attendees).DisplayName);
        Assert.True((await _h.RsvpAsync(2, eventId, RsvpStatus.Going, messageId: post.MessageId)).Succeeded);
    }

    [Fact]
    public async Task Unpostable_channel_costs_at_most_one_post_and_the_move_resumes_later()
    {
        _h.Provider.Events = [InDays("a", 3), InDays("b", 10), InDays("c", 20)];
        await _h.SyncAsync();
        await SetChannelAsync(NewChannel);

        _h.Publisher.PostFailure = new InvalidOperationException("Missing Permissions");
        await _h.GuildSyncAsync();
        await _h.GuildSyncAsync();
        Assert.Single(_h.Publisher.Deletes.Distinct());
        Assert.All(await PostsAsync(), m => Assert.Equal(TestHarness.ChannelId, m.ChannelId));

        _h.Publisher.PostFailure = null;
        var sync = await _h.GuildSyncAsync();
        Assert.Equal(3, sync.MessagesMoved);
        var posts = await PostsAsync();
        Assert.Equal(["c", "b", "a"], posts.Select(m => m.Event.SourceEventId));
        Assert.All(posts, m => Assert.Equal(NewChannel, m.ChannelId));
    }

    [Fact]
    public async Task Undeletable_post_is_retried_then_posted_in_the_new_channel_anyway()
    {
        _h.Provider.Events = [InDays("a", 20)];
        await _h.SyncAsync();
        await SetChannelAsync(NewChannel);
        _h.Publisher.OnDelete = _ => throw new InvalidOperationException("Missing Access");

        for (var i = 1; i < EventSyncService.MaxDeleteAttempts; i++)
        {
            Assert.Equal(0, (await _h.GuildSyncAsync()).MessagesMoved);
        }

        Assert.Equal(TestHarness.ChannelId, Assert.Single(await PostsAsync()).ChannelId);

        Assert.Equal(1, (await _h.GuildSyncAsync()).MessagesMoved);
        var post = Assert.Single(await PostsAsync());
        Assert.Equal(NewChannel, post.ChannelId);
        Assert.Equal(0, post.DeleteAttempts); // The new post gets its own attempts.
    }

    [Fact]
    public async Task Finished_events_are_deleted_and_not_posted_again()
    {
        _h.Provider.Events = [InDays("a", 3)];
        await _h.SyncAsync();
        await SetChannelAsync(NewChannel);

        _h.Clock.Advance(TimeSpan.FromDays(5));
        var sync = await _h.GuildSyncAsync();

        Assert.Equal(1, sync.MessagesDeleted);
        Assert.Equal(0, sync.MessagesMoved);
        Assert.Single(_h.Publisher.Posts);
    }

    [Fact]
    public async Task Disabled_guild_and_other_guilds_keep_their_posts()
    {
        const ulong otherGuild = 333;
        _h.AddGuild(otherGuild, g => g.Regions = ["Texas"]);
        _h.Provider.Events = [InDays("a", 3)];
        await _h.SyncAsync();

        await ConfigureAsync(g => { g.EventChannelId = NewChannel; g.Enabled = false; });
        await _h.GuildSyncAsync();
        Assert.Empty(_h.Publisher.Deletes);

        await ConfigureAsync(g => g.Enabled = true);
        Assert.Equal(1, (await _h.GuildSyncAsync()).MessagesMoved);
        Assert.Equal(TestHarness.ChannelId, Assert.Single(await PostsAsync(otherGuild)).ChannelId);
    }

    [Fact]
    public async Task Redraw_that_waited_for_a_move_edits_the_post_in_its_new_channel()
    {
        _h.Provider.Events = [InDays("a", 3)];
        await _h.SyncAsync();
        _h.Clock.Advance(TimeSpan.FromDays(3) + TimeSpan.FromHours(13)); // RSVPs just closed.

        // The move finishes after the closure check loaded its rows but before it gets the post lock.
        _h.Locks = new HookedLock(_h.Locks, async () =>
        {
            await using var db = _h.Database.CreateContext();
            var row = await db.GuildEventMessages.SingleAsync();
            (row.ChannelId, row.MessageId) = (NewChannel, 9999);
            await db.SaveChangesAsync();
        });
        await _h.RerenderClosedRsvpsAsync();

        var update = Assert.Single(_h.Publisher.Updates);
        Assert.Equal((NewChannel, 9999UL), (update.ChannelId, update.MessageId));
    }

    private sealed class HookedLock(IKeyedLock inner, Func<Task> beforeAcquire) : IKeyedLock
    {
        public async Task<IDisposable> AcquireAsync(string key, CancellationToken cancellationToken = default)
        {
            await beforeAcquire();
            return await inner.AcquireAsync(key, cancellationToken);
        }
    }
}
