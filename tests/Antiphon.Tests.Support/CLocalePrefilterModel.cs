using Antiphon.Server.Application.Services;

namespace Antiphon.Tests.Application;

/// <summary>
/// In-process model of the SQL prefilter as PostgreSQL evaluates it:
/// <c>lower(rtrim(replace(stored, '\', '/'), '/') COLLATE "C") LIKE pattern ESCAPE '!'</c>. Under the
/// C collation <c>lower</c> folds only A-Z and <c>_</c> matches exactly one code point. It covers the
/// patterns <see cref="WorkingDirectoryIdentity.CandidatePattern"/> emits (literals, <c>_</c> and
/// <c>!</c> escapes, never a <c>%</c> wildcard). The SQL also carries the untrimmed prefix guard
/// <c>LIKE pattern || %</c>, which this trimmed match implies, so the model leaves it out; the
/// PostgreSQL witnesses assert that the database returns exactly the rows this model admits, which
/// is also the evidence that the guard drops nothing.
/// </summary>
internal static class CLocalePrefilterModel
{
    public static bool Admits(string stored, string pattern)
    {
        var text = stored.Replace('\\', '/').TrimEnd('/').EnumerateRunes()
            .Select(rune => rune.Value is >= 'A' and <= 'Z' ? rune.Value + 32 : rune.Value)
            .ToArray();
        // Review 5de0f5a5 round 4: walk the pattern by Unicode scalar value, as PostgreSQL does in a
        // UTF-8 database, so a supplementary-plane literal (two UTF-16 units) is one token.
        var tokens = pattern.EnumerateRunes().Select(rune => rune.Value).ToArray();
        var position = 0;
        for (var index = 0; index < tokens.Length; index++)
        {
            if (position >= text.Length)
                return false;
            var token = tokens[index];
            if (token == '%')
                throw new InvalidOperationException("the model covers no % wildcard");
            if (token == '_')
            {
                position++;
                continue;
            }

            if (token == WorkingDirectoryIdentity.CandidatePatternEscape[0])
                token = tokens[++index];
            if (text[position] != token)
                return false;
            position++;
        }

        return position == text.Length;
    }
}
