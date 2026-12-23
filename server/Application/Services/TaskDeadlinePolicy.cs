using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// How long an OPEN task is allowed to run, and which clock says so (CARD-0020 S2/S3). One
/// implementation, shared by the sweep that acts on it (<c>AgentTaskDispatcher.FailOverdueTasksAsync</c>)
/// and the projection that previews it (<c>AttentionService</c>, <see cref="AttentionKind.Overdue"/>)
/// — the same reason <c>AgentTaskLiveness</c> is shared by the dead-session pair: a row the view
/// shows that the sweep would not fail (or the reverse) is a defect with no single place to fix it.
///
/// <para><b>Codex <c>token_count</c> holds the model-wait clock without becoming a transcript
/// row.</b> After the boot substitution, a phase that is still
/// <see cref="DeadlineKind.ModelWait"/> ages from the later of the last transcript timestamp and
/// <c>AgentSession.CodexTokenCountAt</c>, still capped at this task's own age. The heartbeat does
/// not move the boot notice, the local-tool clock, the role ceiling, or <see cref="DescribeLast"/>.
/// A null column leaves Claude and Grok on the transcript clock. Silence of both signals still
/// fails at the same model-wait limit, and this type still does not kill the session.</para>
///
/// <para><b>Two clocks, and the tighter one wins.</b> The hard ceiling
/// (<c>RolePolicyEntry.TimeoutMinutes</c>, 240) counts time since dispatch outside completed
/// Blocked intervals. Working holds still count. A Review round 2 or 3 with a prior Found or Clean verdict uses
/// <c>RolePolicyEntry.ShortTimeoutMinutes</c> (60, source <c>shortReview</c>) in that place when
/// create passed no ceiling; the role <c>TimeoutMinutes</c> stays 240. The phase deadline (20 min model wait / 90 min local execution)
/// is a TIGHTENING of it, not a replacement: it only ever applies while the session is mid-turn,
/// which is precisely the case <see cref="AttentionKind.PastExpectedIdle"/> declines by
/// construction ("a session that is mid-turn is never listed for being slow"). The two conditions
/// therefore partition the open tasks between them rather than overlapping.</para>
///
/// <para><b>The phase is read ONLY through the shared working verdict</b>
/// (<c>SessionMessageQueueService.IsWorkingAsync</c>). The last entry's <c>Kind</c> is not a phase
/// signal on its own: <c>UserPrompt</c> carries at least four different things and three of them
/// mean no API call is coming (a <c>&lt;local-command-stdout&gt;</c> record, an interrupt marker, a
/// compaction continuation prompt — CARD-0041). Measured 2026-08-20: every one of the six longest
/// <c>UserPrompt</c>-headed gaps in ten days, up to 45.5 HOURS, was a <c>/compact</c> housekeeping
/// record, so a deadline keyed on raw Kind would have failed three healthy sessions 45 hours early.
/// <c>IsWorkingAsync</c> already excludes all three, and it is the THIRD implementation of that rule
/// — a fourth would be a defect by this repo's own standing rule. Kind is used only to pick WHICH
/// deadline applies once working is true.</para>
///
/// <para><b>Read-only and side-effect free.</b> Nothing here fails, kills, settles or writes; it
/// answers "which deadline, how far through it" and the caller decides. Both callers pull the
/// transcript first (CARD-0055) — this reads whatever the caller has already made current.</para>
/// </summary>
internal static class TaskDeadlinePolicy
{
    /// <summary>
    /// How far through a deadline a task must be before it is worth SAYING anything. The attention
    /// projection lists it here; the sweep still only acts at 1.0. It is the same relationship
    /// <c>NeverStartedGrace</c> (2 min) has with <c>DeliveryFailTimeoutMinutes</c> (10) — surface
    /// the condition while it is still recoverable, rather than reporting it afterwards in the
    /// failure list.
    /// </summary>
    internal const double PreviewFraction = 0.8;

    internal enum DeadlineKind
    {
        /// <summary>The role's hard wall-clock ceiling, measured from <c>DispatchedAt</c>.</summary>
        Ceiling = 0,

        /// <summary>Mid-turn with the model owing the next token.</summary>
        ModelWait = 1,

        /// <summary>Mid-turn with a local tool (build, test suite, grep) owing its result.</summary>
        LocalExecution = 2,

        /// <summary>
        /// The BOOT turn: the session has produced nothing at all since its own first prompt, so
        /// the model owes its FIRST token (CARD-0353 S1). A tightening of
        /// <see cref="ModelWait"/> for NOTICE only: since CARD-1151 its breach is detection
        /// (<see cref="BootStallPolicy"/>), never a failure, stop or retry.
        /// </summary>
        BootModelWait = 3,
        ProviderInputWait = 4,
    }

    /// <summary>
    /// The session's last transcript entry, with <paramref name="At"/> already resolved to the
    /// record's own <c>Timestamp</c> where it has one and its arrival <c>CreatedAt</c> otherwise.
    /// </summary>
    internal sealed record LastEntry(long Sequence, string Kind, DateTime At);

    /// <param name="Elapsed">
    /// Time spent against this deadline: wall clock since dispatch for the ceiling, or the phase's
    /// age capped at this task's own age. A boot phase ages from the accepted prompt. Other phases
    /// use transcript activity, with the Codex heartbeat also considered for model wait.
    /// </param>
    /// <param name="Summary">
    /// One line naming the clock, the phase and the last entry's age — the failure reason and the
    /// attention headline are the same sentence, so a row and the failure it becomes read alike.
    /// </param>
    internal sealed record Verdict(
        DeadlineKind Kind,
        TimeSpan Limit,
        TimeSpan Elapsed,
        string? Phase,
        TimeSpan? LastEntryAge,
        string Summary)
    {
        /// <summary>The deadline has been passed. Only this may fail a task.</summary>
        internal bool Breached => Limit > TimeSpan.Zero && Elapsed >= Limit;

        /// <summary>0..1+ against the limit. The tighter of two clocks is the one further through.</summary>
        internal double Fraction =>
            Limit <= TimeSpan.Zero ? 0d : Elapsed.TotalSeconds / Limit.TotalSeconds;

        /// <summary>Worth surfacing to a human, whether or not it has fired yet.</summary>
        internal bool WorthSurfacing => Fraction >= PreviewFraction;

        /// <summary>
        /// CARD-1151 D-1. The unresolved boot episode behind this verdict, whichever clock won;
        /// null when the boot predicate positively answered (a model row since the launch clock,
        /// or no ACCEPTED prompt: a queued-only one never counts, R1). Non-null means the task is
        /// detection only.
        /// </summary>
        internal BootStallFacts? Boot { get; init; }
        internal Verdict? PhaseDeadline { get; init; }
        internal Verdict? CeilingDeadline { get; init; }
        internal bool Working { get; init; }
    }

    /// <summary>
    /// The role's ceiling in minutes. A role with no <c>RolePolicy</c> entry (<c>Custom</c>,
    /// <c>Check</c>) falls back to <see cref="DelegationSettings.DefaultTimeoutMinutes"/>, mirroring
    /// how <c>DefaultLevel</c> already covers an unlisted role: unconfigured is not unwatched.
    /// </summary>
    internal static int CeilingMinutes(DelegationSettings settings, AgentTaskRole role) =>
        settings.RolePolicy.TryGetValue(role.ToString(), out var policy)
            ? policy.TimeoutMinutes
            : settings.DefaultTimeoutMinutes;

    internal static async Task<Dictionary<Guid, TimeSpan>> PausesAsync(
        ITaskDeadlineStore store, IReadOnlyList<AgentTask> tasks, DateTime now, CancellationToken ct)
    {
        var resumed = tasks.Where(t => t.DispatchedAt != null && t.AgentSessionId != null
            && (t.RepliedAtSequence != null || t.RepliedAt >= t.DispatchedAt)).ToDictionary(t => t.Id);
        if (resumed.Count == 0) return [];

        var events = await store.ListBlockIntervalsAsync(resumed.Keys.ToArray(), now, ct);
        var pauses = new Dictionary<Guid, TimeSpan>();
        foreach (var group in events.GroupBy(e => e.TaskId))
        {
            var dispatch = resumed[group.Key].DispatchedAt;
            DateTime? start = null;
            var total = TimeSpan.Zero;
            foreach (var e in group)
            {
                if (e.At < dispatch) continue;
                if (e.Type is AgentTaskEventType.Blocked or AgentTaskEventType.Conflicted)
                    start ??= e.At;
                else if (start is { } from && e.Reply is { } reply)
                {
                    var prefix = BlockedNote.RepliedContinuePrefix;
                    if (reply.StartsWith(prefix, StringComparison.Ordinal)) reply = reply[prefix.Length..];
                    if (!BlockedQuestion.IsBlockedAnswer(reply)) continue;
                    total += e.At - from;
                    start = null;
                }
            }
            pauses[group.Key] = total;
        }
        return pauses;
    }

    internal static async Task<TimeSpan> PauseAsync(
        ITaskDeadlineStore store, AgentTask task, DateTime now, CancellationToken ct) =>
        (await PausesAsync(store, [task], now, ct)).GetValueOrDefault(task.Id);

    internal static TimeSpan Charged(DateTime dispatched, DateTime now, TimeSpan paused) =>
        NonNegative(now - dispatched - paused);

    internal static string PauseSummary(TimeSpan paused) =>
        $"Role ceiling excludes time Blocked ({(long)paused.TotalMinutes} min paused).";

    /// <summary>
    /// The tightest deadline this task is closest to breaching, or null when none is armed, none
    /// applies, or the task is nowhere near one yet.
    /// </summary>
    internal static async Task<Verdict?> EvaluateAsync(
        ITaskDeadlineStore store, AgentTask task, DateTime now, DelegationSettings settings, CancellationToken ct, TaskProviderWaitFacts? providerWait = null,
        TimeSpan? paused = null)
    {
        if (task.Status == AgentTaskStatus.Blocked || task.AgentSessionId is not Guid sessionId || task.DispatchedAt is not DateTime dispatched)
            return null;
        if (providerWait is not null && (!providerWait.Fresh(now)
            || providerWait.Binding.TaskId != task.Id || providerWait.Binding.Attempt != task.Attempt
            || providerWait.Binding.SessionId != sessionId || providerWait.Binding.DispatchedAt != dispatched))
            providerWait = null;
        if (await store.GrokRulesUnsettledAsync(sessionId, ct)) return null;

        var ceiling = TimeSpan.FromMinutes(CeilingHoldFacts.Bound(task, settings));
        var modelWait = Minutes(settings.ModelWaitDeadlineMinutes);
        var localExecution = Minutes(settings.LocalExecutionDeadlineMinutes);
        var bootWait = Minutes(settings.BootModelWaitDeadlineMinutes);
        if (ceiling <= TimeSpan.Zero && modelWait <= TimeSpan.Zero
            && localExecution <= TimeSpan.Zero && bootWait <= TimeSpan.Zero)
            return null;

        var elapsed = NonNegative(now - dispatched);

        // Every deadline's elapsed time is capped at the time since dispatch. A task below the
        // preview threshold of the smallest armed limit can skip the transcript reads.
        var smallest = SmallestArmed(ceiling, modelWait, localExecution, bootWait);
        if (smallest <= TimeSpan.Zero || elapsed < smallest * PreviewFraction)
            return null;

        var last = await LoadLastEntryAsync(store, sessionId, ct);
        var lastAge = last is null ? (TimeSpan?)null : NonNegative(now - last.At);

        // CARD-1151 D-1: the boot predicate is read at most once per evaluation and its facts ride
        // on whichever verdict wins.
        BootStallFacts? bootFacts = null;
        var bootRead = false;
        async Task<BootStallFacts?> ReadBootAsync()
        {
            bootRead = true;
            var launch = await LoadLaunchAsync(store, task, sessionId, ct);
            var turn = await BootReplyWatch.LoadBootTurnAsync(store.BootReplies, sessionId, launch.Clock, ct);
            bootFacts = turn is null
                ? null
                : BootStallPolicy.Facts(
                    launch.StartedAt, launch.Clock, turn,
                    settings.BootModelWaitDeadlineMinutes, settings.ModelWaitDeadlineMinutes);
            return bootFacts;
        }

        Verdict? best = null;
        Verdict? phaseDeadline = null;
        if (ceiling > TimeSpan.Zero)
        {
            var pause = paused ?? await PauseAsync(store, task, now, ct);
            var charged = Charged(dispatched, now, pause);
            best = new Verdict(
                DeadlineKind.Ceiling, ceiling, charged, last?.Kind, lastAge,
                $"Ran {Duration(charged)} against the {ceiling.TotalMinutes:0.##}-minute ceiling for "
                + $"role {task.Role}. {DescribeLast(last, lastAge)} {PauseSummary(pause)}");
        }
        var ceilingDeadline = best;
        var working = last is not null && await store.IsWorkingAsync(sessionId, ct);

        // The phase arm. Working is asked BEFORE Kind is looked at, and only for a task that could
        // actually be near a phase deadline — see the class comment for why that order is the whole
        // point rather than an optimisation.
        var phaseLimitFloor = SmallestArmed(modelWait, localExecution, bootWait);
        if (last is not null
            && lastAge is TimeSpan age
            && phaseLimitFloor > TimeSpan.Zero
            && working)
        {
            var (phaseKind, phaseLimit) = ClassifyPhase(last.Kind, modelWait, localExecution);
            if (phaseKind == DeadlineKind.LocalExecution && providerWait is { IsWait: true })
                phaseKind = DeadlineKind.ProviderInputWait;

            // A title can surface a boot deadline when the accepted prompt still awaits a reply
            // (CARD-0356). The title remains the diagnostic tail. General model wait still reads
            // the facts when the boot notice is disabled for detection-only handling (CARD-1151).
            var phaseAge = age;
            if ((phaseKind == DeadlineKind.ModelWait || (last.Kind == TranscriptKinds.TurnTitle && bootWait > TimeSpan.Zero))
                && await ReadBootAsync() is { } boot
                && bootWait > TimeSpan.Zero)
            {
                (phaseKind, phaseLimit) = (DeadlineKind.BootModelWait, bootWait);
                phaseAge = NonNegative(now - boot.PromptAt);
            }

            if (phaseLimit > TimeSpan.Zero)
            {
                // A warm delegate's session carries the PREVIOUS task's tail, so the phase clock is
                // capped at this task's own age: nothing is ever failed for a stall it inherited.
                var phaseElapsed = Smaller(phaseAge, elapsed);
                if (phaseKind == DeadlineKind.ModelWait)
                {
                    var heartbeat = await store.LoadCodexTokenCountAsync(sessionId, ct);
                    if (heartbeat is DateTime hb)
                    {
                        phaseElapsed = ModelWaitElapsed(now, dispatched, last.At, hb);
                    }
                }
                var label = phaseKind switch
                {
                    DeadlineKind.BootModelWait => "waiting on the model's FIRST token",
                    DeadlineKind.ModelWait => "waiting on the model",
                    _ => "waiting on a local tool",
                };
                var candidate = new Verdict(
                    phaseKind, phaseLimit, phaseElapsed, last.Kind, lastAge,
                    $"Mid-turn and {label} for {Duration(phaseElapsed)}, against a "
                    + $"{(int)phaseLimit.TotalMinutes}-minute deadline. {DescribeLast(last, lastAge)}"
                    + (phaseKind == DeadlineKind.BootModelWait
                        ? " No qualifying boot-model reply since its own prompt"
                          + " (the check ignores Grok rules-turn responses) — this is a boot turn."
                        : string.Empty));
                if (phaseKind == DeadlineKind.ProviderInputWait)
                    candidate = candidate with { Summary = $"Mid-turn with a current Claude {providerWait!.DialogLabel}. The local-tool clock is {Duration(phaseElapsed)}, against its {(int)phaseLimit.TotalMinutes}-minute budget. Tool execution is not confirmed. {DescribeLast(last, lastAge)}" };
                phaseDeadline = candidate;
                best = Select(ceilingDeadline, candidate);
            }
        }

        if (best is not { WorthSurfacing: true })
            return null;

        // A verdict the caller may act on carries the boot identity whichever clock won: a role
        // ceiling, an earlier custom ceiling, or a non-boot phase. Only read here when the phase
        // arm did not already answer, so it costs nothing on the ordinary preview path.
        if (!bootRead && last is not null)
            await ReadBootAsync();
        if (providerWait is { IsWait: true } && best.Kind != DeadlineKind.ProviderInputWait)
            best = best with { Summary = best.Summary + " " + providerWait.Diagnosis };
        return best with { Boot = bootFacts, PhaseDeadline = phaseDeadline, CeilingDeadline = ceilingDeadline, Working = working };
    }

    // A real overdue phase is never hidden by a larger ceiling fraction.
    internal static Verdict? Select(Verdict? ceiling, Verdict? phase) =>
        phase is { Breached: true, Kind: DeadlineKind.ModelWait or DeadlineKind.LocalExecution or DeadlineKind.ProviderInputWait } ? phase
        : ceiling is null || phase is not null && phase.Fraction > ceiling.Fraction ? phase : ceiling;

    internal static TimeSpan ModelWaitElapsed(DateTime now, DateTime dispatched, DateTime lastAt, DateTime? heartbeat) =>
        Smaller(NonNegative(now - (heartbeat is { } hb && hb > lastAt ? hb : lastAt)), NonNegative(now - dispatched));

    /// <summary>
    /// Which ordinary phase deadline a mid-turn session's last entry selects. An unrecognised
    /// tail gets the role ceiling. <see cref="EvaluateAsync"/> checks a <c>TurnTitle</c> tail
    /// separately for an unresolved boot prompt.
    /// </summary>
    internal static (DeadlineKind Kind, TimeSpan Limit) ClassifyPhase(
        string kind, TimeSpan modelWait, TimeSpan localExecution) => kind switch
        {
            // The model owes the next token. Four kinds, one phase: after a prompt or a tool result
            // it is the first token that is late, and mid-stream (Thinking/AssistantText) it is the
            // next chunk — measured maxima 217 s, 1 478 s, 33 s and 146 s respectively.
            TranscriptKinds.UserPrompt
                or TranscriptKinds.ToolResult
                or TranscriptKinds.Thinking
                or TranscriptKinds.AssistantText => (DeadlineKind.ModelWait, modelWait),

            // A local tool is running. Legitimately long — a build or a test suite — which is the
            // whole reason a flat timeout is wrong: measured max 5 311 s.
            TranscriptKinds.ToolCall => (DeadlineKind.LocalExecution, localExecution),

            _ => (DeadlineKind.Ceiling, TimeSpan.Zero),
        };

    /// <summary>
    /// The clock a boot turn is measured from: <c>max(DispatchedAt, LaunchResumedAt)</c>
    /// (CARD-0340 S2). A launch the reconciler resumed starts its boot turn at the resume, not at
    /// the original dispatch — otherwise a restart longer than the boot deadline would fail a
    /// session that had only just been handed its prompt.
    /// </summary>
    internal static async Task<DateTime> LaunchClockAsync(
        ITaskDeadlineStore store, AgentTask task, Guid sessionId, CancellationToken ct) =>
        (await LoadLaunchAsync(store, task, sessionId, ct)).Clock;

    /// <summary>
    /// <see cref="LaunchClockAsync"/> plus the session row's accepted generation, in the same one
    /// query. The generation is null when the row is missing.
    /// </summary>
    private static async Task<(DateTime Clock, DateTime? StartedAt)> LoadLaunchAsync(
        ITaskDeadlineStore store, AgentTask task, Guid sessionId, CancellationToken ct)
    {
        var row = await store.LoadLaunchAsync(sessionId, ct);
        return (LaunchClock(task.DispatchedAt, row?.LaunchResumedAt), row?.StartedAt);
    }

    /// <summary>
    /// <c>max(DispatchedAt, LaunchResumedAt)</c> over values the caller already holds. The boot
    /// warning writer re-derives it from the locked rows (CARD-1151 R2), so both read one rule.
    /// </summary>
    internal static DateTime LaunchClock(DateTime? dispatchedAt, DateTime? launchResumedAt)
    {
        var clock = dispatchedAt ?? DateTime.MinValue;
        return launchResumedAt is DateTime at && at > clock ? at : clock;
    }

    /// <summary>
    /// The session's last transcript entry, with the timestamp tie-break.
    ///
    /// <para>Stored sequences are ARRIVAL-ordered, not time-ordered: a backfill rebases entries it
    /// missed past the session's max, so the row with the highest <c>Sequence</c> is not always the
    /// newest. Measured 2026-08-20 over 71 801 entries: 195 adjacent pairs (0.27%) run backwards in
    /// time, 72 of them by more than a minute. Sequence stays the default verdict — same as
    /// <c>IsWorkingAsync</c> — and a strictly later timestamp overrides it, which is the direction
    /// that can only ever make a stall look YOUNGER and so can only ever withhold a failure.</para>
    /// </summary>
    internal static async Task<LastEntry?> LoadLastEntryAsync(
        ITaskDeadlineStore store, Guid sessionId, CancellationToken ct)
    {
        var entry = await store.LoadLastEntryAsync(sessionId, ct);
        return entry is null ? null : new LastEntry(entry.Sequence, entry.Kind, entry.At);
    }

    /// <summary>The phase clause both the failure reason and the attention row end with.</summary>
    internal static string DescribeLast(LastEntry? last, TimeSpan? age) =>
        last is null
            ? "The session has never written a transcript entry."
            : $"Last transcript entry: {last.Kind}"
              + (age is TimeSpan a ? $", {Duration(a)} ago." : ".");

    internal static string Duration(TimeSpan span)
    {
        span = NonNegative(span);
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}h{span.Minutes:00}m"
            : $"{(int)span.TotalMinutes}m";
    }

    private static TimeSpan Minutes(int minutes) =>
        minutes <= 0 ? TimeSpan.Zero : TimeSpan.FromMinutes(minutes);

    private static TimeSpan NonNegative(TimeSpan span) => span < TimeSpan.Zero ? TimeSpan.Zero : span;

    private static TimeSpan Smaller(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <summary>The smallest ARMED limit; <see cref="TimeSpan.Zero"/> when none is armed.</summary>
    private static TimeSpan SmallestArmed(params TimeSpan[] limits)
    {
        var smallest = TimeSpan.Zero;
        foreach (var limit in limits)
        {
            if (limit <= TimeSpan.Zero)
                continue;
            if (smallest <= TimeSpan.Zero || limit < smallest)
                smallest = limit;
        }

        return smallest;
    }
}
