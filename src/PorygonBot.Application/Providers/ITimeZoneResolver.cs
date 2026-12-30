namespace PorygonBot.Application.Providers;

public interface ITimeZoneResolver
{
    /// <summary>Returns the time zone at the coordinates, or null when it cannot be determined.</summary>
    TimeZoneInfo? Resolve(double latitude, double longitude);
}
