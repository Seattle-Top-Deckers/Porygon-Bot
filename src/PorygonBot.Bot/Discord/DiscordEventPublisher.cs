using Discord;
using Discord.Net;
using Discord.WebSocket;
using PorygonBot.Application.Publishing;
using PorygonBot.Application.Rsvps;
using PorygonBot.Domain;

namespace PorygonBot.Bot.Discord;

public sealed class DiscordEventPublisher(DiscordSocketClient client, DiscordReadySignal ready, TimeProvider clock)
    : IEventMessagePublisher
{
    public int LayoutVersion => EventEmbedBuilder.LayoutVersion;

    public async Task<ulong> PostAsync(
        ulong guildId, ulong channelId, PokemonEvent pokemonEvent, RsvpSummary rsvps, RegistrationDetails registration,
        CancellationToken cancellationToken = default)
    {
        var channel = await GetChannelAsync(guildId, channelId, cancellationToken)
                      ?? throw new InvalidOperationException($"Channel {channelId} in guild {guildId} does not exist.");

        var message = await channel.SendMessageAsync(
            embed: EventEmbedBuilder.BuildEmbed(pokemonEvent, rsvps, registration),
            components: EventEmbedBuilder.BuildComponents(pokemonEvent, clock.GetUtcNow().UtcDateTime),
            allowedMentions: AllowedMentions.None,
            options: new RequestOptions { CancelToken = cancellationToken });

        return message.Id;
    }

    public async Task UpdateAsync(
        GuildEventMessage message, PokemonEvent pokemonEvent, RsvpSummary rsvps, CancellationToken cancellationToken = default)
    {
        var channel = await GetChannelAsync(message.GuildId, message.ChannelId, cancellationToken)
                      ?? throw new InvalidOperationException($"Channel {message.ChannelId} in guild {message.GuildId} does not exist.");

        await channel.ModifyMessageAsync(message.MessageId, m =>
        {
            m.Embed = EventEmbedBuilder.BuildEmbed(pokemonEvent, rsvps, message.GetRegistration());
            m.Components = EventEmbedBuilder.BuildComponents(pokemonEvent, clock.GetUtcNow().UtcDateTime);
        }, new RequestOptions { CancelToken = cancellationToken });
    }

    public async Task<bool> DeleteAsync(GuildEventMessage message, CancellationToken cancellationToken = default)
    {
        try
        {
            var channel = await GetChannelAsync(message.GuildId, message.ChannelId, cancellationToken);
            if (channel is null) return false;

            await channel.DeleteMessageAsync(message.MessageId, new RequestOptions { CancelToken = cancellationToken });
            return true;
        }
        catch (HttpException ex) when (ex.DiscordCode is DiscordErrorCode.UnknownMessage or DiscordErrorCode.UnknownChannel)
        {
            // Someone already deleted the post or its channel.
            return false;
        }
    }

    /// <returns>The channel, or null if it no longer exists.</returns>
    private async Task<ITextChannel?> GetChannelAsync(ulong guildId, ulong channelId, CancellationToken cancellationToken)
    {
        await ready.WaitAsync(cancellationToken);

        var channel = await client.GetChannelAsync(channelId, new RequestOptions { CancelToken = cancellationToken });
        if (channel is null) return null;

        if (channel is not ITextChannel text || text.GuildId != guildId)
        {
            throw new InvalidOperationException($"Channel {channelId} is not a text channel in guild {guildId}.");
        }

        return text;
    }
}
