using System.Text.RegularExpressions;

namespace Antiphon.Agents.Pty;

// Herdr/Codex extraction slice 13: these two Codex screen helpers stay in Antiphon.Agents.Pty, moved verbatim
// out of CodexDetectors.cs, because shared code here uses them (SubmitEvidence reads CodexWorkingIndicator,
// TuiResponseAnalyzer reads CodexOutputText). The other Codex detectors build in Antiphon.Agents.Pty.Codex.

/// <summary>
/// The Codex TUI's turn-in-progress indicator — the only positive screen signal a live turn
/// produces, and the gate the screen fallback now hangs on (CARD-0108 S2).
///
/// <para><b>MEASURED 2026-08-20, codex-cli 0.147.0, modern ConPTY:</b> while a turn runs the TUI
/// repaints a line of the form <c>• Working (12s • esc to interrupt)</c> at roughly 1 Hz (the
/// bullet alternates •/◦ and the elapsed count climbs), and the line LEAVES the screen the moment
/// the turn completes. Codex renders no "Worked for Ns" done-line the way Grok does — a completed
/// turn's screen carries the answer and a fresh composer, nothing else — so the indicator's
/// disappearance is the whole screen signal. The OSC-0 title also carries a braille spinner while
/// busy, but it spins during MCP startup with no turn running: that is "busy", not "turn running",
/// and it is deliberately not used here.</para>
///
/// <para>Both halves of the line are matched, on one row, because either alone is text a model
/// could plausibly emit into its own answer.</para>
/// </summary>
public static class CodexWorkingIndicator
{
    public const string Prefix = "Working (";
    public const string Suffix = "esc to interrupt)";

    public static bool IsVisible(string? renderedScreen)
    {
        if (string.IsNullOrEmpty(renderedScreen))
            return false;

        foreach (var line in renderedScreen.Split('\n'))
        {
            var open = line.IndexOf(Prefix, StringComparison.Ordinal);
            if (open >= 0 && line.IndexOf(Suffix, open + Prefix.Length, StringComparison.Ordinal) >= 0)
                return true;
        }

        return false;
    }
}

/// <summary>
/// Preserves word boundaries in Codex raw-text consumers when CUP/CUF moves separate words.
/// This is not terminal repaint reconstruction; rendered frames and transcript replies keep
/// their existing authority. Other ANSI controls retain the shared stripper's behavior.
/// </summary>
public static class CodexOutputText
{
    private static readonly Regex CursorWordSeparator =
        new(@"\x1b\[[0-9;]*[HC]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string Clean(string? raw) =>
        AnsiStripper.Clean(CursorWordSeparator.Replace(raw ?? string.Empty, " ")) ?? string.Empty;
}
