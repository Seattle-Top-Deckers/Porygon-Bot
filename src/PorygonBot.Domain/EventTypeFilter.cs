namespace PorygonBot.Domain;

/// <summary>The <c>type</c> option on the <c>/events</c> commands.</summary>
public enum EventTypeFilter
{
    /// <summary>Challenges and Cups.</summary>
    All,
    Cups,
    Challenges,
}

public static class EventTypeFilterExtensions
{
    /// <summary>The single event type the filter keeps, or null for <see cref="EventTypeFilter.All"/>.</summary>
    public static PokemonEventType? EventType(this EventTypeFilter filter) => filter switch
    {
        EventTypeFilter.Cups => PokemonEventType.Cup,
        EventTypeFilter.Challenges => PokemonEventType.Challenge,
        _ => null,
    };

    public static bool Matches(this EventTypeFilter filter, PokemonEventType type) =>
        filter.EventType() is not { } only || only == type;
}
