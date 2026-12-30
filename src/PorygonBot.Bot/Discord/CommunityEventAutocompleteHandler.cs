using Discord;
using Discord.Interactions;
using PorygonBot.Application.Community;

namespace PorygonBot.Bot.Discord;

/// <summary>
/// Suggests the community events the member may change, for <c>/events edit</c> and <c>/events cancel</c>: the ones they
/// added, or all of the server's with Manage Server. The value is the event ID.
/// </summary>
public sealed class CommunityEventAutocompleteHandler : AutocompleteHandler
{
    /// <summary>Discord shows at most 25 suggestions.</summary>
    private const int MaxSuggestions = 25;

    public override async Task<AutocompletionResult> GenerateSuggestionsAsync(
        IInteractionContext context, IAutocompleteInteraction autocompleteInteraction, IParameterInfo parameter, IServiceProvider services)
    {
        if (context.Guild is null) return AutocompletionResult.FromSuccess();

        var communityEvents = services.GetRequiredService<CommunityEventService>();
        var typed = autocompleteInteraction.Data.Current.Value?.ToString();

        var events = await communityEvents.GetEditableAsync(
            context.Guild.Id, context.User.Id, CanManageAll(context.User), typed, MaxSuggestions);

        return AutocompletionResult.FromSuccess(events.Select(e =>
            new AutocompleteResult(EventEmbedBuilder.AutocompleteLabel(e), e.Id.ToString("N"))));
    }

    /// <summary>Whether the member may change community events that others added.</summary>
    public static bool CanManageAll(IUser user) => user is IGuildUser { GuildPermissions.ManageGuild: true };
}
