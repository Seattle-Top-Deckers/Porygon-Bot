using PorygonBot.Domain;

namespace PorygonBot.Application.Rsvps;

/// <summary>A member marked Going or Interested for an event.</summary>
/// <param name="DisplayName">Last stored server nickname; null if never stored.</param>
/// <param name="HasLeft">True when the member has left the server.</param>
public sealed record Attendee(ulong UserId, RsvpStatus Status, string? DisplayName, bool HasLeft);
