using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Operations that require a phone-home runner transport.</summary>
public interface IPhoneHomeRunnerClient : ISessionRunnerClient
{
    /// <summary>The store registered on this client's connection, or null if it cannot be verified.</summary>
    Guid? RegistrationStoreId => null;

    Task<CodexQuotaReadResult?> ReadCodexQuotaAsync(CodexQuotaReadRequest request, CancellationToken ct) =>
        Task.FromResult<CodexQuotaReadResult?>(null);

    /// <summary>GitHub #257: start a repo command on this runner; null when it does not run Command schedules' commands.</summary>
    Task<PhoneHomeRepoCommandStatus?> RunRepoCommandAsync(PhoneHomeRunRepoCommandRequest request, CancellationToken ct) =>
        Task.FromResult<PhoneHomeRepoCommandStatus?>(null);

    /// <summary>GitHub #257: how a started repo command is doing; null when the runner cannot say (not connected, or no such operation).</summary>
    Task<PhoneHomeRepoCommandStatus?> RepoCommandStatusAsync(PhoneHomeRepoCommandStatusRequest request, CancellationToken ct) =>
        Task.FromResult<PhoneHomeRepoCommandStatus?>(null);

    /// <summary>
    /// GitHub #264: replace this runner's setting overrides; null when it does not take them (no <c>settingOverridesV1</c>), is not
    /// current, or did not answer.
    /// </summary>
    Task<PhoneHomeApplySettingsResult?> ApplySettingsAsync(PhoneHomeApplySettingsRequest request, CancellationToken ct) =>
        Task.FromResult<PhoneHomeApplySettingsResult?>(null);

    Task<RunnerRetireResult> RetireAsync(bool force, string reason, CancellationToken ct);

    Task ReleaseGhostSlotAsync(GhostSlotReleaseRequest request, CancellationToken ct) =>
        throw new NotSupportedException("Generation-bound slot release is unavailable.");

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
