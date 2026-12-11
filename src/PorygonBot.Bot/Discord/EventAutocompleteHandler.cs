using Discord;
using Discord.Interactions;
using PorygonBot.Application.Queries;

namespace PorygonBot.Bot.Discord;

/// <summary>Which events <c>/events details</c> offers.</summary>
public enum EventTimeframe
{
    Upcoming,
    Past,
}

/// <summary>
/// Suggests this server's events for <c>/events details</c>, labelled with date and name. The value is the event ID,
/// so the user never types it. Reads the command's <c>when</c> option to choose upcoming or past events.
/// </summary>
public sealed class EventAutocompleteHandler : AutocompleteHandler
{
    public const string WhenOption = "when";

    /// <summary>Discord shows at most 25 suggestions.</summary>
    private const int MaxSuggestions = 25;

    public override async Task<AutocompletionResult> GenerateSuggestionsAsync(
        IInteractionContext context, IAutocompleteInteraction autocompleteInteraction, IParameterInfo parameter, IServiceProvider services)
    {
        if (context.Guild is null) return AutocompletionResult.FromSuccess();

        var queries = services.GetRequiredService<EventQueryService>();
        var typed = autocompleteInteraction.Data.Current.Value?.ToString();
        var past = ReadTimeframe(autocompleteInteraction) == EventTimeframe.Past;

        var events = await queries.SearchPostedAsync(context.Guild.Id, past, typed, MaxSuggestions);

        return AutocompletionResult.FromSuccess(events.Select(e =>
            new AutocompleteResult(EventEmbedBuilder.AutocompleteLabel(e.Event), e.Event.Id.ToString("N"))));
    }

    private static EventTimeframe ReadTimeframe(IAutocompleteInteraction interaction)
    {
        var value = interaction.Data.Options.FirstOrDefault(o => o.Name == WhenOption)?.Value?.ToString();
        return Enum.TryParse<EventTimeframe>(value, ignoreCase: true, out var timeframe) ? timeframe : EventTimeframe.Upcoming;
    }
}
