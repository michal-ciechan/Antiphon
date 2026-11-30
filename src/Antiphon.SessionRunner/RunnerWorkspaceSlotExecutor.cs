using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>One mutation gate and recovery cadence for the runner's workspace operations.</summary>
internal sealed class RunnerWorkspaceSlotExecutor(
    Func<RunnerWorkspaceService> workspace, string runnerId, Func<Guid> readStore, TimeProvider time)
{
    internal SemaphoreSlim MutationLock { get; } = new(1, 1);
    private DateTimeOffset? _maintainedAt;

    internal async Task<T> RunDirectAsync<T>(
        Func<CancellationToken, Task<T>> action, CancellationToken disconnected, CancellationToken stopping)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(disconnected, stopping);
        wait.CancelAfter(DirectWorkspaceSlotWire.MutationTimeout);
        await MutationLock.WaitAsync(wait.Token);
        try
        {
            wait.Token.ThrowIfCancellationRequested();
            // A client can lose its reply while a durable operation is completing.
            return await action(stopping);
        }
        finally { MutationLock.Release(); }
    }

    // These operations run under MutationLock. Phone-home also uses that gate for
    // ordinary workspace commands and honors its pending session-placement boundary.
    internal Task<PhoneHomeWorkspaceMirrorResponse> LeaseAsync(PhoneHomeWorkspaceMirrorRequest request, CancellationToken ct)
    {
        if (request.Slot != true || request.Binding is not { } binding)
            throw Refuse("A bound slot lease is required.");
        if (binding.RunnerId != runnerId)
            throw Refuse("runner_store_mismatch");
        if (!Guid.TryParse(binding.RunnerStoreId, out var store))
            throw Refuse("runner_store_mismatch");
        RequireStore(store);
        if (runnerId == RunnerPlatformWire.DesktopId
            && (binding.Attempt <= 0 || binding.SourceFullRef != "refs/heads/" + request.Branch
                || !DelegateBranchName.TryParse(request.Branch, out var branch)
                || branch.Branch != request.Branch || branch.ShortId != binding.TaskId.ToString("N")[..8]))
            throw Refuse("slot_source_mismatch");
        return UsePoolAsync((_, token) => workspace().MirrorAsync(request, token), ct);
    }

    internal Task<PhoneHomeWorkspaceSlotReleaseResponse> ReleaseAsync(
        PhoneHomeWorkspaceSlotReleaseRequest request, CancellationToken ct, Guid? store = null)
    {
        if (store is { } expected) RequireStore(expected);
        Pool().RequireReleaseOwner(request);
        return UsePoolAsync((pool, token) => pool.ReleaseAsync(request, token), ct);
    }

    internal Task<PhoneHomeWorkspacePublishResponse> PublishAsync(
        PhoneHomeWorkspacePublishRequest request, CancellationToken ct) =>
        workspace().PublishAsync(request, ct);

    internal async Task<PhoneHomeWorkspacePublishResponse> PublishBoundAsync(
        DirectWorkspaceSlotPublish request, CancellationToken ct)
    {
        RequireStore(request.StoreId);
        if (request.Request is null)
            throw Refuse("Workspace publish body is required.");
        Pool().RequirePublicationOwner(request);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(DirectWorkspaceSlotWire.PublishTimeout);
        return await PublishAsync(request.Request, deadline.Token);
    }

    internal Task<PhoneHomeWorkspaceSlotColdResetResponse> ColdResetAsync(
        PhoneHomeWorkspaceSlotColdResetRequest request, CancellationToken ct, Guid? store = null)
    {
        if (store is { } expected)
        {
            RequireStore(expected);
            return Pool().ColdResetAsync(request, ct, requireCoordinates: true);
        }
        if (Pool().HasColdResetIntent(request.RequestId))
            return Pool().ColdResetAsync(request, ct);
        return UsePoolAsync((pool, token) => pool.ColdResetAsync(request, token), ct);
    }

    internal Task<PhoneHomeWorkspaceSlotQuarantineReleaseResponse> ReleaseQuarantineAsync(
        PhoneHomeWorkspaceSlotQuarantineReleaseRequest request, CancellationToken ct, Guid? store = null)
    {
        if (store is { } expected)
            RequireStore(expected);
        return Pool().ReleaseQuarantineAsync(request, ct, requireGeneration: store is not null);
    }

    private void RequireStore(Guid expected)
    {
        var actual = readStore();
        if (actual == Guid.Empty)
            throw Refuse("recipient_store_unreadable");
        if (actual != expected)
            throw Refuse("runner_store_mismatch");
    }

    private RunnerWorkspaceSlotPool Pool() => workspace().SlotPool ?? throw Refuse(WorkspaceSlotCodes.Disabled);

    private async Task<T> UsePoolAsync<T>(
        Func<RunnerWorkspaceSlotPool, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        var pool = Pool();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (runnerId == RunnerPlatformWire.DesktopId)
            budget.CancelAfter(DirectWorkspaceSlotWire.MutationTimeout);
        var token = budget.Token;
        var now = time.GetUtcNow();
        try
        {
            if (_maintainedAt is null || now - _maintainedAt >= TimeSpan.FromMinutes(15))
            {
                if (_maintainedAt is null)
                    await pool.StartAsync(token);
                else
                    await pool.MaintainAsync(token);
                _maintainedAt = now;
            }
            return await action(pool, token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // A canceled action may have recorded intent. Recover it before the next mutation.
            _maintainedAt = null;
            throw;
        }
    }

    private static PhoneHomeAdmissionException Refuse(string detail) =>
        new(PhoneHomeProblemTypes.UnsupportedTarget, detail, 409);
}
