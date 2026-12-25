using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2140 S3b-2. The operator routes for runner <c>desktop</c>: one read of the direct runner's slot ledger, and the
/// cold reset and quarantine release forwarded to it. The store is the one the runner advertises and its ledger names; the
/// direct executor wants each slot's lease generation and preparation (cold reset) and the directory generation (quarantine
/// release), which come from that same read. The runner's own checks still decide; nothing here changes a slot.
/// </summary>
public static class DirectWorkspaceSlotOperations
{
    public const string UnavailableCode = "workspace_slot_runner_unavailable";

    public static async Task<WorkspaceSlotLedgerView> ReadAsync(IDirectWorkspaceSlotClient? client, CancellationToken ct)
    {
        var capabilities = client is null ? null : await client.GetCapabilitiesAsync(ct);
        if (capabilities?.WorkspaceStoreId is not { } store || store == Guid.Empty
            || capabilities.Features?.Contains(RunnerCapabilityFeatures.WorkspaceSlotV1, StringComparer.Ordinal) != true)
            throw new ConflictException("The desktop runner does not advertise workspace slots.", UnavailableCode);
        var ledger = await client!.GetWorkspaceSlotLedgerAsync(ct);
        if (ledger.StoreId != store)
            throw new ConflictException("The desktop runner's slot store changed while it was read; read it again.", UnavailableCode);
        return ledger;
    }

    public static async Task<PhoneHomeWorkspaceSlotColdResetResponse> ColdResetAsync(IDirectWorkspaceSlotClient? client,
        IReadOnlyList<string>? slots, bool all, string requester, string reason, string operatorToken, CancellationToken ct)
    {
        var ledger = await ReadAsync(client, ct);
        // A slot that never held a lease has no preparation and nothing to reset; all takes only the slots the runner can reset.
        var targets = all
            ? ledger.Slots.Where(slot => slot.State is "Free" or "Leased" or "ColdResetting" && !slot.ReleaseRequested
                && slot.PreparationId is not null).ToList()
            : (slots ?? []).Select(id => ledger.Slots.FirstOrDefault(slot => slot.SlotId == id && slot.PreparationId is not null)
                ?? throw new ConflictException($"Slot {id} is not a leased-before slot of the desktop runner.",
                    "workspace_slot_cold_reset_invalid")).ToList();
        if (targets.Count == 0)
            return new(Guid.Empty, []);
        var request = new PhoneHomeWorkspaceSlotColdResetRequest(Guid.NewGuid(), [.. targets.Select(slot => slot.SlotId)], false,
            requester, reason, [.. targets.Select(slot => new WorkspaceSlotColdResetTarget(slot.SlotId, slot.Generation, slot.PreparationId!.Value))]);
        return await client!.ColdResetWorkspaceSlotsAsync(new(ledger.StoreId, request), operatorToken, ct);
    }

    public static async Task<PhoneHomeWorkspaceSlotQuarantineReleaseResponse> ReleaseQuarantineAsync(IDirectWorkspaceSlotClient? client,
        string dirId, string disposition, string reason, string operatorToken, CancellationToken ct)
    {
        var ledger = await ReadAsync(client, ct);
        var entry = ledger.Quarantines.FirstOrDefault(item => item.DirId == dirId)
            ?? throw new ConflictException($"Quarantined directory {dirId} is not open on the desktop runner.",
                "workspace_slot_quarantine_release_invalid");
        return await client!.ReleaseWorkspaceSlotQuarantineAsync(
            new(ledger.StoreId, new(dirId, disposition, reason, entry.DirectoryGeneration)), operatorToken, ct);
    }

    /// <summary>
    /// Review 90496e19 N-2. After the operator recorded a stuck direct slot released, ask the desktop runner to free the lease
    /// too. The runner's own owner check decides (Review ac67d67a A-1): it answers <c>already_free</c> once it freed that lease
    /// and refuses a slot that moved on to another generation or task, which reads <c>not_held</c>. Its CARD-2689 check decides
    /// as for any release: work not on origin is quarantined (the directory is kept), never discarded. <c>unknown (code)</c>
    /// means the ask did not complete; running the same record again asks again.
    /// </summary>
    public static async Task<string> FreeRecordedLeaseAsync(IDirectWorkspaceSlotClient? client, Guid taskId, string slotId,
        int generation, CancellationToken ct)
    {
        try
        {
            var ledger = await ReadAsync(client, ct);
            var answer = await client!.ReleaseWorkspaceSlotAsync(new(ledger.StoreId, new(slotId, generation, taskId, TaskSettled: true)), ct);
            return string.IsNullOrWhiteSpace(answer.Detail) ? answer.Outcome : answer.Outcome + ": " + answer.Detail;
        }
        catch (ConflictException ex) when (ex.Code is WorkspaceSlotCodes.GenerationMismatch or WorkspaceSlotCodes.TaskMismatch)
        {
            return "not_held";
        }
        catch (Exception ex) when (ex is HttpException or HttpRequestException or System.Text.Json.JsonException or InvalidOperationException
                                       || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return $"unknown ({(ex as HttpException)?.Code ?? ex.GetType().Name})";
        }
    }
}
