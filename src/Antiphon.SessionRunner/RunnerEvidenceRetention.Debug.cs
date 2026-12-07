using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using static Antiphon.SessionRunner.RunnerWorkspaceNoFollowDelete;

namespace Antiphon.SessionRunner;

internal sealed partial class RunnerEvidenceRetention
{
    private static readonly byte[] DebugContinuationKey = RandomNumberGenerator.GetBytes(32);

    internal async Task<PhoneHomeTempSweepResponse> CensusDebugAsync(PhoneHomeTempSweepRequest request,
        DebugEvidenceRetentionRequest policy, DebugEvidenceCustody custody, string ledgerRoot,
        Func<Guid, CancellationToken, Task<RunnerRetentionOwnerStatus>>? readOwner,
        Func<CancellationToken, Task<IReadOnlyList<string>?>>? readWorktrees,
        Func<int, string, ulong?> readMount, int rowLimit, long byteLimit, CancellationToken ct)
    {
        const string family = DebugEvidenceRetentionRequest.Family;
        var root = custody.Root;
        var cutoff = clock.GetUtcNow().UtcDateTime.AddHours(-Math.Max(request.MinAgeHours, policy.AgeDays * 24));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var token = deadline.Token;
        var rows = new List<TempSweepCandidate>();
        var bytes = 0L;
        var budgetRefusal = false;
        LinuxLeaf parent;
        IReadOnlyList<string> names;
        string identity;
        try
        {
            if (IsLinuxEntryAbsent(root))
                return policy.Continuation is null ? Result() : Result("debug_census_changed");
            parent = custody.VerifyRoot(readMount);
            identity = JsonSerializer.Serialize(new
            {
                root, parent, request.MinAgeHours, policy.AgeDays, byteLimit,
                exemptions = request.Evidence!.Exemptions.Order(StringComparer.Ordinal),
            });
            string? after = null;
            if (policy.Continuation is { } continuation)
            {
                if (continuation.Length is < 68 or > DebugEvidenceRetentionRequest.MaxContinuationLength
                    || continuation[64] != '.' || continuation[65] is not ('0' or '1'))
                    return Result("debug_continuation_invalid");
                var payload = continuation[65..];
                if (!continuation.AsSpan(0, 64).SequenceEqual(SignContinuation(identity, payload)))
                    return Result("debug_census_changed");
                budgetRefusal = payload[0] == '1';
                try
                {
                    after = new UTF8Encoding(false, true).GetString(Convert.FromHexString(payload[1..]));
                    if (after is "." or ".." || after.IndexOfAny(['/', '\0']) >= 0)
                        return Result("debug_continuation_invalid");
                }
                catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
                {
                    return Result("debug_continuation_invalid");
                }
            }

            // Inspect every top-level name before taking the bounded ordinal page. If that
            // inventory cannot finish, there is no proof that a token could safely advance.
            names = ListDebugEvidenceNames(root, parent, after, rowLimit + 1, token);
            if (custody.VerifyRoot(readMount) != parent)
                return Result("debug_census_changed");
        }
        catch (Refusal refusal) when (refusal.Reason == "debug_name_encoding_unproven")
        {
            return Result(refusal.Reason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return Result("debug_root_unproven");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && token.IsCancellationRequested)
        {
            return Result("debug_name_scan_budget");
        }

        var holdersAtStart = new Lazy<Func<string, HolderScan>>(() => holders.Capture(token));
        var ledger = new Lazy<CensusLedger?>(() => ReadCensusLedger(ledgerRoot, (uint)runnerUid));
        var worktrees = new Lazy<Task<IReadOnlyList<string>?>>(() =>
            readWorktrees?.Invoke(token) ?? Task.FromResult<IReadOnlyList<string>?>(null));
        string? last = null;
        try
        {
            foreach (var name in names.Take(rowLimit))
            {
                token.ThrowIfCancellationRequested();
                var row = await EvaluateAsync(name);
                if (row.Verdict == TempSweepCodes.WouldRemove)
                {
                    if (row.Bytes > byteLimit)
                    {
                        row = row with { Verdict = TempSweepCodes.Kept, Reason = "debug_candidate_byte_limit" };
                        budgetRefusal = true;
                    }
                    else if (row.Bytes > byteLimit - bytes)
                        return Finish("debug_page_byte_limit", last);
                    else
                        bytes += row.Bytes;
                }
                rows.Add(row);
                last = name;
            }
            return names.Count > rowLimit ? Finish("debug_page_row_limit", last) : Finish(null, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && token.IsCancellationRequested)
        {
            return Finish("debug_census_deadline", last);
        }

        PhoneHomeTempSweepResponse Finish(string? reason, string? cursor)
        {
            try
            {
                if (custody.VerifyRoot(readMount) != parent)
                    return Result("debug_census_changed", discardRows: true);
                if (rows.Any(row => row.Verdict == TempSweepCodes.WouldRemove) && ledger.Value is { } opened
                    && ReadLinuxLeaf(Path.Combine(ledgerRoot, "ledger.json")) != opened.File)
                    return Result("debug_slot_custody_changed", discardRows: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Result("debug_root_unproven", discardRows: true);
            }
            // A budget refusal travels with the cursor so the final page can still report an incomplete census.
            if (budgetRefusal)
                reason = "debug_candidate_budget";
            if (cursor is null)
                return Result(reason);
            var payload = (budgetRefusal ? "1" : "0") + Convert.ToHexString(Encoding.UTF8.GetBytes(cursor));
            return Result(reason, SignContinuation(identity, payload) + "." + payload);
        }

        PhoneHomeTempSweepResponse Result(string? reason = null, string? next = null, bool discardRows = false) =>
            new(TempSweepModes.DryRun, discardRows ? [] : rows, [], Complete: reason is null,
                Truncated: next is not null, Reason: reason, Root: root, Continuation: next);

        async Task<TempSweepCandidate> EvaluateAsync(string name)
        {
            var path = Path.Combine(root, name);
            var registered = DebugEvidenceCustody.RegisteredName(name);
            var display = registered ? name : Uri.EscapeDataString(name);
            Guid? owner = null;
            DateTime? newest = null;
            long size = 0;
            TempSweepCandidate Keep(string reason) => new(display, family, TempSweepCodes.Kept, reason, size, newest,
                Detail: newest is null ? "bytes=unknown;ageHours=unknown" : null, Root: root, TaskId: owner);
            if (!registered)
                return Keep("debug_name_unregistered");
            if (IsExempt(path, request.Evidence!.Exemptions))
                return Keep("exempt");

            try
            {
                var selected = ReadLinuxLeaf(path, readMount);
                if (selected.ParentIdentity != parent.Identity || selected.Mount != parent.Mount)
                    return Keep("outside_scope");
                if (selected.Kind == 0xa000)
                    return Keep(TempSweepCodes.Symlink);
                if (selected.Kind != 0x4000)
                    return Keep(TempSweepCodes.UnprovenContent);

                // The configured Debug root must itself be outside any worktree. Inventory
                // also checks the leaf and every descendant for Git metadata.
                var repositoryBoundary = Path.GetDirectoryName(root)!;
                RequireNoLinuxRepositoryAncestors(path, repositoryBoundary);
                using var lease = custody.Acquire(name, exclusive: true);
                if (ReadLinuxLeaf(path, readMount) != selected)
                    return Keep(TempSweepCodes.ChangedSinceInventory);
                if (ownerUid(path) != runnerUid)
                    return Keep(TempSweepCodes.ForeignOwner);
                owner = custody.ReadOwner(path, selected);

                if (ledger.Value is not { State: var slots })
                    return Keep("debug_slot_custody_unknown");
                if (slots.QuarantinedDirectories.Any(item => item.IsOpen
                    && (item.TaskId == owner || IsExempt(path, [item.Path]))))
                    return Keep("debug_slot_quarantined");
                if (slots.QuarantinedDirectories.Any(item => item.IsOpen && item.TaskId is null))
                    return Keep("debug_slot_custody_unknown");
                if (slots.Slots.Any(slot => slot.TaskId == owner || IsExempt(path, [slot.Path])))
                    return Keep("debug_slot_held");

                if (await worktrees.Value is not { } registeredPaths)
                    return Keep("debug_worktree_custody_unknown");
                if (IsExempt(path, registeredPaths))
                    return Keep("protected_repository");

                var entries = await InventoryAsync(path, selected.Identity, token, metadataOnly: true, readMount: readMount,
                    refuseEntry: entry => IsProtectedName(Path.GetFileName(entry)), protectRepositoriesUnder: repositoryBoundary);
                if (entries.Any(entry => ownerUid(Path.Combine(path, entry.Path)) != runnerUid))
                    return Keep(TempSweepCodes.ForeignOwner);
                if (entries.Any(entry => entry.ModifiedUtc is null))
                    return Keep(TempSweepCodes.AgeUnknown);
                newest = entries.Select(entry => entry.ModifiedUtc!.Value).Append(selected.ModifiedUtc).Max();
                size = entries.Where(entry => !entry.Directory).Sum(entry => entry.Size);
                if (newest > cutoff)
                    return Keep(TempSweepCodes.TooYoung);

                var scan = holdersAtStart.Value(path);
                if (!scan.Complete)
                    return Keep(TempSweepCodes.HolderScanUnknown);
                if (scan.Holders.Count != 0)
                    return Keep(TempSweepCodes.LiveProcess);

                if (readOwner is null)
                    return Keep("debug_owner_unproven");
                var status = await readOwner(owner.Value, token);
                if (status.TaskId != owner || !status.Terminal)
                    return Keep(status.Reason ?? "debug_owner_unproven");

                lease.Verify();
                if (ReadLinuxLeaf(path, readMount) != selected)
                    return Keep(TempSweepCodes.ChangedSinceInventory);
                return new(name, family, TempSweepCodes.WouldRemove, Bytes: size, NewestWriteUtc: newest, Root: root, TaskId: owner);
            }
            catch (RetentionAuthorityUnavailableException)
            {
                return Keep("debug_owner_unavailable");
            }
            catch (Refusal refusal)
            {
                if (refusal.BudgetLimited)
                {
                    budgetRefusal = true;
                    return Keep("debug_candidate_inventory_budget");
                }
                return Keep(refusal.Reason);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                return Keep(TempSweepCodes.UnprovenContent);
            }
        }
    }

    private static string SignContinuation(string policyIdentity, string payload) =>
        Convert.ToHexString(HMACSHA256.HashData(DebugContinuationKey, Encoding.UTF8.GetBytes(policyIdentity + "\n" + payload)));

    private sealed record CensusLedger(WorkspaceSlotLedgerState State, LinuxLeaf File);

    private static CensusLedger? ReadCensusLedger(string root, uint uid)
    {
        try
        {
            var directory = ReadLinuxLeaf(root);
            var path = Path.Combine(root, "ledger.json");
            var proof = ReadLinuxLeaf(path);
            var bytes = ReadOwnedRegularFile(root, directory, "ledger.json", uid, limit: 4 * 1024 * 1024);
            using var json = JsonDocument.Parse(bytes);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("slots", out var slots) || slots.ValueKind != JsonValueKind.Array
                || !json.RootElement.TryGetProperty("quarantinedDirectories", out var quarantine)
                || quarantine.ValueKind != JsonValueKind.Array)
                return null;
            var state = json.RootElement.Deserialize<WorkspaceSlotLedgerState>(PhoneHomeFraming.Json);
            return state is not null && state.Slots.All(slot => slot is not null && Path.IsPathFullyQualified(slot.Path))
                && state.QuarantinedDirectories.All(item => item is not null && Path.IsPathFullyQualified(item.Path))
                && ReadLinuxLeaf(path) == proof ? new(state, proof) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }
}
