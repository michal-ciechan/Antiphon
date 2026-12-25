namespace Antiphon.Tests.TestHelpers;

internal static class WorkingDirectoryCaseData
{
    /// <summary>
    /// Review 0d322ed5 round 2: case variants beyond ASCII. Windows spellings fold case with
    /// <c>ToLowerInvariant</c>, so the corpus covers é/É, ü/Ü, Greek (including final sigma),
    /// Turkish dotted and dotless i, ß/ẞ, the Kelvin and Angstrom signs (non-ASCII letters whose
    /// lower case is ASCII or Latin-1) and a supplementary-plane pair. POSIX copies stay exact.
    /// </summary>
    internal static readonly string[] CaseFoldWords =
    [
        "café", "CAFÉ", "Café", "cafe", "CAFE",
        "über", "ÜBER", "Über", "uber",
        "σοφια", "ΣΟΦΙΑ", "Σοφια",
        "οδος", "ΟΔΟΣ", "οδοσ",
        "\u0130zmir", "izmir", "Izmir", "\u0131zmir", "IZMIR",
        "straße", "STRAẞE", "STRASSE", "strasse",
        "\u212Aelvin", "kelvin", "KELVIN",
        "\u212Bngstrom", "ångstrom", "ÅNGSTROM",
        "\U00010400x", "\U00010428x",
        // Review 5de0f5a5 round 4: a caseless supplementary-plane code point stays a literal (two
        // UTF-16 units) in the pattern; U+20001 is a distinct sibling of the same UTF-16 length.
        SupplementaryLiteral + "x", SupplementaryLiteral + "X", SupplementarySibling + "x",
    ];

    /// <summary>U+20000, a caseless CJK Extension B code point outside the BMP.</summary>
    internal const string SupplementaryLiteral = "\U00020000";

    /// <summary>U+20001, the next caseless supplementary code point.</summary>
    internal const string SupplementarySibling = "\U00020001";

    internal static IReadOnlyList<string> CaseFoldCorpus(string u)
    {
        var corpus = new List<string>();
        for (var i = 0; i < CaseFoldWords.Length; i++)
        {
            var word = CaseFoldWords[i];
            corpus.Add(i % 2 == 0 ? $@"C:\fold-{u}\{word}" : $"c:/FOLD-{u}/{word}/");
            corpus.Add($"/srv/fold-{u}/{word}");
        }

        return corpus;
    }
}
