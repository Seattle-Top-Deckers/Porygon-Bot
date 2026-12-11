using PorygonBot.Application.Rsvps;
using PorygonBot.Domain;

namespace PorygonBot.Application.Publishing;

/// <summary>Posts and edits event messages in a chat platform (Discord).</summary>
public interface IEventMessagePublisher
{
    /// <summary>
    /// Version of the post layout (embed and buttons). Bump it when the layout changes so the next sync
    /// re-renders every existing post; see <see cref="Domain.GuildEventMessage.LayoutVersion"/>.
    /// </summary>
    int LayoutVersion { get; }

    /// <returns>The ID of the created message.</returns>
    Task<ulong> PostAsync(
        ulong guildId,
        ulong channelId,
        PokemonEvent pokemonEvent,
        RsvpSummary rsvps,
        CancellationToken cancellationToken = default);

    Task UpdateAsync(
        GuildEventMessage message,
        PokemonEvent pokemonEvent,
        RsvpSummary rsvps,
        CancellationToken cancellationToken = default);
}
