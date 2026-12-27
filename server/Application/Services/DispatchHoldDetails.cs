using System.Globalization;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Stable dispatcher-hold detail strings (CARD-0535 / CARD-0537). Ages and counters must not appear
/// in Held details — <c>TraceHeldAsync</c> dedupes on exact text.
/// </summary>
public static class DispatchHoldDetails
{
    public const string WarningPrefix = "Warning:";
    public const string ErrorPrefix = "Error:";
    public const string RoutingPinPrefix = "routing pin not before";

    public const string SiblingInspectionPending = "Held: same-card base inspection is pending.";
    public const string SiblingInspectionCapacity = "Held: same-card base inspection capacity is occupied.";
    public const string SiblingIntegrationUnknown = "Held: same-card pending integration could not be inspected.";

    public const string LeaseOccupiedUnknown =
        "Held: repository mutation lease is occupied by another process (no running land on this repository; a worktree creation, gated commit, verification cleanup or another server instance holds landing.lock).";

    public static string ConcurrencyCap(int max) =>
        $"Held: concurrency cap reached ({max} process-spawning tasks running); waiting for a slot.";

    /// <summary>
    /// CARD-1478. Exact text is the dedupe key. A stale or missing sample says availableMb=unknown
    /// rather than repeating a number that is not a current reading.
    /// </summary>
    public static string DesktopLaunchMemory(string freshness, DateTimeOffset? sampleAt, long? availableMb, int floorMb)
    {
        var at = sampleAt is { } observed ? observed.ToString("O") : "unknown";
        var available = availableMb is long mb ? mb.ToString(CultureInfo.InvariantCulture) : "unknown";
        return $"desktop_launch_memory: freshness={freshness} sampleAt={at} availableMb={available} floorMb={floorMb.ToString(CultureInfo.InvariantCulture)}";
    }

    public static string LeaseHeldByLand(
        string holderShort, string holderTitle, string requestShort, DateTime startedAt)
    {
        var title = holderTitle.Length <= 60 ? holderTitle : holderTitle[..60];
        return $"Held: repository mutation lease is held by the land of task {holderShort} ({title}); land request {requestShort}, admitted {startedAt:O}.";
    }

    public static string LeaseFenced(string reason) =>
        $"Held: repository mutation lease is fenced: {reason}.";

    /// <summary>CARD-2779. The same words <c>DescribeUnavailableAsync</c> writes for a window this server holds open.</summary>
    public const string VerificationRunningLead = "the landing of task ";

    public const string VerificationRunningMarker =
        "is running its verification build or waiting for a build slot, since ";

    public const string VerificationNoRecovery = "no recovery needed now";

    /// <summary>
    /// Minutes added to <see cref="LandingSettings.BuildSlotWaitMinutes"/> before a verification
    /// sentence is a fence. The slot wait covers admission; this covers the build.
    /// </summary>
    public const int HealthyVerificationBuildAllowanceMinutes = 60;

    /// <summary>
    /// A verification sentence younger than the slot wait plus
    /// <see cref="HealthyVerificationBuildAllowanceMinutes"/> is a running build.
    /// Default settings make that 90 minutes.
    /// </summary>
    public static TimeSpan HealthyVerificationLimit(int buildSlotWaitMinutes) =>
        TimeSpan.FromMinutes(Math.Max(0, buildSlotWaitMinutes) + HealthyVerificationBuildAllowanceMinutes);

    /// <summary>The limit from a default <see cref="LandingSettings"/>.</summary>
    public static readonly TimeSpan HealthyVerificationMaxAge =
        HealthyVerificationLimit(new LandingSettings().BuildSlotWaitMinutes);

    /// <summary>
    /// CARD-0743: <paramref name="step"/> is the holder's current landing step. The text carries the step's fixed
    /// start, never its age, so it changes once per step. A null step leaves the sentence without that clause.
    /// </summary>
    public static string LeaseHeldByOwner(
        Guid? taskId, string? purpose, DateTimeOffset? acquiredAt, LandingCurrentStep? step = null)
    {
        var who = taskId is Guid id ? id.ToString("N") : "none";
        var doing = step is null ? "" : $"; landing step: {step.Name}, since {step.Since:O}";
        return $"Held: repository mutation lease is occupied by task {who} purpose={purpose} acquired={acquiredAt:O}{doing}.";
    }

    public static string LeaseUnknownAdmissionWriter(string holderShort, string holderTitle, string requestShort)
    {
        var title = holderTitle.Length <= 60 ? holderTitle : holderTitle[..60];
        return $"Held: repository mutation lease owner is unknown; admission writer task {holderShort} ({title}); land request {requestShort}.";
    }

    public static string PinnedAgentParkedOn(
        string agentName, string parkedShort, AgentTaskStatus parkedStatus)
    {
        var text =
            $"Held: pinned agent '{agentName}' is not idle; it is parked on task {parkedShort} ({parkedStatus}).";
        if (parkedStatus == AgentTaskStatus.Blocked)
        {
            text +=
                $" That task is waiting for an answer: reply to it (scripts/antiphon delegate reply {parkedShort} \"...\") or cancel it (POST /api/agent-tasks/{parkedShort}/cancel); this follow-up dispatches when the agent is released to the pool.";
        }

        return text;
    }

    public static string PinnedAgentNoOpenTask(string agentName, AgentStatus agentStatus, Guid? agentId = null)
    {
        var stopRoute = agentId is Guid id
            ? $"POST /api/agents/{id:D}/stop"
            : "POST /api/agents/{id}/stop";
        return $"Held: pinned agent '{agentName}' is {agentStatus} with no open task and has not been released to the pool; stop it ({stopRoute}) to relaunch, or cancel this task.";
    }

    public static string StandingAgentBusy(
        string agentName, string busyShort, AgentTaskStatus busyStatus) =>
        $"Held: standing agent '{agentName}' is busy with task {busyShort} ({busyStatus}) on its live session.";

    /// <summary>CARD-0633 D-5 (b): prefix of <see cref="RemoteMirrorRequested"/>.</summary>
    public const string RemoteMirrorRequestedPrefix = "Held: remote workspace preparation is in flight";

    /// <summary>
    /// CARD-0633 D-5 (b): the branch push and runner mirror are running off the tick. The instant
    /// is the operation's start, so repeated ticks of one operation dedupe on the same text.
    /// </summary>
    public static string RemoteMirrorRequested(string runnerId, DateTime since) =>
        $"{RemoteMirrorRequestedPrefix} for runner '{runnerId}' (branch push and mirror requested {since:O}); the task dispatches once the mirror is recorded.";

    /// <summary>CARD-0633 D-5 (a) / D-6: a failed preparation's backoff is holding the task.</summary>
    public static string RemotePrepBackoff(string runnerId, int failures, DateTime notBefore) =>
        $"Held: remote workspace preparation for runner '{runnerId}' failed {failures} time(s) in a row; next attempt not before {notBefore:O}.";

    /// <summary>CARD-0633 D-5 (c): the runner is not connected or not dispatch-eligible.</summary>
    public static string RunnerUnavailable(string runnerId, string reason) =>
        $"Held: RunnerUnavailable: runner '{runnerId}' is not dispatch-eligible ({reason}); the task stays Queued.";

    internal const string WalledSessionPrefix = "Held: RunnerUnavailable: the end of session ";

    /// <summary>CARD-2806: a usage wall ended the previous attempt, and its stop is not confirmed.</summary>
    public static string WalledSession(Guid sessionId, string? runnerId, TimeSpan limit) =>
        $"{WalledSessionPrefix}{sessionId:D} on runner '{runnerId ?? "desktop"}' is not confirmed after a usage wall. The next "
        + $"attempt starts when it is. After {limit.TotalMinutes:0} minutes the task fails instead.";

    /// <summary>
    /// CARD-0727 D-8. A queued task whose runner is draining and has no eligible redirect.
    /// The redirect clause stays in the sentence so a later eligibility change dedupes on new text.
    /// </summary>
    public static string RunnerDraining(string runnerId, string? reason, string? redirectTo)
    {
        var why = string.IsNullOrWhiteSpace(reason) ? "no reason recorded" : reason.Trim();
        var redirect = string.IsNullOrWhiteSpace(redirectTo)
            ? "no redirect"
            : $"redirect '{redirectTo.Trim()}' is not accepting work";
        return $"Held: runner '{runnerId}' is draining ({why}); {redirect}";
    }

    /// <summary>
    /// CARD-0824 D-3: a slot-bound task on a draining runner moves only after that runner confirms the
    /// slot released. Stable text (no attempt counter) so the trace dedupes.
    /// </summary>
    public static string WorkspaceSlotReleasePending(string runnerId, string slotId, int generation, string? redirectTo) =>
        $"Held: {Antiphon.SessionRunner.Contracts.WorkspaceSlotCodes.ReleasePending}: runner '{runnerId}' has not confirmed the release of workspace slot {slotId} generation {generation}; the drain redirect to '{redirectTo}' waits for it.";

    /// <summary>
    /// Review f4c293bc D-1: the old runner answered <c>slot_unknown</c> the bounded number of times and is not asked
    /// again. The drain redirect waits for an operator to release the lease where it is held or record the release.
    /// </summary>
    public static string WorkspaceSlotReleaseStuck(string runnerId, string slotId, int generation, string? redirectTo) =>
        $"Held: {Antiphon.SessionRunner.Contracts.WorkspaceSlotCodes.ReleaseStuck}: runner '{runnerId}' does not know workspace slot {slotId} generation {generation}; the drain redirect to '{redirectTo}' waits for an operator to release the lease where it is held or record the release with POST {WorkspaceSlotReleaseService.RecordReleaseRoute(runnerId, slotId)}.";

    /// <summary>
    /// CARD-2140 S3a D-1, S3b-1 (d). A requeued direct slot task whose slot has been released, or whose release has been
    /// asked: it launches once the release pass returns it to the pending sentinel and a new slot is leased.
    /// </summary>
    public static string DirectSlotRearm(string slotId, int generation, bool released) =>
        $"Held: direct_slot_rearm_held: desktop workspace slot {slotId} generation {generation} "
        + (released ? "has been released" : "is being released")
        + "; this attempt leases a new slot from the pushed branch once the release is recorded.";

    /// <summary>
    /// CARD-0653: the runner's declared seats are full. Occupied and capacity stay out of the
    /// dedupe key's changing half only while the fraction is stable, which is the hold itself.
    /// </summary>
    public static string RunnerAtCapacity(string runnerId, int occupied, int capacity) =>
        $"Held: runner '{runnerId}' at capacity {occupied}/{capacity}; the task stays Queued until a session slot frees.";

    public static string HostBudget(string hostId, int occupied, int effective, int? configured, int? declared) =>
        $"Held: host '{hostId}' budget {hostId} {occupied}/{effective} " +
        $"(configured {configured?.ToString() ?? "default"}, runner declares {declared?.ToString() ?? "n/a"}); waiting for a seat.";

    public static string StandingAgentNoSession(string agentName) =>
        $"Held: standing agent '{agentName}' (always-on) has no live session; waiting for supervision to restart it.";

    public static string Escalation(
        string prefix,
        int seconds,
        DateTime heldSince,
        DateTime createdAt,
        string lastHeldDetail,
        int running,
        int max,
        IReadOnlyList<string> occupantShorts,
        DispatchHoldLedger? ledger = null)
    {
        var occupants = string.Join(",", occupantShorts.Take(8));
        // CARD-1431: class= names the dominant stint before reason=. reason= stays the latest
        // sentence so ExtractEscalationReason, which cuts a Warning: or Error: header at
        // "; running=", still returns it alone. A title's reason= is not a header.
        // CARD-0672 D-3: the per-class totals follow occupants=.
        var named = ledger is null ? "" : $"class={ledger.DominantName}; ";
        var wait = ledger is null ? "" : "; " + ledger.Describe();
        return $"{prefix} dispatch held {seconds}s since {heldSince:O}; created {createdAt:O}; {named}reason={lastHeldDetail}; running={running} of {max}; occupants={occupants}{wait}.";
    }

    /// <summary>
    /// CARD-2779. The landing sentence from <see cref="VerificationRunningLead"/> through
    /// <see cref="VerificationNoRecovery"/>, or false when those words are missing.
    /// </summary>
    public static bool TryVerificationRunningSentence(string? detail, out string sentence)
    {
        sentence = string.Empty;
        var reason = Reason(detail);
        var lead = reason.IndexOf(VerificationRunningLead, StringComparison.Ordinal);
        if (lead < 0)
            return false;
        var recovery = reason.IndexOf(VerificationNoRecovery, lead, StringComparison.Ordinal);
        if (recovery < 0)
            return false;
        var slice = reason[lead..(recovery + VerificationNoRecovery.Length)];
        if (slice.IndexOf(VerificationRunningMarker, StringComparison.Ordinal) < 0)
            return false;
        sentence = slice;
        return true;
    }

    /// <summary>
    /// Maps a stored hold sentence onto a diagnostic class. The original text stays the evidence.
    /// This does not acquire a lease, delete a journal, or change dispatch.
    /// </summary>
    public static ExpectationHoldClassification Classify(
        string? detail, DateTime? asOf = null, TimeSpan? healthyMaxAge = null)
    {
        var evidence = detail ?? string.Empty;
        if (string.IsNullOrWhiteSpace(evidence))
            return new ExpectationHoldClassification(ExpectationHoldClass.Unknown, evidence);

        var reason = ExtractEscalationReason(evidence) ?? evidence;
        if (TryVerificationRunningSentence(reason, out _))
        {
            // Younger than the caller's limit this sentence is a running verification. At or past
            // that age, or when the since timestamp cannot be read, it stays a fence.
            var limit = healthyMaxAge ?? HealthyVerificationMaxAge;
            var klass = IsCurrentHealthyVerification(reason, AsUtc(asOf ?? DateTime.UtcNow), limit)
                ? ExpectationHoldClass.RepositoryVerification
                : ExpectationHoldClass.RepositoryFenced;
            return new ExpectationHoldClassification(klass, evidence);
        }

        if (reason.Contains("repository mutation lease is fenced", StringComparison.Ordinal))
            return new ExpectationHoldClassification(ExpectationHoldClass.RepositoryFenced, evidence);
        if (reason.Contains("repository mutation lease is occupied by another process", StringComparison.Ordinal)
            || reason.Contains("no running land on this repository", StringComparison.Ordinal))
            return new ExpectationHoldClassification(ExpectationHoldClass.RepositoryOwnerUnknown, evidence);
        if (reason.Contains("RunnerUnavailable", StringComparison.Ordinal)
            || reason.Contains("is not dispatch-eligible", StringComparison.Ordinal))
            return new ExpectationHoldClassification(ExpectationHoldClass.RunnerUnavailable, evidence);
        if (reason.Contains("is held; dispatch paused for that model", StringComparison.Ordinal))
            return new ExpectationHoldClassification(ExpectationHoldClass.ModelHeld, evidence);
        if (IsOrdinaryWait(reason))
            return new ExpectationHoldClassification(ExpectationHoldClass.OrdinaryWait, evidence);
        return new ExpectationHoldClassification(ExpectationHoldClass.Unknown, evidence);
    }

    private static bool IsCurrentHealthyVerification(string reason, DateTime observed, TimeSpan limit)
    {
        if (!TryVerificationSince(reason, out var since))
            return false;
        var age = observed - since;
        return age >= TimeSpan.Zero && age < limit;
    }

    private static bool TryVerificationSince(string reason, out DateTime since)
    {
        since = default;
        var markerAt = reason.IndexOf(VerificationRunningMarker, StringComparison.Ordinal);
        if (markerAt < 0)
            return false;
        var start = markerAt + VerificationRunningMarker.Length;
        if (start >= reason.Length)
            return false;
        var end = reason.IndexOf(' ', start);
        if (end < 0)
            end = reason.Length;
        if (!DateTime.TryParse(
                reason[start..end],
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed))
            return false;
        since = AsUtc(parsed);
        return true;
    }

    private static DateTime AsUtc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

    /// <summary>
    /// CARD-0672 D-3: the ledger class of a stored hold sentence (an escalation row is unwrapped
    /// first). Finer-grained than <see cref="Classify"/>, which keeps its own classes; this one only
    /// says which kind of wait a stint of queue time was spent in. Anchored on each sentence's fixed
    /// prefix where it has one, so a task title quoted inside a sentence cannot re-class it.
    /// </summary>
    public static DispatchHoldClass ClassOf(string? detail)
    {
        if (TryReportedLedgerClass(detail, out var reported))
            return reported;
        var reason = Reason(detail);
        if (reason.StartsWith("Held: dispatch concurrency parallel limit", StringComparison.Ordinal))
            return DispatchHoldClass.Parallel;
        if (reason.StartsWith("Held: running task ", StringComparison.Ordinal)
            || (reason.StartsWith("Held: '", StringComparison.Ordinal)
                && reason.Contains("' intersects running task ", StringComparison.Ordinal)))
            return DispatchHoldClass.Scope;
        if (reason.StartsWith("Held: repository mutation lease", StringComparison.Ordinal))
            return DispatchHoldClass.Lease;
        if (reason.StartsWith("Held: remote workspace preparation", StringComparison.Ordinal))
            return DispatchHoldClass.RemotePrep;
        if (reason.StartsWith("Held: host '", StringComparison.Ordinal))
            return reason.Contains("host 'local'", StringComparison.Ordinal) ? DispatchHoldClass.Cap : DispatchHoldClass.Runner;
        if (reason.StartsWith("Held: RunnerUnavailable", StringComparison.Ordinal)
            || (reason.StartsWith("Held: runner '", StringComparison.Ordinal)
                && reason.Contains("' at capacity ", StringComparison.Ordinal)))
            return DispatchHoldClass.Runner;
        if (reason.StartsWith("Held: concurrency cap reached", StringComparison.Ordinal)
            || (reason.StartsWith("waiting for ", StringComparison.Ordinal)
                && reason.Contains(" capacity (", StringComparison.Ordinal)))
            return DispatchHoldClass.Cap;
        if (reason.StartsWith("Held: pinned agent '", StringComparison.Ordinal)
            || reason.StartsWith("Held: standing agent '", StringComparison.Ordinal))
            return DispatchHoldClass.Agent;
        if (reason.EndsWith(" is landing", StringComparison.Ordinal)
            || (reason.StartsWith("held: ", StringComparison.Ordinal)
                && reason.Contains(" is landing and is not yet in ", StringComparison.Ordinal)))
            return DispatchHoldClass.Landing;
        if (reason.StartsWith(RoutingPinPrefix, StringComparison.Ordinal)
            || reason.EndsWith(" is held; dispatch paused for that model.", StringComparison.Ordinal))
            return DispatchHoldClass.Routing;
        if (reason.StartsWith("Held: same-card base inspection", StringComparison.Ordinal)
            || reason.StartsWith(SiblingIntegrationUnknown, StringComparison.Ordinal))
            return DispatchHoldClass.SiblingInspection;
        return DispatchHoldClass.Other;
    }

    /// <summary>
    /// CARD-1431: an escalation names its dominant class in the <c>class=</c> token that precedes
    /// <c>reason=</c>. CARD-1835: that token is only the escalation header
    /// (<see cref="WarningPrefix"/> or <see cref="ErrorPrefix"/>, then <c>class=&lt;name&gt;; reason=</c>
    /// as the first <c>reason=</c>). A title inside a hold sentence cannot supply it.
    /// </summary>
    private static bool TryReportedLedgerClass(string? detail, out DispatchHoldClass holdClass)
    {
        holdClass = default;
        if (string.IsNullOrEmpty(detail))
            return false;
        if (!detail.StartsWith(WarningPrefix, StringComparison.Ordinal)
            && !detail.StartsWith(ErrorPrefix, StringComparison.Ordinal))
            return false;

        const string classMarker = "class=";
        const string headerTail = "; reason=";
        var classAt = detail.IndexOf(classMarker, StringComparison.Ordinal);
        if (classAt < 0)
            return false;
        var start = classAt + classMarker.Length;
        var end = start;
        while (end < detail.Length && char.IsAsciiLetter(detail[end]))
            end++;
        if (end == start || !detail.AsSpan(end).StartsWith(headerTail, StringComparison.Ordinal))
            return false;
        var reasonAt = end + headerTail.IndexOf("reason=", StringComparison.Ordinal);
        if (detail.IndexOf("reason=", StringComparison.Ordinal) != reasonAt)
            return false;

        var name = detail[start..end];
        foreach (var value in Enum.GetValues<DispatchHoldClass>())
        {
            if (string.Equals(DispatchHoldLedger.NameOf(value), name, StringComparison.Ordinal))
            {
                holdClass = value;
                return true;
            }
        }

        return false;
    }

    /// <summary>The hold sentence itself, unwrapped from a <see cref="Escalation"/> row when it is one.</summary>
    public static string Reason(string? detail)
    {
        var text = detail ?? string.Empty;
        return ExtractEscalationReason(text) ?? text;
    }

    private static readonly System.Text.RegularExpressions.Regex LandHolderPattern = new(
        @"land of task (?<task>[0-9a-f]{8})\b(?:.*?land request (?<request>[0-9a-f]{8})\b)?"
        + @"|\(task (?<task>[0-9a-f]{8})\) is landing"
        + @"|^(?<task>[0-9a-f]{8}) is landing",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// CARD-0650: the land a <see cref="LeaseHeldByLand"/>, repair-source or kept-branch hold waits
    /// on, as the short task id (and short land request id when the sentence names one). Null for
    /// any other hold.
    /// </summary>
    public static (string TaskShort, string? RequestShort)? LandHolder(string reason)
    {
        if (!reason.Contains("repository mutation lease is held by the land", StringComparison.Ordinal)
            && !reason.Contains("is landing", StringComparison.Ordinal))
            return null;
        var match = LandHolderPattern.Match(reason);
        if (!match.Success)
            return null;
        var request = match.Groups["request"];
        return (match.Groups["task"].Value, request.Success ? request.Value : null);
    }

    private static readonly System.Text.RegularExpressions.Regex LeaseOwnerTaskPattern = new(
        @"occupied by task (?<id>[0-9a-fA-F]{32}) purpose=",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// CARD-1076 D-6: the task id in a <see cref="LeaseHeldByOwner"/> sentence
    /// (<c>occupied by task &lt;32 hex&gt; purpose=</c>). Null for every other sentence,
    /// including a fenced journal that happens to contain a 32-hex task id.
    /// </summary>
    public static Guid? LeaseOwnerTaskId(string? reason)
    {
        if (string.IsNullOrEmpty(reason))
            return null;
        var match = LeaseOwnerTaskPattern.Match(reason);
        if (!match.Success)
            return null;
        return Guid.TryParseExact(match.Groups["id"].Value, "N", out var id) ? id : null;
    }

    /// <summary>CARD-0650: the cap a <see cref="ConcurrencyCap"/> hold names. Null for any other hold.</summary>
    public static int? ConcurrencyCapLimit(string reason)
    {
        const string marker = "concurrency cap reached (";
        var start = reason.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return null;
        start += marker.Length;
        var end = start;
        while (end < reason.Length && char.IsAsciiDigit(reason[end]))
            end++;
        return end > start && int.TryParse(
                reason[start..end],
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out var cap)
            ? cap
            : null;
    }

    private static string? ExtractEscalationReason(string text)
    {
        // CARD-1835: only an escalation header unwraps. A title that contains reason= is not one.
        if (!text.StartsWith(WarningPrefix, StringComparison.Ordinal)
            && !text.StartsWith(ErrorPrefix, StringComparison.Ordinal))
            return null;
        const string marker = "reason=";
        var start = text.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return null;
        start += marker.Length;
        var end = text.IndexOf("; running=", start, StringComparison.Ordinal);
        if (end < 0)
            return null;
        return text[start..end].Trim();
    }

    private static bool IsOrdinaryWait(string text) =>
        text.Contains("concurrency cap reached", StringComparison.Ordinal)
        || text.Contains("repository mutation lease is held by the land", StringComparison.Ordinal)
        || text.Contains("is landing", StringComparison.Ordinal)
        || text.Contains(RoutingPinPrefix, StringComparison.Ordinal)
        || text.Contains("remote workspace preparation", StringComparison.Ordinal)
        || text.Contains("pinned agent '", StringComparison.Ordinal)
        || text.Contains("standing agent '", StringComparison.Ordinal)
        || text.Contains("already writing in this shared checkout", StringComparison.Ordinal)
        || (text.Contains("intersects", StringComparison.Ordinal)
            && text.Contains("running task", StringComparison.Ordinal));
}

/// <summary>
/// CARD-0672 D-3: which kind of wait a queued task's hold was. Separate from
/// <see cref="ExpectationHoldClass"/>, which says whether a hold is expected at all.
/// </summary>
public enum DispatchHoldClass { Lease, RemotePrep, Runner, Cap, Scope, Agent, Landing, Routing, Other, Parallel, SiblingInspection }
