namespace Antiphon.Server.Domain.Enums;

// Review engine enums (docs/features/012-review-engine/api.md). The C# names carry a Review prefix
// where a bare name would collide (GateDecision is an entity); the serialised member names are the
// contract's PascalCase strings.

public enum ReviewHost
{
    GitHub,
    Local,
}

public enum ReviewRunStatus
{
    Queued,
    Running,
    AwaitingFixes,
    AtGate,
    Approved,
    AwaitingMerge,
    Merged,
    Closed,
    Failed,

    /// <summary>GitHub #94: a queued eval case was not claimed because its suite was already at the spend ceiling.</summary>
    SkippedBudget,

    /// <summary>
    /// GitHub #282: a clean round waits for the PR's required status checks before bot approval (waiting on the bot while they run,
    /// on the author once one failed).
    /// </summary>
    AwaitingChecks,
}

public enum ReviewStage
{
    Intake,
    Categorise,
    Select,
    Review,
    Collate,
    Verify,
    Publish,
    AwaitingFixes,
    HumanGate,
    Approval,
    BranchMaintenance,
    Done,
}

public enum ReviewNodeKind
{
    Code,
    Decision,
    Completion,
    Agent,
    FanOut,
    Join,
    Gate,
    Wait,

    /// <summary>An authored prompt over named input blocks, answered by a completion chain as a flat string object (GH-63).</summary>
    Prompt,
    Extension,

    /// <summary>CARD-2424: an allowlisted executable run on the pinned head; off unless Review:CommandNodesEnabled and Review:ScriptExtensionsEnabled.</summary>
    Command,
}

public enum ReviewNodeStatus
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Skipped,
    Waiting,
    NotReached,

    /// <summary>The step failed, and its <c>onFailure: continue</c> policy let the run go on (with a fallback where it has one).</summary>
    FailedContinued,

    /// <summary>A newer iteration retired this reviewer obligation.</summary>
    Superseded,
}

public enum ReviewSeverity
{
    Nit,
    Minor,
    Major,
    Blocker,
}

public enum ReviewFindingStatus
{
    Open,
    WillFix,
    Fixed,
    Disputed,
    Dismissed,
    Deferred,
    Outdated,
    Accepted,
}

public enum ReviewSyncState
{
    NotApplicable,
    Pending,
    Synced,
    Failed,
}

public enum ReviewFindingAction
{
    WillFix,
    Fixed,
    Dismiss,
    Dispute,
    Question,
    Defer,
    NotABlocker,
    Reply,
}

public enum ReviewReasonCategory
{
    FalsePositive,
    ByDesign,
    OutOfScope,
    AcceptedRisk,
    FixLater,
    Duplicate,
    StylePreference,
}

public enum ReviewDismissScope
{
    Instance,
    Path,
    Repo,
    Team,
}

/// <summary>
/// GitHub #190: what a person's reply on a finding's thread means, as the reply classifier reads it (a decision model, or the
/// regexes as the fast path and the fallback).
/// </summary>
public enum ReviewReplyIntent
{
    /// <summary>
    /// Rows from before GitHub #382, when one outcome covered a fix and a promise. The classifier no longer answers it; use
    /// <see cref="Fixed"/>, <see cref="FixClaimed"/> or <see cref="WillFix"/>.
    /// </summary>
    FixedOrWillFix,

    /// <summary>GitHub #382: fixed in this pull request, and the reply names a commit of it that changes the finding's file.</summary>
    Fixed,

    /// <summary>
    /// GitHub #382: the reply says it is fixed, and nothing backs that yet: the next fix check decides. Never a classifier's answer: a
    /// "fixed" with no evidence becomes this (<c>ReviewReplyClaims</c>).
    /// </summary>
    FixClaimed,

    /// <summary>GitHub #384: part of the finding is fixed and part is not; the finding stays open for the rest.</summary>
    PartlyFixed,

    /// <summary>GitHub #382: a fix is promised or planned, in this pull request or another; nothing is fixed yet.</summary>
    WillFix,

    /// <summary>GitHub #382, #383: the reply asks someone to make the change, or an agent says it is working on it.</summary>
    Requested,

    /// <summary>The finding is right; nothing said about a fix.</summary>
    Accepted,

    /// <summary>
    /// GitHub #254: the finding is right, and the work moves out of this pull request (a ticket, an issue, a follow-up change).
    /// Stored by name, so its place among the members is free.
    /// </summary>
    Deferred,

    /// <summary>The problem the finding describes is not there.</summary>
    FalsePositive,

    /// <summary>The code is meant to be this way, or the risk is accepted.</summary>
    ByDesign,

    /// <summary>The problem is real, but the finding's suggestion is the wrong fix.</summary>
    WrongDirection,

    /// <summary>A rule for future reviews, beyond this PR.</summary>
    StandingInstruction,

    Question,
    Other,
}

/// <summary>GitHub #190: where an instruction taken from a reply applies.</summary>
public enum ReviewInstructionScope
{
    PullRequest,

    /// <summary>Files matching a path glob (<c>ReviewLearnSignal.ScopePath</c>).</summary>
    Path,

    Repo,
    Team,
}

public enum ReviewGateKind
{
    ReviewGate,
    ApprovalGate,
    DisputedFindings,
    LearnProposal,

    /// <summary>After the approval: a person confirms the merge (design 4.12). Optional, off per repo.</summary>
    MergeGate,
}

public enum ReviewGateDecision
{
    Approve,
    AnotherRound,
    Close,
}

public enum ReviewQueueItemStatus
{
    Unassigned,
    Assigned,
    InProgress,
    Done,
}

public enum ReviewTransport
{
    Http,
    Seat,
    OneShot,
}

public enum ReviewWaitingOn
{
    Author,
    Humans,
    Bot,
}

/// <summary>Where a saved workflow revision applies to fresh intake (GH-62 S2): a repository wins over the instance.</summary>
public enum ReviewWorkflowScope
{
    Instance,
    Repository,

    /// <summary>GH-62 S4: one run's next round only; never chosen for a new run's intake.</summary>
    NextRound,
}
