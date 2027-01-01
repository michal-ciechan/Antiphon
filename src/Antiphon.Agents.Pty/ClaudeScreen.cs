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
        Compact(screen).Contains("esctointerrupt", StringComparison.Ordinal);

    /// <summary>True when the composer is present and accepting input.</summary>
    public static bool ComposerIsLive(string screen)
    {
        var compact = Compact(screen);
        return compact.Contains("forshortcuts", StringComparison.Ordinal)
            || compact.Contains("bypasspermissionson", StringComparison.Ordinal);
    }

    /// <summary>
    /// CARD-0650 S4 repair 3. The text inside Claude's bottom composer, when the screen shows one
    /// that can be read: the rows between the last two horizontal rules (or the last rounded box),
    /// the first of them carrying the prompt glyph, with at most a few hint rows under the lower
    /// rule. The glyph, box sides and surrounding blanks are removed. False when no such region is
    /// on screen (a mid-redraw frame, a choice menu open under the composer, a composer taller than the
    /// screen); the caller then has no composer evidence and must not treat the composer as empty.
    /// A slash-command autocomplete directly under the box is still that composer.
    /// <para>Repair 4 (review 8adb4cd6): the box must be the live one at the bottom of the screen.
    /// Every non-blank row under it is Claude's hint bar (at least one, all recognised) or one
    /// slash-command autocomplete opened by the draft, so an older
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

        var rows = screen.ReplaceLineEndings("\n").Split('\n');
        if (!TryReadBottomChrome(rows, out var bottom, out _))
            return false;
        var top = LastRuleRow(rows, bottom - 1);
        if (top < 0 || bottom - top < 2 || rows[top].Trim().Length != rows[bottom].Trim().Length)
            return false;

        var first = rows[top + 1].Trim().Trim('│').Trim();
        if (first.Length == 0 || first[0] is not ('❯' or '>'))
            return false;

        var lines = new List<string> { first[1..].Trim() };
        for (var r = top + 2; r < bottom; r++)
            lines.Add(rows[r].Trim().Trim('│').Trim());
        content = string.Join('\n', lines).Trim();
        return true;
    }

    /// <summary>
    /// CARD-2742 S1. The live bottom of a Claude screen: the last rule row, and under it only
    /// recognised hint rows (one to four) or one slash autocomplete opened by the draft.
    /// <paramref name="bottom"/> is that rule's row index; <paramref name="suggestions"/> counts the
    /// autocomplete rows.
    /// </summary>
    private static bool TryReadBottomChrome(string[] rows, out int bottom, out int suggestions)
    {
        suggestions = 0;
        bottom = LastRuleRow(rows, rows.Length - 1);
        if (bottom < 0)
            return false;
        if (bottom + 1 < rows.Length && rows[bottom + 1].TrimStart().StartsWith("⚠ ~/.claude/", StringComparison.Ordinal))
            return IsConfigDirectoryFooter(rows, bottom + 1);
        var below = 0;
        var inSuggestion = false;
        var descriptionColumn = -1;
        for (var r = bottom + 1; r < rows.Length; r++)
        {
            if (rows[r].Trim().Length == 0)
                continue;
            if (!inSuggestion && IsComposerHintRow(rows[r]))
            {
                below++;
                continue;
            }
            if (!inSuggestion && IsSlashSuggestionHighlight(rows[r]))
            {
                inSuggestion = true;
                suggestions++;
                var column = SlashDescriptionColumn(rows[r]);
                if (column >= 0)
                    descriptionColumn = column;
                continue;
            }
            if (inSuggestion && IsSlashSuggestionCommand(rows[r]))
            {
                suggestions++;
                var column = SlashDescriptionColumn(rows[r]);
                if (column >= 0)
                    descriptionColumn = column;
                continue;
            }
            if (inSuggestion && IsSlashSuggestionContinuation(rows[r], descriptionColumn))
            {
                suggestions++;
                continue;
            }
            return false;
        }
        if (suggestions > MaxSlashSuggestionRows)
            return false;
        if (below == 0)
        {
            if (suggestions == 0)
                return false;
        }
        else if (below > MaxHintRowsBelowComposer)
            return false;
        return true;
    }

    // Claude 2.1.358 wraps this notice above the permission or paste hint. Match the entire
    // footer as a unit: neither an isolated path nor a partial warning is a hint.
    private static bool IsConfigDirectoryFooter(string[] rows, int first)
    {
        const string notice = "⚠ ~/.claude/CLAUDE.md and ~/.claude/rules no longer load here because "
            + "CLAUDE_CONFIG_DIR is set · to keep using CLAUDE.md, add @~/.claude/CLAUDE.md to ";
        var last = Array.FindLastIndex(rows, row => !string.IsNullOrWhiteSpace(row));
        if (last <= first || last - first >= MaxHintRowsBelowComposer)
            return false;
        var hint = rows[last].TrimStart();
        if (!hint.StartsWith("⏵⏵ bypass permissions on (shift+tab to cycle)", StringComparison.Ordinal)
            && !hint.StartsWith("paste again to expand", StringComparison.Ordinal))
            return false;

        var text = string.Join(" ", rows[first..last].Select(row => row.Trim()));
        return text.StartsWith(notice, StringComparison.Ordinal)
            && ConfigInstructionsPath().IsMatch(text[notice.Length..]);
    }

    [GeneratedRegex(@"^(?:~[\\/]|[A-Za-z]:\\|/)(?:[^\\/\s]+[\\/])*CLAUDE\.md$")]
    private static partial Regex ConfigInstructionsPath();

    /// <summary>
    /// CARD-2742 S1. A draft taller than the screen: Claude's top rule and prompt row have scrolled
    /// off, leaving the draft's indented rows above the live bottom rule and hint bar. True only
    /// when the bottom is exactly <see cref="TryReadComposer"/>'s without a slash autocomplete, no
    /// rule row stands anywhere above it, and at least three non-blank rows sit above it, each
    /// indented by two spaces and none starting with a prompt glyph. <paramref name="tail"/> is the
    /// visible end of the draft, never empty, so it can never grant a re-type. Callers try
    /// <see cref="TryReadComposer"/> first.
    /// </summary>
    public static bool TryReadOverflowedComposer(string screen, out string tail)
    {
        tail = string.Empty;
        if (string.IsNullOrEmpty(screen))
            return false;
        var rows = screen.ReplaceLineEndings("\n").Split('\n');
        if (!TryReadBottomChrome(rows, out var bottom, out var suggestions) || suggestions > 0)
            return false;
        if (LastRuleRow(rows, bottom - 1) >= 0)
            return false;
        var lines = new List<string>();
        for (var r = 0; r < bottom; r++)
        {
            if (rows[r].Trim().Length == 0)
                continue;
            if (!rows[r].StartsWith("  ", StringComparison.Ordinal)
                || rows[r].TrimStart()[0] is '❯' or '>')
                return false;
            lines.Add(rows[r].Trim());
        }
        if (lines.Count < MinOverflowedComposerRows)
            return false;
        tail = string.Join('\n', lines);
        return true;
    }

    /// <summary>Fewer visible draft rows than this is not a composer that overflowed the screen.</summary>
    private const int MinOverflowedComposerRows = 3;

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

    /// <summary>The hint bar, and at most a usage banner, an effort row and a wrapped badge row, sit under the composer.</summary>
    private const int MaxHintRowsBelowComposer = 4;

    /// <summary>A slash autocomplete that replaced the hint bar. Longer than this is conversation, not a palette.</summary>
    private const int MaxSlashSuggestionRows = 12;

    /// <summary>
    /// A row of the hint bar under Claude's composer: the permission-mode line, the shortcuts hint,
    /// the auto-compact meter, the effort row or the usage banner. Anything else under the lower rule
    /// (conversation, a dialog option, a wrapped remainder, the body's own tail) is not.
    /// </summary>
    private static bool IsComposerHintRow(string row)
    {
        var compact = Compact(row);
        return compact.Contains("forshortcuts", StringComparison.Ordinal)
            || compact.Contains("bypasspermissionson", StringComparison.Ordinal)
            || compact.Contains("accepteditson", StringComparison.Ordinal)
            || compact.Contains("planmodeon", StringComparison.Ordinal)
            || compact.Contains("shifttabtocycle", StringComparison.Ordinal)
            || compact.Contains("autocompact", StringComparison.Ordinal)
            || compact.Contains("usagelimit", StringComparison.Ordinal)
            // Claude 2.1.310: "You've used 77% of your weekly limit · resets … · /usage-credits …"
            || (compact.Contains("youveused", StringComparison.Ordinal)
                && compact.Contains("limit", StringComparison.Ordinal))
            // Claude 2.1.310: shown under a "[Pasted text #1 +N lines]" draft.
            || compact.Contains("pasteagaintoexpand", StringComparison.Ordinal)
            || (compact.Contains("effort", StringComparison.Ordinal)
                && (compact.Contains("low", StringComparison.Ordinal)
                    || compact.Contains("medium", StringComparison.Ordinal)
                    || compact.Contains("high", StringComparison.Ordinal)
                    || compact.Contains("max", StringComparison.Ordinal)))
            || IsWrappedHintCommandRow(row);
    }

    /// <summary>The highlighted first row of Claude's slash autocomplete: <c>&gt; /remote-control …</c>.</summary>
    private static bool IsSlashSuggestionHighlight(string row)
    {
        var text = row.TrimStart();
        if (text.Length == 0 || text[0] != '>')
            return false;
        return IsSlashCommandToken(text[1..].TrimStart());
    }

    /// <summary>Another command row in that palette, kept near the left margin so a wrapped <c>/ DROPPED</c> is not one.</summary>
    private static bool IsSlashSuggestionCommand(string row)
    {
        var indent = 0;
        while (indent < row.Length && row[indent] == ' ')
            indent++;
        return indent <= 6 && IsSlashCommandToken(row.TrimStart());
    }

    /// <summary>
    /// The command Enter would select on an open slash palette: the highlighted row's token.
    /// False when the first non-hint row under the composer is not that highlight.
    /// </summary>
    public static bool TryReadHighlightedSlashCommand(string screen, out string command)
    {
        command = string.Empty;
        if (string.IsNullOrEmpty(screen))
            return false;
        var rows = screen.ReplaceLineEndings("\n").Split('\n');
        var bottom = LastRuleRow(rows, rows.Length - 1);
        if (bottom < 0)
            return false;
        for (var r = bottom + 1; r < rows.Length; r++)
        {
            if (rows[r].Trim().Length == 0)
                continue;
            if (IsComposerHintRow(rows[r]))
                continue;
            if (!IsSlashSuggestionHighlight(rows[r]))
                return false;
            return TrySlashCommandToken(rows[r].TrimStart()[1..].TrimStart(), out command);
        }
        return false;
    }

    /// <summary>
    /// A slash palette is not the only thing on this screen. A blocking detector hit, or a
    /// dialog shape the detector does not name (rate limit, login, trust, update, sign-in),
    /// means Enter would be aimed at something other than the typed command.
    /// </summary>
    public static bool SlashPaletteCarriesAnotherDialog(string screen)
    {
        if (ClaudeBlockingPromptDetector.Detect(screen) is not null)
            return true;
        var compact = Compact(screen);
        return compact.Contains("youvehit", StringComparison.Ordinal)
            || compact.Contains("sessionlimit", StringComparison.Ordinal)
            || compact.Contains("loginexpired", StringComparison.Ordinal)
            || compact.Contains("pleaserunlogin", StringComparison.Ordinal)
            || compact.Contains("trustthisfolder", StringComparison.Ordinal)
            || compact.Contains("updateavailable", StringComparison.Ordinal)
            || compact.Contains("signinwithchatgpt", StringComparison.Ordinal)
            || compact.Contains("disconnectthissession", StringComparison.Ordinal)
            || compact.Contains("bypasspermissionsenabled", StringComparison.Ordinal);
    }

    /// <summary>A wrapped description under a slash command, aligned with that command's description.</summary>
    private static bool IsSlashSuggestionContinuation(string row, int descriptionColumn)
    {
        if (descriptionColumn < 0 || IsBlockingDialogRow(row) || IsRuleRow(row))
            return false;
        var indent = 0;
        while (indent < row.Length && row[indent] == ' ')
            indent++;
        if (indent < descriptionColumn || indent >= row.Length)
            return false;
        var text = row.Trim();
        return text.Length > 0 && text[0] != '>' && text.Any(char.IsLetter);
    }

    /// <summary>Index of the description that follows a slash token and its separating spaces.</summary>
    private static int SlashDescriptionColumn(string row)
    {
        var i = 0;
        while (i < row.Length && row[i] == ' ')
            i++;
        if (i < row.Length && row[i] == '>')
        {
            i++;
            while (i < row.Length && row[i] == ' ')
                i++;
        }
        if (i >= row.Length || row[i] != '/' || !IsSlashCommandToken(row[i..]))
            return -1;
        i++;
        while (i < row.Length && (char.IsLetterOrDigit(row[i]) || row[i] is '-' or '_'))
            i++;
        if (i >= row.Length || !char.IsWhiteSpace(row[i]))
            return -1;
        while (i < row.Length && char.IsWhiteSpace(row[i]))
            i++;
        return i < row.Length ? i : -1;
    }

    private static bool TrySlashCommandToken(string text, out string command)
    {
        command = string.Empty;
        if (!IsSlashCommandToken(text))
            return false;
        var i = 1;
        while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '-' or '_'))
            i++;
        command = text[..i];
        return command.Length > 1;
    }

    /// <summary>A choice, Yes/No option, "Do you want" row, or confirm/cancel footer. Not palette prose.</summary>
    private static bool IsBlockingDialogRow(string row)
    {
        var text = row.Trim().Trim('│').Trim();
        if (text.Length == 0)
            return false;
        if (text[0] is '❯' or '>')
            text = text[1..].Trim();
        if (text.Length == 0)
            return false;
        if (IsNumberedChoice(text) || StartsOption(text, "Yes") || StartsOption(text, "No"))
            return true;
        var compact = Compact(text);
        if (compact.Contains("doyouwant", StringComparison.Ordinal))
            return true;
        return compact.Length <= 80
            && (compact.Contains("enterto", StringComparison.Ordinal)
                || compact.Contains("escto", StringComparison.Ordinal)
                || compact.Contains("spacetoselect", StringComparison.Ordinal));
    }

    private static bool IsNumberedChoice(string text)
    {
        if (text.Length > 2 && text[0] is '(' or '[')
        {
            var close = text[0] == '(' ? ')' : ']';
            var i = 1;
            if (!char.IsDigit(text[i]))
                return false;
            while (i < text.Length && char.IsDigit(text[i]))
                i++;
            return i < text.Length && text[i] == close;
        }
        if (text.Length > 1 && char.IsDigit(text[0]))
        {
            var i = 0;
            while (i < text.Length && char.IsDigit(text[i]))
                i++;
            return i < text.Length && text[i] == '.';
        }
        return false;
    }

    private static bool StartsOption(string text, string word) =>
        text.StartsWith(word, StringComparison.OrdinalIgnoreCase)
        && (text.Length == word.Length || !char.IsLetterOrDigit(text[word.Length]));

    private static bool IsSlashCommandToken(string text)
    {
        if (text.Length < 2 || text[0] != '/')
            return false;
        var i = 1;
        if (!char.IsLetter(text[i]))
            return false;
        i++;
        while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '-' or '_'))
            i++;
        return i == text.Length || char.IsWhiteSpace(text[i]);
    }

    /// <summary>
    /// The hint bar's right-hand slash-command badges ("/rc", "/effort") wrapped onto a row of
    /// their own when the bar is wider than the terminal (Claude 2.1.310 added "← for agents"),
    /// optionally followed by the remote-control status ("/rc connecting…").
    /// </summary>
    private static bool IsWrappedHintCommandRow(string row)
    {
        var tokens = row.Split([' ', '·', ' '], StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length > 0 && tokens[0] is "/rc" or "/effort"
            && tokens.All(t => t is "/rc" or "/effort" || IsRemoteControlStatusWord(t));
    }

    private static bool IsRemoteControlStatusWord(string token)
    {
        var word = token.TrimEnd('…', '.');
        return word.Length > 0 && word.All(char.IsLetter)
            && (token.EndsWith('…') || token.EndsWith("...", StringComparison.Ordinal)
                || word is "connected" or "disconnected" or "failed" or "offline");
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
