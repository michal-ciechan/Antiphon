using System.Text;

namespace Antiphon.Agents.Pty;

/// <summary>
/// CARD-0514 D-4: conservative recognizer for Claude Code's <c>/remote-control</c> management
/// menu. Actionable presence requires a coherent ordered block on the current rendered grid:
/// heading, Disconnect, Show QR, Continue, Esc footer. A partial remnant is never Esc authority
/// and never a clear composer. Match rendered grids, not append-only ANSI history.
/// <para>Two footers are accepted (case-insensitive): the original <c>Enter to select · Esc to
/// continue</c> and the Claude Code 2.1.346 footer <c>↑/↓ to navigate · enter to select · esc to
/// close</c>. Both mean the same thing for this menu: Esc closes it, and the default-selected row
/// is <c>Continue</c>, which also just closes it. Missing the new footer wedged the orchestrator on
/// 2026-12-14 (queued input stalled behind an unrecognised menu).</para>
/// </summary>
public static class ClaudeRemoteControlMenu
{
    public static bool AllowsDismiss(string screen)
    {
        if (screen.Length > 65_536 || screen.Count(c => c == '\n') >= 512) return false;
        var lines = NormalizeLines(screen);
        if (lines.Count == 0 || !EndsWithFooter(lines[^1])) return false;
        var heading = screen.LastIndexOf(HeadingLiteral, StringComparison.Ordinal);
        if (heading < 0) return false;
        var current = screen[heading..];
        return IsPresent(current)
            && ClaudeBlockingPromptDetector.Detect(string.Join('\n', NormalizeLines(current).SkipLast(1))) is null;
    }
    public const string HeadingLiteral = "Remote Control";
    public const string DisconnectLiteral = "Disconnect this session";
    public const string ShowQrLiteral = "Show QR code";
    public const string ContinueLiteral = "Continue";

    /// <summary>The 2.1.346 pre-connection status line under the heading (no Show QR row yet).</summary>
    public const string ConnectingLiteral = "/rc connecting";
    /// <summary>The original footer token (CLI up to 2.1.34x).</summary>
    public const string FooterLiteral = "Esc to continue";

    /// <summary>The Claude Code 2.1.346 footer token: <c>↑/↓ to navigate · enter to select · esc to close</c>.</summary>
    public const string CloseFooterLiteral = "esc to close";

    /// <summary>Every footer token this menu is known to paint; matched case-insensitively.</summary>
    public static readonly IReadOnlyList<string> FooterLiterals = [FooterLiteral, CloseFooterLiteral];

    /// <summary>True when the normalized line carries one of the menu's footer tokens.</summary>
    public static bool IsFooterLine(string line)
    {
        foreach (var footer in FooterLiterals)
        {
            if (line.Contains(footer, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool EndsWithFooter(string line)
    {
        foreach (var footer in FooterLiterals)
        {
            if (line.EndsWith(footer, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public readonly record struct Classification(bool IsPresent, bool HasRemnant)
    {
        public bool IsClear => !IsPresent && !HasRemnant;
    }

    public static bool IsPresent(string? renderedScreen) => Classify(renderedScreen).IsPresent;

    public static bool HasRemnant(string? renderedScreen) => Classify(renderedScreen).HasRemnant;

    public static bool IsClear(string? renderedScreen) => Classify(renderedScreen).IsClear;

    public static Classification Classify(string? renderedScreen)
    {
        if (string.IsNullOrEmpty(renderedScreen))
            return default;

        var lines = NormalizeLines(renderedScreen);
        if (lines.Count == 0)
            return default;

        var heading = IndexOfLine(lines, static line => LineEquals(line, HeadingLiteral), 0);
        var disconnect = heading >= 0
            ? IndexOfContains(lines, DisconnectLiteral, heading + 1)
            : -1;
        var showQr = disconnect >= 0
            ? IndexOfContains(lines, ShowQrLiteral, disconnect + 1)
            : -1;
        // 2.1.346 paints the menu before the bridge connects: a "/rc connecting…" status line
        // under the heading and no Show QR row yet. Only that exact status line, between the
        // heading and Disconnect, lets the block stand without the Show QR row.
        if (showQr < 0 && disconnect >= 0 && HasConnectingStatus(lines, heading + 1, disconnect))
            showQr = disconnect;
        var cont = showQr >= 0
            ? IndexOfContinueRow(lines, showQr + 1)
            : -1;
        var footer = cont >= 0
            ? IndexOfLine(lines, IsFooterLine, cont + 1)
            : -1;

        if (heading >= 0 && disconnect >= 0 && showQr >= 0 && cont >= 0 && footer >= 0)
            return new Classification(IsPresent: true, HasRemnant: false);

        var anyToken = ContainsAnyMenuToken(lines);
        return anyToken
            ? new Classification(IsPresent: false, HasRemnant: true)
            : default;
    }

    internal static IReadOnlyList<string> NormalizeLines(string renderedScreen)
    {
        var result = new List<string>();
        foreach (var raw in renderedScreen.Split(["\r\n", "\n", "\r"], StringSplitOptions.None))
        {
            var normalized = NormalizeLine(raw);
            if (normalized.Length == 0)
                continue;
            result.Add(normalized);
        }

        return result;
    }

    private static string NormalizeLine(string raw)
    {
        var builder = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (ch is >= '\u2500' and <= '\u257F' or '\u2500' or '|' or '+' )
                continue;
            if (char.IsControl(ch) && ch is not '\t')
                continue;
            builder.Append(ch);
        }

        var collapsed = builder.ToString().Trim();
        if (collapsed.Length == 0)
            return "";
        builder.Clear();
        var previousSpace = false;
        foreach (var ch in collapsed)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (previousSpace)
                    continue;
                builder.Append(' ');
                previousSpace = true;
                continue;
            }

            previousSpace = false;
            builder.Append(ch);
        }

        var line = builder.ToString().Trim();
        if (line.StartsWith("> ", StringComparison.Ordinal))
            line = line[2..].Trim();
        else if (line.StartsWith('>') && line.Length > 1 && !char.IsLetterOrDigit(line[1]))
            line = line[1..].Trim();
        return line;
    }

    private static bool LineEquals(string line, string expected) =>
        string.Equals(line, expected, StringComparison.Ordinal);

    private static int IndexOfLine(IReadOnlyList<string> lines, Func<string, bool> predicate, int start)
    {
        for (var i = start; i < lines.Count; i++)
        {
            if (predicate(lines[i]))
                return i;
        }

        return -1;
    }

    private static int IndexOfContains(IReadOnlyList<string> lines, string token, int start) =>
        IndexOfLine(lines, line => line.Contains(token, StringComparison.Ordinal), start);

    private static bool HasConnectingStatus(IReadOnlyList<string> lines, int start, int end)
    {
        for (var i = start; i < end && i < lines.Count; i++)
        {
            if (lines[i].StartsWith(ConnectingLiteral, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static int IndexOfContinueRow(IReadOnlyList<string> lines, int start)
    {
        for (var i = start; i < lines.Count; i++)
        {
            var line = lines[i];
            if (IsFooterLine(line))
                continue;
            if (LineEquals(line, ContinueLiteral) || line.StartsWith(ContinueLiteral + " ", StringComparison.Ordinal))
                return i;
        }

        return -1;
    }

    private static bool ContainsAnyMenuToken(IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
        {
            if (LineEquals(line, HeadingLiteral)
                || line.Contains(DisconnectLiteral, StringComparison.Ordinal)
                || line.Contains(ShowQrLiteral, StringComparison.Ordinal)
                // Only the menu-specific old footer marks a remnant on its own. "esc to close" is
                // generic Claude chrome (other pickers paint it), so alone it proves nothing.
                || line.Contains(FooterLiteral, StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}
