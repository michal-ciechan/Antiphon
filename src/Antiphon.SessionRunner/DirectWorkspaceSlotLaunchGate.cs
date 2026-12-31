using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// GitHub #395: <c>POST /sessions</c> started a session without looking at the workspace slot its working directory is in, so a
/// session could start in a direct-pool slot while the slot was being cleaned. A clean scans for processes that still use the slot,
/// and a session that started and exited before the last scan went unnoticed. A start whose working directory is inside a slot now
/// takes the pool's mutation lock (the one every slot operation holds) and is refused with 409 unless the slot is
/// <see cref="WorkspaceSlotStates.Leased"/>. The start runs under the lock, so no clean can begin between the check and the
/// launch. Phone-home launches already share a lock with the slot operations; a start outside every slot is unchanged.
/// </summary>
internal static class DirectWorkspaceSlotLaunchGate
{
    /// <summary>The problem type of a start refused because its slot is not leased.</summary>
    internal const string NotLeased = "workspace_slot_not_leased";

    /// <summary>The problem type of a start that waited <see cref="DirectWorkspaceSlotWire.MutationTimeout"/> for the slot lock.</summary>
    internal const string Busy = "workspace_slot_busy";

    /// <summary>Starts a session through <paramref name="start"/>, guarded by the direct slot pool of <paramref name="slots"/> (null: none).</summary>
    internal static Task<IResult> StartAsync(DirectWorkspaceSlotHost? slots, string? cwd, Func<Task<IResult>> start, CancellationToken ct) =>
        StartAsync(slots?.Executor?.MutationLock, () => slots?.SlotContaining(cwd), start, DirectWorkspaceSlotWire.MutationTimeout, ct);

    /// <summary>
    /// The gate: no slot holds the working directory (<paramref name="slotOf"/> null), so <paramref name="start"/> runs as before;
    /// otherwise under <paramref name="mutationLock"/>, and only while the slot, read again under the lock, is leased.
    /// </summary>
    internal static async Task<IResult> StartAsync(SemaphoreSlim? mutationLock, Func<WorkspaceSlotRecord?> slotOf, Func<Task<IResult>> start,
        TimeSpan wait, CancellationToken ct)
    {
        if (mutationLock is null || slotOf() is not { } seen)
            return await start();

        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(ct);
        waiting.CancelAfter(wait);
        try
        {
            await mutationLock.WaitAsync(waiting.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Results.Problem(title: Busy, statusCode: 409, type: Busy,
                detail: $"Workspace slot {seen.Id} stayed busy with another slot operation; the session was not started.");
        }

        try
        {
            if (slotOf() is not { State: WorkspaceSlotStates.Leased, ReleaseRequested: false })
            {
                var state = slotOf()?.State ?? "gone";
                return Results.Problem(title: NotLeased, statusCode: 409, type: NotLeased,
                    detail: $"Workspace slot {seen.Id} is {state}; a session starts in a slot only while the slot is leased.");
            }

            return await start();
        }
        finally
        {
            mutationLock.Release();
        }
    }
}
