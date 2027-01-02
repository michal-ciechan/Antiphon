using System.Linq.Expressions;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Domain.Enums;

/// <summary>
/// The one structural choice made when delegating: a <see cref="Worker"/> does a piece of work and
/// reports, an <see cref="Orchestrator"/> owns a chunk and runs its own agents. Nothing in the
/// system decomposes work automatically — a human or an agent picks this.
/// </summary>
public enum AgentTaskKind
{
    Worker = 0,

    /// <summary>
    /// A sub-orchestrator: gets the orchestrator contract, the delegate skill, and a token with
    /// the create scope. Its report is a ROLLUP of its subtree, not a work product.
    /// </summary>
    Orchestrator = 1,
}

/// <summary>
/// What the work IS. Maps to a model tier via <c>DelegationSettings.RolePolicy</c> — that mapping
/// is the whole cost decision, so it lives in config rather than here.
/// </summary>
public enum AgentTaskRole
{
    Custom = 0,
    Plan = 1,
    Code = 2,
    Review = 3,
    Debug = 4,
    Coverage = 5,
    Docs = 6,
    Commit = 7,
    Test = 8,
    Deploy = 9,
    /// <summary>Resolve a merge conflict left behind by a Worktree task.</summary>
    Merge = 10,

    /// <summary>
    /// Interpret one check-in bundle (CARD-0047 slice 4). Not work anyone delegates by hand: the
    /// check worker creates these, pinned to the standing check interpreter, and reads the answer
    /// off <see cref="Antiphon.Server.Domain.Entities.AgentTask.Result"/>.
    ///
    /// <para>The role exists so three carve-outs can key on something structural rather than on a
    /// naming convention: these rows are hidden from the delegations board by default (there is one
    /// per interpreted check and none of them is anybody's work), they bypass the concurrent-task
    /// cap (a pinned task delivered into an already-running session spawns no process), and they are
    /// never armed for or selected by the check sweep — a check that checked a check would
    /// recurse.</para>
    /// </summary>
    Check = 11,

    /// <summary>
    /// Distill a settled report (CARD-0330). Reserved here so CARD-0352 can treat Distill as a
    /// specialist without waiting for that card to land. Not a role anyone delegates by hand.
    /// </summary>
    Distill = 12,

    /// <summary>
    /// Title an untitled task or label an unlabelled card (CARD-0352). Not a role anyone delegates
    /// by hand: the diagnose worker creates these, pinned to the standing diagnose seat.
    /// </summary>
    Diagnose = 13,

    /// <summary>
    /// Diagnose a card's root cause (CARD-0146). A pipeline stage: evidence only, no fix design.
    /// </summary>
    Investigate = 14,

    /// <summary>
    /// Write the verification design for a plan (CARD-0146). A pipeline stage at Plan tier.
    /// </summary>
    TestDesign = 15,

    /// <summary>Run positive controls against committed Code work.</summary>
    Mutation = 16,
}

public enum AgentTaskStatus
{
    Queued = 0,
    Dispatched = 1,
    Working = 2,
    /// <summary>The delegate asked a question — it needs an answer, not a retry.</summary>
    Blocked = 3,
    Succeeded = 4,
    Failed = 5,
    Canceled = 6,
}

/// <summary>
/// Where the delegate runs. A fresh delegation that omits it gets <see cref="Worktree"/>
/// (CARD-0644); <see cref="Shared"/> and <see cref="ReadOnly"/> are explicit choices, as is reusing
/// an existing agent's checkout. The numeric values and the stored/entity default of
/// <see cref="Shared"/> are persistence compatibility for historical rows, not the dispatch default.
/// </summary>
public enum WorkspaceMode
{
    /// <summary>Runs directly in the task's working directory, no isolation.</summary>
    Shared = 0,

    /// <summary>A fresh git worktree on a task branch, merged back into the parent's branch.</summary>
    Worktree = 1,

    /// <summary>Shared directory, but the brief says don't write.</summary>
    ReadOnly = 2,
}

/// <summary>Provenance of an admitted task's workspace decision (CARD-0458).</summary>
public enum WorkspaceSource
{
    Explicit,
    Project,
    Global,
    DirtySource,
    NoRepository,
    Pinned,
    Orchestrator,
}

/// <summary>Where the delegate's report goes when the task settles.</summary>
public enum AgentTaskReplyTo
{
    /// <summary>Nowhere — the result lands on the board only (the manual entry point's default).</summary>
    None = 0,

    /// <summary>Delivered into the parent agent session that created the task.</summary>
    Session = 1,
}

public enum AgentTaskEventType
{
    Created = 0,
    Dispatched = 1,
    Escalated = 2,
    Blocked = 3,
    Replied = 4,
    Merged = 5,
    Conflicted = 6,
    Retried = 7,
    Completed = 8,
    Failed = 9,
    Canceled = 10,
    Rejected = 11,
    /// <summary>Something legal but risky — an orchestrator sharing its caller's directory.</summary>
    Warning = 12,

    /// <summary>
    /// A scheduled check-in ran (CARD-0047). Records the digest's head so the drawer shows what the
    /// caller was told and when — a check is an observation, never a state change, so this is the
    /// only trace it leaves on the task.
    /// </summary>
    Check = 13,

    /// <summary>
    /// The caller refined the task mid-flight (CARD-0062) — a message to a delegate that is already
    /// working, or an amendment folded into a still-queued brief. Records what the delegate was told
    /// and when, so a report that diverges from the original brief reads as steered, not off-piste.
    /// Never a state change: the task keeps working.
    /// </summary>
    Refined = 14,

    /// <summary>
    /// The marked turn was killed by a retryable API-error stub (CARD-0072 S5a-3). The task stays
    /// Working with a resume scheduled; this event names the class and the fire time. Written
    /// exactly once per stub — the ApiErrorRecovery row is the idempotency marker that stops
    /// SettleDeferredReportsAsync from re-entering the defer arm forever.
    /// </summary>
    ApiErrorDeferred = 15,

    /// <summary>
    /// The caller already read this completion report through a status poll, so the queued note was
    /// reduced to a pointer while preserving its caller-facing header and warning.
    /// </summary>
    NoteShrunk = 16,

    /// <summary>A digest channel was told this blocked task needs a human answer.</summary>
    HumanNotified = 17,

    /// <summary>
    /// The dispatcher declined to start this task because its declared scope intersects a running
    /// task's (CARD-0063). Written ONCE, on the tick the hold begins — a re-hold on the next tick
    /// is silent, and a hold that resolves is not an event (the dispatch is). Before this the wait
    /// was invisible: the one real hold in 623 tasks left nothing behind but its own queue time.
    /// </summary>
    Held = 18,

    /// <summary>
    /// The task touched an area (or an unmapped path) its declared scope did not cover
    /// (CARD-0063 S4). Recorded at settlement, from the same git-diff-vs-baseline data the Files
    /// review surface already merges. NEVER a state change and never a block: a drift that recurs
    /// is either a caller who should declare that area too, or a map missing a path.
    /// </summary>
    ScopeDrift = 19,

    /// <summary>The caller explicitly queued this finished Worktree task for server-side landing.</summary>
    LandRequested = 20,

    /// <summary>The server rebased, verified, fast-forwarded, pushed, and cleaned up the task branch.</summary>
    Landed = 21,

    /// <summary>
    /// A requested land operation stopped because the target did not advance (fetch, remote-ahead,
    /// rebase, verify, fast-forward, or push failed). The task branch and worktree are retained so
    /// a follow-up delegate can continue from facts. Cleanup failure after a successful push is
    /// <see cref="LandedWithResidue"/>, not this.
    /// </summary>
    LandRefused = 22,

    /// <summary>
    /// The task's (kind, level) was re-chosen from a complexity chain (or later a multi-candidate
    /// pin) because the previous snapshot could not run (CARD-0090). Never a silent guess past
    /// the listed candidates. Appended after shipped 22; do not renumber.
    /// </summary>
    Rerouted = 23,

    /// <summary>
    /// The target advanced and the push succeeded; the branch and/or directory could not be fully
    /// removed (CARD-0328). The task stays Succeeded — residue is a fact about the repo. Re-run
    /// <c>-Land</c> to retry cleanup.
    /// </summary>
    LandedWithResidue = 24,

    /// <summary>
    /// A settled report was distilled (CARD-0330). Reserved so CARD-0352 can land the specialist
    /// substrate without colliding on the next event number.
    /// </summary>
    Distilled = 25,

    /// <summary>
    /// The diagnose seat applied a title or labels (CARD-0352). Never a state change of the
    /// diagnosed work — the event names what was written and which diagnose task produced it.
    /// </summary>
    Diagnosed = 26,

    /// <summary>
    /// An orchestrator recorded a finding override for a stage run (CARD-0272 S3). The
    /// <see cref="Entities.StageOutcome"/> row is the structured record; this event is the
    /// drawer line. Appended after shipped 26 — the plan named 24 before
    /// <see cref="LandedWithResidue"/> occupied it. Do not renumber.
    /// </summary>
    FindingRecorded = 27,

    /// <summary>CARD-0412: a capacity-recovery lifecycle event on this task. Not Failed and not a no-op Rerouted.</summary>
    CapacityRecovery = 28,
    /// <summary>Exact remote containment confirmed; cleanup has its own durable status.</summary>
    AlreadyPresent = 29,
    /// <summary>Cleanup retry/update for an existing publication; never another publication.</summary>
    LandingCleanup = 30,
    HeldReleased = 31,
    LandAged = 32,

    /// <summary>
    /// CARD-0527. The server committed this Shared task's footprint through the gated primitive.
    /// Detail is the sha plus the committed paths. Never a push.
    /// </summary>
    Committed = 33,

    /// <summary>Durable settlement identity saved before a gated commit can mutate Git.</summary>
    CommitRecoveryStarted = 34,

    /// <summary>The gate proved no commit was made. Detail names the recovery-start event and gate outcome.</summary>
    CommitRecoveryNotNeeded = 35,

    /// <summary>
    /// CARD-0547. A terminal or requeue path proceeded without recovering the obligation.
    /// Detail names the started event, the path and the reason.
    /// </summary>
    CommitRecoveryAbandoned = 36,

    /// <summary>
    /// CARD-0535. A Queued task's dispatcher hold has aged past
    /// <c>Delegation:DispatchHeldWarningSeconds</c> or <c>DispatchHeldErrorSeconds</c>.
    /// Detail starts with <c>Warning:</c> or <c>Error:</c>. Appended; never renumber.
    /// </summary>
    HeldAged = 37,
    /// <summary>A NeedsResolution request was replaced by a new reviewed landing request.</summary>
    LandSuperseded = 38,
    /// <summary>The owner source branch was explicitly aligned with the reviewed source.</summary>
    SourceAdopted = 39,
    /// <summary>CARD-0407. An audited in-turn internal decision check, never a task settlement.</summary>
    DecisionQuestion = 40,

    /// <summary>
    /// CARD-0824 S1c (T-D-5). One preparation's workspace slot decision, saved before its first mirror request and
    /// reused by every resend: <c>workspace_slot_decision: slot|legacy preparation=&lt;id&gt; reason=&lt;reason&gt;</c>, or
    /// <c>workspace_slot_decision: cleared preparation=&lt;id&gt; refusal=&lt;code&gt;</c> after a definitive runner refusal.
    /// Appended; never renumber.
    /// </summary>
    WorkspaceSlotDecision = 41,

    /// <summary>CARD-0824 S2. One origin branch deletion state or reason change on a landing row. 42: master's S1c holds 41.</summary>
    LandingBranchDeletion = 42,

    /// <summary>
    /// CARD-1803. A digest page that a Blocked seat is still held and its caller note is undelivered.
    /// Detection only: the session is not stopped and the task is not canceled. Detail is the channel id.
    /// Appended; never renumber.
    /// </summary>
    BlockedSeatEscalated = 43,

    /// <summary>CARD-2546. The successful slot preparation, saved with the lease coordinates.</summary>
    WorkspaceSlotLeased = 44,
}

/// <summary>
/// CARD-0527. Per-task override for whether settlement commits this task's own dirty footprint.
/// Null on the row means inherit from the project column, then <c>Delegation:CommitOnSettle</c>.
/// Stored as text.
/// </summary>
public enum CommitOnSettlePolicy
{
    Never = 0,
    Always = 1,
    Agent = 2,
}

/// <summary>
/// Caller-declared work hardness for a complexity chain (CARD-0090). Distinct from
/// <see cref="AgentModelLevel"/> — they share the word Medium on purpose (the requester's word)
/// but are different JSON fields and different script parameters (<c>-Complexity Medium</c> vs
/// <c>-Level Medium</c>).
/// </summary>
public enum TaskComplexity
{
    Hard = 0,
    Medium = 1,
    Easy = 2,
}

/// <summary>
/// How a settled report was classified (CARD-0159). Legacy is the column default so every
/// pre-existing row is labelled rather than guessed; new settlements always write a non-Legacy
/// value. Never a new <see cref="AgentTaskStatus"/> — Succeeded with UnmarkedAfterNudge is still
/// Succeeded to every consumer of <c>IsSettled</c>.
/// </summary>
public enum AgentTaskReportEvidence
{
    /// <summary>Row predates CARD-0159 — no evidence class was recorded.</summary>
    Legacy = 0,

    /// <summary>The report closed with <c>[antiphon-report:id done|blocked|failed]</c>.</summary>
    Marked = 1,

    /// <summary>
    /// No closing line; settled after a second unmarked end after the delivered nudge
    /// (or a dead session skipped the nudge) (CARD-0248).
    /// </summary>
    UnmarkedAfterNudge = 2,

    /// <summary>No closing line; last-two-lines <c>?</c> heuristic (kept from before CARD-0159).</summary>
    QuestionHeuristic = 3,

    /// <summary>CARD-0046: the turn-ending response never wrote its own text; settled on the join.</summary>
    FinalMessageMissing = 4,

    /// <summary>
    /// A specialist row (<see cref="AgentTaskRole.Check"/>, Distill, Diagnose) — the nudge is
    /// skipped; the standing seat has its own format.
    /// </summary>
    Exempt = 5,

    /// <summary>
    /// No closing line; the one nudge was issued; the session stayed idle on that same
    /// boundary past <c>UnmarkedWaitingMinutes</c> (CARD-0294). Distinct from
    /// <see cref="QuestionHeuristic"/> (trailing <c>?</c>) and <see cref="UnmarkedAfterNudge"/>
    /// (a later unmarked end settled Succeeded).
    /// </summary>
    UnmarkedWaiting = 6,
}

/// <summary>
/// CARD-0515. Where a list row's project identity came from. <see cref="None"/> is honest
/// unscoped work — never inferred from a filesystem path.
/// </summary>
public enum AgentTaskScopeSource
{
    None = 0,
    Task = 1,
    Card = 2,
}

/// <summary>
/// Durable, machine-readable class of a task failure (CARD-0256). Null on every existing and
/// otherwise-unclassified failure — prose in <c>FailureReason</c> stays the human record.
/// The repeat-dispatch guard keys on this rather than parsing that prose.
/// </summary>
public enum AgentTaskFailureCode
{
    /// <summary>
    /// The bound session reached <see cref="SessionStatus.Stopped"/> with zero transcript
    /// entries and no operator-stop source. Antiphon observed no prompt; the reason names the
    /// recorded <c>TerminationSource</c> when one exists, and says "not recorded" only for
    /// <see cref="SessionTerminationSource.Unknown"/>.
    /// </summary>
    StoppedBeforeFirstPrompt = 0,

    /// <summary>
    /// Structural authentication failure: a 401 turn-kill (CARD-0286) or a provider
    /// sign-in screen at launch (CARD-0324); never a retryable transport glitch.
    /// </summary>
    AuthenticationRequired = 1,

    /// <summary>
    /// A Code-role Worktree task reported <c>done</c> but the isolated worktree had no
    /// post-dispatch commit and no changed or untracked files (CARD-0286). Objective zero
    /// progress, not a guess about why the delegate stopped.
    /// </summary>
    CompletedWithoutProgress = 2,

    /// <summary>
    /// CARD-0353 S2. The boot prompt was delivered and transcript-confirmed, and the session then
    /// produced no qualifying boot-model reply — <c>BootReplyWatch.HasModelReplySinceAsync</c>
    /// ignores Grok rules-turn responses — for
    /// <c>DelegationSettings.BootModelWaitDeadlineMinutes</c>. Measured on 2026-09-03: an xAI
    /// capacity incident left three Grok requests accepted and never answered, with no retry and
    /// no error, because Grok Build 1.0.13 has no first-token timeout.
    ///
    /// <para><b>Deliberately absent from
    /// <c>AgentTaskService.FindLaunchFailureRepeatAsync</c>'s block list.</b> That list stops a
    /// same-goal re-run; this code's whole remedy IS an automatic re-run, so listing it would make
    /// the retry block itself.</para>
    /// </summary>
    ProviderUnresponsive = 3,
    /// <summary>The selected standing specialist identity changed before dispatch.</summary>
    SpecialistIdentityMismatch = 4,

    /// <summary>
    /// CARD-0079. The occupant was released because its Check turn is the silent
    /// compaction continuation, after both the delivery deadline and the episode grace.
    /// This is not the generic never-delivered kill.
    /// </summary>
    CompactionContinuationStalled = 5,

    /// <summary>
    /// CARD-0079. After a confirmed automatic stop, an untyped Check occupant of that
    /// same generation was retired. Distinct from a delivery timeout.
    /// </summary>
    CompactionRecoveryRetiredGeneration = 6,
    SubscriptionQuotaExceeded = 7,

    /// <summary>
    /// The task's turn was killed by a <c>cyber_policy</c> API error (Codex) more times than
    /// <c>ApiErrorRecoverySettings.CyberPolicyResumeCap</c> allows resumes. It is not resumed
    /// again; the caller re-dispatches it (on Claude). Reason prefix <c>cyber_policy_loop:</c>.
    /// </summary>
    CyberPolicyLoop = 8,
}

/// <summary>
/// Standing-specialist roles (CARD-0330 D3 / CARD-0352 D2). Check, Distill, and Diagnose are
/// Antiphon furniture, not somebody's delegated work: hidden from the board unless asked, outside
/// the process cap, never card-bound, never armed for a check, never compacted on reuse.
/// </summary>
public static class AgentTaskRoles
{
    public static bool IsSpecialist(AgentTaskRole role) =>
        role is AgentTaskRole.Check or AgentTaskRole.Distill or AgentTaskRole.Diagnose;

    /// <summary>The same set for membership tests in database queries.</summary>
    public static IReadOnlyList<AgentTaskRole> Specialists { get; } =
        Enum.GetValues<AgentTaskRole>().Where(IsSpecialist).ToArray();

    /// <summary>
    /// Pipeline stages (CARD-0146). Helpers (Debug, Test, Coverage, Docs, Commit, Deploy, Merge,
    /// Custom) and specialists are not stages. Keys the handoff block, stage bundles, and ready
    /// projection.
    /// </summary>
    public static bool IsStage(AgentTaskRole role) =>
        role is AgentTaskRole.Investigate
            or AgentTaskRole.Plan
            or AgentTaskRole.TestDesign
            or AgentTaskRole.Code
            or AgentTaskRole.Review
            or AgentTaskRole.Mutation;

    /// <summary>
    /// EF-translatable "is a pipeline stage" predicate. <see cref="IsStage"/> does not translate.
    /// </summary>
    public static readonly Expression<Func<AgentTask, bool>> Stage =
        t => t.Role == AgentTaskRole.Investigate
            || t.Role == AgentTaskRole.Plan
            || t.Role == AgentTaskRole.TestDesign
            || t.Role == AgentTaskRole.Code
            || t.Role == AgentTaskRole.Review
            || t.Role == AgentTaskRole.Mutation;

    /// <summary>
    /// EF-translatable "not a specialist" predicate. A method call does not translate; this
    /// expression does. Inline the three-way comparison only when combining with other predicates
    /// in a single lambda.
    /// </summary>
    public static readonly Expression<Func<AgentTask, bool>> NotSpecialist =
        t => t.Role != AgentTaskRole.Check
            && t.Role != AgentTaskRole.Distill
            && t.Role != AgentTaskRole.Diagnose;

    /// <summary>
    /// Optional work: cancelled at its execution deadline rather than dispatched late, because
    /// nobody is waiting on it by then. Distill is optional wholesale; a Check is optional only
    /// while it carries the durable full-inline input policy that makes it a standing-seat
    /// request (CARD-0415 S2) — an operator-armed Check has no deadline to expire against.
    /// EF-translatable; <see cref="IsOptionalWork"/> is the in-memory twin.
    /// </summary>
    public static readonly Expression<Func<AgentTask, bool>> OptionalWork =
        t => t.Role == AgentTaskRole.Distill
            || (t.Role == AgentTaskRole.Check && t.SpecialistInputPolicyJson != null)
            || t.OutboundDeliveryId != null;

    /// <summary>In-memory twin of <see cref="OptionalWork"/>. Keep the two in step.</summary>
    public static bool IsOptionalWork(AgentTask task) =>
        task.Role == AgentTaskRole.Distill
            || (task.Role == AgentTaskRole.Check && task.SpecialistInputPolicyJson is not null)
            || task.OutboundDeliveryId is not null;

    /// <summary>
    /// The roles whose task may carry a <c>SpecialistInputPolicy</c> — complete facts typed
    /// straight into a standing seat instead of the ordinary spilled file pointer (CARD-0415 S2).
    /// Only Check has a certified input envelope; a second specialist earns this by measurement,
    /// not by inheriting it here.
    /// </summary>
    public static bool CarriesFullInlineInput(AgentTaskRole role) => role is AgentTaskRole.Check;

    /// <summary>
    /// The settled body is one reading line (CARD-0689). Distill and Diagnose keep the whole result.
    /// </summary>
    public static bool PresentsSingleReading(AgentTaskRole role) => role is AgentTaskRole.Check;
}

/// <summary>
/// Why a Worktree task's recorded base was chosen (CARD-0508). <see cref="Unset"/> is the
/// historical default; <see cref="CardCurrent"/> is reserved for the deferred sibling-selection
/// slice and is never written by S1/S2.
/// </summary>
public enum WorktreeBaseSource
{
    Unset = 0,
    Repair = 1,
    Explicit = 2,
    MergeTarget = 3,
    CardCurrent = 4,
    DefaultBranch = 5,
    RepoHead = 6,
}

/// <summary>The caller's durable choice for a new card-bound Worktree.</summary>
public enum RequestedWorktreeBaseMode { Auto = 0, Target = 1, Task = 2 }
