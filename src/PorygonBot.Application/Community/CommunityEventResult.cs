using PorygonBot.Application.Queries;
using PorygonBot.Domain;

namespace PorygonBot.Application.Community;

/// <summary>
/// What a member typed for an event. When adding, the first five are required. When editing, null keeps the
/// current value, and <see cref="ClearValue"/> clears an optional text.
/// </summary>
public sealed record CommunityEventInput
{
    public const string ClearValue = "none";

    public string? Name { get; init; }
    public CommunityEventCategory? Category { get; init; }

    /// <summary>Date at the venue, e.g. "2027-01-16".</summary>
    public string? Date { get; init; }

    /// <summary>Time at the venue, e.g. "11:00 AM" or "11:00".</summary>
    public string? Time { get; init; }

    public string? Venue { get; init; }
    public string? Address { get; init; }
    public EventFormat? Format { get; init; }
    public string? Link { get; init; }
    public string? EntryFee { get; init; }
    public string? Prizes { get; init; }
    public string? Details { get; init; }

    /// <summary>Most players who can register. 0 clears it. Editing only.</summary>
    public int? Capacity { get; init; }

    /// <summary><see cref="RegistrationStatus.Unknown"/> clears it. Editing only.</summary>
    public RegistrationStatus? Registration { get; init; }

    /// <summary>
    /// Only <see cref="Link"/>, <see cref="Capacity"/> and <see cref="Registration"/> are given: the details any member
    /// may change on any event.
    /// </summary>
    public bool IsRegistrationOnly => this with { Link = null, Capacity = null, Registration = null } == new CommunityEventInput();

    /// <summary>
    /// Only details that PokéData doesn't provide are given, which any member may change on its events. Not
    /// <see cref="Prizes"/>: sanctioned events can't have cash prizes.
    /// </summary>
    public bool IsAllowedOnSourceEvents => (this with { EntryFee = null, Details = null }).IsRegistrationOnly;
}

public enum CommunityEventOutcome
{
    /// <summary>Done, and the post is up to date.</summary>
    Succeeded,

    /// <summary>Saved, but Discord refused the edit. The next sync redraws the post.</summary>
    SavedButNotRedrawn,

    /// <summary>Not posted: it looks like <see cref="CommunityEventResult.Duplicate"/>. Waiting for confirmation.</summary>
    LooksLikeDuplicate,

    /// <summary>Nothing was changed. <see cref="CommunityEventResult.Error"/> says why.</summary>
    Failed,
}

public sealed record CommunityEventResult(CommunityEventOutcome Outcome)
{
    public string? Error { get; init; }

    /// <summary>The event, and the post it is in once the channel is back in date order.</summary>
    public GuildEventListing? Listing { get; init; }

    /// <summary>The already posted event that this one looks like.</summary>
    public GuildEventListing? Duplicate { get; init; }

    /// <summary>Identifies the event waiting for confirmation.</summary>
    public Guid PendingId { get; init; }

    /// <summary>The place the typed address was matched to, so the member can spot a wrong match.</summary>
    public string? MatchedAddress { get; init; }

    /// <summary>An address was typed but could not be looked up, so the server's own time zone was used.</summary>
    public bool AddressNotFound { get; init; }

    public static CommunityEventResult Fail(string error) => new(CommunityEventOutcome.Failed) { Error = error };
}
