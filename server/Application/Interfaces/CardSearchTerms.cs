using System.Globalization;
using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// A <c>/api/cards/search</c> query split into the literal text and the card / tracker-issue
/// references it names. Shared by the WHERE clause and the ranking so both read one parse.
/// </summary>
/// <remarks>
/// Reference forms: <c>183</c> and <c>#183</c> name card 183 AND tracker issue 183;
/// <c>CARD-0183</c>/<c>card 183</c> name only the card; <c>GH-183</c>, <c>gh 183</c>,
/// <c>issue 183</c>, <c>issue #183</c>, <c>github #183</c> name only the issue; a pasted
/// <c>http(s)://</c> URL names the issue with that URL. For any reference form the identifier,
/// external key and URL columns match EXACTLY (183 never finds CARD-1834 or issue #1830); the text
/// columns (alias, title, description, terminal reason, labels, issue author) still match the
/// literal as a substring. Plain text matches every column as a case-insensitive substring.
/// The client mirror is <c>client/src/features/board/cardSearch.ts</c>.
/// </remarks>
public sealed record CardSearchTerms
{
    private static readonly Regex BareNumber = new(@"^#?\s*([0-9]{1,9})$", RegexOptions.CultureInvariant);
    private static readonly Regex CardForm = new(@"^card[-\s]?#?\s*([0-9]{1,9})$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex IssueForm = new(
        @"^(?:gh|github|issue|gh\s+issue|github\s+issue)\s*[-:]?\s*#?\s*([0-9]{1,9})$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex UrlForm = new(@"^https?://\S+$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>The trimmed literal query.</summary>
    public required string Text { get; init; }

    /// <summary>ILIKE pattern for <see cref="Text"/> as a literal substring (escape char <c>\</c>).</summary>
    public string Pattern => "%" + Text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";

    /// <summary>True for reference forms: identifier/key/URL columns are matched exactly, not as substrings.</summary>
    public bool ReferenceOnly { get; init; }

    /// <summary>Lower-cased identifiers matched exactly (<c>card-0183</c>).</summary>
    public string[] Identifiers { get; init; } = [];

    /// <summary>ILIKE pattern for a foreign tracker identifier ending in the number (<c>%-183</c>).</summary>
    public string? IdentifierSuffixPattern { get; init; }

    /// <summary>The tracker issue number a reference form names.</summary>
    public int? IssueNumber { get; init; }

    /// <summary>Lower-cased external keys matched exactly (<c>#183</c>, <c>183</c>).</summary>
    public string[] IssueKeys { get; init; } = [];

    /// <summary>Lower-cased issue URLs matched exactly (with and without trailing slash).</summary>
    public string[] IssueUrls { get; init; } = [];

    /// <summary>ILIKE pattern for a GitHub issue URL with that number (<c>%/issues/183</c>).</summary>
    public string? IssueUrlPattern => IssueNumber is int n ? $"%/issues/{n}" : null;

    /// <summary>ILIKE pattern for a GitHub pull-request URL with that number (<c>%/pull/183</c>).</summary>
    public string? PullUrlPattern => IssueNumber is int n ? $"%/pull/{n}" : null;

    public static CardSearchTerms Parse(string query)
    {
        var text = query.Trim();
        if (UrlForm.IsMatch(text))
        {
            var url = text;
            var cut = url.IndexOfAny(['?', '#']);
            if (cut >= 0) url = url[..cut];
            url = url.TrimEnd('/').ToLowerInvariant();
            return new CardSearchTerms { Text = text, ReferenceOnly = true, IssueUrls = [url, url + "/"] };
        }

        if (Number(BareNumber, text) is int both)
        {
            return new CardSearchTerms
            {
                Text = text, ReferenceOnly = true, Identifiers = [CardIdentifier(both)],
                IdentifierSuffixPattern = "%-" + both.ToString(CultureInfo.InvariantCulture),
                IssueNumber = both, IssueKeys = IssueKeysFor(both),
            };
        }

        if (Number(CardForm, text) is int card)
            return new CardSearchTerms { Text = text, ReferenceOnly = true, Identifiers = [CardIdentifier(card)] };

        if (Number(IssueForm, text) is int issue)
            return new CardSearchTerms { Text = text, ReferenceOnly = true, IssueNumber = issue, IssueKeys = IssueKeysFor(issue) };

        return new CardSearchTerms { Text = text };
    }

    private static int? Number(Regex form, string text)
    {
        var match = form.Match(text);
        return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? n : null;
    }

    private static string CardIdentifier(int n) => "card-" + n.ToString("0000", CultureInfo.InvariantCulture);

    private static string[] IssueKeysFor(int n)
    {
        var digits = n.ToString(CultureInfo.InvariantCulture);
        return ["#" + digits, digits];
    }
}
