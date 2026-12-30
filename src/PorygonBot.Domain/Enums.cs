namespace PorygonBot.Domain;

public enum PokemonGame
{
    TCG,
    VG,
    GO,
}

public enum PokemonEventType
{
    Challenge,
    Cup,
    Regional,
    International,
    SpecialEvent,
    Prerelease,
    Friendly,
    Other,

    /// <summary>Added by hand in a server, not listed by a source. See <see cref="CommunityEventCategory"/>.</summary>
    Community,
}

/// <summary>What kind of event a community event is. What's at stake goes in <see cref="PokemonEvent.Prizes"/>.</summary>
public enum CommunityEventCategory
{
    Tournament,
    Weekly,
    Release,
    Casual,
    Other,
}

/// <summary>The game format of a community event.</summary>
public enum EventFormat
{
    Standard,
    Expanded,
    GLC,
    Retro,

    /// <summary>Draft or sealed.</summary>
    Limited,
    Other,
}

public enum EventStatus
{
    Active,

    /// <summary>
    /// The event no longer appears in the source. It may have been cancelled.
    /// </summary>
    Removed,

    /// <summary>A community event that its organizer cancelled.</summary>
    Cancelled,
}

/// <summary>Whether an event still takes registrations, as members report it.</summary>
public enum RegistrationStatus
{
    /// <summary>Clears an earlier answer. Stored as null, never as this value.</summary>
    Unknown,
    Accepting,
    NotAccepting,
}

public enum RsvpStatus
{
    Interested,
    Going,
    NotGoing,
}

public enum DistanceUnit
{
    Miles,
    Kilometers,
}
