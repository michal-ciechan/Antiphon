using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Operations that require a phone-home runner transport.</summary>
public interface IPhoneHomeRunnerClient : ISessionRunnerClient
{
    Task<CodexQuotaReadResult?> ReadCodexQuotaAsync(CodexQuotaReadRequest request, CancellationToken ct) =>
        Task.FromResult<CodexQuotaReadResult?>(null);

    /// <summary>GitHub #257: start a repo command on this runner; null when it does not run Command schedules' commands.</summary>
    Task<PhoneHomeRepoCommandStatus?> RunRepoCommandAsync(PhoneHomeRunRepoCommandRequest request, CancellationToken ct) =>
        Task.FromResult<PhoneHomeRepoCommandStatus?>(null);

    /// <summary>GitHub #257: how a started repo command is doing; null when the runner cannot say (not connected, or no such operation).</summary>
    Task<PhoneHomeRepoCommandStatus?> RepoCommandStatusAsync(PhoneHomeRepoCommandStatusRequest request, CancellationToken ct) =>
        Task.FromResult<PhoneHomeRepoCommandStatus?>(null);

    Task<RunnerRetireResult> RetireAsync(bool force, string reason, CancellationToken ct);

    Task<PhoneHomeWorkspaceMirrorResponse> MirrorWorkspaceAsync(
        PhoneHomeWorkspaceMirrorRequest request, CancellationToken ct);

    Task<PhoneHomeWorkspacePublishResponse> PublishWorkspaceAsync(
        PhoneHomeWorkspacePublishRequest request, CancellationToken ct);

    Task<PhoneHomeWorkspaceSlotReleaseResponse> ReleaseWorkspaceSlotAsync(
        PhoneHomeWorkspaceSlotReleaseRequest request, CancellationToken ct);

    Task<PhoneHomeWorkspaceRetentionInventoryResponse> GetWorkspaceRetentionInventoryAsync(CancellationToken ct);

    Task<PhoneHomeWorkspaceRetainResponse> RetainWorkspaceAsync(
        PhoneHomeWorkspaceRetainRequest request, CancellationToken ct);

    Task<PhoneHomeTempSweepResponse> TempSweepAsync(PhoneHomeTempSweepRequest request, CancellationToken ct);

    Task<PhoneHomeWorkspaceRemoveResponse> RemoveWorkspaceAsync(
        PhoneHomeWorkspaceRemoveRequest request, CancellationToken ct, Func<CancellationToken, ValueTask<string?>>? beforeSend = null);
}
