using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Relay.Core.Policy;

/// <summary>
/// Matches sender addresses against patterns such as <c>*@klant.nl</c>, <c>scanner@klant.nl</c>,
/// <c>*@*.klant.nl</c> or <c>*</c>. Matching is case-insensitive; '*' matches any sequence, '?' one character.
/// </summary>
public static class SenderPatterns
{
    private static readonly ConcurrentDictionary<string, Regex> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>An empty pattern list means: any sender allowed.</summary>
    public static bool IsAllowed(string? address, IReadOnlyCollection<string>? patterns)
    {
        if (patterns is null || patterns.Count == 0)
        {
            return true;
        }

        address = (address ?? "").Trim();
        foreach (var pattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            if (GetRegex(pattern.Trim()).IsMatch(address))
            {
                return true;
            }
        }

        return false;
    }

    public static bool IsValidPattern(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        pattern = pattern.Trim();
        if (pattern == "*")
        {
            return true;
        }

        var at = pattern.IndexOf('@');
        return at >= 0 && at == pattern.LastIndexOf('@') && at < pattern.Length - 1 && !pattern.Any(char.IsWhiteSpace);
    }

    private static Regex GetRegex(string pattern) =>
        Cache.GetOrAdd(pattern, p =>
        {
            var regex = "^" + Regex.Escape(p).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
            return new Regex(regex, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        });
}
