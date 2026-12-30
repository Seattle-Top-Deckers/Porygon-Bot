using System.Globalization;
using System.Text;

namespace PorygonBot.Application.Community;

/// <summary>Reads and compares the free text members type when they add an event.</summary>
public static class CommunityEventText
{
    private static readonly string[] TimeFormats = ["h:mm tt", "h:mmtt", "h tt", "htt", "H:mm"];

    /// <summary>Shorter texts match only when equal: "TCG" is part of too many names to mean anything.</summary>
    private const int MinContainedLength = 5;

    private const double MinSimilarity = 0.8;

    private const int MaxLinkLength = 512;

    public static bool TryParseDate(string text, out DateOnly date) =>
        DateOnly.TryParseExact(text.Trim(), "yyyy-M-d", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    /// <summary>Accepts 12-hour times with AM or PM, and 24-hour times.</summary>
    public static bool TryParseTime(string text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text.Trim(), TimeFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    /// <summary>Accepts https links only, and escapes them so they are safe inside a Markdown link.</summary>
    public static bool TryParseLink(string text, out string link)
    {
        link = "";
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return false;

        link = uri.AbsoluteUri.Replace("(", "%28").Replace(")", "%29");
        return link.Length <= MaxLinkLength;
    }

    /// <summary>Same page, ignoring a trailing slash, a fragment and letter case.</summary>
    public static bool SameLink(string? a, string? b) =>
        a is not null && b is not null && string.Equals(LinkKey(a), LinkKey(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether two names or venues are probably the same: equal, one inside the other, or a few typos apart.
    /// Case, accents, spaces and punctuation are ignored.
    /// </summary>
    public static bool CloselyMatches(string? a, string? b)
    {
        var (x, y) = (Normalize(a), Normalize(b));
        if (x.Length == 0 || y.Length == 0) return false;
        if (x == y) return true;

        var (shorter, longer) = x.Length <= y.Length ? (x, y) : (y, x);
        if (shorter.Length < MinContainedLength) return false;

        return longer.Contains(shorter, StringComparison.Ordinal)
               || 1 - (double)EditDistance(x, y) / longer.Length >= MinSimilarity;
    }

    private static string LinkKey(string link) => link.Split('#')[0].TrimEnd('/');

    private static string Normalize(string? text)
    {
        var result = new StringBuilder();
        foreach (var c in (text ?? "").Normalize(NormalizationForm.FormD))
        {
            if (char.IsLetterOrDigit(c)) result.Append(char.ToLowerInvariant(c));
        }

        return result.ToString();
    }

    /// <summary>Levenshtein distance.</summary>
    private static int EditDistance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var substitution = diagonal + (a[i - 1] == b[j - 1] ? 0 : 1);
                diagonal = row[j];
                row[j] = Math.Min(substitution, Math.Min(row[j], row[j - 1]) + 1);
            }
        }

        return row[b.Length];
    }
}
