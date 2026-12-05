using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

internal readonly record struct WorkspaceDiskAlertVolume(string RunnerId, string VolumePath);
internal sealed record WorkspaceDiskAlertLevel(Alert Payload, int Thresholds);
internal sealed record WorkspaceDiskAlertObservation(WorkspaceDiskAlertVolume Volume, DateTime CapturedAt,
    IReadOnlyList<WorkspaceDiskAlertLevel> Levels)
{
    internal const string AlertSource = "workspace-disk";
}

internal readonly record struct WorkspaceDiskAlertClaim(Guid AlertId, AlertSeverity Severity, Guid ClaimId,
    int Attempts, bool AlreadyRouted);

internal interface IWorkspaceDiskAlertStore
{
    Task<IReadOnlyList<Alert>> CaptureAsync(WorkspaceDiskAlertObservation observation, DateTime now, CancellationToken ct);
    Task<IReadOnlyList<WorkspaceDiskAlertClaim>> ClaimDueAsync(DateTime now, CancellationToken ct);
    Task<int> SettleAsync(WorkspaceDiskAlertClaim claim, bool accepted, DateTime now, CancellationToken ct);
    Task<int> PruneRetiredAsync(IReadOnlyList<WorkspaceDiskAlertVolume> watched, CancellationToken ct);
}
