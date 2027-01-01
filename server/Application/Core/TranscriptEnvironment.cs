using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Services;

/// <summary>Mask credential assignments without reformatting the surrounding prompt or tool input.</summary>
internal static partial class TranscriptEnvironment
{
    private const string Name = @"(?:[a-z0-9_]+_(?:token|secret|password|credentials?)|(?:[a-z0-9_]+_)?(?:api|private|access)_key|x-antiphon-task-token)";
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    [GeneratedRegex(@"\A" + Name + @"\z", Options)]
    private static partial Regex SecretName();

    internal static bool IsSecretName(string name) => SecretName().IsMatch(name);

    // Shell assignments, JSON fields (also in clipped output) and PowerShell's Name/Value table.
    // Keep opening quotes and leave closing quotes in place. A shell reference is not a value.
    [GeneratedRegex("""((?:\b|(?<=\\n))""" + Name + """
        (?: (?:\\?["'])? [ \t]* [=:] [ \t]* | [ \t]{2,} | \t ))
        (?:
            (?<quote>") (?: [^"\\\r\n] | \\. )+
          | (?<quote>') [^'\r\n]+
          | (?<quote>\\") (?: [^"\\\r\n] | \\[^"] )+
          | (?! \$[a-z_{] | %s\\n ) [^\s"'\\;,}\]…]+
        )
        """, Options | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex Assignment();

    [return: NotNullIfNotNull(nameof(text))]
    internal static string? Mask(string? text) =>
        text is null || (!text.Contains('_') && !text.Contains("X-Antiphon-", StringComparison.OrdinalIgnoreCase))
            ? text : Assignment().Replace(text, "$1$2***");
}
