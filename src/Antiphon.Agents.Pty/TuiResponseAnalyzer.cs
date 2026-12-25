using System.Text;
using System.Text.RegularExpressions;

namespace Antiphon.Agents.Pty;

/// <summary>
/// Extracts the reply text from a raw TUI snapshot (the prompt echo and chrome stripped) and says whether
/// it asks a question. Shared by the Codex, Grok and OpenCode runner adapters; formerly CodexResponseAnalyzer.
/// </summary>
public static class TuiResponseAnalyzer
{
    private static readonly Regex BlankLineRun =
        new(@"\n{3,}", RegexOptions.Compiled);

    public static bool IsAskingQuestion(
        string? rawSnapshot, string? prompt = null, bool preserveCursorWordBoundaries = false) =>
        ExtractResponse(rawSnapshot, prompt, preserveCursorWordBoundaries).Contains('?');

    // Grok and OpenCode also use this analyzer. Cursor separation belongs only to
    // Codex raw-output callers, which explicitly opt in.
    public static string ExtractResponse(
        string? rawSnapshot, string? prompt = null, bool preserveCursorWordBoundaries = false)
    {
        var clean = preserveCursorWordBoundaries
            ? CodexOutputText.Clean(rawSnapshot)
            : AnsiStripper.Clean(rawSnapshot) ?? string.Empty;
        clean = clean.Replace("\r\n", "\n").Replace('\r', '\n');

        if (!string.IsNullOrWhiteSpace(prompt))
        {
            var echoEnd = -1;
            if (preserveCursorWordBoundaries)
            {
                // Prefer the plain echo: cursor separation can create an earlier match
                // before the literal echo, leaving that later echo in the response.
                var plain = (AnsiStripper.Clean(rawSnapshot) ?? string.Empty)
                    .Replace("\r\n", "\n").Replace('\r', '\n');
                echoEnd = FindPromptEchoEnd(plain, prompt);
                if (echoEnd >= 0)
                    clean = plain;
            }
            if (echoEnd < 0)
                echoEnd = FindPromptEchoEnd(clean, prompt);
            if (echoEnd >= 0)
                clean = clean[echoEnd..];
        }

        clean = BlankLineRun.Replace(clean, "\n\n");
        return clean.Trim();
    }

    /// <summary>
    /// Offset just past the echoed prompt, or -1 when no echo is present.
    /// <para>
    /// The terminal hard-wraps the echo at the window width, so a prompt whose echo crosses
    /// the right margin is NOT literally present in the snapshot — a newline sits inside it.
    /// Matching literally only, the echo survived into the response, which both leaked the
    /// user's own prompt into <c>ResponseText</c> and reported any '?' the prompt contained as
    /// the agent asking a question (which parks a channel-bound session waiting on a human).
    /// </para>
    /// <para>
    /// Wrapping is a function of the echo's column offset, so ordinary long prompts trip this
    /// in production. <c>CodexAdapterLocalShellTests</c> only saw it when cmd's prompt prefix —
    /// the cwd — pushed the echo past the margin, so it presented as depending on where the
    /// repo was checked out: green from C:\src\Antiphon, red from a deep worktree path.
    /// </para>
    /// </summary>
    private static int FindPromptEchoEnd(string clean, string prompt)
    {
        var normalized = prompt.Replace("\r\n", "\n").Replace('\r', '\n');

        var literal = clean.IndexOf(normalized, StringComparison.Ordinal);
        if (literal >= 0)
            return literal + normalized.Length;

        // Project the snapshot onto its newline-free form, remembering where each kept
        // character came from, so a match can be mapped back to an offset in the original.
        // Only newlines are dropped: ConPTY wraps by inserting a break at the margin and
        // does not pad or re-flow, so every other character of the echo survives verbatim.
        var flat = new StringBuilder(clean.Length);
        var origin = new int[clean.Length];
        for (var i = 0; i < clean.Length; i++)
        {
            if (clean[i] == '\n') continue;
            origin[flat.Length] = i;
            flat.Append(clean[i]);
        }

        var flatPrompt = normalized.Replace("\n", "");
        if (flatPrompt.Length == 0)
            return -1;

        var match = flat.ToString().IndexOf(flatPrompt, StringComparison.Ordinal);
        if (match < 0)
            return -1;

        return origin[match + flatPrompt.Length - 1] + 1;
    }
}
