using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Interfaces;

public interface IDirectWorkspaceSlotClient
{
    Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct);
    /// <summary>CARD-2140 S3b-2. The operator read of the direct runner's slot ledger.</summary>
    Task<WorkspaceSlotLedgerView> GetWorkspaceSlotLedgerAsync(CancellationToken ct);
    Task<PhoneHomeWorkspaceMirrorResponse> LeaseWorkspaceSlotAsync(PhoneHomeWorkspaceMirrorRequest request, CancellationToken ct);
    Task<PhoneHomeWorkspacePublishResponse> PublishWorkspaceSlotAsync(DirectWorkspaceSlotPublish request, CancellationToken ct);
    Task<PhoneHomeWorkspaceSlotReleaseResponse> ReleaseWorkspaceSlotAsync(
        DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotReleaseRequest> request, CancellationToken ct);
    Task<PhoneHomeWorkspaceSlotColdResetResponse> ColdResetWorkspaceSlotsAsync(
        DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotColdResetRequest> request, string? operatorToken, CancellationToken ct);
    Task<PhoneHomeWorkspaceSlotQuarantineReleaseResponse> ReleaseWorkspaceSlotQuarantineAsync(
        DirectWorkspaceSlotRequest<PhoneHomeWorkspaceSlotQuarantineReleaseRequest> request, string? operatorToken, CancellationToken ct);
}
