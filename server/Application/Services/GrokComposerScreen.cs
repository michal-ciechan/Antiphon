using System.Text.RegularExpressions;
using Antiphon.Agents.Pty;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0491. Fail-closed read of a Grok ready screen. Empty is the measured composer box
/// row (<c>│ &gt;</c>, on Linux <c>│ ❯</c>, with only spaces before the closing border). The Shift+Tab / Ctrl+x
/// footer is chrome and is not the prompt.
/// </summary>
public enum GrokComposerState
{
    Empty = 0,
    Draft = 1,
    Unreadable = 2,
}

public static class GrokComposerScreen
{
    private const char Box = '\u2502';
    private const char TopLeft = '\u256D';
    private const char BottomLeft = '\u2570';

    // CARD-2390: Grok 1.0.92 draws the same box with square corners.
    private const char SquareTopLeft = '\u250C';
    private const char SquareBottomLeft = '\u2514';

    public static GrokComposerState Classify(string? rendered)
    {
        if (string.IsNullOrWhiteSpace(rendered))
            return GrokComposerState.Unreadable;

        var lines = rendered.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');
        var prompt = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (IsPromptLine(lines[i]))
                prompt = i;
        }

        if (prompt < 0)
            return GrokComposerState.Unreadable;

        for (var i = prompt + 1; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]) || IsChrome(lines[i]))
                continue;
            return GrokComposerState.Unreadable;
        }

        return PromptBody(lines[prompt]).Length == 0
            ? GrokComposerState.Empty
            : GrokComposerState.Draft;
    }

    /// <summary>
    /// CARD-2836: the box holds some text. Its border stands directly above the prompt. Above the last option of a dialog
    /// in such a frame stands another option.
    /// </summary>
    public static bool HoldsText(string? rendered)
    {
        var lines = (rendered ?? "").ReplaceLineEndings("\n").Split('\n');
        return Classify(rendered) == GrokComposerState.Draft && Array.FindLastIndex(lines, IsPromptLine) is > 0 and var prompt
            && lines[prompt - 1].TrimStart() is [TopLeft or SquareTopLeft, ..];
    }

    /// <summary>
    /// CARD-2836: the box at the bottom begins with this message, in one row or in several. A dialog in a frame of the
    /// same kind shows something else.
    /// </summary>
    public static bool BoxShows(string? rendered, string body)
    {
        var lines = (rendered ?? "").ReplaceLineEndings("\n").Split('\n');
        var prompt = Array.FindLastIndex(lines, IsPromptLine);
        if (prompt < 0)
            return false;
        var end = prompt + 1;
        while (end < lines.Length && lines[end].TrimStart() is [Box, ..])
            end++;
        return lines[end..].All(line => string.IsNullOrWhiteSpace(line) || IsChrome(line))
            && ComposerDeliveryEvidence.BeginsWith(PromptBody(lines[prompt]) + string.Concat(lines[(prompt + 1)..end]), body);
    }

    /// <summary>
    /// CARD-2824: Grok shows a running turn in one row with a spinner, a running time and "[stop]" at its end. Only the
    /// place directly above the composer box counts, or above the task list that can stand between them. A row that
    /// ends in the scroll bar belongs to the text area, where a command's output can look the same.
    /// </summary>
    public static bool ShowsRunningTurn(string? rendered)
    {
        var lines = (rendered ?? "").ReplaceLineEndings("\n").Split('\n');
        var row = Array.FindLastIndex(lines, IsPromptLine) - 2;
        if (row < 1 || lines[row + 1].TrimStart() is not [TopLeft or SquareTopLeft, ..] || !IsBlank(lines[row]))
            return false;

        row--;
        if (row > 0 && IsBlank(lines[row - 1]) && RunningTurn.IsMatch(lines[row]))
            return true;
        while (row > 1 && !IsBlank(lines[row - 1]))
            row--;
        return row > 1 && TaskListHead.IsMatch(lines[row]) && RunningTurn.IsMatch(lines[row - 2]);
    }

    /// <summary>
    /// CARD-2825: a turn runs, or a prompt waits in Grok for the end of one. Grok's last line then offers the key of its
    /// own queue (recorded during the start, and written down from a turn in CARD-0355).
    /// </summary>
    public static bool IsBusy(string? rendered) => ShowsRunningTurn(rendered)
        || (rendered ?? "").TrimEnd().ReplaceLineEndings("\n").Split('\n')[^1].Contains("Ctrl+;:queue", StringComparison.Ordinal);

    private static readonly Regex RunningTurn = new(
        @"^\s*[^\w\s]\s.*\d(ms|s|m|h)\b.*\[stop\]\s*$", RegexOptions.CultureInvariant);

    private static readonly Regex TaskListHead = new(@"^\s*[^\w\s]\s+Tasks\s+\d+\b", RegexOptions.CultureInvariant);

    private static bool IsBlank(string line) => line.AsSpan().Trim(" \u2588").IsEmpty;

    private static bool IsPromptMark(char c) => c is '>' or '\u276f';

    private static bool IsPromptLine(string line)
    {
        var box = line.IndexOf(Box);
        if (box < 0 || box + 1 >= line.Length)
            return false;
        var i = box + 1;
        while (i < line.Length && line[i] == ' ')
            i++;
        return i < line.Length && IsPromptMark(line[i]);
    }

    private static bool IsChrome(string line)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Length > 0 && trimmed[0] is TopLeft or BottomLeft or SquareTopLeft or SquareBottomLeft)
            return true;
        return line.Contains("Shift+Tab", StringComparison.Ordinal)
            && line.Contains("Ctrl+x", StringComparison.Ordinal);
    }

    private static string PromptBody(string line)
    {
        var box = line.IndexOf(Box);
        var i = box + 1;
        while (i < line.Length && line[i] == ' ')
            i++;
        if (i < line.Length && IsPromptMark(line[i]))
            i++;
        var rest = line[i..];
        var close = rest.LastIndexOf(Box);
        if (close >= 0)
            rest = rest[..close];
        return rest.Trim();
    }
}
