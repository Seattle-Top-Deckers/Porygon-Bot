using Discord;
using Discord.Interactions;
using PorygonBot.Application.Community;

namespace PorygonBot.Bot.Discord;

/// <summary>
/// Suggests events for <c>/events edit</c>: every event with a post in this server, because anyone may add registration
/// details. The value is the event ID.
/// </summary>
public sealed class EditableEventAutocompleteHandler : AutocompleteHandler
{
    /// <summary>Discord shows at most 25 suggestions.</summary>
    private const int MaxSuggestions = 25;

    public override async Task<AutocompletionResult> GenerateSuggestionsAsync(
        IInteractionContext context, IAutocompleteInteraction autocompleteInteraction, IParameterInfo parameter, IServiceProvider services)
    {
        if (context.Guild is null) return AutocompletionResult.FromSuccess();

        var communityEvents = services.GetRequiredService<CommunityEventService>();
        var typed = autocompleteInteraction.Data.Current.Value?.ToString();

        var events = await communityEvents.GetEditableAsync(context.Guild.Id, typed, MaxSuggestions);

        return AutocompletionResult.FromSuccess(events.Select(e =>
            new AutocompleteResult(EventEmbedBuilder.AutocompleteLabel(e), e.Id.ToString("N"))));
    }
}
