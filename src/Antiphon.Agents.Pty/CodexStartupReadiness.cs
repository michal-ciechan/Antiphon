namespace Antiphon.Agents.Pty;

public enum CodexStartupReason
{
    Ready,
    Unknown,
    Loading,
    McpBoot,
    McpIncomplete,
    Working,
    QueueMode,
    QueuedFollowUp,
    Trust,
    BlockingUpdate,
    Sandbox,
    SignIn,
    AccountBootstrap,
}

public readonly record struct CodexStartupObservation(
    bool IsReadyCandidate,
    CodexStartupReason Reason,
    string NormalizedRegion,
    bool McpVisible)
{
    public bool IsReady => IsReadyCandidate;

    public static CodexStartupObservation Ready(string region, bool mcpVisible) =>
        new(true, CodexStartupReason.Ready, region, mcpVisible);

    public static CodexStartupObservation NotReady(
        CodexStartupReason reason, string region = "", bool mcpVisible = false) =>
        new(false, reason, region, mcpVisible);
}

public sealed record CodexStartupSnapshot(string RenderedScreen, string? RawOutput = null);

/// <summary>
/// CARD-0574 D-1: classify one current rendered Codex startup screen. Pure; no I/O.
/// </summary>
public static class CodexStartupScreen
{
    public const string HintAskAnything = "Ask Codex to do anything";
    public const string HintImproveDocs = "Improve documentation in @filename";
    public const string HintWriteTests = "Write tests for @filename";

    public static readonly string[] SupportedIdleHints =
    [
        HintAskAnything,
        HintImproveDocs,
        HintWriteTests,
    ];

    public static CodexStartupObservation Classify(string? renderedScreen, string? rawOutput = null)
    {
        if (rawOutput is not null && !VisiblePtyOutput.HasVisibleOutput(rawOutput)
            && string.IsNullOrWhiteSpace(renderedScreen))
        {
            return CodexStartupObservation.NotReady(CodexStartupReason.Unknown);
        }

        var lines = NormalizeLines(renderedScreen);
        var text = string.Join('\n', lines);
        var mcpVisible = lines.Length == 0 ? false : CodexMcpBoot.IsVisible(text);

        if (CodexTrustPromptDetector.IsVisibleOnCurrentScreen(text))
            return CodexStartupObservation.NotReady(CodexStartupReason.Trust, mcpVisible: mcpVisible);
        if (ContainsSignIn(text))
            return CodexStartupObservation.NotReady(CodexStartupReason.SignIn, mcpVisible: mcpVisible);
        // CARD-1508. After sign-in, before the empty-screen Unknown return. IsFatal is
        // only the pre-prompt frame: a live composer or ready chrome stays on the
        // composer checks below, and a rendered sign-in above still wins.
        if (CodexAccountBootstrap.IsFatal(renderedScreen, rawOutput))
            return CodexStartupObservation.NotReady(CodexStartupReason.AccountBootstrap);
        if (lines.Length == 0)
            return CodexStartupObservation.NotReady(CodexStartupReason.Unknown);

        if (ContainsSandboxOrInputDisabled(text))
            return CodexStartupObservation.NotReady(CodexStartupReason.Sandbox, mcpVisible: mcpVisible);
        if (ContainsBlockingUpdate(text))
            return CodexStartupObservation.NotReady(CodexStartupReason.BlockingUpdate, mcpVisible: mcpVisible);
        if (text.Contains("MCP startup incomplete", StringComparison.OrdinalIgnoreCase))
            return CodexStartupObservation.NotReady(CodexStartupReason.McpIncomplete, mcpVisible: mcpVisible);
        if (mcpVisible)
            return CodexStartupObservation.NotReady(CodexStartupReason.McpBoot, mcpVisible: true);
        if (CodexWorkingIndicator.IsVisible(text))
            return CodexStartupObservation.NotReady(CodexStartupReason.Working, mcpVisible: mcpVisible);
        if (text.Contains("tab to queue message", StringComparison.OrdinalIgnoreCase))
            return CodexStartupObservation.NotReady(CodexStartupReason.QueueMode, mcpVisible: mcpVisible);
        if (text.Contains("Queued follow-up inputs", StringComparison.OrdinalIgnoreCase))
            return CodexStartupObservation.NotReady(CodexStartupReason.QueuedFollowUp, mcpVisible: mcpVisible);

        if (!HasCodexBanner(lines))
            return CodexStartupObservation.NotReady(CodexStartupReason.Unknown, mcpVisible: mcpVisible);

        var hasModelRow = TryReadSelectedModel(lines, out var modelValue, out var loading,
            out var modelRowSeen);
        if (!hasModelRow && modelRowSeen)
            return CodexStartupObservation.NotReady(CodexStartupReason.Unknown, mcpVisible: mcpVisible);
        if (loading)
            return CodexStartupObservation.NotReady(CodexStartupReason.Loading, mcpVisible: mcpVisible);

        if (!TryReadBottomComposer(lines, out var composerContent, out var footer, out var composerLine))
            return CodexStartupObservation.NotReady(CodexStartupReason.Unknown, mcpVisible: mcpVisible);

        if (!IsIdleComposer(composerContent))
            return CodexStartupObservation.NotReady(CodexStartupReason.Unknown, mcpVisible: mcpVisible);

        if (!IsModelEffortCwdFooter(footer))
            return CodexStartupObservation.NotReady(CodexStartupReason.Unknown, mcpVisible: mcpVisible);
        if (!hasModelRow && !TryReadFooterOnlyModel(footer, out modelValue))
            return CodexStartupObservation.NotReady(CodexStartupReason.Unknown, mcpVisible: mcpVisible);

        var region = NormalizeRegion(modelValue, composerLine, footer);
        return CodexStartupObservation.Ready(region, mcpVisible);
    }

    // A working turn can accept a follow-up. Working alone says nothing about the draft.
    public static bool HasEmptyComposer(string screen) =>
        Classify(screen).Reason is CodexStartupReason.Working or CodexStartupReason.Ready or CodexStartupReason.Unknown
        && TryReadBottomComposer(NormalizeLines(screen), out var content, out var footer, out _)
        && IsIdleComposer(content) && IsModelEffortCwdFooter(footer)
        && TryReadFooterOnlyModel(footer, out _);

    internal static string[] NormalizeLines(string? screen)
    {
        if (string.IsNullOrEmpty(screen))
            return [];

        var normalized = screen.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');
        var raw = normalized.Split('\n');
        var lines = new string[raw.Length];
        for (var i = 0; i < raw.Length; i++)
            lines[i] = raw[i].TrimEnd();
        return lines;
    }

    internal static string NormalizeRegion(string model, string composer, string footer) =>
        model.Trim() + "\n" + composer.Trim() + "\n" + footer.Trim();

    private static bool HasCodexBanner(string[] lines)
    {
        foreach (var line in lines)
        {
            if (line.Contains("OpenAI Codex", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static bool TryReadSelectedModel(
        string[] lines, out string modelValue, out bool loading, out bool modelRowSeen)
    {
        modelValue = "";
        loading = false;
        modelRowSeen = false;
        foreach (var line in lines)
        {
            var stripped = StripBox(line);
            var idx = stripped.IndexOf("model:", StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
                continue;
            modelRowSeen = true;

            var rest = stripped[(idx + "model:".Length)..].Trim();
            var cut = rest.IndexOf("/model", StringComparison.OrdinalIgnoreCase);
            if (cut >= 0)
                rest = rest[..cut].Trim();
            if (rest.Length == 0)
                return false;

            if (IsLoadingModel(rest))
            {
                loading = true;
                modelValue = rest;
                return true;
            }

            modelValue = rest;
            return true;
        }

        return false;
    }

    // Codex 0.158.0 can omit the old model: row entirely. Its current ready screen instead
    // names the selected model and effort in the footer beneath the empty composer.
    // This is a fallback only when no model: row was drawn; an empty/loading row is not repaired
    // by borrowing the footer.
    internal static bool TryReadFooterOnlyModel(string footer, out string modelValue)
    {
        modelValue = "";
        var dot = footer.IndexOf('·');
        if (dot <= 0)
            return false;

        var parts = footer[..dot].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !parts[0].StartsWith("GPT-", StringComparison.OrdinalIgnoreCase))
            return false;
        if (parts[1] is not ("low" or "medium" or "high" or "xhigh" or "max" or "ultra" or "default"))
            return false;

        var cwd = footer[(dot + 1)..].Trim();
        if (!(cwd.StartsWith('~') || cwd.StartsWith('/') || cwd.Contains('\\')))
            return false;

        modelValue = parts[0] + " " + parts[1];
        return true;
    }

    private static bool IsLoadingModel(string value)
    {
        if (value.Equals("loading", StringComparison.OrdinalIgnoreCase))
            return true;
        return value.StartsWith("loading", StringComparison.OrdinalIgnoreCase)
            && (value.Length == 7 || !char.IsLetterOrDigit(value[7]));
    }

    /// <summary>
    /// A prompt is already on screen, or the ready banner and model-effort footer are.
    /// The pre-prompt account/read frame has neither.
    /// </summary>
    internal static bool IsLiveSession(string? rendered)
    {
        var lines = NormalizeLines(rendered);
        if (TryReadBottomComposer(lines, out _, out _, out _))
            return true;
        if (!HasCodexBanner(lines))
            return false;
        var end = lines.Length - 1;
        while (end >= 0 && lines[end].Length == 0)
            end--;
        return end >= 0 && IsModelEffortCwdFooter(lines[end]);
    }

    /// <summary>
    /// Codex 0.170.0 draws this under the model/effort/cwd footer.
    /// 0.160.0 kept the warning chip on the footer, which stayed the last line.
    /// </summary>
    internal static bool IsAgentShortcutsRow(string line)
    {
        var t = line.Trim();
        return t.Contains("for agents", StringComparison.Ordinal)
            && t.Contains("for shortcuts", StringComparison.Ordinal);
    }

    /// <summary>
    /// CARD-2437: codex-cli 0.177 draws the composer between two full-width rules of U+2500
    /// (measured 120 wide at 120 columns). Only a row that is nothing but that glyph is a rule.
    /// </summary>
    internal static bool IsComposerRuleRow(string line)
    {
        var t = line.Trim();
        if (t.Length < ComposerRuleMinimumWidth)
            return false;
        foreach (var c in t)
        {
            if (c != '─')
                return false;
        }

        return true;
    }

    private const int ComposerRuleMinimumWidth = 20;

    /// <summary>
    /// The 0.177 ruled composer: when the row under the composer is a rule, the row over it must
    /// be one too. <paramref name="composerTop"/> is the composer's first row.
    /// </summary>
    internal static bool HasComposerTopRule(string[] lines, int composerTop) =>
        composerTop > 0 && IsComposerRuleRow(lines[composerTop - 1]);

    private static bool TryReadBottomComposer(
        string[] lines, out string composerContent, out string footer, out string composerLine)
    {
        composerContent = "";
        footer = "";
        composerLine = "";

        var end = lines.Length - 1;
        while (end >= 0 && lines[end].Length == 0)
            end--;
        if (end < 0)
            return false;

        // Codex 0.170.0 draws an agents/shortcuts row under the model footer.
        // Step back to that footer. A 0.160 footer keeps the warning chip on the
        // model line, which does not match and stays the last line.
        if (IsAgentShortcutsRow(lines[end]))
        {
            end--;
            while (end >= 0 && lines[end].Length == 0)
                end--;
            if (end < 0)
                return false;
        }

        footer = lines[end];
        var composerIdx = end - 1;
        if (composerIdx >= 0 && lines[composerIdx].Length == 0)
            composerIdx--;
        if (composerIdx < 0)
            return false;

        // Codex 0.177 draws a full-width rule directly under the composer (and another directly
        // over it). Step over exactly one; the composer must then sit under its own top rule.
        var ruled = IsComposerRuleRow(lines[composerIdx]);
        if (ruled)
            composerIdx--;
        if (composerIdx < 0)
            return false;

        composerLine = lines[composerIdx];
        if (!TryParseComposer(composerLine, out _, out composerContent))
            return false;
        if (ruled && !HasComposerTopRule(lines, composerIdx))
            return false;

        return true;
    }

    internal static bool TryParseComposer(string line, out string glyph, out string content)
    {
        glyph = "";
        content = "";
        var t = line.TrimStart();
        if (t.Length == 0)
            return false;
        var g = t[0];
        if (g is not ('>' or '›'))
            return false;
        if (t.Length > 1 && t[1] == '_')
            return false;
        if (t.Contains("OpenAI Codex", StringComparison.Ordinal))
            return false;

        glyph = g.ToString();
        content = t.Length == 1 ? "" : t[1..].Trim();
        return true;
    }

    internal static bool IsIdleComposer(string content)
    {
        if (content.Length == 0)
            return true;
        foreach (var hint in SupportedIdleHints)
        {
            if (content.Equals(hint, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    internal static bool IsModelEffortCwdFooter(string line)
    {
        var t = line.Trim();
        if (t.Length == 0)
            return false;
        if (t.Contains("context left", StringComparison.OrdinalIgnoreCase))
            return false;
        if (t.Contains("tab to queue", StringComparison.OrdinalIgnoreCase))
            return false;

        var dot = t.IndexOf('·');
        if (dot <= 0)
            return false;
        var left = t[..dot].Trim();
        var right = t[(dot + 1)..].Trim();
        if (right.Length == 0)
            return false;
        var parts = left.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2;
    }

    /// <summary>
    /// CARD-0662: the 0.156.1 signed-out screen offers "1. Sign in with ChatGPT / 2. Sign in with
    /// Device Code / 3. Provide your own API key" above "Press enter to continue", so it must be
    /// matched here, before <see cref="ContainsBlockingUpdate"/> claims that footer.
    /// </summary>
    private static bool ContainsSignIn(string text) =>
        text.Contains("Please sign in", StringComparison.OrdinalIgnoreCase)
        || text.Contains("Sign in to continue", StringComparison.OrdinalIgnoreCase)
        || text.Contains("sign in to", StringComparison.OrdinalIgnoreCase)
        || text.Contains("Sign in with ChatGPT", StringComparison.OrdinalIgnoreCase)
        || text.Contains("Sign in with Device Code", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsSandboxOrInputDisabled(string text) =>
        text.Contains("sandbox setup", StringComparison.OrdinalIgnoreCase)
        || text.Contains("Set up the Codex agent sandbox", StringComparison.OrdinalIgnoreCase)
        || text.Contains("input disabled", StringComparison.OrdinalIgnoreCase)
        || text.Contains("input is disabled", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// CARD-0777: 0.156.1 and 0.158.0 draw the update modal with an "enter continue · esc skip"
    /// footer, not "Press enter to continue", so "Skip until next version" (an option only the
    /// modal offers, never the dismissed-version banner above a live composer) also marks it.
    /// </summary>
    private static bool ContainsBlockingUpdate(string text) =>
        text.Contains("Press enter to continue", StringComparison.OrdinalIgnoreCase)
        || IsMeasuredUpdatePicker(text);

    internal static bool IsMeasuredUpdatePicker(string text) =>
        text.Contains("Update available", StringComparison.OrdinalIgnoreCase)
        && text.Contains("Skip until next version", StringComparison.OrdinalIgnoreCase);

    private static string StripBox(string line)
    {
        var t = line.Trim();
        t = t.Trim('│', '|', '┃', '╭', '╮', '╰', '╯', '─', '━');
        return t.Trim();
    }
}

/// <summary>
/// CARD-0574 D-2: elapsed-time settle tracker. No I/O; callers pass elapsed ticks.
/// </summary>
public sealed class CodexReadyTracker
{
    private readonly TimeSpan _settle;
    private TimeSpan? _candidateSince;
    private string? _region;
    private int _positiveObservations;

    public CodexReadyTracker(TimeSpan settle)
    {
        _settle = settle < TimeSpan.Zero ? TimeSpan.Zero : settle;
    }

    public CodexStartupReason LastReason { get; private set; } = CodexStartupReason.Unknown;
    public bool McpEverSeen { get; private set; }

    public bool Observe(CodexStartupObservation observation, TimeSpan elapsed)
    {
        if (observation.McpVisible)
            McpEverSeen = true;
        LastReason = observation.Reason;

        if (!observation.IsReadyCandidate)
        {
            _candidateSince = null;
            _region = null;
            _positiveObservations = 0;
            return false;
        }

        if (_region is not null && !string.Equals(_region, observation.NormalizedRegion, StringComparison.Ordinal))
        {
            _candidateSince = elapsed;
            _region = observation.NormalizedRegion;
            _positiveObservations = 1;
            LastReason = CodexStartupReason.Unknown;
            return false;
        }

        if (_candidateSince is null)
        {
            _candidateSince = elapsed;
            _region = observation.NormalizedRegion;
            _positiveObservations = 1;
            return false;
        }

        _positiveObservations++;
        if (_positiveObservations < 2)
            return false;
        return elapsed - _candidateSince.Value >= _settle;
    }

    public void Reset()
    {
        _candidateSince = null;
        _region = null;
        _positiveObservations = 0;
        LastReason = CodexStartupReason.Unknown;
    }
}

public sealed class CodexReadyWaitOptions
{
    public TimeSpan MaxWait { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(50);
    public TimeSpan BootStatusThreshold { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// CARD-2500: how long the trust dialog may stay on the current frame, accept still highlighted, after an Enter
    /// before the gate presses Enter again. codex-cli 0.177.4 on Windows lost the one Enter in 2 of 12 real launches.
    /// </summary>
    public TimeSpan TrustEnterRetryInterval { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>CARD-2500: the most Enters the gate sends to the trust dialog in one wait, the first included.</summary>
    public int MaxTrustEnters { get; init; } = 3;

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    public Action<string>? OnDiagnostic { get; init; }
    public Action<int>? OnBootStatusThreshold { get; init; }

    /// <summary>
    /// CARD-0777: the last frame the gate observed, handed over once when the wait ends not-ready
    /// (null when no snapshot was ever read). Kept out of <see cref="OnDiagnostic"/> on purpose:
    /// log lines stay bounded and screen-free (CARD-0574 R-56); the caller stores the frame.
    /// </summary>
    public Action<CodexStartupSnapshot?>? OnNotReadyFrame { get; init; }
}

/// <summary>
/// CARD-0574: one bounded positive-ready wait. Snapshot, trust write and exit delegates only.
/// </summary>
public static class CodexReadyWait
{
    public static async Task<bool> WaitAsync(
        Func<CancellationToken, Task<CodexStartupSnapshot?>> snapshotAsync,
        CodexReadyWaitOptions options,
        Func<string, CancellationToken, Task>? writeAsync = null,
        Func<bool>? isExited = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshotAsync);
        ArgumentNullException.ThrowIfNull(options);

        var time = options.TimeProvider ?? TimeProvider.System;
        ct.ThrowIfCancellationRequested();
        if (isExited?.Invoke() == true)
            return false;
        if (options.MaxWait <= TimeSpan.Zero)
        {
            options.OnDiagnostic?.Invoke("codex-startup not-ready reason=deadline elapsedMs=0 mcpSeen=false");
            return false;
        }

        var started = time.GetUtcNow();
        var deadline = started + options.MaxWait;
        var tracker = new CodexReadyTracker(options.Settle);
        var trustEnters = 0;
        var lastTrustEnterAt = DateTimeOffset.MinValue;
        var dismissedUpdate = false;
        var warnedBoot = false;
        CodexStartupSnapshot? lastSnapshot = null;
        var poll = options.PollInterval <= TimeSpan.Zero
            ? TimeSpan.FromMilliseconds(50)
            : options.PollInterval;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (isExited?.Invoke() == true)
            {
                LogFinal(options, tracker, started, time, success: false, lastSnapshot);
                return false;
            }

            var now = time.GetUtcNow();
            var remaining = deadline - now;
            if (remaining <= TimeSpan.Zero)
            {
                LogFinal(options, tracker, started, time, success: false, lastSnapshot);
                return false;
            }

            CodexStartupSnapshot? snapshot;
            try
            {
                snapshot = await ReadBoundedAsync(snapshotAsync, time, remaining, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                LogFinal(options, tracker, started, time, success: false, lastSnapshot);
                return false;
            }

            lastSnapshot = snapshot ?? lastSnapshot;
            ct.ThrowIfCancellationRequested();
            if (isExited?.Invoke() == true)
            {
                LogFinal(options, tracker, started, time, success: false, lastSnapshot);
                return false;
            }

            now = time.GetUtcNow();
            if (now >= deadline)
            {
                LogFinal(options, tracker, started, time, success: false, lastSnapshot);
                return false;
            }

            if (snapshot is null)
            {
                tracker.Observe(CodexStartupObservation.NotReady(CodexStartupReason.Unknown), now - started);
            }
            else
            {
                var screen = snapshot.RenderedScreen ?? "";
                if (CodexTrustPromptDetector.IsVisibleOnCurrentScreen(screen)
                    && trustEnters < Math.Max(1, options.MaxTrustEnters))
                {
                    // CARD-0662: Enter takes the highlighted option; never send it while the
                    // highlight is off the accept option (0.156.1's other option is "Quit").
                    // CARD-2500: a lost Enter leaves the same dialog on screen; press again only
                    // after the retry interval, and never more than MaxTrustEnters in all.
                    if (writeAsync is null || !CodexTrustPromptDetector.IsAcceptSelectedOnCurrentScreen(screen)
                        || (trustEnters > 0 && now - lastTrustEnterAt < options.TrustEnterRetryInterval))
                    {
                        tracker.Observe(
                            CodexStartupObservation.NotReady(CodexStartupReason.Trust),
                            now - started);
                    }
                    else
                    {
                        remaining = deadline - time.GetUtcNow();
                        if (remaining <= TimeSpan.Zero)
                        {
                            LogFinal(options, tracker, started, time, success: false, lastSnapshot);
                            return false;
                        }

                        try
                        {
                            await WriteBoundedAsync(writeAsync, "\r", time, remaining, ct);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            LogFinal(options, tracker, started, time, success: false, lastSnapshot);
                            return false;
                        }

                        trustEnters++;
                        lastTrustEnterAt = time.GetUtcNow();
                        if (trustEnters > 1)
                            options.OnDiagnostic?.Invoke($"codex-startup trust-enter-retry attempt={trustEnters}");
                        tracker.Reset();
                        continue;
                    }
                }
                else
                {
                    var observation = CodexStartupScreen.Classify(screen, snapshot.RawOutput);
                    if (!dismissedUpdate
                        && observation.Reason == CodexStartupReason.BlockingUpdate
                        && CodexStartupScreen.IsMeasuredUpdatePicker(screen)
                        && writeAsync is not null)
                    {
                        // Keep the measured blocker as the timeout reason even if Escape
                        // consumes the remaining budget before another frame is read.
                        tracker.Reset();
                        tracker.Observe(observation, now - started);
                        remaining = deadline - time.GetUtcNow();
                        if (remaining <= TimeSpan.Zero)
                        {
                            LogFinal(options, tracker, started, time, success: false, lastSnapshot);
                            return false;
                        }

                        try
                        {
                            // The update picker's footer says "esc skip". Answer it once, then
                            // require fresh positive readiness after the screen changes.
                            await WriteBoundedAsync(writeAsync, "\u001b", time, remaining, ct);
                        }
                        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                        {
                            LogFinal(options, tracker, started, time, success: false, lastSnapshot);
                            return false;
                        }

                        dismissedUpdate = true;
                        options.OnDiagnostic?.Invoke(
                            $"codex-startup update-picker escape-sent elapsedMs={(int)(time.GetUtcNow() - started).TotalMilliseconds}");
                        continue;
                    }

                    var elapsed = time.GetUtcNow() - started;
                    if (observation.McpVisible || tracker.McpEverSeen)
                    {
                        if (!warnedBoot
                            && options.BootStatusThreshold > TimeSpan.Zero
                            && elapsed >= options.BootStatusThreshold
                            && tracker.McpEverSeen)
                        {
                            warnedBoot = true;
                            options.OnBootStatusThreshold?.Invoke((int)options.BootStatusThreshold.TotalMilliseconds);
                        }
                    }

                    if (tracker.Observe(observation, elapsed))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (isExited?.Invoke() == true)
                        {
                            LogFinal(options, tracker, started, time, success: false, lastSnapshot);
                            return false;
                        }

                        if (time.GetUtcNow() >= deadline)
                        {
                            LogFinal(options, tracker, started, time, success: false, lastSnapshot);
                            return false;
                        }

                        options.OnDiagnostic?.Invoke(
                            $"codex-startup ready reason=positive-settle elapsedMs={(int)(time.GetUtcNow() - started).TotalMilliseconds} mcpSeen={tracker.McpEverSeen}");
                        return true;
                    }
                }
            }

            now = time.GetUtcNow();
            remaining = deadline - now;
            if (remaining <= TimeSpan.Zero)
            {
                LogFinal(options, tracker, started, time, success: false, lastSnapshot);
                return false;
            }

            var delay = poll < remaining ? poll : remaining;
            try
            {
                await Task.Delay(delay, time, ct);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                LogFinal(options, tracker, started, time, success: false, lastSnapshot);
                return false;
            }
        }
    }

    private static void LogFinal(
        CodexReadyWaitOptions options,
        CodexReadyTracker tracker,
        DateTimeOffset started,
        TimeProvider time,
        bool success,
        CodexStartupSnapshot? lastSnapshot = null)
    {
        var elapsedMs = (int)(time.GetUtcNow() - started).TotalMilliseconds;
        if (success)
        {
            options.OnDiagnostic?.Invoke(
                $"codex-startup ready reason=positive-settle elapsedMs={elapsedMs} mcpSeen={tracker.McpEverSeen}");
            return;
        }

        options.OnDiagnostic?.Invoke(
            $"codex-startup not-ready reason={tracker.LastReason} elapsedMs={elapsedMs} mcpSeen={tracker.McpEverSeen}");
        options.OnNotReadyFrame?.Invoke(lastSnapshot);
    }

    private static async Task<CodexStartupSnapshot?> ReadBoundedAsync(
        Func<CancellationToken, Task<CodexStartupSnapshot?>> snapshotAsync,
        TimeProvider time,
        TimeSpan remaining,
        CancellationToken caller)
    {
        using var gate = CancellationTokenSource.CreateLinkedTokenSource(caller);
        var read = snapshotAsync(gate.Token);
        var timeout = Task.Delay(remaining, time, gate.Token);
        var done = await Task.WhenAny(read, timeout);
        if (done == read)
        {
            await gate.CancelAsync();
            return await read;
        }

        await gate.CancelAsync();
        try { await read; }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested) { }
        caller.ThrowIfCancellationRequested();
        throw new OperationCanceledException(gate.Token);
    }

    private static async Task WriteBoundedAsync(
        Func<string, CancellationToken, Task> writeAsync,
        string input,
        TimeProvider time,
        TimeSpan remaining,
        CancellationToken caller)
    {
        using var gate = CancellationTokenSource.CreateLinkedTokenSource(caller);
        var write = writeAsync(input, gate.Token);
        var timeout = Task.Delay(remaining, time, gate.Token);
        var done = await Task.WhenAny(write, timeout);
        if (done == write)
        {
            await gate.CancelAsync();
            await write;
            return;
        }

        await gate.CancelAsync();
        try { await write; }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested) { }
        caller.ThrowIfCancellationRequested();
        throw new OperationCanceledException(gate.Token);
    }
}
