using System.Diagnostics;
using Antiphon.SessionRunner.Contracts;
using static Antiphon.SessionRunner.RunnerWorkspaceNoFollowDelete;

namespace Antiphon.SessionRunner;

internal sealed partial class RunnerEvidenceRetention
{
    internal sealed record DebugSweep(DebugEvidenceCustody Custody, Func<Guid, CancellationToken, Task<bool>>? OwnerCurrent,
        Func<Guid, string, CancellationToken, Task>? Authorize, Func<int, string, ulong?> ReadMount,
        Action<string>? BeforeLease, Action<string>? BeforeNativeUnlink, int ReportBudget);

    private async Task<(List<TempSweepCandidate> Rows, int Count, long Bytes, bool Truncated, bool AuthorityLost)> SweepDebugAsync(
        PhoneHomeTempSweepRequest request, DebugSweep debug, int entryBudget, long byteBudget,
        Func<string, HolderScan> inspectHolders, RunnerTempSweepDispositionJournal? dispositions, long started, CancellationToken ct)
    {
        const string family = DebugEvidenceRetentionRequest.Family;
        var root = debug.Custody.Root;
        var policy = request.Evidence!.Debug!;
        var owners = policy.Owners.ToHashSet();
        var now = clock.GetUtcNow().UtcDateTime;
        var cutoff = now.AddHours(-Math.Max(request.MinAgeHours, policy.AgeDays * 24));
        var execute = request.Mode == TempSweepModes.Execute;
        var timeBudget = TimeSpan.FromMinutes(5);
        var startedClock = clock.GetTimestamp();
        bool OutOfTime() => Stopwatch.GetElapsedTime(started) >= timeBudget || clock.GetElapsedTime(startedClock) >= timeBudget;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeBudget);
        var token = deadline.Token;
        var rows = new List<TempSweepCandidate>();
        var count = 0;
        var bytes = 0L;
        var kept = 0;
        var truncated = false;
        LinuxLeaf parent;
        IReadOnlyList<string> names;
        try
        {
            if (IsLinuxEntryAbsent(root))
                return (rows, 0, 0, false, false);
            parent = debug.Custody.VerifyRoot(debug.ReadMount);
            names = ListDebugEvidenceNames(root, parent, debug.ReportBudget + entryBudget + 1, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            rows.Add(new(".", family, TempSweepCodes.Kept, "debug_root_unproven", Root: root));
            return (rows, 0, 0, false, false);
        }

        foreach (var name in names)
        {
            ct.ThrowIfCancellationRequested();
            if (count >= entryBudget || kept >= debug.ReportBudget || OutOfTime())
            {
                truncated = true;
                break;
            }

            TempSweepCandidate row;
            try
            {
                row = await EvaluateAsync(name);
            }
            catch (RetentionAuthorityUnavailableException)
            {
                return (rows, count, bytes, truncated, true);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && token.IsCancellationRequested)
            {
                return (rows, count, bytes, true, false);
            }
            rows.Add(row);
            if (row.Verdict is TempSweepCodes.Removed or TempSweepCodes.WouldRemove)
            {
                count++;
                bytes += row.Bytes;
            }
            else
                kept++;
        }

        return (rows, count, bytes, truncated, false);

        async Task<TempSweepCandidate> EvaluateAsync(string name)
        {
            var path = Path.Combine(root, name);
            var displayName = DebugEvidenceCustody.RegisteredName(name) ? name : Uri.EscapeDataString(name);
            Guid? taskId = null;
            DateTime? newest = null;
            long size = 0;
            TempSweepDisposition? receipt = null;
            TempSweepCandidate Keep(string reason) => new(displayName, family, TempSweepCodes.Kept, reason, size, newest,
                Detail: newest is null ? "bytes=unknown;ageHours=unknown" : null,
                Root: root, TaskId: taskId, DispositionId: receipt?.Id, DispositionIdentity: receipt?.Identity,
                CompletedAtUtc: receipt?.CompletedAtUtc);

            if (!DebugEvidenceCustody.RegisteredName(name))
                return Keep("debug_name_unregistered");
            if (IsExempt(path, request.Evidence.Exemptions))
                return Keep("exempt");
            if (debug.OwnerCurrent is null || execute && (debug.Authorize is null || dispositions is null))
                return Keep("debug_authority_unavailable");

            try
            {
                // The first stat is diagnostic only. No contents or registration are read until the lease is held.
                var selected = ReadLinuxLeaf(path, debug.ReadMount);
                if (selected.ParentIdentity != parent.Identity || selected.Mount != parent.Mount)
                    return Keep("outside_scope");
                if (selected.Kind == 0xa000)
                    return Keep(TempSweepCodes.Symlink);
                if (selected.Kind != 0x4000)
                    return Keep(TempSweepCodes.UnprovenContent);
                debug.BeforeLease?.Invoke(path);
                using var lease = debug.Custody.Acquire(name, exclusive: true);
                var leaf = ReadLinuxLeaf(path, debug.ReadMount);
                if (leaf != selected)
                    return Keep(TempSweepCodes.ChangedSinceInventory);
                if (ownerUid(path) != runnerUid)
                    return Keep(TempSweepCodes.ForeignOwner);
                var owner = debug.Custody.ReadOwner(path, leaf);
                if (!owners.Contains(owner) || !await debug.OwnerCurrent(owner, token))
                    return Keep("owner_not_terminal");
                taskId = owner;

                static bool Protected(string name) => IsProtectedName(Path.GetFileName(name));
                var entries = await InventoryAsync(path, leaf.Identity, token, metadataOnly: true, readMount: debug.ReadMount,
                    refuseEntry: Protected, protectRepositoriesUnder: root);
                if (entries.Any(entry => ownerUid(Path.Combine(path, entry.Path)) != runnerUid))
                    return Keep(TempSweepCodes.ForeignOwner);
                newest = entries.Where(entry => !entry.Directory).Select(entry => entry.ModifiedUtc).Max() ?? leaf.ModifiedUtc;
                size = entries.Sum(entry => entry.Size);
                if (newest > cutoff)
                    return Keep(TempSweepCodes.TooYoung);
                if (size > byteBudget - bytes || OutOfTime())
                    return Keep(TempSweepCodes.TickBound);

                void RequireNoHolder(HolderScan scan)
                {
                    if (!scan.Complete)
                        throw new Refusal(TempSweepCodes.HolderScanUnknown, path);
                    if (scan.Holders.Count > 0)
                        throw new Refusal(TempSweepCodes.LiveProcess, path);
                }

                RequireNoHolder(inspectHolders(path));
                if (execute)
                {
                    await debug.Authorize!(owner, path, token);

                    void ConfirmBeforeUnlink()
                    {
                        if (OutOfTime())
                            throw new Refusal(TempSweepCodes.TickBound, path);
                        lease.Verify();
                        if (debug.Custody.VerifyRoot(debug.ReadMount).Identity != parent.Identity)
                            throw new Refusal(TempSweepCodes.ChangedSinceInventory, root);
                        RequireNoHolder(holders.ScanForUnlink(path, token));
                    }

                    await dispositions!.RemoveAsync(request, path, family, leaf, size, () =>
                        DeleteOwnedAsync(path, leaf.Identity, entries, null, null, token, metadataOnly: true,
                            beforeDisposition: _ =>
                            {
                                RequireNoHolder(holders.Scan(path, token));
                                return Task.CompletedTask;
                            },
                            expectedLeaf: leaf, readMount: debug.ReadMount, refuseEntry: Protected,
                            authorizeUnlink: cancellation => debug.Authorize(owner, path, cancellation), confirmBeforeUnlink: ConfirmBeforeUnlink,
                            protectRepositoriesUnder: root, requiredUid: (uint)runnerUid,
                            beforeNativeUnlink: debug.BeforeNativeUnlink),
                        token, owner, newest, clock, record => receipt = record);
                }

                return new(name, family, execute ? TempSweepCodes.Removed : TempSweepCodes.WouldRemove,
                    Bytes: size, NewestWriteUtc: newest, Root: root, TaskId: taskId, DispositionId: receipt?.Id,
                    DispositionIdentity: receipt?.Identity, CompletedAtUtc: receipt?.CompletedAtUtc);
            }
            catch (Refusal refusal)
            {
                return Keep(refusal.Reason);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                return Keep(receipt is null ? TempSweepCodes.UnprovenContent : TempSweepCodes.DeleteFailed);
            }
        }
    }
}
