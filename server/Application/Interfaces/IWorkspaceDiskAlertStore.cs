using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

internal readonly record struct WorkspaceDiskAlertVolume(string RunnerId, string VolumePath);
internal sealed record WorkspaceDiskAlertLevel(Alert Payload, int Thresholds)
{
    public bool FallbackPersisted { get; set; }
    public bool FallbackAccepted { get; set; }
}
internal sealed record WorkspaceDiskAlertObservation(WorkspaceDiskAlertVolume Volume, DateTime CapturedAt,
    IReadOnlyList<WorkspaceDiskAlertLevel> Levels)
{
    internal const string AlertSource = "workspace-disk";
}

internal readonly record struct WorkspaceDiskAlertClaim(Guid AlertId, AlertSeverity Severity, Guid ClaimId,
    int Attempts, bool AlreadyRouted);

internal readonly record struct WorkspaceDiskAlertProgress(AlertSeverity Severity, DateTime? LastSampleAt,
    int Thresholds, Guid? PendingAlertId);

internal readonly record struct WorkspaceDiskFallbackIntake(bool Inserted, bool NeedsRouting);

internal sealed class WorkspaceDiskAlertCommitUnconfirmedException(Exception cause)
    : Exception("Could not verify the workspace disk alert capture commit", cause);

internal interface IWorkspaceDiskAlertStore
{
    Task<IReadOnlyList<Alert>> CaptureAsync(WorkspaceDiskAlertObservation observation, DateTime now, CancellationToken ct);
    Task<WorkspaceDiskFallbackIntake> PersistFallbackAsync(Alert alert, CancellationToken ct);
    Task<WorkspaceDiskAlertProgress[]> ReadProgressAsync(WorkspaceDiskAlertVolume volume, CancellationToken ct);
    Task<IReadOnlyList<WorkspaceDiskAlertClaim>> ClaimDueAsync(DateTime now, CancellationToken ct);
    Task<int> SettleAsync(WorkspaceDiskAlertClaim claim, bool accepted, DateTime now, CancellationToken ct);
    Task<int> PruneRetiredAsync(IReadOnlyList<WorkspaceDiskAlertVolume> watched, CancellationToken ct);
}
