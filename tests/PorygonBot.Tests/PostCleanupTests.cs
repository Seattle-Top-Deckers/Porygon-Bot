using Microsoft.EntityFrameworkCore;
using PorygonBot.Application.Sync;
using PorygonBot.Domain;

namespace PorygonBot.Tests;

/// <summary>RSVP windows, greying out RSVP buttons when RSVPs close, and deleting posts after the event day.</summary>
public class PostCleanupTests : IDisposable
{
    /// <summary>10:00 AM in Dallas (CDT, UTC-5).</summary>
    private static readonly DateTime DallasStart = new(2026, 10, 10, 15, 0, 0, DateTimeKind.Utc);

    /// <summary>Midnight in Dallas at the end of the event day.</summary>
    private static readonly DateTime DallasMidnight = new(2026, 10, 11, 5, 0, 0, DateTimeKind.Utc);

    private readonly TestHarness _h = new();

    public void Dispose() => _h.Dispose();

    private async Task<Guid> PostEventAsync(string id = "26-10-000001", string? timeZoneId = "America/Chicago", DateTime? start = null)
    {
        var ev = _h.SourceEvent(id, start ?? DallasStart);
        ev.TimeZoneId = timeZoneId;
        _h.Provider.Events.Add(ev);
        await _h.SyncAsync();
        return (await _h.GetEventAsync(id)).Id;
    }

    private void SetNow(DateTime utc) => _h.Clock.SetUtcNow(new DateTimeOffset(utc));

    private async Task<GuildEventMessage> GetMessageAsync(Guid eventId)
    {
        await using var db = _h.Database.CreateContext();
        return await db.GuildEventMessages.SingleAsync(m => m.EventId == eventId);
    }

    // ---- Schedule rules ----

    private static PokemonEvent Event(DateTime start, string? timeZoneId) => new()
    {
        Source = "pokedata",
        SourceEventId = "x",
        Name = "League Cup",
        StartDateTime = start,
        TimeZoneId = timeZoneId,
    };

    [Fact]
    public void Known_time_zone_closes_rsvps_after_an_hour_and_expires_at_venue_midnight()
    {
        var ev = Event(DallasStart, "America/Chicago");

        Assert.Equal(DallasStart.AddHours(1), ev.GetRsvpClosesAt());
        Assert.True(ev.IsRsvpOpen(DallasStart.AddMinutes(59)));
        Assert.False(ev.IsRsvpOpen(DallasStart.AddHours(1)));
        Assert.Equal(DallasMidnight, ev.GetPostExpiresAt());
    }

    [Fact]
    public void Unknown_time_zone_closes_rsvps_after_twelve_hours_and_expires_at_noon_utc_next_day()
    {
        // Wall-clock 10:00 stored as UTC.
        var start = new DateTime(2026, 10, 10, 10, 0, 0, DateTimeKind.Utc);
        var ev = Event(start, timeZoneId: null);

        Assert.Equal(start.AddHours(12), ev.GetRsvpClosesAt());
        Assert.Equal(new DateTime(2026, 10, 11, 12, 0, 0, DateTimeKind.Utc), ev.GetPostExpiresAt());

        // A time zone this system doesn't know is treated as unknown.
        Assert.Equal(start.AddHours(12), Event(start, "Not/AZone").GetRsvpClosesAt());
    }

    // ---- RSVP window ----

    [Fact]
    public async Task Rsvps_close_one_hour_after_start_when_the_time_zone_is_known()
    {
        var eventId = await PostEventAsync();

        SetNow(DallasStart.AddMinutes(59));
        Assert.True((await _h.RsvpAsync(userId: 1, eventId, RsvpStatus.Going)).Succeeded);

        SetNow(DallasStart.AddHours(1));
        var late = await _h.RsvpAsync(userId: 2, eventId, RsvpStatus.Going);
        Assert.False(late.Succeeded);
        Assert.Equal("RSVPs for this event are closed.", late.Error);

        // The caller gets the event so it can grey out the buttons on the post right away.
        Assert.True(late.RsvpsClosed);
        Assert.Equal(eventId, late.Event?.Id);
    }

    [Fact]
    public async Task Rsvps_stay_open_twelve_hours_when_the_time_zone_is_unknown()
    {
        var eventId = await PostEventAsync(timeZoneId: null);

        SetNow(DallasStart.AddHours(11));
        Assert.True((await _h.RsvpAsync(userId: 1, eventId, RsvpStatus.Going)).Succeeded);

        SetNow(DallasStart.AddHours(12));
        Assert.False((await _h.RsvpAsync(userId: 2, eventId, RsvpStatus.Going)).Succeeded);
    }

    [Fact]
    public async Task Sync_rerenders_a_post_once_when_its_rsvps_close()
    {
        await PostEventAsync();

        SetNow(DallasStart.AddMinutes(30));
        await _h.GuildSyncAsync();
        Assert.Empty(_h.Publisher.Updates);

        SetNow(DallasStart.AddHours(2));
        var sync = await _h.GuildSyncAsync();
        Assert.Equal(1, sync.MessagesUpdated);

        SetNow(DallasStart.AddHours(4));
        await _h.GuildSyncAsync();
        Assert.Single(_h.Publisher.Updates);
    }

    [Fact]
    public async Task Closure_check_greys_out_a_post_soon_after_rsvps_close_without_a_full_sync()
    {
        await PostEventAsync();
        await PostEventAsync("26-10-000002", start: DallasStart.AddDays(1));
        _h.Publisher.Updates.Clear(); // The later event was posted last, so the two posts were reordered.

        SetNow(DallasStart.AddMinutes(59));
        Assert.Equal(0, await _h.RerenderClosedRsvpsAsync());

        SetNow(DallasStart.AddHours(1).AddMinutes(4));
        Assert.Equal(1, await _h.RerenderClosedRsvpsAsync());
        Assert.Single(_h.Publisher.Updates);

        // Neither the next check nor the next full sync draws it again.
        Assert.Equal(0, await _h.RerenderClosedRsvpsAsync());
        Assert.Equal(0, (await _h.GuildSyncAsync()).MessagesUpdated);
    }

    [Fact]
    public async Task Closure_check_skips_deleted_posts()
    {
        var eventId = await PostEventAsync(timeZoneId: null);
        SetNow(new DateTime(2026, 10, 11, 12, 0, 0, DateTimeKind.Utc));
        await using (var db = _h.Database.CreateContext())
        {
            // Deleted before it was ever redrawn as closed.
            (await db.GuildEventMessages.SingleAsync(m => m.EventId == eventId)).DeletedAt = _h.Now;
            await db.SaveChangesAsync();
        }

        Assert.Equal(0, await _h.RerenderClosedRsvpsAsync());
        Assert.Empty(_h.Publisher.Updates);
    }

    // ---- Deleting posts ----

    [Fact]
    public async Task Post_is_deleted_at_the_first_sync_after_venue_midnight_and_its_data_is_kept()
    {
        var eventId = await PostEventAsync();
        await _h.RsvpAsync(userId: 1, eventId, RsvpStatus.Going, displayName: "Ash");
        var messageId = (await GetMessageAsync(eventId)).MessageId;

        SetNow(DallasMidnight.AddMinutes(-1));
        await _h.GuildSyncAsync();
        Assert.Empty(_h.Publisher.Deletes);

        SetNow(DallasMidnight.AddHours(3));
        var sync = await _h.GuildSyncAsync();

        Assert.Equal(1, sync.MessagesDeleted);
        Assert.Equal([messageId], _h.Publisher.Deletes);
        Assert.Equal(_h.Now, (await GetMessageAsync(eventId)).DeletedAt);

        // RSVPs and the attendee list survive the post.
        Assert.Equal([1UL], (await _h.GetAttendeesAsync(eventId)).Select(a => a.UserId));

        // Later syncs neither delete again, edit, nor repost it, even after a layout change.
        _h.Publisher.Updates.Clear();
        _h.Publisher.LayoutVersion++;
        SetNow(DallasMidnight.AddDays(1));
        var later = await _h.SyncAsync();
        Assert.Single(_h.Publisher.Deletes);
        Assert.Empty(_h.Publisher.Updates);
        Assert.Equal(0, later.MessagesCreated);
    }

    [Fact]
    public async Task Post_without_a_time_zone_is_deleted_after_noon_utc_the_next_day()
    {
        await PostEventAsync(timeZoneId: null);

        SetNow(new DateTime(2026, 10, 11, 11, 59, 0, DateTimeKind.Utc));
        await _h.GuildSyncAsync();
        Assert.Empty(_h.Publisher.Deletes);

        SetNow(new DateTime(2026, 10, 11, 12, 0, 0, DateTimeKind.Utc));
        await _h.GuildSyncAsync();
        Assert.Single(_h.Publisher.Deletes);
    }

    [Fact]
    public async Task Post_already_deleted_by_someone_else_is_marked_deleted()
    {
        var eventId = await PostEventAsync();
        _h.Publisher.OnDelete = _ => false;

        SetNow(DallasMidnight);
        var sync = await _h.GuildSyncAsync();

        Assert.Equal(0, sync.MessagesDeleted);
        Assert.NotNull((await GetMessageAsync(eventId)).DeletedAt);

        await _h.GuildSyncAsync();
        Assert.Single(_h.Publisher.Deletes);
    }

    [Fact]
    public async Task Failed_deletes_are_retried_then_given_up()
    {
        var eventId = await PostEventAsync();
        _h.Publisher.OnDelete = _ => throw new InvalidOperationException("Missing Access");

        SetNow(DallasMidnight);
        for (var i = 0; i < EventSyncService.MaxDeleteAttempts + 2; i++)
        {
            await _h.GuildSyncAsync();
        }

        Assert.Equal(EventSyncService.MaxDeleteAttempts, _h.Publisher.Deletes.Count);
        var message = await GetMessageAsync(eventId);
        Assert.Null(message.DeletedAt);
        Assert.Equal(EventSyncService.MaxDeleteAttempts, message.DeleteAttempts);
    }

    [Fact]
    public async Task Possibly_cancelled_post_is_deleted_on_the_same_schedule()
    {
        var eventId = await PostEventAsync();
        await using (var db = _h.Database.CreateContext())
        {
            (await db.Events.SingleAsync(e => e.Id == eventId)).MarkRemoved();
            await db.SaveChangesAsync();
        }

        SetNow(DallasMidnight.AddMinutes(-1));
        await _h.GuildSyncAsync();
        Assert.Empty(_h.Publisher.Deletes);

        SetNow(DallasMidnight);
        await _h.GuildSyncAsync();
        Assert.Single(_h.Publisher.Deletes);
    }

    [Fact]
    public async Task Posts_in_disabled_guilds_are_deleted_too()
    {
        await PostEventAsync();
        await using (var db = _h.Database.CreateContext())
        {
            (await db.GuildConfigurations.SingleAsync()).Enabled = false;
            await db.SaveChangesAsync();
        }

        SetNow(DallasMidnight);
        await _h.GuildSyncAsync();
        Assert.Single(_h.Publisher.Deletes);
    }
}
