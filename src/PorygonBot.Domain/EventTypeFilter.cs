namespace PorygonBot.Domain;

/// <summary>The <c>type</c> option on the <c>/events</c> commands.</summary>
public enum EventTypeFilter
{
    /// <summary>Every type, including community events.</summary>
    All,
    Cups,
    Challenges,

    /// <summary>Events added by hand in the server, in every category.</summary>
    Community,
}

public static class EventTypeFilterExtensions
{
    /// <summary>The single event type the filter keeps, or null for <see cref="EventTypeFilter.All"/>.</summary>
    public static PokemonEventType? EventType(this EventTypeFilter filter) => filter switch
    {
        EventTypeFilter.Cups => PokemonEventType.Cup,
        EventTypeFilter.Challenges => PokemonEventType.Challenge,
        EventTypeFilter.Community => PokemonEventType.Community,
        _ => null,
    };

    public static bool Matches(this EventTypeFilter filter, PokemonEventType type) =>
        filter.EventType() is not { } only || only == type;
}
