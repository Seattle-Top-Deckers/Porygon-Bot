namespace PorygonBot.Application.Rsvps;

/// <summary>RSVP counts for an event in a guild, plus who is Going or Interested for the names on the post.</summary>
public sealed record RsvpSummary(int Interested, int Going, int NotGoing)
{
    public static readonly RsvpSummary Empty = new(0, 0, 0);

    /// <summary>
    /// Members marked Going or Interested, in <see cref="RsvpService.GetAttendeesAsync"/> order. Empty when not loaded.
    /// </summary>
    public IReadOnlyList<Attendee> Attendees { get; init; } = [];

    /// <summary>Compares the counts and the attendees in order (a record would compare the list by reference).</summary>
    public bool Equals(RsvpSummary? other) =>
        other is not null
        && Interested == other.Interested
        && Going == other.Going
        && NotGoing == other.NotGoing
        && Attendees.SequenceEqual(other.Attendees);

    public override int GetHashCode() => HashCode.Combine(Interested, Going, NotGoing, Attendees.Count);
}
