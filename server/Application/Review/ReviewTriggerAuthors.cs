namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #272: the PR author filters on trigger rules (<c>skipAuthors</c>, <c>onlyAuthors</c>). A pattern is a login in which
/// <c>*</c> stands for any run of characters and <c>?</c> for one character; everything else is literal, so <c>dependabot[bot]</c>
/// and <c>*[bot]</c> work as written. Matching ignores case and covers the whole login.
/// </summary>
public static class ReviewTriggerAuthors
{
    internal const int MaxPatterns = 100;

    public static bool IsValid(IReadOnlyList<string>? patterns) => patterns is null
        || patterns.Count <= MaxPatterns && patterns.Distinct(StringComparer.OrdinalIgnoreCase).Count() == patterns.Count
            && patterns.All(pattern => !string.IsNullOrEmpty(pattern) && pattern.Length <= 100
                && pattern.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' or '[' or ']' or '*' or '?'));

    /// <summary>The first pattern that matches <paramref name="login"/>, or null.</summary>
    public static string? FirstMatch(string login, IReadOnlyList<string>? patterns) =>
        patterns?.FirstOrDefault(pattern => Matches(login, pattern));

    // Greedy wildcard match that returns to the last star on a mismatch: no regex, linear for one star, never exponential.
    public static bool Matches(string login, string pattern)
    {
        int l = 0, p = 0, star = -1, mark = 0;
        while (l < login.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = l;
            }
            else if (p < pattern.Length && (pattern[p] == '?' || char.ToLowerInvariant(pattern[p]) == char.ToLowerInvariant(login[l])))
            {
                l++;
                p++;
            }
            else if (star >= 0)
            {
                p = star + 1;
                l = ++mark;
            }
            else
            {
                return false;
            }
        }
        while (p < pattern.Length && pattern[p] == '*')
            p++;
        return p == pattern.Length;
    }
}
