using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

// The dispatcher gives up the mutation lock for this work and takes it back before returning.
internal delegate Task RunSlotCleanup(Func<Task> cleanup);

/// <summary>One mutation gate and recovery cadence for the runner's workspace operations.</summary>
internal sealed class RunnerWorkspaceSlotExecutor(
    Func<RunnerWorkspaceService> workspace, string runnerId, Func<Guid>? readStore, TimeProvider time)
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
        if (binding.Attempt <= 0 || binding.SourceFullRef != "refs/heads/" + request.Branch
                || !DelegateBranchName.TryParse(request.Branch, out var branch)
                || branch.Branch != request.Branch || branch.ShortId != binding.TaskId.ToString("N")[..8])
            throw Refuse("slot_source_mismatch");
        return UseDirectPoolAsync((_, token) => workspace().MirrorSlotAsync(request, token, direct: true), ct);
    }

    internal async Task PrepareMirrorAsync(Guid taskId, CancellationToken ct, RunSlotCleanup? outside = null)
    {
        if (_maintainedAt is not null)
            await Pool().RecoverForMirrorAsync(taskId, ct, outside);
        await MaintainAsync(ct, outside);
    }

    internal async Task<PhoneHomeWorkspaceSlotReleaseResponse> ReleaseAsync(
        PhoneHomeWorkspaceSlotReleaseRequest request, CancellationToken ct, Guid? store = null, RunSlotCleanup? outside = null)
    {
        if (store is not { } expected)
        {
            var recovered = _maintainedAt is null ? null : await Pool().RecoverReleaseAsync(request, ct, outside);
            var pool = await MaintainAsync(ct, outside);
            // Settlement already woke any capacity waiter, which can immediately reuse the slot.
            return recovered ?? await pool.ReleaseAsync(request, outside, ct);
        }
        RequireStore(expected);
        Pool().RequireReleaseOwner(request);
        return await UseDirectPoolAsync((pool, token) => pool.ReleaseAsync(request, token), ct);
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

    internal async Task<PhoneHomeWorkspaceSlotColdResetResponse> ColdResetAsync(
        PhoneHomeWorkspaceSlotColdResetRequest request, CancellationToken ct, Guid? store = null, RunSlotCleanup? outside = null)
    {
        if (store is not { } expected)
            return await (await MaintainAsync(ct, outside)).ColdResetAsync(request, outside, ct);
        RequireStore(expected);
        Pool().RequireDirectColdReset(request);
        return await UseDirectPoolAsync((pool, token) => pool.ColdResetDirectAsync(request, token), ct);
    }

    internal async Task<PhoneHomeWorkspaceSlotQuarantineReleaseResponse> ReleaseQuarantineAsync(
        PhoneHomeWorkspaceSlotQuarantineReleaseRequest request, CancellationToken ct, Guid? store = null, RunSlotCleanup? outside = null)
    {
        if (store is not { } expected)
            return await (await MaintainAsync(ct, outside)).ReleaseQuarantineAsync(request, outside, ct);
        RequireStore(expected);
        return await UseDirectPoolAsync((pool, token) => pool.ReleaseQuarantineAsync(request, token, requireGeneration: true), ct);
    }

    private void RequireStore(Guid expected)
    {
        var actual = readStore?.Invoke() ?? Guid.Empty;
        if (actual == Guid.Empty)
            throw Refuse("recipient_store_unreadable");
        if (actual != expected)
            throw Refuse("runner_store_mismatch");
    }

    private RunnerWorkspaceSlotPool Pool() => workspace().SlotPool ?? throw Refuse(WorkspaceSlotCodes.Disabled);

    internal async Task<RunnerWorkspaceSlotPool> MaintainAsync(CancellationToken ct, RunSlotCleanup? outside = null)
    {
        var pool = Pool();
        var now = time.GetUtcNow();
        if (now - _maintainedAt < TimeSpan.FromMinutes(15)) return pool;
        // Claim the pass before lending the gate. A disconnect still requires startup recovery.
        var startup = _maintainedAt is null;
        _maintainedAt = DateTimeOffset.MaxValue;
        try
        {
            await pool.MaintainAsync(startup, outside, ct);
            _maintainedAt = now;
            return pool;
        }
        catch
        {
            _maintainedAt = null;
            throw;
        }
    }

    private async Task<T> UseDirectPoolAsync<T>(
        Func<RunnerWorkspaceSlotPool, CancellationToken, Task<T>> action, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(DirectWorkspaceSlotWire.MutationTimeout);
        var token = budget.Token;
        try
        {
            return await action(await MaintainAsync(token), token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException
                                       or PhoneHomeAdmissionException)
        {
            // A canceled or refused action may have recorded intent, such as a reset whose git could not
            // start after Releasing (CARD-2689). Recover it before the next mutation.
            _maintainedAt = null;
            throw;
        }
    }

    private static PhoneHomeAdmissionException Refuse(string detail) =>
        new(PhoneHomeProblemTypes.UnsupportedTarget, detail, 409);
}
