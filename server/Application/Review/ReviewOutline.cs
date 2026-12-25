using System.Globalization;
using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #327: an outline of an added file for a reviewer pack that cannot hold it whole: the added lines with their line numbers at the
/// head, and which of them declare a type or a member (or a Markdown heading). Heuristic and language-neutral: declarations keywords
/// (<c>class</c>, <c>interface</c>, <c>record</c>, <c>enum</c>, <c>def</c>, <c>func</c>, <c>fn</c>, <c>function</c>, ...) and C-family members
/// with an access or storage modifier; statements (<c>return</c>, <c>if</c>, calls) are not declarations.
/// </summary>
public static partial class ReviewOutline
{
    /// <summary>The added lines of a diff section (each <c>+</c> line, not the <c>+++</c> header), with their line numbers at the head.</summary>
    public static IReadOnlyList<(int Line, string Text)> AddedLines(string section)
    {
        var lines = new List<(int, string)>();
        var next = 0;
        foreach (var raw in section.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                next = HunkStart().Match(line) is { Success: true } m ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 1;
                continue;
            }

            if (next == 0 || line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal))
                continue;
            if (line.StartsWith('+'))
                lines.Add((next++, line[1..].TrimEnd()));
            else if (line.StartsWith(' '))
                next++;
        }

        return lines;
    }

    /// <summary>Whether <paramref name="line"/> (an added line of <paramref name="path"/>) declares a type or a member, or is a Markdown heading.</summary>
    public static bool IsSignature(string path, string line)
    {
        var text = line.Trim();
        if (text.Length == 0)
            return false;
        if (path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase))
            return text.StartsWith('#');
        if (text.StartsWith("//", StringComparison.Ordinal) || text.StartsWith("/*", StringComparison.Ordinal) || text.StartsWith('*')
            || text.StartsWith('#') || text.StartsWith("--", StringComparison.Ordinal) || text.StartsWith("<!--", StringComparison.Ordinal))
            return false;
        return Declaration().IsMatch(text) || Member().IsMatch(text);
    }

    [GeneratedRegex(@"^@@ -\d+(?:,\d+)? \+(\d+)")]
    private static partial Regex HunkStart();

    // A declaration keyword after optional attributes and modifiers: class Foo, public sealed record Bar, export function baz, def qux, pub fn x.
    [GeneratedRegex(@"^(?:\[[^\]]*\]\s*)*(?:(?:public|private|protected|internal|static|sealed|abstract|partial|virtual|override|async|readonly|export|default|extern|unsafe|final|open|data|inline|suspend|declare|required|file|pub(?:\([^)]*\))?)\s+)*(?:class|interface|record|struct|enum|namespace|module|trait|impl|object|type|function\*?|def|func|fn|fun|delegate|event)\b")]
    private static partial Regex Declaration();

    // A C-family member with at least one modifier, a type and a name, then a parameter list, a body, an initialiser or an end:
    // public Task RunAsync(...), private readonly int count;, export const handler = ..., internal static string Name => ...
    [GeneratedRegex(@"^(?:\[[^\]]*\]\s*)*(?:(?:public|private|protected|internal|static|sealed|abstract|virtual|override|async|readonly|extern|unsafe|final|required|partial|const|export)\s+)+(?:[\w<>\[\],.?:*&]+\s+)*?[\w.]+\s*(?:[(<{=;]|=>)")]
    private static partial Regex Member();
}
