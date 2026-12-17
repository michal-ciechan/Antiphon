using System.Text.RegularExpressions;
using Antiphon.Server.Application.Review.Execution;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #318: where the Read first slide opens a hunk. A long hunk at the top of a file (a new file is one hunk from line 1) opened
/// at its usings and namespace; it now opens at the declaration the change is about: the one enclosing the file's most severe kept
/// finding in the hunk, else the first method-like declaration, else the first line past the preamble. The doc comment and attributes
/// right above that declaration stay in view. Short hunks and hunks lower in the file open where they start.
/// </summary>
public static partial class ReviewDeckReadFirst
{
    /// <summary>Hunks shorter than this open where they start.</summary>
    public const int MinFoldedLines = 30;

    // A method, function or constructor: modifiers then a name and "(" (C#, Java, Kotlin), or function/def/func/fun.
    [GeneratedRegex(
        @"^\s*(?:(?:export\s+)?(?:default\s+)?(?:async\s+)?function\s*\*?\s*\w+|(?:async\s+)?def\s+\w+|func\s+|(?:override\s+|suspend\s+|private\s+|internal\s+)*fun\s+\w+|(?:(?:public|private|protected|internal|static|async|override|virtual|sealed|abstract|partial|extern|unsafe|final|synchronized)\s+)+[\w<>\[\],.?\s]*?\b(?!(?:if|for|foreach|while|switch|catch|using|lock|return|new)\b)[A-Za-z_]\w*\s*(?:<[^<>()=;]*>)?\s*\()",
        RegexOptions.CultureInvariant)]
    private static partial Regex Declaration();

    // Lines that only set up the file: usings, imports, package and namespace lines, directives, blank lines and plain comments.
    [GeneratedRegex(
        @"^\s*(?:$|using\s|import\s|from\s+\S+\s+import\s|package\s|namespace\s|#(?:nullable|pragma|region|endregion|if|endif)\b|//|/\*|\*|['""]use strict['""]|(?:const|let|var)\s+\w+\s*=\s*require\()",
        RegexOptions.CultureInvariant)]
    private static partial Regex Preamble();

    // Lines that belong to the declaration below them: doc comments and attributes or annotations.
    [GeneratedRegex(@"^\s*(?:///|/\*\*|\*|\[|@\w)", RegexOptions.CultureInvariant)]
    private static partial Regex Leading();

    /// <summary>The first new-side line to show of <paramref name="hunk"/>, or null to show it all.</summary>
    public static int? StartOf(DeckHunk hunk, IReadOnlyList<FindingCandidate> findings)
    {
        if (hunk.NewStart > 1 || hunk.Lines.Count < MinFoldedLines)
            return null;
        var lines = hunk.Lines.Where(l => l.New is not null).ToList();
        if (lines.Count == 0)
            return null;

        var at = Index(lines, findings.Where(f => f.File == hunk.Path && f.Line >= 1)
            .OrderByDescending(f => f.Severity).ThenBy(f => f.Line).Select(f => (int?)f.Line).FirstOrDefault());
        if (at is { } finding)
        {
            var enclosing = Enumerable.Range(0, finding + 1).Reverse().FirstOrDefault(i => Declaration().IsMatch(lines[i].Text), -1);
            at = enclosing >= 0 ? enclosing : Math.Max(0, finding - 3);
        }
        else
        {
            var declaration = lines.FindIndex(l => Declaration().IsMatch(l.Text));
            var body = lines.FindIndex(l => !Preamble().IsMatch(l.Text));
            at = declaration >= 0 ? declaration : body >= 0 ? body : null;
        }

        if (at is not { } start)
            return null;
        while (start > 0 && Leading().IsMatch(lines[start - 1].Text))
            start--;
        return start == 0 ? null : lines[start].New;
    }

    // The name a declaration line declares: the first identifier (not a keyword) right before a "(", after any generic arguments.
    [GeneratedRegex(@"\b(?!(?:func|function|def|fun|if|for|foreach|while|switch|catch|using|lock|return|new)\b)([A-Za-z_]\w*)\s*(?:<[^<>()=;]*>)?\s*\(",
        RegexOptions.CultureInvariant)]
    private static partial Regex DeclaredName();

    /// <summary>
    /// GitHub #317: the name of the method or function enclosing new-side line <paramref name="line"/> of <paramref name="hunk"/>, read
    /// from the nearest declaration at or above it in the hunk; null when the hunk shows none.
    /// </summary>
    public static string? EnclosingName(DeckHunk hunk, int line)
    {
        var lines = hunk.Lines.Where(l => l.New is not null && l.New <= line).ToList();
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (Declaration().Match(lines[i].Text) is { Success: true } declaration
                && DeclaredName().Match(lines[i].Text, declaration.Index) is { Success: true } name)
                return name.Groups[1].Value;
        }

        return null;
    }

    /// <summary>GitHub #317: whether a line calls <paramref name="name"/> (a declaration of that name is not a call).</summary>
    public static bool Calls(string text, string name) =>
        !Declaration().IsMatch(text)
        && Regex.IsMatch(text, $@"(?<![\w.]){Regex.Escape(name)}\s*(?:<[^<>()=;]*>)?\s*\(|\.{Regex.Escape(name)}\s*(?:<[^<>()=;]*>)?\s*\(", RegexOptions.CultureInvariant);

    private static int? Index(List<DeckLine> lines, int? line)
    {
        if (line is not { } wanted)
            return null;
        var index = lines.FindIndex(l => l.New == wanted);
        return index >= 0 ? index : null;
    }
}
