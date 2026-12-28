using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Dtos;

public enum WorktreeRemovalPurpose { Publication, LocalMerge, Verification, SettledTask, UnclaimedCreation }

/// <summary>
/// CARD-2829: what <c>WorktreeManager.CreateAsync</c> writes before the folder and the branch exist. It says which
/// creation made them and at which commit, never that they may be deleted.
/// </summary>
public sealed record WorktreeCreationRecord(Guid CreationId, string RepositoryPath, string WorktreePath, string Branch,
    string StartSha, string? GitDirectory, DateTimeOffset LastTouchedAt);

/// <summary>The one task a creation belongs to, and why its folder must stay. No reason: nobody can claim it any more.</summary>
public sealed record UnclaimedCreationVerdict(Guid? TaskId, string? Reason);

/// <summary>Coordinates to recheck, never authority by themselves.</summary>
public sealed record WorktreeRemovalRequest(WorktreeRemovalPurpose Purpose,
    LandSourceCoordinates Source, string CommonDirectory, string GitDirectory,
    string ExpectedSourceSha, string ExpectedTargetSha, Guid? LandingId, RepositoryLease Lease,
    bool TargetCheckoutRecorded = false, string? TargetCheckoutPath = null, Guid? VerificationSealId = null,
    WorktreeCleanupContext? CleanupContext = null, string? ManagedRoot = null,
    Guid? RetirementId = null, bool HasDeletionIntent = false,
    string? LandedSha = null, Guid? CardDoneEndpointId = null,
    // CARD-1717 D-1. Re-read immediately before each irreversible step. Null skips the gate
    // (caller-filed, publication, local merge); a system:desktop-legacy-policy release without it is
    // refused (B-B-1). A reason preserves the bytes.
    Func<CancellationToken, ValueTask<string?>>? LiveAuthorization = null,
    // CARD-1708. Set for a system:desktop-legacy-policy release: before anything moves, each commit only the tree's
    // HEAD reflog or its branch reflog reaches gets refs/antiphon/salvage/<SalvageScope>/<sha>; a failure refuses.
    string? SalvageScope = null,
    // CARD-2829. The creation record an UnclaimedCreation removal is about; it is read again before each step.
    Guid? CreationId = null,
    // CARD-2829. A registration of that creation that changed after this moment is in someone's hands.
    DateTimeOffset? RegistrationSettledBefore = null)
{
    internal Services.RetirementLeaseScope? Retirement { get; init; }
}
