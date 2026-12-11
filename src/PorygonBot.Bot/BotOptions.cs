using System.Globalization;

namespace PorygonBot.Bot;

/// <summary>Deployment settings read from environment variables.</summary>
public sealed class BotOptions
{
    public required string DiscordToken { get; init; }
    public required string DatabasePath { get; init; }
    /// <summary>How often cached events are matched to guilds and posted. Does not contact PokéData.</summary>
    public required TimeSpan EventSyncInterval { get; init; }

    /// <summary>
    /// When not empty, slash commands register to these guilds only (instant). Empty registers globally.
    /// </summary>
    public IReadOnlyList<ulong> CommandGuildIds { get; init; } = [];

    public static BotOptions FromConfiguration(IConfiguration configuration)
    {
        var token = configuration["DISCORD_TOKEN"];
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new InvalidOperationException("DISCORD_TOKEN is not set.");
        }

        var intervalText = configuration["EVENT_SYNC_INTERVAL"];
        var interval = TimeSpan.FromHours(6);
        if (!string.IsNullOrWhiteSpace(intervalText)
            && !TimeSpan.TryParse(intervalText, CultureInfo.InvariantCulture, out interval))
        {
            throw new InvalidOperationException($"EVENT_SYNC_INTERVAL '{intervalText}' is not a valid TimeSpan (e.g. 06:00:00).");
        }

        // Guild sync reads only the local cache; PokéData polling is PokeData:RefreshInterval.
        if (interval < TimeSpan.FromMinutes(5))
        {
            throw new InvalidOperationException("EVENT_SYNC_INTERVAL must be at least 00:05:00.");
        }

        var commandGuildIds = ParseGuildIds(configuration["DISCORD_COMMAND_GUILD_ID"]);

        var databasePath = configuration["DATABASE_PATH"];

        return new BotOptions
        {
            DiscordToken = token,
            DatabasePath = string.IsNullOrWhiteSpace(databasePath) ? "data/porygonbot.db" : databasePath,
            EventSyncInterval = interval,
            CommandGuildIds = commandGuildIds,
        };
    }

    /// <summary>
    /// Parses a comma-separated list of Discord server IDs. Blank entries are skipped and duplicates removed;
    /// any other entry that is not a valid ID stops startup.
    /// </summary>
    private static IReadOnlyList<ulong> ParseGuildIds(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var ids = new List<ulong>();
        foreach (var part in text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!ulong.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0)
            {
                throw new InvalidOperationException(
                    $"DISCORD_COMMAND_GUILD_ID entry '{part}' is not a valid ID. Use a comma-separated list of Server IDs.");
            }

            if (!ids.Contains(id))
            {
                ids.Add(id);
            }
        }

        return ids;
    }
}
