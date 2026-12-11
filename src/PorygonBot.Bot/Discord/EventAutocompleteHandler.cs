using Discord;
using Discord.Interactions;
using PorygonBot.Application.Queries;
using PorygonBot.Domain;

namespace PorygonBot.Bot.Discord;

/// <summary>Which events <c>/events details</c> offers.</summary>
public enum EventTimeframe
{
    Upcoming,
    Past,
}

/// <summary>
/// Suggests this server's events for <c>/events details</c>, labelled with date and name. The value is the event ID,
/// so the user never types it. Reads the command's <c>when</c> option to choose upcoming or past events, and its
/// <c>type</c> option to limit suggestions to Cups or Challenges.
/// </summary>
public sealed class EventAutocompleteHandler : AutocompleteHandler
{
    public const string WhenOption = "when";
    public const string TypeOption = "type";

    /// <summary>Discord shows at most 25 suggestions.</summary>
    private const int MaxSuggestions = 25;

    public override async Task<AutocompletionResult> GenerateSuggestionsAsync(
        IInteractionContext context, IAutocompleteInteraction autocompleteInteraction, IParameterInfo parameter, IServiceProvider services)
    {
        if (context.Guild is null) return AutocompletionResult.FromSuccess();

        var queries = services.GetRequiredService<EventQueryService>();
        var typed = autocompleteInteraction.Data.Current.Value?.ToString();
        var past = ReadOption(autocompleteInteraction, WhenOption, EventTimeframe.Upcoming) == EventTimeframe.Past;
        var type = ReadOption(autocompleteInteraction, TypeOption, EventTypeFilter.All);

        var events = await queries.SearchPostedAsync(context.Guild.Id, past, typed, MaxSuggestions, type);

        return AutocompletionResult.FromSuccess(events.Select(e =>
            new AutocompleteResult(EventEmbedBuilder.AutocompleteLabel(e.Event), e.Event.Id.ToString("N"))));
    }

    /// <summary>Reads another option the user has already filled in; autocomplete sees the whole command so far.</summary>
    private static T ReadOption<T>(IAutocompleteInteraction interaction, string name, T fallback) where T : struct, Enum
    {
        var value = interaction.Data.Options.FirstOrDefault(o => o.Name == name)?.Value?.ToString();
        return Enum.TryParse<T>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) ? parsed : fallback;
    }
}
