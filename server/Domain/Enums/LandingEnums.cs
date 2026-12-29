namespace Antiphon.Server.Domain.Enums;

public enum LandPhase
{
    Inspected = 0, RecoveryPinned = 1, RebaseStarted = 2, Prepared = 3, Verified = 4,
    TargetAdvanceStarted = 5, LocalTargetAdvanced = 6, PushStarted = 7,
    PublicationConfirmed = 8, CleanupStarted = 9, Complete = 10, Refused = 11,
}

public enum LandPublicationOutcome { Unconfirmed = 0, Landed = 1, AlreadyPresent = 2, Refused = 3 }
/// <summary>
/// <see cref="Abandoned"/> (CARD-1446 D-4): a refused cleanup the Publication lane has retried
/// <c>WorktreeResidue:MaxCleanupRetries</c> times; the worktree is kept and only an explicit -Land retries.
/// Every <c>Cleanup != Complete</c> reader still reads it as residue.
/// </summary>
public enum LandCleanupStatus { NotStarted = 0, Pending = 1, Complete = 2, Refused = 3, Abandoned = 4 }
public enum LandOperationMode { Fresh = 0, ResumePublication = 1, CleanupRetry = 2 }

public enum LandRequestState { Queued, Held, Running, NeedsResolution, Completed, Superseded, Canceled }
public enum LandRecoveryMode { None = 0, OwnerReviewedSource = 1, AdoptReviewedSource = 2 }
public enum LandNotificationKind { Held, Aged, Conflict, Outcome, DispatchBase, DeliveryFailure, TaskCompletion, LegacyCheckNote, ProviderInputWait = 8, SeatRelease = 9 }
public enum LandNotificationState { Queued, RetryPending, AwaitingReceipt, Confirmed, NotRequired, DestinationUnavailable, Canceled, LegacyUnverified }

public enum LandSourceResolutionState { None = 0, Observed = 1, AdvanceStarted = 2, Resolved = 3 }

public enum LandSourceRelationship
{
    Unknown = 0,
    Equal = 1,
    Behind = 2,
    LocalAhead = 3,
    Diverged = 4,
    Missing = 5,
    Unavailable = 6,
}

public enum LandApprovalKind { ExplicitCaller = 0, ReviewEvidence = 1, InheritedResume = 2, LateBinding = 3 }

/// <summary>
/// CARD-0824 S2. <see cref="Deleting"/> is the intent saved before the origin push; <see cref="Deleted"/> and
/// <see cref="Kept"/> are terminal; <see cref="Deferred"/> is re-evaluated every sweep.
/// </summary>
public enum LandBranchDeletionState { None = 0, Deferred = 1, Deleting = 2, Deleted = 3, Kept = 4 }
