namespace PorygonBot.Domain;

/// <summary>
/// The last known server nickname of a member who has RSVPed in a guild. One per (GuildId, DiscordUserId).
/// Used to sort attendee lists and to name members who have since left the server.
/// </summary>
public class GuildMember
{
    public const int MaxDisplayNameLength = 64;

    public ulong GuildId { get; set; }
    public ulong DiscordUserId { get; set; }

    /// <summary>Server nickname, falling back to the global display name, then the username.</summary>
    public required string DisplayName { get; set; }

    public DateTime UpdatedAt { get; set; }

    /// <summary>When the member was last seen leaving the server; null while they are a member.</summary>
    public DateTime? LeftAt { get; set; }
}
