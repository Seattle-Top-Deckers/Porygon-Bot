using Discord;
using Discord.Interactions;
using PorygonBot.Application.Queries;

namespace PorygonBot.Bot.Discord;

/// <summary>
/// Suggests this server's events for <c>/events details</c>, labelled with date and name. The value is the event ID,
/// so the user never types it. Before the user types, it lists upcoming events soonest first; once they type, it
/// searches every event posted in the server, past ones included.
/// </summary>
public sealed class EventAutocompleteHandler : AutocompleteHandler
{
    /// <summary>Discord shows at most 25 suggestions.</summary>
    private const int MaxSuggestions = 25;

    public override async Task<AutocompletionResult> GenerateSuggestionsAsync(
        IInteractionContext context, IAutocompleteInteraction autocompleteInteraction, IParameterInfo parameter, IServiceProvider services)
    {
        if (context.Guild is null) return AutocompletionResult.FromSuccess();

        var queries = services.GetRequiredService<EventQueryService>();
        var typed = autocompleteInteraction.Data.Current.Value?.ToString();

        var events = await queries.SearchPostedAsync(context.Guild.Id, typed, MaxSuggestions);

        return AutocompletionResult.FromSuccess(events.Select(e =>
            new AutocompleteResult(EventEmbedBuilder.AutocompleteLabel(e.Event), e.Event.Id.ToString("N"))));
    }
}
