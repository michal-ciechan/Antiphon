using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Antiphon.Agents.Pty;

public enum ClaudeReadinessOutcome { Ready, NotAnswerable, TrustFailed, EffortFailed, ProbeFailed, Exited, BypassFailed }
public sealed record ClaudeReadinessResult(ClaudeReadinessOutcome Outcome, string Detail, int Writes = 0,
    ClaudeTrustDialogLayout TrustLayout = ClaudeTrustDialogLayout.Unknown)
{
    public bool Ready => Outcome is ClaudeReadinessOutcome.Ready or ClaudeReadinessOutcome.NotAnswerable;
}

public sealed record ClaudeReadinessOptions(ComposerProbeOptions Probe, TimeSpan TrustBudget,
    TimeSpan EffortBudget, TimeSpan DisabledProbeBudget)
{
    /// <summary>Per-key highlight poll for the startup dialogs; null is <see cref="ClaudeTrustDialogKeys.HighlightSettle"/>.</summary>
    public TimeSpan? HighlightSettle { get; init; }
}

/// <summary>One post-floor deadline and token-write allowance across every startup modal.</summary>
public static class ClaudeStartupReadiness
{
    /// <summary>
    /// CARD-0453: the first non-blank rows of a screen the launch failed closed on (an unknown
    /// dialog the probe could not get past), each capped, so the failure names what was showing
    /// without a diagnostic build and without copying a secret (D-2): every unbroken run of 16 or
    /// more characters is redacted, and when a full-width row ends in a run (a token the terminal
    /// may have cut), that run and the run that starts the next row are redacted too. A box border
    /// is not text: width and fullness are measured without a row's right border (CARD-2735).
    /// </summary>
    internal static string ScreenHead(string? screen)
    {
        static string Redact(Match m) => $"<redacted {m.Length} chars>";
        var lines = (screen ?? "").ReplaceLineEndings("\n").Split('\n').Select(r => r.TrimEnd()).ToArray();
        // A box's right border is not text: every boxed row reaches it, so width and fullness are
        // measured without it (CARD-2735), or every boxed row would lose its last and first word.
        var width = lines.Max(l => l.TrimEnd('│', '┃', '║').TrimEnd().Length);
        var rows = new List<string>();
        var cut = false;
        foreach (var line in lines)
        {
            var row = Regex.Replace(line.Trim(' ', '\t', '│', '┃', '║'), "[─━═]{2,}", "─").Trim();
            var continues = cut;
            cut = line.TrimEnd('│', '┃', '║').TrimEnd().Length == width && Regex.IsMatch(row, @"\S*[\p{L}\p{N}]\S*$");
            if (row.Length == 0 || row == "─") continue;
            if (continues) row = Regex.Replace(row, @"^\S+", Redact);
            if (cut) row = Regex.Replace(row, @"\S+$", Redact);
            row = Regex.Replace(row, @"\S{16,}", Redact);
            rows.Add(row.Length > 120 ? row[..120] + "…" : row);
            if (rows.Count == 10) break;
        }
        var head = string.Join(" | ", rows);
        return head.Length > 0 ? head : "(blank)";
    }

    public static async Task<ClaudeReadinessResult> RunAsync(
        string probeToken, Func<CancellationToken, Task<string>> snapshotScreen,
        Func<string, CancellationToken, Task> write, ClaudeEffortIntent intent,
        ClaudeReadinessOptions options, Action<string>? log, Task exited, CancellationToken ct,
        TimeProvider? time = null, bool permissionBypassLaunch = false, Action<string>? onBypassAccepted = null)
    {
        var clock = Stopwatch.StartNew();
        var enabled = options.Probe.Timeout > TimeSpan.Zero;
        var budget = enabled ? options.Probe.Timeout : options.DisabledProbeBudget;
        var writes = 0;
        string? lastScreen = null;
        async Task<string> Snapshot(CancellationToken t) => lastScreen = await snapshotScreen(t);
        ClaudeReadinessResult Failed(ClaudeReadinessOutcome outcome, string text) => new(outcome,
            outcome == ClaudeReadinessOutcome.ProbeFailed ? $"{text}; screen: {ScreenHead(lastScreen)}" : text, writes);
        var bypassAnswered = false;
        var active = ClaudeReadinessOutcome.ProbeFailed;
        var detail = "startup deadline exhausted";
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(budget > TimeSpan.Zero ? budget : TimeSpan.FromMilliseconds(1));
        var token = bounded.Token;
        // Await/own the exit observer; do not leave a continuation retaining the adapter indefinitely.
        async Task WatchExitAsync()
        {
            try { await exited.WaitAsync(token); await bounded.CancelAsync(); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
        var observer = WatchExitAsync();
        try
        {
            while (clock.Elapsed < budget)
            {
                token.ThrowIfCancellationRequested();
                var screen = await Snapshot(token);
                var prompt = ClaudeBlockingPromptDetector.Detect(screen);
                if (prompt?.Kind == ClaudeBlockingPromptKind.EffortChoice)
                {
                    active = ClaudeReadinessOutcome.EffortFailed;
                    var menu = ClaudeEffortPrompt.Parse(screen)!;
                    var selected = menu.Select(intent);
                    var enters = 0;
                    string EffortDetail() => $"requested={(intent.Invalid ? "invalid" : intent.Value ?? "absent (Keep option)")}; current={menu.Current}; suggested={menu.Suggested}; selected={selected}; Enter={enters}; inspect the effort picker and relaunch with a supported explicit effort";
                    detail = EffortDetail();
                    async Task EffortWrite(string key, CancellationToken keyToken)
                    {
                        await write(key, keyToken);
                        if (key == "\r") enters++;
                        detail = EffortDetail();
                    }
                    var remaining = budget - clock.Elapsed;
                    // log as trace: the resolver reports each change of its clearance gate, so the
                    // "Claude startup:" line and the persisted launch-block reason carry the
                    // diagnosis without a diagnostic build.
                    var result = await ClaudeEffortPrompt.ResolveAsync(snapshotScreen, EffortWrite, intent,
                        remaining < options.EffortBudget ? remaining : options.EffortBudget, token, log, time);
                    detail = result.Detail;
                    log?.Invoke(detail);
                    if (!result.Cleared) return new(active, detail, writes);
                    continue;
                }
                if (prompt?.Kind == ClaudeBlockingPromptKind.BypassPermissionsWarning && permissionBypassLaunch)
                {
                    // CARD-2402 D-5: only a launch whose own argv carried the bypass flag. One accept
                    // per readiness pass, so the two-Enter ceiling holds even if the dialog repaints.
                    active = ClaudeReadinessOutcome.BypassFailed;
                    if (bypassAnswered)
                    {
                        detail = "bypass-permissions dialog returned after it was accepted; nothing more typed";
                        log?.Invoke(detail);
                        return new(active, detail, writes);
                    }
                    bypassAnswered = true;
                    var accept = await ClaudeBlockingPromptDetector.AcceptBypassPermissionsAsync(
                        snapshotScreen, write, options.TrustBudget,
                        options.HighlightSettle ?? ClaudeTrustDialogKeys.HighlightSettle, token);
                    detail = accept.Detail;
                    log?.Invoke(detail);
                    if (!accept.Cleared) return new(active, detail, writes);
                    onBypassAccepted?.Invoke(detail);
                    continue;
                }
                if (prompt?.Kind == ClaudeBlockingPromptKind.TrustFolder)
                {
                    active = ClaudeReadinessOutcome.TrustFailed;
                    var resolution = await ClaudeBlockingPromptDetector.ClearStartupTrustPromptAsync(
                        snapshotScreen, write, options.TrustBudget, token);
                    detail = resolution.Detail ?? "trust gate deadline exhausted";
                    log?.Invoke(detail);
                    if (resolution.Outcome != ClaudeStartupBlockOutcome.TrustCleared)
                        return new(active, detail, writes, prompt.Layout);
                    continue;
                }
                if (prompt is not null)
                {
                    log?.Invoke($"Skipping input probe: {prompt.Kind} is not auto-answerable.");
                    return new(ClaudeReadinessOutcome.NotAnswerable, "unrelated modal; no input", writes);
                }
                if (!enabled) return new(ClaudeReadinessOutcome.Ready, "probe disabled; startup gate cleared", writes);
                active = ClaudeReadinessOutcome.ProbeFailed;
                if (writes >= options.Probe.MaxWrites) return new(active, "cumulative token-write limit exhausted", writes);
                async Task ProbeWriteAsync(string input, CancellationToken inputToken)
                {
                    await write(input, inputToken);
                    // Retain successful token writes even when the shared deadline cancels the probe.
                    if (input == probeToken) writes++;
                }
                var probe = await ComposerInputProbe.RunAsync(probeToken, Snapshot, ProbeWriteAsync,
                    options.Probe with { Timeout = budget - clock.Elapsed, MaxWrites = options.Probe.MaxWrites - writes },
                    log, ClaudeBlockingPromptDetector.IsBlocked, token);
                if (probe.Outcome == ComposerProbeOutcome.InterruptedByModal)
                    continue; // Discard all pre-modal proof; the next probe must render and clear anew.
                return probe.Responsive ? new(ClaudeReadinessOutcome.Ready, probe.Outcome.ToString(), writes)
                    : Failed(active, probe.Outcome.ToString());
            }
            return Failed(active, detail);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Failed(exited.IsCompleted ? ClaudeReadinessOutcome.Exited : active,
                detail + "; startup deadline or process exit");
        }
        finally
        {
            await bounded.CancelAsync();
            await observer;
        }
    }
}
