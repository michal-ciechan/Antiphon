using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Antiphon.Agents.Pty;

public enum ClaudeEffortOption { Unknown, Keep, Switch }

public sealed record ClaudeEffortIntent(string? Value = null, bool Invalid = false)
{
    public static ClaudeEffortIntent Read(IEnumerable<string> args)
    {
        var tokens = args.ToArray();
        string? value = null;
        var invalid = false;
        for (var i = 0; i < tokens.Length; i++)
        {
            if (tokens[i] == "--") break;
            string? candidate;
            if (tokens[i] == "--effort")
                candidate = i + 1 < tokens.Length && !tokens[i + 1].StartsWith("--") ? tokens[++i] : "";
            else if (tokens[i].StartsWith("--effort=", StringComparison.Ordinal))
                candidate = tokens[i][9..];
            else continue;
            candidate = candidate.Trim().ToLowerInvariant();
            invalid |= !ClaudeEffortPrompt.IsEffort(candidate) || (value is not null && value != candidate);
            value = candidate;
        }
        return new(value, invalid);
    }
}

/// <param name="Title">The dialog question as painted, whitespace collapsed.</param>
/// <param name="KeepLabel">The option that keeps <paramref name="Current"/>, marker removed.</param>
/// <param name="SwitchLabel">The option that switches to <paramref name="Suggested"/>, marker removed.</param>
public sealed record ClaudeEffortMenu(string Title, string KeepLabel, string SwitchLabel, string Current, string Suggested, ClaudeEffortOption Highlight)
{
    public bool SameIdentity(ClaudeEffortMenu other) =>
        string.Equals(Title, other.Title, StringComparison.OrdinalIgnoreCase)
        && string.Equals(KeepLabel, other.KeepLabel, StringComparison.OrdinalIgnoreCase)
        && string.Equals(SwitchLabel, other.SwitchLabel, StringComparison.OrdinalIgnoreCase)
        && Current == other.Current && Suggested == other.Suggested;
    public ClaudeEffortOption Select(ClaudeEffortIntent intent)
    {
        if (intent.Invalid) return ClaudeEffortOption.Unknown;
        if (intent.Value is null || intent.Value == Current) return ClaudeEffortOption.Keep;
        return intent.Value == Suggested ? ClaudeEffortOption.Switch : ClaudeEffortOption.Unknown;
    }
}

public readonly record struct ClaudeEffortResolution(bool Cleared, string Detail);

/// <summary>
/// Settle waits advance <see cref="Elapsed"/> by exactly the requested duration.
/// A stalled scheduler must not shrink a budget measured on this clock.
/// </summary>
internal interface IManualTimeProvider
{
    TimeSpan Elapsed { get; }
    void Advance(TimeSpan duration);
}

/// <summary>
/// The startup effort-default picker, recognised by its structure (CARD-0453). Claude Code serves
/// its copy per cohort ({model}/{from}/{to} substituted, optional title and labels, a cancelFirst
/// row order) and falls back to built-in copy, so no sentence is matched: a question row that
/// names effort, then — before the next rule or fence — exactly one block of exactly two option
/// rows, each naming one distinct effort level, exactly one of them saying "keep". The keep row's
/// level is <see cref="ClaudeEffortMenu.Current"/>, the other's <see cref="ClaudeEffortMenu.Suggested"/>.
/// Anything else is not this dialog and is never answered.
/// </summary>
public static class ClaudeEffortPrompt
{
    private const string Efforts = "low|medium|high|xhigh|max";
    private static readonly Regex EffortWord = new($@"\b(?:{Efforts})\b", RegexOptions.CultureInvariant);
    public static bool IsEffort(string value) => value is "low" or "medium" or "high" or "xhigh" or "max";
    private static string Collapse(string text) => Regex.Replace(text.Trim(), @"\s+", " ");
    private static string Row(string text) => text.Trim(' ', '\t', '│', '┃', '║');
    private static bool IsRule(string row) => row.Any(c => c is '─' or '━' or '═');
    private static bool IsMarked(string row) => row.StartsWith('>') || row.StartsWith('❯');
    private static string[] EffortsIn(string text) => [.. EffortWord.Matches(text.ToLowerInvariant()).Select(m => m.Value)];

    public static ClaudeEffortMenu? Parse(string screen)
    {
        var rows = screen.ReplaceLineEndings("\n").Split('\n').Select(Row).ToArray();
        var fenced = new bool[rows.Length];
        for (int i = 0, open = 0; i < rows.Length; i++)
        {
            if (rows[i].StartsWith("```")) { open ^= 1; fenced[i] = true; }
            else fenced[i] = open == 1;
        }
        for (var i = 0; i < rows.Length; i++)
        {
            if (fenced[i] || !rows[i].EndsWith('?')) continue;
            // A two-row (wrapped) question joins the text row above it.
            var title = Collapse(i > 0 && !fenced[i - 1] && rows[i - 1].Length > 0 && !IsRule(rows[i - 1])
                ? rows[i - 1] + " " + rows[i] : rows[i]);
            if (!Regex.IsMatch(title, @"(?i)\beffort\b")) continue;
            var end = i + 1;
            while (end < rows.Length && !fenced[end] && !IsRule(rows[end])) end++;
            ClaudeEffortMenu? found = null;
            var candidates = 0;
            for (var j = i + 1; j < end; j++)
            {
                if (rows[j].Length == 0) continue;
                var first = j;
                while (j + 1 < end && rows[j + 1].Length > 0) j++;
                if (Options(title, rows[first..(j + 1)], rows[(i + 1)..end]) is { } menu) { found = menu; candidates++; }
            }
            if (candidates == 1) return found;
        }
        return null;
    }

    /// <summary>One block of exactly two option rows; a row naming no level continues onto the next.</summary>
    private static ClaudeEffortMenu? Options(string title, string[] block, string[] section)
    {
        var entries = new List<(string Label, bool Marked)>();
        foreach (var row in block)
        {
            var marked = IsMarked(row);
            var label = Collapse(marked ? row[1..] : row);
            if (!marked && entries.Count > 0 && EffortsIn(entries[^1].Label).Length == 0)
                entries[^1] = (entries[^1].Label + " " + label, entries[^1].Marked);
            else entries.Add((label, marked));
        }
        if (entries.Count != 2 || entries.Any(e => e.Label.EndsWith('?') || EffortsIn(e.Label).Length != 1)) return null;
        var keeps = entries.Select(e => Regex.IsMatch(e.Label, @"(?i)\bkeep\b")).ToArray();
        if (keeps.Count(k => k) != 1) return null;
        var keep = entries[keeps[0] ? 0 : 1];
        var change = entries[keeps[0] ? 1 : 0];
        var current = EffortsIn(keep.Label)[0];
        var suggested = EffortsIn(change.Label)[0];
        // The question may name only these two levels, and a name substituted into a label (the
        // model) must appear elsewhere in the dialog: an inconsistent dialog is not this one.
        if (current == suggested || EffortsIn(title).Any(e => e != current && e != suggested)) return null;
        var context = title + " " + string.Join(" ", section.Where(r => !block.Contains(r)));
        if (!entries.All(e => e.Label.Split(' ').Skip(1)
                .Where(w => w.Any(c => char.IsUpper(c) || char.IsDigit(c)) && !IsEffort(w.ToLowerInvariant()))
                .All(w => context.Contains(w, StringComparison.OrdinalIgnoreCase))))
            return null;
        var highlight = entries.Count(e => e.Marked) != 1 ? ClaudeEffortOption.Unknown
            : keep.Marked ? ClaudeEffortOption.Keep : ClaudeEffortOption.Switch;
        return new(title, keep.Label, change.Label, current, suggested, highlight);
    }

    /// <summary>
    /// CARD-0453 D-1: the parsed dialog is the bottom of the screen — the last non-blank row,
    /// marker removed, is one of its option labels or the wrapped end of one. The runner's key
    /// gate uses this instead of any wording, so it admits exactly the dialog the answerer parsed.
    /// </summary>
    internal static bool EndsScreen(string screen, ClaudeEffortMenu menu)
    {
        var last = screen.ReplaceLineEndings("\n").Split('\n').Select(Row).LastOrDefault(r => r.Length > 0) ?? "";
        var text = Collapse(IsMarked(last) ? last[1..] : last);
        return text.Length > 0 && new[] { menu.KeepLabel, menu.SwitchLabel }.Any(label =>
            string.Equals(label, text, StringComparison.OrdinalIgnoreCase)
            || label.EndsWith(" " + text, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The first screen row that repeats this dialog's own title or an option label — a remnant of
    /// whichever copy was served, beside the CARD-0449 cohort patterns of <see cref="FirstRemnant(string)"/>.
    /// </summary>
    internal static string? FirstRemnant(string screen, ClaudeEffortMenu menu)
    {
        foreach (var line in screen.ReplaceLineEndings("\n").Split('\n'))
        {
            var row = Row(line);
            var text = Collapse(IsMarked(row) ? row[1..] : row);
            if (text.Length == 0 || !new[] { menu.Title, menu.KeepLabel, menu.SwitchLabel }
                    .Any(t => string.Equals(t, text, StringComparison.OrdinalIgnoreCase))) continue;
            return row.Length > 60 ? row[..60] : row;
        }
        return null;
    }

    private const string Remnant =
        @"^\s*[│┃║]?\s*(?:Use .+ effort by default\?|[>❯]?\s*Keep (?:low|medium|high|xhigh|max)\s*$|[>❯]?\s*Switch .+ effort\s*$)";

    public static bool HasRemnant(string screen) => Regex.IsMatch(screen, "(?im)" + Remnant);

    /// <summary>
    /// The first row <see cref="HasRemnant"/> matched, trimmed and capped at 60 characters — the
    /// whole diagnosis when a launch blocks on the remnant gate, named in the block reason so the
    /// next incident is answerable without a diagnostic build.
    /// </summary>
    public static string? FirstRemnant(string screen)
    {
        foreach (var line in screen.ReplaceLineEndings("\n").Split('\n'))
        {
            var row = Row(line);
            if (!Regex.IsMatch(row, "(?i)" + Remnant)) continue;
            return row.Length > 60 ? row[..60] : row;
        }
        return null;
    }

    public static string? CurrentEffort(string screen)
    {
        // Current-session banner only: descriptive recommendation text is not applied state.
        var match = Regex.Match(screen, $@"(?im)^.*\bwith ({Efforts}) effort(?:\s*[·│]|\s*$)");
        return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
    }

    /// <param name="trace">
    /// Invoked only when the clearance gate's outcome CHANGES between polls, never per poll — the
    /// runner-side adapter logs through the server logger at Information level, so a 50 ms
    /// heartbeat would be pure noise.
    /// </param>
    /// <param name="time">
    /// An <see cref="IManualTimeProvider"/> measures the budget and the settle gaps on that clock:
    /// each wait advances it by exactly the requested duration, so a stalled scheduler cannot
    /// spend the budget. Any other provider, including null, keeps the wall-clock stopwatch.
    /// </param>
    public static async Task<ClaudeEffortResolution> ResolveAsync(
        Func<CancellationToken, Task<string>> snapshotScreen,
        Func<string, CancellationToken, Task> write,
        ClaudeEffortIntent intent,
        TimeSpan budget,
        CancellationToken ct,
        Action<string>? trace = null,
        TimeProvider? time = null)
    {
        var manual = time as IManualTimeProvider;
        var clock = manual is null ? Stopwatch.StartNew() : null;
        TimeSpan Elapsed() => manual is null ? clock!.Elapsed : manual.Elapsed;
        Task WaitAsync(TimeSpan delay, CancellationToken waitToken)
        {
            if (manual is null)
                return Task.Delay(delay, waitToken);
            waitToken.ThrowIfCancellationRequested();
            if (delay > TimeSpan.Zero)
                manual.Advance(delay);
            return Task.CompletedTask;
        }
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // A manual clock is the budget. A wall-clock CancelAfter would still expire under load
        // and report the deadline before the logical settle gaps had elapsed.
        if (manual is null)
            bounded.CancelAfter(budget > TimeSpan.Zero ? budget : TimeSpan.FromMilliseconds(1));
        var token = bounded.Token;
        ClaudeEffortMenu? original = null;
        var target = ClaudeEffortOption.Unknown;
        var enters = 0;
        // Diagnostics: the summary below turns "settle deadline exhausted" into the whole
        // diagnosis, so the next incident is answerable from the persisted launch-block reason.
        var polls = 0;
        var clear = 0;
        var gate = "none";
        var held = false;
        string? lastScreen = null;
        ClaudeEffortResolution Result(bool cleared, string cause) => new(cleared,
            $"requested={ (intent.Invalid ? "invalid" : intent.Value ?? "absent (Keep option)") }; current={original?.Current ?? "unknown"}; "
            + $"suggested={original?.Suggested ?? "unknown"}; selected={target}; Enter={enters}; {cause}"
            + $" [polls={polls} clear={clear} last={gate} "
            + $"composer={(lastScreen is not null && ClaudeScreen.ComposerIsLive(lastScreen) ? "live" : "absent")}]. "
            + (cleared ? "" : "Inspect the effort picker and relaunch with a supported explicit effort."));
        try
        {
            lastScreen = await snapshotScreen(token);
            original = Parse(lastScreen);
            if (original is null) return Result(false, "no complete effort dialog");
            target = original.Select(intent);
            if (target == ClaudeEffortOption.Unknown || original.Highlight == ClaudeEffortOption.Unknown)
                return Result(false, "ambiguous intent or highlight; input withheld");
            await WaitAsync(ClaudeTrustDialogKeys.HighlightSettle, token);
            var nextEnter = TimeSpan.Zero;
            var navigation = 0;
            // The last frame that qualified for clearance. Clearance needs a settled PAIR: one
            // frame proves nothing, because a dialog mid-repaint parses as neither dialog nor
            // remnant for an instant.
            string? kept = null;
            void Note(string? rejected)
            {
                var changed = (rejected is not null && rejected != gate) || (kept is not null) != held;
                if (rejected is not null) gate = rejected;
                held = kept is not null;
                if (changed) trace?.Invoke($"effort settle: polls={polls} clear={clear} last={gate} kept={(held ? "yes" : "no")}");
            }
            while (Elapsed() < budget)
            {
                polls++;
                var screen = lastScreen = await snapshotScreen(token);
                var menu = Parse(screen);
                if (menu is null)
                {
                    // Clearance is two consecutive settled, remnant-free, non-parsing frames. No
                    // dependency on the composer's hint-bar wording (a reworded hint bar would
                    // otherwise fail every launch) and no separate "next modal" acceptance path —
                    // a modal that appears and holds still is accepted by the same rule. The
                    // composer probe that follows is the positive proof of an accepting composer.
                    if (enters == 0) { kept = null; Note(null); }
                    else if ((FirstRemnant(screen) ?? FirstRemnant(screen, original)) is { } row)
                    {
                        kept = null;
                        Note($"remnant:\"{row}\"");
                    }
                    else if (kept is not null && ClaudeScreen.IsSettled(kept, screen))
                    {
                        var observed = CurrentEffort(screen);
                        var desired = target == ClaudeEffortOption.Keep ? original.Current : original.Suggested;
                        if (observed is not null && observed != desired)
                            return Result(false, $"visible current effort contradicts selection ({observed})");
                        clear++;
                        return Result(true, "two settled clear observations");
                    }
                    else
                    {
                        var unsettled = kept is not null;
                        kept = screen;
                        clear = 1;
                        Note(unsettled ? "unsettled" : null);
                    }
                    await WaitAsync(TimeSpan.FromMilliseconds(50), token);
                    continue;
                }
                kept = null;
                Note("parse");
                if (!original.SameIdentity(menu) || menu.Highlight == ClaudeEffortOption.Unknown)
                    return Result(false, "dialog identity or highlight changed; input withheld");
                string? key = null;
                if (menu.Highlight != target && enters == 0 && navigation < ClaudeTrustDialogKeys.HighlightNextCandidates.Length)
                    key = ClaudeTrustDialogKeys.HighlightNextCandidates[navigation++];
                else if (enters < 3 && Elapsed() >= nextEnter)
                {
                    if (menu.Highlight != target) return Result(false, "intended highlight not reached; Enter withheld");
                    key = "\r";
                }
                if (key is not null)
                {
                    // Mandatory fresh validation immediately before every key, including retries.
                    var fresh = Parse(lastScreen = await snapshotScreen(token));
                    if (fresh is null || !original.SameIdentity(fresh) || fresh.Highlight != menu.Highlight)
                        return Result(false, "fresh dialog identity or highlight changed; input withheld");
                    token.ThrowIfCancellationRequested();
                    await write(key, token);
                    if (key == "\r") { enters++; nextEnter = Elapsed() + ClaudeTrustDialogKeys.HighlightSettle; }
                    else await WaitAsync(ClaudeTrustDialogKeys.HighlightSettle, token);
                }
                await WaitAsync(TimeSpan.FromMilliseconds(50), token);
            }
            return Result(false, "settle deadline exhausted");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result(false, "settle deadline exhausted");
        }
    }
}
