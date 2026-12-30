using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using PorygonBot.Application.Caching;
using PorygonBot.Application.Persistence;
using PorygonBot.Application.Providers;
using PorygonBot.Application.Publishing;
using PorygonBot.Application.Queries;
using PorygonBot.Application.Rsvps;
using PorygonBot.Application.Sync;
using PorygonBot.Domain;

namespace PorygonBot.Application.Community;

/// <summary>
/// Adds, edits and cancels events that members enter by hand because PokéData doesn't list them, and lets any member add
/// registration details to any event posted in their server. A community event
/// belongs to the server it was added in and is posted there straight away, whatever the server's area, type and
/// look-ahead settings. From then on the normal sync maintains its post: date order, channel moves, RSVP closing and
/// deletion after the event day. Callers should trigger a sync after a change so the channel is put in date order.
/// </summary>
public class CommunityEventService(
    IApplicationDbContext db,
    IEventMessagePublisher publisher,
    RsvpService rsvps,
    CachedGeocoder geocoder,
    ITimeZoneResolver timeZones,
    IKeyedLock locks,
    IMemoryCache cache,
    TimeProvider clock,
    ILogger<CommunityEventService> logger)
{
    /// <summary>How long a possible duplicate waits for an answer. Discord stops accepting it after 15 minutes anyway.</summary>
    public static readonly TimeSpan PendingLifetime = TimeSpan.FromMinutes(15);

    public const string PendingExpiredError = "That event was already posted or cancelled, or you waited too long. Run `/events add` again if you still need it.";

    private const string PickError = "Pick an event from the list that appears as you type.";
    private const string LinkError = "The link must be a full web address starting with `https://`.";

    /// <summary>Posts a new event, unless it looks like one that is already posted: then the member must confirm.</summary>
    public async Task<CommunityEventResult> AddAsync(
        ulong guildId, ulong userId, string userName, CommunityEventInput input, CancellationToken cancellationToken = default)
    {
        var guild = await GetGuildAsync(guildId, cancellationToken);
        if (GetPostingBlocker(guild) is { } blocker) return CommunityEventResult.Fail(blocker);

        if (string.IsNullOrWhiteSpace(input.Name) || string.IsNullOrWhiteSpace(input.Venue)
            || input.Category is null || input.Date is null || input.Time is null)
        {
            return CommunityEventResult.Fail("An event needs a name, category, date, time and venue.");
        }

        var pokemonEvent = new PokemonEvent
        {
            Source = PokemonEvent.ManualSource,
            SourceEventId = Guid.NewGuid().ToString("N"),
            Name = input.Name.Trim(),
            Game = PokemonGame.TCG,
            EventType = PokemonEventType.Community,
            OwnerGuildId = guildId,
            CreatedByUserId = userId,
            CreatedByName = userName,
        };

        // Looks up the address, so it runs before taking the lock.
        var applied = await ApplyAsync(pokemonEvent, input, guild!, cancellationToken);
        if (applied.Error is not null) return CommunityEventResult.Fail(applied.Error);

        // One at a time per server, so when two people add the same event at once, the second is warned.
        using var addLock = await AcquireAsync(guildId, cancellationToken);

        var duplicate = await FindDuplicateAsync(guildId, pokemonEvent, cancellationToken);
        if (duplicate is not null)
        {
            var pendingId = Guid.NewGuid();
            cache.Set(new PendingKey(pendingId), new Pending(guildId, userId, pokemonEvent, applied), PendingLifetime);
            return new CommunityEventResult(CommunityEventOutcome.LooksLikeDuplicate) { Duplicate = duplicate, PendingId = pendingId };
        }

        return await PostAsync(guild!, pokemonEvent, applied, cancellationToken);
    }

    /// <summary>Posts an event that looked like a duplicate, after its author chose to post it anyway.</summary>
    public async Task<CommunityEventResult> ConfirmAsync(
        ulong guildId, ulong userId, Guid pendingId, CancellationToken cancellationToken = default)
    {
        // Under the lock, so a double click posts it once.
        using var addLock = await AcquireAsync(guildId, cancellationToken);

        if (GetPending(guildId, userId, pendingId) is not { } pending) return CommunityEventResult.Fail(PendingExpiredError);

        var guild = await GetGuildAsync(guildId, cancellationToken);
        if (GetPostingBlocker(guild) is { } blocker) return CommunityEventResult.Fail(blocker);
        if (GetStartError(pending.Event.StartDateTime) is { } startError) return CommunityEventResult.Fail(startError);

        var result = await PostAsync(guild!, pending.Event, pending.Applied, cancellationToken);
        if (result.Outcome != CommunityEventOutcome.Failed) cache.Remove(new PendingKey(pendingId));
        return result;
    }

    /// <summary>Drops an event that looked like a duplicate.</summary>
    /// <returns><c>false</c> if it was already posted, dropped or expired.</returns>
    public async Task<bool> DiscardAsync(ulong guildId, ulong userId, Guid pendingId, CancellationToken cancellationToken = default)
    {
        using var addLock = await AcquireAsync(guildId, cancellationToken);
        if (GetPending(guildId, userId, pendingId) is null) return false;

        cache.Remove(new PendingKey(pendingId));
        return true;
    }

    /// <summary>
    /// Changes the given fields and redraws the post. Anyone may change the link, capacity and registration status of any
    /// event, and the entry fee and details of PokéData events. Everything else can only be changed on community events,
    /// by the member who added it or a manager.
    /// </summary>
    /// <param name="canManageAll">The member may change every field of events that others added.</param>
    public async Task<CommunityEventResult> EditAsync(
        ulong guildId, ulong userId, bool canManageAll, Guid eventId, CommunityEventInput input, CancellationToken cancellationToken = default)
    {
        if (input == new CommunityEventInput()) return CommunityEventResult.Fail("Give at least one option to change.");

        using var editLock = await AcquireAsync(guildId, cancellationToken);

        var (message, error) = await GetPostedAsync(guildId, eventId, cancellationToken);
        if (message is null) return CommunityEventResult.Fail(error!);

        if (!message.Event.IsCommunity)
        {
            if (!input.IsAllowedOnSourceEvents)
            {
                return CommunityEventResult.Fail(
                    "This event comes from PokéData, so you can only change its `link`, `capacity`, `registration`, `entry_fee` and `details`.");
            }
        }
        else if (!input.IsRegistrationOnly && !canManageAll && message.Event.CreatedByUserId != userId)
        {
            return CommunityEventResult.Fail(
                "Only the person who added this event, or someone with Manage Server, can change that. " +
                "Anyone can change `link`, `capacity` and `registration`.");
        }

        if (input.Capacity is { } capacity) message.RegistrationCapacity = capacity > 0 ? capacity : null;
        if (input.Registration is { } registration)
        {
            message.RegistrationStatus = registration == RegistrationStatus.Unknown ? null : registration;
        }

        if (!message.Event.IsCommunity)
        {
            // Not on the event: that is shared with other servers, and the next PokéData refresh would overwrite it.
            if (input.Link is not null)
            {
                if (!TryReadLink(input.Link, out var link))
                {
                    db.ChangeTracker.Clear();
                    return CommunityEventResult.Fail(LinkError);
                }

                message.EventPageUrl = link;
            }

            if (input.EntryFee is not null) message.EntryFee = Optional(input.EntryFee);
            if (input.Details is not null) message.Details = Optional(input.Details);

            return await SaveAndRedrawAsync(message, new Applied(), "edited", userId, cancellationToken);
        }

        var guild = await GetGuildAsync(guildId, cancellationToken);
        var applied = await ApplyAsync(message.Event, input, guild, cancellationToken);
        if (applied.Error is not null)
        {
            // Some fields may already be set on the tracked event.
            db.ChangeTracker.Clear();
            return CommunityEventResult.Fail(applied.Error);
        }

        return await SaveAndRedrawAsync(message, applied, "edited", userId, cancellationToken);
    }

    /// <summary>Marks the event cancelled on its post and closes its RSVPs. The post stays up until after the event day.</summary>
    /// <param name="canManageAll">The member may cancel events that others added.</param>
    public async Task<CommunityEventResult> CancelAsync(
        ulong guildId, ulong userId, bool canManageAll, Guid eventId, CancellationToken cancellationToken = default)
    {
        using var editLock = await AcquireAsync(guildId, cancellationToken);

        var (message, error) = await GetPostedAsync(guildId, eventId, cancellationToken);
        if (message is null) return CommunityEventResult.Fail(error!);
        if (!message.Event.IsCommunity) return CommunityEventResult.Fail(PickError);
        if (!canManageAll && message.Event.CreatedByUserId != userId)
        {
            return CommunityEventResult.Fail("Only the person who added this event, or someone with Manage Server, can cancel it.");
        }

        message.Event.Status = EventStatus.Cancelled;
        return await SaveAndRedrawAsync(message, new Applied(), "cancelled", userId, cancellationToken);
    }

    /// <summary>
    /// Events whose details any member can edit: every event with a post in the server that isn't cancelled, soonest
    /// first, filtered by name, venue or city.
    /// </summary>
    public Task<IReadOnlyList<PokemonEvent>> GetEditableAsync(
        ulong guildId, string? text, int limit, CancellationToken cancellationToken = default) =>
        SearchAsync(Posted(guildId), text, limit, cancellationToken);

    /// <summary>Community events the member can cancel, soonest first, filtered by name, venue or city.</summary>
    public Task<IReadOnlyList<PokemonEvent>> GetCancellableAsync(
        ulong guildId, ulong userId, bool canManageAll, string? text, int limit, CancellationToken cancellationToken = default) =>
        SearchAsync(
            Posted(guildId).Where(m => m.Event.OwnerGuildId == guildId && (canManageAll || m.Event.CreatedByUserId == userId)),
            text, limit, cancellationToken);

    private IQueryable<GuildEventMessage> Posted(ulong guildId) =>
        db.GuildEventMessages
            .AsNoTracking()
            .Where(m => m.GuildId == guildId && m.DeletedAt == null && m.Event.Status != EventStatus.Cancelled);

    private static async Task<IReadOnlyList<PokemonEvent>> SearchAsync(
        IQueryable<GuildEventMessage> messages, string? text, int limit, CancellationToken cancellationToken)
    {
        var events = await messages
            .Select(m => m.Event)
            .OrderBy(e => e.StartDateTime)
            .ToListAsync(cancellationToken);

        var search = text?.Trim() ?? "";
        return events
            .Where(e => e.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                        || e.VenueName?.Contains(search, StringComparison.OrdinalIgnoreCase) == true
                        || e.City?.Contains(search, StringComparison.OrdinalIgnoreCase) == true)
            .Take(limit)
            .ToList();
    }

    private async Task<(GuildEventMessage? Message, string? Error)> GetPostedAsync(
        ulong guildId, Guid eventId, CancellationToken cancellationToken)
    {
        var message = await db.GuildEventMessages
            .Include(m => m.Event)
            .SingleOrDefaultAsync(m => m.GuildId == guildId && m.EventId == eventId, cancellationToken);

        if (message is null) return (null, PickError);
        if (message.Event.Status == EventStatus.Cancelled) return (null, "This event is already cancelled.");
        if (message.DeletedAt is not null) return (null, "This event is over and its post was deleted.");
        return (message, null);
    }

    /// <summary>Copies the given fields onto the event, looking up the address and time zone. Saves nothing.</summary>
    private async Task<Applied> ApplyAsync(
        PokemonEvent ev, CommunityEventInput input, GuildConfiguration? guild, CancellationToken cancellationToken)
    {
        if (input.Name is not null)
        {
            if (string.IsNullOrWhiteSpace(input.Name)) return new Applied("The event needs a name.");
            ev.Name = input.Name.Trim();
        }

        if (input.Venue is not null)
        {
            if (string.IsNullOrWhiteSpace(input.Venue)) return new Applied("The event needs a venue.");
            ev.VenueName = input.Venue.Trim();
        }

        if (input.Link is not null)
        {
            if (!TryReadLink(input.Link, out var link)) return new Applied(LinkError);
            ev.RegistrationUrl = link;
        }

        ev.Category = input.Category ?? ev.Category;
        ev.Format = input.Format ?? ev.Format;
        if (input.EntryFee is not null) ev.EntryFee = Optional(input.EntryFee);
        if (input.Prizes is not null) ev.Prizes = Optional(input.Prizes);
        if (input.Details is not null) ev.Details = Optional(input.Details);

        // The start is entered in venue time, so work out the date and time first, then the zone, then convert.
        var adding = ev.StartDateTime == default;
        var localStart = adding ? default : ev.GetLocalStart();
        var date = DateOnly.FromDateTime(localStart);
        var time = TimeOnly.FromDateTime(localStart);
        if (input.Date is not null && !CommunityEventText.TryParseDate(input.Date, out date))
        {
            return new Applied("I couldn't read that date. Write it as year-month-day, like `2027-01-16`.");
        }

        if (input.Time is not null && !CommunityEventText.TryParseTime(input.Time, out time))
        {
            return new Applied("I couldn't read that time. Write it like `11:00 AM` or `11:00`.");
        }

        var applied = new Applied();
        if (adding || input.Address is not null)
        {
            ev.Address = input.Address is null ? null : Optional(input.Address);
            var location = ev.Address is null ? null : await TryGeocodeAsync(ev.Address, cancellationToken);
            ev.Latitude = location?.Latitude;
            ev.Longitude = location?.Longitude;
            applied = new Applied(MatchedAddress: location?.DisplayName, AddressNotFound: ev.Address is not null && location is null);

            var zone = location is null ? null : timeZones.Resolve(location.Latitude, location.Longitude);
            zone ??= await GetServerTimeZoneAsync(guild, cancellationToken);

            // When editing, the previous zone is still the best guess.
            if (zone is not null) ev.TimeZoneId = zone.Id;
        }

        if (!ev.TryGetTimeZone(out var venueZone))
        {
            return new Applied(applied.AddressNotFound
                ? "I couldn't find that address, and I can't tell this server's time zone from its settings. Try a simpler address, like a street and city."
                : "I can't tell the event's time zone from this server's settings. Add the `address` option, like a street and city.");
        }

        var start = PokemonEvent.ToUtc(date.ToDateTime(time), venueZone);
        if (start != ev.StartDateTime)
        {
            if (GetStartError(start) is { } startError) return new Applied(startError);
            ev.StartDateTime = start;
        }

        return applied;
    }

    private string? GetStartError(DateTime start)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (start <= now) return "That date and time are in the past.";
        return start > now.AddYears(1) ? "That date is more than a year away." : null;
    }

    private async Task<GeocodedLocation?> TryGeocodeAsync(string address, CancellationToken cancellationToken)
    {
        try
        {
            return await geocoder.GeocodeAsync(address, cancellationToken);
        }
        catch (GeocodingException ex)
        {
            // Not worth losing what the member typed: the server's own time zone usually applies.
            logger.LogWarning(ex, "Address lookup failed for a community event");
            return null;
        }
    }

    /// <summary>
    /// The time zone of the server's configured location, or null when there is no single one. Servers that filter by
    /// region have no coordinates, so theirs is the zone shared by every cached event in their regions.
    /// </summary>
    private async Task<TimeZoneInfo?> GetServerTimeZoneAsync(GuildConfiguration? guild, CancellationToken cancellationToken)
    {
        if (guild is null) return null;
        if (guild.HasRadiusFilter) return timeZones.Resolve(guild.Latitude!.Value, guild.Longitude!.Value);
        if (!guild.HasRegionFilter) return null;

        var country = guild.Country!.Trim().ToUpperInvariant();
        var known = await db.Events
            .Where(e => e.OwnerGuildId == null && e.Country == country && e.TimeZoneId != null)
            .Select(e => new { e.Region, e.TimeZoneId })
            .Distinct()
            .ToListAsync(cancellationToken);

        var regions = guild.Regions
            .Select(r => r.Trim())
            .Where(r => r.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var ids = known
            .Where(k => regions.Count == 0 || (k.Region is not null && regions.Contains(k.Region)))
            .Select(k => k.TimeZoneId!)
            .Distinct()
            .ToList();

        return ids.Count == 1 && TimeZoneInfo.TryFindSystemTimeZoneById(ids[0], out var zone) ? zone : null;
    }

    /// <summary>
    /// An upcoming event posted in the server, from any source, that is probably the same one: a similar name or venue
    /// on the same local date, or the same link.
    /// </summary>
    private async Task<GuildEventListing?> FindDuplicateAsync(ulong guildId, PokemonEvent ev, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var date = ev.GetLocalStart().Date;

        var posted = await db.GuildEventMessages
            .AsNoTracking()
            .Include(m => m.Event)
            .Where(m => m.GuildId == guildId
                        && m.DeletedAt == null
                        && m.Event.Status == EventStatus.Active
                        && m.Event.StartDateTime > now)
            .OrderBy(m => m.Event.StartDateTime)
            .ToListAsync(cancellationToken);

        var match = posted.FirstOrDefault(m =>
            CommunityEventText.SameLink(m.Event.RegistrationUrl, ev.RegistrationUrl)
            || CommunityEventText.SameLink(m.EventPageUrl, ev.RegistrationUrl)
            || (m.Event.GetLocalStart().Date == date
                && (CommunityEventText.CloselyMatches(m.Event.Name, ev.Name)
                    || CommunityEventText.CloselyMatches(m.Event.VenueName, ev.VenueName))));

        return match is null ? null : new GuildEventListing(match.Event, match);
    }

    /// <summary>Posts and saves the event. Call while holding the server's lock.</summary>
    private async Task<CommunityEventResult> PostAsync(
        GuildConfiguration guild, PokemonEvent ev, Applied applied, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var channelId = guild.EventChannelId!.Value;
        ev.FirstSeenAt = ev.LastSeenAt = ev.LastModifiedAt = now;

        var message = new GuildEventMessage
        {
            GuildId = guild.GuildId,
            EventId = ev.Id,
            Event = ev,
            ChannelId = channelId,
            CreatedAt = now,
            LastUpdatedAt = now,
            LayoutVersion = publisher.LayoutVersion,
        };

        // Post first: an event that can't be posted is not saved, so the member can simply try again.
        try
        {
            message.MessageId = await publisher.PostAsync(guild.GuildId, channelId, ev, RsvpSummary.Empty, message.GetRegistration(), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to post community event to channel {ChannelId} in guild {GuildId}", channelId, guild.GuildId);
            return CommunityEventResult.Fail(
                "Discord didn't let me post in the events channel, so the event wasn't added. " +
                "Check that I can view the channel, send messages and embed links there, then try again.");
        }

        db.Events.Add(ev);
        db.GuildEventMessages.Add(message);
        try
        {
            // Not cancellable: the post exists.
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch
        {
            // Don't leave a post whose buttons can never work.
            try
            {
                await publisher.DeleteAsync(message, CancellationToken.None);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to delete unsaved community event message {MessageId}", message.MessageId);
            }

            throw;
        }

        logger.LogInformation(
            "Community event {EventId} added by user {UserId} in guild {GuildId} as message {MessageId}",
            ev.Id, ev.CreatedByUserId, guild.GuildId, message.MessageId);

        return await SucceedAsync(CommunityEventOutcome.Succeeded, message, applied, cancellationToken);
    }

    private async Task<CommunityEventResult> SaveAndRedrawAsync(
        GuildEventMessage message, Applied applied, string action, ulong userId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (message.Event.IsCommunity) message.Event.LastModifiedAt = now;

        // Counts as never rendered until it is redrawn below, so if that fails the next sync redraws it.
        message.LastUpdatedAt = DateTime.MinValue;
        await db.SaveChangesAsync(cancellationToken);
        logger.LogInformation(
            "Event {EventId} {Action} by user {UserId} in guild {GuildId}", message.EventId, action, userId, message.GuildId);

        using var postLock = await locks.AcquireEventPostsAsync(message.GuildId, cancellationToken);

        // A reorder or a channel change may have moved the event since it was loaded.
        var post = await db.GetCurrentPostAsync(message.Id, cancellationToken);
        if (post is not null)
        {
            post.CopyTo(message);
            try
            {
                var summary = await rsvps.GetSummaryAsync(message.EventId, message.GuildId, cancellationToken);
                await publisher.UpdateAsync(message, message.Event, summary, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Failed to update message {MessageId} for event {EventId}", message.MessageId, message.EventId);
                return await SucceedAsync(CommunityEventOutcome.SavedButNotRedrawn, message, applied, cancellationToken);
            }

            message.LastUpdatedAt = now;
            message.LayoutVersion = publisher.LayoutVersion;
            await db.SaveChangesAsync(CancellationToken.None);
        }

        return await SucceedAsync(CommunityEventOutcome.Succeeded, message, applied, cancellationToken);
    }

    private async Task<CommunityEventResult> SucceedAsync(
        CommunityEventOutcome outcome, GuildEventMessage message, Applied applied, CancellationToken cancellationToken) =>
        new(outcome)
        {
            Listing = new GuildEventListing(message.Event, await PredictPostAsync(message, cancellationToken)),
            MatchedAddress = applied.MatchedAddress,
            AddressNotFound = applied.AddressNotFound,
        };

    /// <summary>
    /// The post the event will be in once the next sync has put the channel in date order. Linking the post it is in
    /// now would open a different event a few seconds later.
    /// </summary>
    private async Task<GuildEventMessage> PredictPostAsync(GuildEventMessage message, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var live = await db.GuildEventMessages
            .AsNoTracking()
            .Include(m => m.Event)
            .Where(m => m.GuildId == message.GuildId && m.ChannelId == message.ChannelId && m.DeletedAt == null)
            .ToListAsync(cancellationToken);

        // Untracked copies: nothing is saved here.
        var channel = live.Where(m => m.Event.GetPostExpiresAt() > now).ToList();
        EventSyncService.AssignInDateOrder(channel);
        return channel.SingleOrDefault(m => m.EventId == message.EventId) ?? message;
    }

    private Task<GuildConfiguration?> GetGuildAsync(ulong guildId, CancellationToken cancellationToken) =>
        db.GuildConfigurations.AsNoTracking().SingleOrDefaultAsync(g => g.GuildId == guildId, cancellationToken);

    private static string? GetPostingBlocker(GuildConfiguration? guild)
    {
        if (guild?.EventChannelId is null)
        {
            return "This server has no events channel yet. Someone with Manage Server can set one with `/eventbot configure`.";
        }

        return guild.Enabled
            ? null
            : "Event posting is turned off in this server. Someone with Manage Server can turn it on with `/eventbot configure enabled:True`.";
    }

    private Task<IDisposable> AcquireAsync(ulong guildId, CancellationToken cancellationToken) =>
        locks.AcquireAsync($"community-events:{guildId}", cancellationToken);

    private Pending? GetPending(ulong guildId, ulong userId, Guid pendingId) =>
        cache.TryGetValue(new PendingKey(pendingId), out Pending? pending) && pending!.GuildId == guildId && pending.UserId == userId
            ? pending
            : null;

    /// <summary>Reads a typed link. Blank or "none" is valid and gives null.</summary>
    private static bool TryReadLink(string text, out string? link)
    {
        link = null;
        if (Optional(text) is not { } typed) return true;
        if (!CommunityEventText.TryParseLink(typed, out var parsed)) return false;

        link = parsed;
        return true;
    }

    /// <summary>Trims, and turns blank or "none" into null.</summary>
    private static string? Optional(string text)
    {
        text = text.Trim();
        return text.Length == 0 || text.Equals(CommunityEventInput.ClearValue, StringComparison.OrdinalIgnoreCase) ? null : text;
    }

    private sealed record Applied(string? Error = null, string? MatchedAddress = null, bool AddressNotFound = false);

    private sealed record Pending(ulong GuildId, ulong UserId, PokemonEvent Event, Applied Applied);

    private readonly record struct PendingKey(Guid Id);
}
