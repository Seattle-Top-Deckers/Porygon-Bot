namespace PorygonBot.Domain;

/// <summary>The Discord message posted for an event in a guild.</summary>
public class GuildEventMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public ulong GuildId { get; set; }
    public Guid EventId { get; set; }
    public PokemonEvent Event { get; set; } = null!;

    public ulong ChannelId { get; set; }
    public ulong MessageId { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime LastUpdatedAt { get; set; }

    /// <summary>
    /// The post layout version this message was last rendered with. Posts below the current version are
    /// re-rendered on the next sync, so existing posts pick up layout changes such as new buttons.
    /// </summary>
    public int LayoutVersion { get; set; }

    /// <summary>
    /// When the bot deleted the post, or found it already gone, after the event day. The row is kept so attendee
    /// lists and <c>/events details</c> still work, and so the event is never posted again. Deleted posts are never
    /// edited.
    /// </summary>
    public DateTime? DeletedAt { get; set; }

    /// <summary>Failed attempts to delete the post. The bot stops trying after a few.</summary>
    public int DeleteAttempts { get; set; }

    // Registration details that members add with /events edit. They live here, not on the event, because PokéData events
    // are shared by every server and are overwritten by each refresh.

    /// <summary>
    /// The organizer's own page for a PokéData event, shown next to the official one. Community events keep their link
    /// in <see cref="PokemonEvent.RegistrationUrl"/> instead.
    /// </summary>
    public string? EventPageUrl { get; set; }

    /// <summary>Most players who can register.</summary>
    public int? RegistrationCapacity { get; set; }

    public RegistrationStatus? RegistrationStatus { get; set; }

    /// <summary>For a PokéData event. Community events keep theirs in <see cref="PokemonEvent.EntryFee"/>.</summary>
    public string? EntryFee { get; set; }

    /// <summary>For a PokéData event. Community events keep theirs in <see cref="PokemonEvent.Details"/>.</summary>
    public string? Details { get; set; }

    public RegistrationDetails GetRegistration() => new(EventPageUrl, RegistrationCapacity, RegistrationStatus, EntryFee, Details);
}

/// <summary>What members of one server added about registering for an event. Null means nobody has said.</summary>
public sealed record RegistrationDetails(
    string? EventPageUrl = null, int? Capacity = null, RegistrationStatus? Status = null, string? EntryFee = null, string? Details = null)
{
    public static readonly RegistrationDetails None = new();
}
