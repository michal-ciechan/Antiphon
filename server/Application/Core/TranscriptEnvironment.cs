using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Services;

/// <summary>Mask credential assignments without reformatting the surrounding prompt or tool input.</summary>
internal static partial class TranscriptEnvironment
{
    internal const string CutMarker = "…[truncated]";

    private const string Name = @"(?:[a-z0-9_]+_(?:token|secret|password|credentials?)|(?:[a-z0-9_]+_)?(?:api|private|access)_key|x-antiphon-task-token)";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"\A" + Name + @"\z", Options)]
    private static partial Regex SecretName();

    internal static bool IsSecretName(string name) => SecretName().IsMatch(name);

    // Shell assignments, JSON fields (also in clipped output) and PowerShell's Name/Value table.
    // A quoted JSON key must introduce a string. Keep opening quotes and leave closing quotes
    // in place. Shell references and the review brief's printf placeholder carry no value.
    [GeneratedRegex("""((?:\b|(?<=\\n))""" + Name + """
        (?: \\?" \s* : \s* (?=\\?") | '? [ \t]* [=:] [ \t]* | [ \t]{2,} | \t ))
        (?:
            (?<quote>") (?: [^"\\\r\n] | \\. )+
          | (?<quote>') [^'\r\n]+
          | (?<quote>\\") (?: [^"\\\r\n] | \\[^"] )+
          | (?! \$[a-z_{] | %s\\n ) [^\s"'\\;,}\]]+
        )
        """, Options | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Assignment();

    [return: NotNullIfNotNull(nameof(text))]
    internal static string? Mask(string? text)
    {
        if (text is null || (!text.Contains('_') && !text.Contains("X-Antiphon-", StringComparison.OrdinalIgnoreCase)))
            return text;

        const string replacement = "$1$2***";
        return text.EndsWith(CutMarker, StringComparison.Ordinal)
            ? Assignment().Replace(text[..^CutMarker.Length], replacement) + CutMarker
            : Assignment().Replace(text, replacement);
    }
}
