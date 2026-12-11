namespace PorygonBot.Bot.Discord;

/// <summary>Builds and parses "Who's going?" button custom IDs: <c>event-attendees:{eventId}</c>.</summary>
public static class AttendeesButtonId
{
    public const string Prefix = "event-attendees";

    public static string Create(Guid eventId) => $"{Prefix}:{eventId:N}";
}
