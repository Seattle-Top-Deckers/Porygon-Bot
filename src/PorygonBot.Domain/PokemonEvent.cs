using System.Diagnostics.CodeAnalysis;

namespace PorygonBot.Domain;

/// <summary>
/// A normalized Pokémon event, independent of the provider it came from.
/// All date/time values are UTC.
/// </summary>
public class PokemonEvent
{
    /// <summary><see cref="Source"/> of community events, which members add by hand.</summary>
    public const string ManualSource = "manual";

    public Guid Id { get; set; } = Guid.NewGuid();

    public required string Source { get; set; }
    public required string SourceEventId { get; set; }

    public required string Name { get; set; }
    public PokemonGame Game { get; set; }
    public PokemonEventType EventType { get; set; }
    public EventStatus Status { get; set; } = EventStatus.Active;

    public DateTime StartDateTime { get; set; }
    public DateTime? EndDateTime { get; set; }

    /// <summary>IANA time zone of the venue, when known.</summary>
    public string? TimeZoneId { get; set; }

    public string? VenueName { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? Region { get; set; }
    public string? PostalCode { get; set; }
    public string? Country { get; set; }

    public double? Latitude { get; set; }
    public double? Longitude { get; set; }

    public string? RegistrationUrl { get; set; }
    public string? SourceUrl { get; set; }

    /// <summary>
    /// The server a community event was added in, the only one it is ever shown in. Null for events from a source.
    /// </summary>
    public ulong? OwnerGuildId { get; set; }

    /// <summary>The member who added a community event.</summary>
    public ulong? CreatedByUserId { get; set; }

    /// <summary>That member's server nickname when they added it, for the post footer, which can't show mentions.</summary>
    public string? CreatedByName { get; set; }

    public CommunityEventCategory? Category { get; set; }
    public EventFormat? Format { get; set; }
    public string? EntryFee { get; set; }
    public string? Prizes { get; set; }
    public string? Details { get; set; }

    public bool IsCommunity => EventType == PokemonEventType.Community;

    public DateTime FirstSeenAt { get; set; }
    public DateTime LastSeenAt { get; set; }

    /// <summary>Last time a material change was detected.</summary>
    public DateTime LastModifiedAt { get; set; }

    /// <summary>
    /// Successful source refreshes in a row that should have listed this upcoming event but did not.
    /// Failed refreshes never count. Reset when the event reappears.
    /// </summary>
    public int MissingCount { get; set; }

    /// <summary>First successful refresh in the current run of <see cref="MissingCount"/>.</summary>
    public DateTime? MissingSince { get; set; }

    /// <summary>How long after the start RSVPs stay open when the venue's time zone is known, for people running late.</summary>
    public static readonly TimeSpan RsvpWindow = TimeSpan.FromHours(1);

    /// <summary>
    /// How long after the stored start RSVPs stay open when the venue's time zone is unknown. Without a time zone the
    /// start is the venue's wall-clock time stored as UTC, so the real start can be several hours later.
    /// </summary>
    public static readonly TimeSpan RsvpWindowWithoutTimeZone = TimeSpan.FromHours(12);

    public bool HasStarted(DateTime utcNow) => StartDateTime <= utcNow;

    /// <summary>When RSVPs close. See <see cref="RsvpWindow"/> and <see cref="RsvpWindowWithoutTimeZone"/>.</summary>
    public DateTime GetRsvpClosesAt() =>
        StartDateTime + (TryGetTimeZone(out _) ? RsvpWindow : RsvpWindowWithoutTimeZone);

    public bool IsRsvpOpen(DateTime utcNow) => utcNow < GetRsvpClosesAt();

    /// <summary>
    /// When the event's Discord posts are deleted: midnight at the venue at the end of the event day. When the time
    /// zone is unknown, noon UTC the day after the stored date, which is past midnight in every time zone.
    /// </summary>
    public DateTime GetPostExpiresAt()
    {
        if (!TryGetTimeZone(out var zone))
        {
            return DateTime.SpecifyKind(StartDateTime.Date.AddDays(1).AddHours(12), DateTimeKind.Utc);
        }

        var midnight = DateTime.SpecifyKind(GetLocalStart().Date.AddDays(1), DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(midnight))
        {
            // Midnight skipped by a DST jump; use the first valid time after it.
            midnight = midnight.AddMinutes(30);
        }

        return TimeZoneInfo.ConvertTimeToUtc(midnight, zone);
    }

    /// <summary>Start time at the venue. Events without a time zone already store the venue's wall-clock time.</summary>
    public DateTime GetLocalStart() =>
        TryGetTimeZone(out var zone)
            ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(StartDateTime, DateTimeKind.Utc), zone)
            : StartDateTime;

    /// <summary>Converts a wall-clock time at a venue to UTC. A time skipped by a DST jump moves past the gap.</summary>
    public static DateTime ToUtc(DateTime local, TimeZoneInfo zone)
    {
        var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(unspecified)) unspecified = unspecified.AddHours(1);
        return TimeZoneInfo.ConvertTimeToUtc(unspecified, zone);
    }

    /// <summary>The venue's time zone, when <see cref="TimeZoneId"/> is set and known to this system.</summary>
    public bool TryGetTimeZone([NotNullWhen(true)] out TimeZoneInfo? zone)
    {
        zone = null;
        return TimeZoneId is not null && TimeZoneInfo.TryFindSystemTimeZoneById(TimeZoneId, out zone);
    }

    /// <summary>
    /// Copies source data onto this event and reports what changed.
    /// Identity, status and tracking timestamps are not copied.
    /// </summary>
    public EventChangeSet ApplySourceData(PokemonEvent source)
    {
        var changes = new EventChangeSet();

        Set(changes, nameof(StartDateTime), StartDateTime, source.StartDateTime, v => StartDateTime = v, material: true);
        Set(changes, nameof(EndDateTime), EndDateTime, source.EndDateTime, v => EndDateTime = v, material: true);
        Set(changes, nameof(EventType), EventType, source.EventType, v => EventType = v, material: true);
        Set(changes, nameof(VenueName), VenueName, source.VenueName, v => VenueName = v, material: true);
        Set(changes, nameof(Address), Address, source.Address, v => Address = v, material: true);
        Set(changes, nameof(City), City, source.City, v => City = v, material: true);
        Set(changes, nameof(Region), Region, source.Region, v => Region = v, material: true);
        Set(changes, nameof(RegistrationUrl), RegistrationUrl, source.RegistrationUrl, v => RegistrationUrl = v, material: true);

        Set(changes, nameof(Name), Name, source.Name, v => Name = v, material: false);
        Set(changes, nameof(Game), Game, source.Game, v => Game = v, material: false);
        Set(changes, nameof(TimeZoneId), TimeZoneId, source.TimeZoneId, v => TimeZoneId = v, material: false);
        Set(changes, nameof(PostalCode), PostalCode, source.PostalCode, v => PostalCode = v, material: false);
        Set(changes, nameof(Country), Country, source.Country, v => Country = v, material: false);
        Set(changes, nameof(Latitude), Latitude, source.Latitude, v => Latitude = v, material: false);
        Set(changes, nameof(Longitude), Longitude, source.Longitude, v => Longitude = v, material: false);
        Set(changes, nameof(SourceUrl), SourceUrl, source.SourceUrl, v => SourceUrl = v, material: false);

        return changes;
    }

    /// <summary>Marks the event as seen in the source. Clears missing state and reactivates a removed event.</summary>
    public EventChangeSet MarkSeen(DateTime utcNow)
    {
        var changes = new EventChangeSet();
        LastSeenAt = utcNow;
        MissingCount = 0;
        MissingSince = null;
        Set(changes, nameof(Status), Status, EventStatus.Active, v => Status = v, material: true);
        return changes;
    }

    /// <summary>
    /// Records one successful source refresh that did not list the event.
    /// Marks it removed once <paramref name="threshold"/> consecutive misses are reached.
    /// </summary>
    public EventChangeSet RecordMissing(DateTime utcNow, int threshold)
    {
        MissingCount++;
        MissingSince ??= utcNow;
        return MissingCount >= threshold ? MarkRemoved() : new EventChangeSet();
    }

    /// <summary>Marks the event as no longer listed by the source.</summary>
    public EventChangeSet MarkRemoved()
    {
        var changes = new EventChangeSet();
        Set(changes, nameof(Status), Status, EventStatus.Removed, v => Status = v, material: true);
        return changes;
    }

    private static void Set<T>(EventChangeSet changes, string field, T current, T incoming, Action<T> assign, bool material)
    {
        if (EqualityComparer<T>.Default.Equals(current, incoming))
        {
            return;
        }

        changes.Add(new EventFieldChange(field, current?.ToString(), incoming?.ToString(), material));
        assign(incoming);
    }
}

public sealed record EventFieldChange(string Field, string? OldValue, string? NewValue, bool IsMaterial);

public sealed class EventChangeSet
{
    private readonly List<EventFieldChange> _changes = [];

    public IReadOnlyList<EventFieldChange> Changes => _changes;
    public bool HasChanges => _changes.Count > 0;
    public bool IsMaterial => _changes.Any(c => c.IsMaterial);

    public void Add(EventFieldChange change) => _changes.Add(change);

    public void Merge(EventChangeSet other) => _changes.AddRange(other._changes);

    public override string ToString() =>
        string.Join("; ", _changes.Select(c => $"{c.Field}: '{c.OldValue}' -> '{c.NewValue}'"));
}
