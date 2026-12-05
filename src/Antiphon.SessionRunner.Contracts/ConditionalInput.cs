using System.Text.Json.Serialization;

namespace Antiphon.SessionRunner.Contracts;

/// <summary>
/// CARD-0514 D-8: generation-and-sequence-conditional maintenance write.
/// Distinct from unguarded <c>POST /sessions/{id}/input</c>. Older runners that lack
/// <see cref="RunnerCapabilityFeatures.ConditionalMaintenanceInputV1"/> must never receive
/// a fallback raw input from automatic RC.
/// </summary>
public static class ConditionalInputOutcomes
{
    public const string Written = "written";
    public const string StaleObservation = "stale-observation";
    public const string GenerationMismatch = "generation-mismatch";
    public const string Missing = "missing";
    public const string Exited = "exited";
    public const string Unsupported = "unsupported";
    public const string Unknown = "unknown";
    public const string ModalBlocked = "modal-blocked";
    public const string ObservationUnknown = "observation-unknown";
}

public sealed record RunnerConditionalInputRequest(
    DateTime ExpectedAcceptedStartedAt,
    long ExpectedLastSequence,
    string Input,
    bool RequireClaudeDialogClear = false,
    long? ExpectedInputRevision = null,
    Guid? ExpectedRuntimeEpoch = null,
    ClaudeDialogInputIntent DialogIntent = ClaudeDialogInputIntent.None,
    RunnerTaskLaunch? TaskLaunch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RunnerAutomaticArmInput? AutomaticArm = null);

public sealed record RunnerAutomaticArmInput(Guid ArmId, long ClaimInputRevision);

public sealed record RunnerConditionalInputFenceRequest(
    int Version,
    Guid SessionId,
    DateTime AcceptedStartedAt,
    Guid RuntimeEpoch,
    Guid ArmId,
    long ClaimInputRevision)
{
    public const int CurrentVersion = 1;
}

public static class ConditionalInputFenceOutcomes
{
    public const string Busy = "busy";
    public const string Held = "held";
    public const string Stale = "stale";
    public const string Unsupported = "unsupported";
    public const string Clear = "clear";
}

public sealed record RunnerConditionalInputFenceResult(
    int Version,
    Guid SessionId,
    DateTime AcceptedStartedAt,
    Guid RuntimeEpoch,
    Guid ArmId,
    long ClaimInputRevision,
    string Outcome,
    string? Reason,
    long? FenceInputRevision = null,
    long? InputRevision = null,
    long? OutputSequence = null);

// Finite internal maintenance actions; none can carry arbitrary task text into a dialog.
public enum ClaudeDialogInputIntent { None, StartupTrust, StartupEffortKeep, StartupEffortSwitch, UnsafeDeleteNo, RemoteControlDismiss }

public sealed record RunnerConditionalInputResult(
    Guid SessionId,
    string Outcome,
    DateTime? AcceptedStartedAt = null,
    long? LastSequence = null);
