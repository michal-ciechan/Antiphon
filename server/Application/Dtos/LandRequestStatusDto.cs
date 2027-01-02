using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Dtos;

/// <summary>Informational pre-outbox history. Never scheduled or inferred to be a receipt.</summary>
public sealed record LegacyLandReceiptDto(Guid EventId, DateTime At, string State, Guid? QueueMessageId = null,
    DateTime? ConfirmedAt = null, long? ConfirmingPromptSequence = null);

public sealed record LandRequestStatusDto(
    Guid Id, LandRequestState State, DateTime RequestedAt, DateTime? StartedAt,
    DateTime LastEvaluatedAt, DateTime LastProgressAt, double AgeSeconds, double NoProgressSeconds,
    int Attempt, string? HoldReasonCode, string? HoldDetail, Guid? HoldingTaskId,
    AgentTaskStatus? HoldingTaskStatus, DateTime? HeldSince, int HoldEpisode,
    Guid? LandingOperationId, Guid? TerminalEventId, string? ReconciliationError,
    IReadOnlyList<LandNotificationStatusDto> Notifications,
    int SchemaVersion = 1,
    string? ExpectedSourceSha = null,
    Guid? ReviewEvidenceId = null,
    LandApprovalKind ApprovalKind = LandApprovalKind.ExplicitCaller,
    LandSourceResolutionState SourceResolutionState = LandSourceResolutionState.None,
    string? LocalBeforeSha = null,
    string? RemoteSourceSha = null,
    string? CandidateSourceSha = null,
    string? ResolvedSourceSha = null,
    LandSourceRelationship SourceRelationship = LandSourceRelationship.Unknown,
    string? SourceRefusalReason = null,
    string? TerminalFailureCode = null,
    Guid? FailureDiagnosticId = null,
    string? FailureExceptionType = null,
    string? SourceDiagnosticCommand = null,
    int? SourceDiagnosticExitCode = null,
    string? SourceDiagnosticCode = null,
    string? SourceDiagnosticExceptionType = null,
    LandRecoveryMode RecoveryMode = LandRecoveryMode.None,
    AgentTaskStatus? RecoveryOwnerStatus = null,
    Guid? RecoverySourceTaskId = null,
    string? RecoverySourceFullRef = null,
    string? RecoveryOwnerRemoteBeforeSha = null,
    string? RecoveryOwnerRemoteAfterSha = null,
    string? RecoveryRelationship = null,
    bool? RecoveryPatchesContained = null,
    string? RecoveryUncontainedPatches = null,
    Guid? SupersedesRequestId = null,
    LandVerificationWaitDto? VerificationWait = null,
    string? StatusPhase = null,
    DateTime? StatusPhaseStartedAt = null,
    string? VerificationFailureStep = null,
    string? VerificationFailureOutput = null)
{
    public static LandRequestStatusDto From(AgentTaskLandRequest r, DateTime now, IReadOnlyList<LandNotificationStatusDto> notifications,
        LandVerificationWaitDto? verificationWait = null, AgentTaskLanding? landing = null)
    {
        var (phase, started) = CurrentPhase(r, landing);
        return new(r.Id, r.State, r.RequestedAt, r.StartedAt, r.LastEvaluatedAt, r.LastProgressAt,
            (now-r.RequestedAt).TotalSeconds,
            r.State == LandRequestState.Completed ? 0 : (now-r.LastProgressAt).TotalSeconds, r.Attempt,
            r.HoldReasonCode, r.HoldDetail, r.HoldingTaskId, r.HoldingTaskStatus, r.HeldSince, r.HoldEpisode,
            r.LandingOperationId, r.TerminalEventId, r.ReconciliationError, notifications,
            r.SchemaVersion, r.ExpectedSourceSha, r.ReviewEvidenceId, r.ApprovalKind, r.SourceResolutionState,
            r.LocalBeforeSha, r.RemoteSourceSha, r.CandidateSourceSha, r.ResolvedSourceSha,
            r.SourceRelationship, r.SourceRefusalReason,
            r.TerminalFailureCode, r.FailureDiagnosticId, r.FailureExceptionType,
            r.SourceDiagnosticCommand, r.SourceDiagnosticExitCode, r.SourceDiagnosticCode,
            r.SourceDiagnosticExceptionType, r.RecoveryMode, r.RecoveryOwnerStatus,
            r.RecoverySourceTaskId, r.RecoverySourceFullRef, r.RecoveryOwnerRemoteBeforeSha,
            r.RecoveryOwnerRemoteAfterSha, r.RecoveryRelationship,
            r.RecoveryPatchesContained, r.RecoveryUncontainedPatches, r.SupersedesRequestId, verificationWait,
            phase, started, landing?.VerificationFailureStep, Services.DiagnosticsRedactor.RedactWithPaths(landing?.VerificationFailureOutput));
    }

    /// <summary>CARD-1995: the coarse phase a status line names. Derived; not a stored land phase.</summary>
    internal static (string? Phase, DateTime? StartedAt) CurrentPhase(AgentTaskLandRequest r, AgentTaskLanding? landing)
    {
        if (landing is null)
            return r.StartedAt is null ? ("queue", r.RequestedAt) : ("admission", r.StartedAt);
        if (landing.RemoteConfirmedAt is not null
            || landing.Phase is LandPhase.PublicationConfirmed or LandPhase.CleanupStarted or LandPhase.Complete)
            return ("confirm", landing.RemoteConfirmedAt ?? landing.UpdatedAt);
        if (landing.PushStartedAt is not null
            || landing.Phase is LandPhase.PushStarted or LandPhase.TargetAdvanceStarted or LandPhase.LocalTargetAdvanced)
            return ("push", landing.PushStartedAt ?? landing.UpdatedAt);
        if (landing.VerificationStartedAt is not null || landing.VerificationFailureStep is not null)
            return ("build", landing.VerificationStartedAt ?? landing.UpdatedAt);
        if (landing.Phase is LandPhase.Inspected or LandPhase.RecoveryPinned or LandPhase.RebaseStarted
            or LandPhase.Prepared or LandPhase.Refused)
            return ("git", landing.CreatedAt == default ? r.StartedAt ?? r.RequestedAt : landing.CreatedAt);
        return r.StartedAt is null ? ("queue", r.RequestedAt) : ("admission", r.StartedAt);
    }
}

/// <summary>CARD-1470/1467: why a running land verification is not progressing.</summary>
public enum LandVerificationWaitKind
{
    /// <summary>The verifier is refused by the build-slot runner's memory floor.</summary>
    WaitingForMemory,
    /// <summary>The verifier is building unleased at the memory-floor fallback cpu count.</summary>
    MemoryFloorFallback,
}

/// <summary>
/// CARD-1470/1467: the live build-slot memory state of this land's verifier, so the status says
/// "waiting for memory" instead of only "no progress". Process-local; a restart starts empty.
/// </summary>
public sealed record LandVerificationWaitDto(LandVerificationWaitKind Kind, long AvailableMb, long FloorMb,
    double WaitedSeconds, int MaxCpuCount, DateTime ObservedAt)
{
    public string Describe() => Kind == LandVerificationWaitKind.WaitingForMemory
        ? $"waiting for memory (available {AvailableMb} MB, floor {FloorMb} MB, waited {(int)(WaitedSeconds / 60)} min)"
        : $"memory-floor fallback at -maxcpucount:{MaxCpuCount} (available {AvailableMb} MB, floor {FloorMb} MB, waited {(int)(WaitedSeconds / 60)} min)";

    /// <summary>The same sentence as <see cref="Describe"/>, serialized on the land status.</summary>
    public string Description => Describe();
}

public sealed record LandNotificationStatusDto(Guid Id, LandNotificationKind Kind, LandNotificationState State,
    Guid? DestinationSessionId, Guid? QueueMessageId, DateTime CreatedAt, DateTime NextAttemptAt,
    int EnqueueAttempts, string? LastErrorCode, DateTime? ConfirmedAt, long? ConfirmingPromptSequence,
    Guid? CollectedBySessionId = null)
{
    public static LandNotificationStatusDto From(AgentTaskLandNotification n) => new(n.Id, n.Kind, n.State,
        n.ParentSessionId, n.QueueMessageId, n.CreatedAt, n.NextAttemptAt, n.EnqueueAttempts, n.LastErrorCode,
        n.ConfirmedAt, n.ConfirmingPromptSequence, n.CollectedBySessionId);
}
