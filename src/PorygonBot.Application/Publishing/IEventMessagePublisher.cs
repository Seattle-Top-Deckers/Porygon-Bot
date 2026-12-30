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
        RegistrationDetails registration,
        CancellationToken cancellationToken = default);

    /// <summary>Redraws the post, with the registration details on <paramref name="message"/>.</summary>
    Task UpdateAsync(
        GuildEventMessage message,
        PokemonEvent pokemonEvent,
        RsvpSummary rsvps,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes a post. Throws when the post may still exist, e.g. missing access or a Discord error.</summary>
    /// <returns><c>true</c> if deleted; <c>false</c> if the message or its channel no longer exists.</returns>
    Task<bool> DeleteAsync(GuildEventMessage message, CancellationToken cancellationToken = default);
}
