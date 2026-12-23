using System.Text;
using System.Text.RegularExpressions;

namespace Antiphon.Agents.Pty;

/// <summary>
/// Separates the Claude TUI's CONSTANTLY-ANIMATING chrome from its actual content.
///
/// This is what makes "has the screen settled?" a usable signal. Two things defeat naive
/// approaches against current builds:
///
///  * the pty never goes quiet — the status line animates continuously (spinner glyph, a randomly
///    chosen gerund, an elapsed counter, a live token count), so a quiet-window detector waits out
///    its whole budget on a turn that finished minutes ago;
///  * two consecutive raw snapshots are never equal for the same reason, so comparing snapshots
///    directly can never report stability either.
///
/// Strip the animated parts and both problems go away: what remains changes only when the model
/// actually writes something.
/// </summary>
public static partial class ClaudeScreen
{
    /// <summary>
    /// The screen with every animating element removed. Two calls a second apart return the same
    /// string when the model is idle, and differ when it is producing output.
    /// </summary>
    public static string Stable(string screen)
    {
        if (string.IsNullOrEmpty(screen))
            return string.Empty;

        var builder = new StringBuilder(screen.Length);
        foreach (var raw in screen.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = StripLine(raw);
            if (line.Length == 0)
                continue;
            builder.Append(line).Append('\n');
        }
        return builder.ToString();
    }

    /// <summary>True when both snapshots have the same non-animating content.</summary>
    public static bool IsSettled(string before, string after) =>
        string.Equals(Stable(before), Stable(after), StringComparison.Ordinal);

    /// <summary>
    /// True while the model is visibly working. The interrupt hint is the only reliable marker:
    /// an elapsed counter also appears on COMPLETED tool annotations ("Listing 1 directory… (21s)")
    /// which never leave the screen, so keying on it makes a turn look like it runs forever.
    /// </summary>
    public static bool IsWorking(string screen) =>
        CompactStatusRows(screen).Any(row => row.Contains("esctointerrupt", StringComparison.Ordinal));

    /// <summary>True when the composer is present and accepting input.</summary>
    public static bool ComposerIsLive(string screen) =>
        CompactStatusRows(screen).Any(row => row.Contains("forshortcuts", StringComparison.Ordinal)
            || row.Contains("bypasspermissionson", StringComparison.Ordinal));

    private static bool IsWorkingFooter(string row) =>
        row.Trim().Replace('\u00a0', ' ') == "⏸ manual mode on · esc to interrupt · ← for agents";

    // The dialog guard can use a spinner row even when the box is unreadable.
    // Keep row boundaries so a damaged footer cannot supply a spinner or a live hint.
    private static IEnumerable<string> CompactStatusRows(string screen)
    {
        foreach (var row in screen.ReplaceLineEndings("\n").Split('\n'))
        {
            var compact = Compact(row);
            var manualMode = row.Contains('⏸')
                || compact.Contains("manualmode", StringComparison.Ordinal)
                || compact.Contains("esctointerruptforagents", StringComparison.Ordinal);
            if (!manualMode || IsWorkingFooter(row))
                yield return compact;
        }
    }

    /// <summary>
    /// CARD-0650 S4 repair 3. The text inside Claude's bottom composer, when the screen shows one
    /// that can be read: the rows between the last two horizontal rules (or the last rounded box),
    /// the first of them carrying the prompt glyph, with at most a few hint rows under the lower
    /// rule. The glyph, box sides and surrounding blanks are removed. False when no such region is
    /// on screen (a mid-redraw frame, a menu open under the composer, a composer taller than the
    /// screen); the caller then has no composer evidence and must not treat the composer as empty.
    /// <para>Repair 4 (review 8adb4cd6): the box must be the live one at the bottom of the screen.
    /// Every non-blank row under it is Claude's hint bar (at least one, all recognised), so an older
    /// frame in a scrolled view, a dialog, or a ghost frame with the body's tail under it is not read;
    /// and both rules are the same width, so a partial ghost border does not pair with a real one.</para>
    /// <para>Repair 5 (review 97ea55ef): one read is a single frame. A stale ghost box at the bottom
    /// can read as present and empty while the body is still in the live composer, so a caller that
    /// treats "empty" as proof needs a second snapshot, settled, that reads empty too.</para>
    /// </summary>
    public static bool TryReadComposer(string screen, out string content)
    {
        content = string.Empty;
        if (string.IsNullOrEmpty(screen))
            return false;

        var rows = screen.TrimEnd().ReplaceLineEndings("\n").Split('\n');
        var bottom = LastRuleRow(rows, rows.Length - 1);
        if (bottom < 0)
            return false;
        var below = 0;
        for (var r = bottom + 1; r < rows.Length; r++)
        {
            var row = rows[r];
            // The 2.1.280 Working footer replaces the entire hint bar. A mixed row can
            // contain a legacy hint (e.g. "1. Yes, keep plan mode on") during a redraw.
            if (row.Contains('⏸'))
            {
                if (r != bottom + 1 || r != rows.Length - 1 || !IsWorkingFooter(row))
                    return false;
                below++;
                continue;
            }
            if (string.IsNullOrWhiteSpace(row))
                continue;
            if (!IsComposerHintRow(rows[r]))
                return false;
            below++;
        }
        if (below == 0 || below > MaxHintRowsBelowComposer)
            return false;
        var top = LastRuleRow(rows, bottom - 1);
        if (top < 0 || bottom - top < 2)
            return false;

        var upper = rows[top].Trim();
        var lower = rows[bottom].Trim();
        var left = rows[top].IndexOf(upper[0]);
        if (lower.Length != upper.Length || rows[bottom].IndexOf(lower[0]) != left)
            return false;

        var rounded = upper is ['╭', .., '╮'] && lower is ['╰', .., '╯'];
        if (!rounded && (upper is not ['─', .., '─'] || lower is not ['─', .., '─']))
            return false;

        var lines = new List<string>(bottom - top - 1);
        for (var r = top + 1; r < bottom; r++)
        {
            var text = rows[r].Trim();
            if (rounded)
            {
                // TerminalScreen trims blank cells. A draft bar can be the last visible
                // character when the right edge is missing, even on a continuation row.
                if (text.Length != upper.Length || text is not ['│', .., '│'] || rows[r].IndexOf('│') != left)
                    return false;
                text = text[1..^1].Trim();
            }
            if (r == top + 1)
            {
                if (text.Length == 0 || text[0] is not ('❯' or '>'))
                    return false;
                text = text[1..].Trim();
            }
            lines.Add(text);
        }
        content = string.Join('\n', lines).Trim();
        return true;
    }

    /// <summary>
    /// True when <see cref="TryReadComposer"/>'s content holds no input: blank, or only Claude's
    /// idle suggestion (<c>Try "how do I log an error?"</c>).
    /// </summary>
    public static bool ComposerContentIsEmpty(string content)
    {
        var text = content.Trim();
        return text.Length == 0
            || (!text.Contains('\n')
                && text.StartsWith("Try \"", StringComparison.Ordinal)
                && text.EndsWith('"'));
    }

    /// <summary>The hint bar, and at most a usage banner and an effort row, sit under the composer.</summary>
    private const int MaxHintRowsBelowComposer = 3;

    /// <summary>
    /// A row of the hint bar under Claude's composer: the permission-mode line, the shortcuts hint,
    /// the auto-compact meter, the effort row or the usage banner. Anything else under the lower rule
    /// (conversation, a dialog option, a wrapped remainder, the body's own tail) is not.
    /// </summary>
    private static bool IsComposerHintRow(string row)
    {
        var compact = Compact(row);
        // A partial redraw can also leave the Working text without its pause glyph.
        if (compact.Contains("manualmode", StringComparison.Ordinal)
            || compact.Contains("esctointerrupt", StringComparison.Ordinal))
            return false;
        return compact.Contains("forshortcuts", StringComparison.Ordinal)
            || compact.Contains("bypasspermissionson", StringComparison.Ordinal)
            || compact.Contains("accepteditson", StringComparison.Ordinal)
            || compact.Contains("planmodeon", StringComparison.Ordinal)
            || compact.Contains("shifttabtocycle", StringComparison.Ordinal)
            || compact.Contains("autocompact", StringComparison.Ordinal)
            || compact.Contains("usagelimit", StringComparison.Ordinal)
            || (compact.Contains("effort", StringComparison.Ordinal)
                && (compact.Contains("low", StringComparison.Ordinal)
                    || compact.Contains("medium", StringComparison.Ordinal)
                    || compact.Contains("high", StringComparison.Ordinal)
                    || compact.Contains("max", StringComparison.Ordinal)));
    }

    private static int LastRuleRow(string[] rows, int from)
    {
        for (var r = from; r >= 0; r--)
        {
            if (IsRuleRow(rows[r]))
                return r;
        }
        return -1;
    }

    /// <summary>
    /// A full rule ("────"), a labelled one ("──── task-f418105f ─"), or a rounded box edge
    /// ("╭────╮", "╰────╯"): mostly '─', starting and ending on rule characters.
    /// </summary>
    private static bool IsRuleRow(string row)
    {
        var t = row.Trim();
        if (t.Length < 10 || t[0] is not ('─' or '╭' or '╰') || t[^1] is not ('─' or '╮' or '╯'))
            return false;
        var dashes = t.Count(c => c == '─');
        return dashes * 2 >= t.Length;
    }

    private static string StripLine(string raw)
    {
        var line = raw.TrimEnd();
        if (line.Trim().Length == 0)
            return string.Empty;

        // The status/spinner row: a spinner glyph, a randomly chosen gerund, and a live counter.
        // Nothing on it is content, and every part of it changes between frames.
        if (SpinnerLineRegex().IsMatch(line))
            return string.Empty;

        // Elapsed/token counters that ride ALONGSIDE real content — "(4s · ↓ 126 tokens)" appended
        // to a tool annotation. Drop the counter, keep the annotation.
        line = CounterRegex().Replace(line, string.Empty);

        // Hint bars and footers that toggle between variants as modes change.
        var compact = Compact(line);
        if (compact.Contains("esctointerrupt", StringComparison.Ordinal)
            || compact.Contains("forshortcuts", StringComparison.Ordinal)
            || compact.Contains("ctrlgtoedit", StringComparison.Ordinal)
            || compact.Contains("shifttabtocycle", StringComparison.Ordinal)
            || compact.Contains("effort", StringComparison.Ordinal) && compact.Contains("xhigh", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        // Box drawing carries no content and reflows as panels resize.
        var trimmed = line.Trim(' ', '─', '│', '╭', '╮', '╰', '╯', '━', '═');
        return trimmed.Length == 0 ? string.Empty : trimmed;
    }

    private static string Compact(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if (char.IsLetterOrDigit(c))
                builder.Append(char.ToLowerInvariant(c));
        }
        return builder.ToString();
    }

    /// <summary>
    /// A spinner row: an animation glyph, then a word ending in the ellipsis Claude uses for its
    /// working verbs ("Inferring…", "Scurrying…", "Cultivating…" — the verb is chosen at random per
    /// frame, so matching the WORD is hopeless; match the shape).
    /// </summary>
    [GeneratedRegex(@"^\s*[✻✽✢✳✶✷·●○◐◓◑◒*∗⁕⏵▪]+\s*\S*…", RegexOptions.Compiled)]
    private static partial Regex SpinnerLineRegex();

    /// <summary>"(4s · ↓ 126 tokens)", "(21s)", "(1m 4s · ↑ 12 tokens)".</summary>
    [GeneratedRegex(@"\(\s*\d+[a-z]?\s*[a-z]*\s*(?:[·|].*?)?\)", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex CounterRegex();
}
