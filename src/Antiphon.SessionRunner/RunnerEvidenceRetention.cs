using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Antiphon.SessionRunner.Contracts;
using static Antiphon.SessionRunner.RunnerWorkspaceNoFollowDelete;

namespace Antiphon.SessionRunner;

/// <summary>Runner-owned evidence roots and stale CLR debug FIFOs. Keep every candidate whose custody is uncertain.</summary>
internal sealed class RunnerEvidenceRetention(
    string workRoot, string tempRoot, IWorkspaceHolderScan holders, Func<string, int?> ownerUid,
    int runnerUid, TimeProvider clock, Func<Guid, CancellationToken, Task<bool>> terminal)
{
    internal int SlotReceiptAgeDays { get; set; } = 7;
    internal const string Receipts = "task-evidence";
    internal const string Heavy = "task-evidence-heavy";
    internal const string Diagnostics = "dotnet-ipc";
    private Func<int, long, CancellationToken, Task<(List<TempSweepCandidate> Rows, int Count, long Bytes, bool AuthorityLost, bool Truncated)>>? _drainDeferred;
    private const string SlotReceipts = "retained";
    private static readonly string[] Roots = ["evidence", "review-evidence", "code-evidence", "merge-evidence", "test-evidence", SlotReceipts];
    private static readonly Regex EvidenceName = new(@"^task-(?<id>[0-9a-f]{8}|[0-9a-f]{32})\z", RegexOptions.CultureInvariant);
    // A missing local PID cannot rule out a listener using the same socket through another container or mount.
    private static readonly Regex DebugPipeName = new(
        @"^clr-debug-pipe-(?<pid>[1-9][0-9]{0,9})-[0-9]+-(?:in|out)\z",
        RegexOptions.CultureInvariant);

    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".ssh", ".env", ".codex", ".claude", ".grok", "pgdata", "postgres",
        "docker", "volumes", "secrets", "credentials", "keyring",
    };

    private sealed record Candidate(string Root, string Name, string Path, string Family, Guid? Owner, int? Pid = null);

    public async Task<(List<TempSweepCandidate> Rows, int Count, long Bytes, bool Truncated, bool AuthorityLost, Dictionary<string, (int Count, long Bytes)> Families, int Deferred)> SweepAsync(
        PhoneHomeTempSweepRequest request, IReadOnlyList<string> tempNames, int entryBudget, long byteBudget,
        Func<string, HolderScan> inspectHolders,
        Func<Guid?, string, CancellationToken, Task>? authorize, RunnerTempSweepDispositionJournal? dispositions,
        CancellationToken ct)
    {
        _drainDeferred = null;
        var settings = request.Evidence!;
        var rows = new List<TempSweepCandidate>();
        var count = 0;
        var bytes = 0L;
        var truncated = false;
        var started = Stopwatch.GetTimestamp();
        var now = clock.GetUtcNow().UtcDateTime;
        var execute = request.Mode == TempSweepModes.Execute;
        var families = new Dictionary<string, (int Count, long Bytes)>(StringComparer.Ordinal);
        var deferred = new List<Candidate>();
        var draining = false;
        var owners = settings.Owners.Where(id => id != Guid.Empty).Distinct().ToLookup(id => id.ToString("N")[..8], StringComparer.Ordinal);
        var fullIds = settings.Owners.ToHashSet();
        var exemptions = settings.Exemptions.ToHashSet(StringComparer.Ordinal);
        foreach (var candidate in Inventory())
        {
            ct.ThrowIfCancellationRequested();
            // The entry cap stops removals, not the census. A later family still gets its count and bytes.
            if (Stopwatch.GetElapsedTime(started) > TimeSpan.FromMinutes(5))
            {
                truncated = true;
                break;
            }

            TempSweepCandidate? row;
            try { row = await EvaluateAsync(candidate); }
            catch (RetentionAuthorityUnavailableException)
            {
                return (rows, count, bytes, truncated, true, families, deferred.Count);
            }
            if (row is null)
                continue;
            if (row.Verdict is TempSweepCodes.Removed or TempSweepCodes.WouldRemove)
            {
                count++;
                bytes += row.Bytes;
            }
            if (rows.Count < 500 || row.Verdict is TempSweepCodes.Removed or TempSweepCodes.WouldRemove)
                rows.Add(row);
            else
                truncated = true;
        }

        _drainDeferred = DrainCapturedAsync;
        return (rows, count, bytes, truncated, false, families, deferred.Count);

        void Note(string family, long size)
        {
            var current = families.TryGetValue(family, out var value) ? value : (0, 0L);
            families[family] = (current.Item1 + 1, current.Item2 + size);
        }

        async Task<(List<TempSweepCandidate> Rows, int Count, long Bytes, bool AuthorityLost, bool Truncated)> DrainCapturedAsync(
            int slots, long room, CancellationToken token)
        {
            draining = true;
            var savedCount = count;
            var savedBytes = bytes;
            var savedEntries = entryBudget;
            var savedRoom = byteBudget;
            count = 0;
            bytes = 0;
            entryBudget = slots;
            byteBudget = room;
            var drainRows = new List<TempSweepCandidate>();
            var drainTruncated = false;
            var lost = false;
            try
            {
                foreach (var candidate in deferred)
                {
                    token.ThrowIfCancellationRequested();
                    if (count >= entryBudget)
                    {
                        drainTruncated = true;
                        break;
                    }
                    TempSweepCandidate? row;
                    try { row = await EvaluateAsync(candidate); }
                    catch (RetentionAuthorityUnavailableException)
                    {
                        lost = true;
                        break;
                    }
                    if (row is null)
                        continue;
                    if (row.Verdict is TempSweepCodes.Removed or TempSweepCodes.WouldRemove)
                    {
                        count++;
                        bytes += row.Bytes;
                    }
                    if (drainRows.Count < 500 || row.Verdict is TempSweepCodes.Removed or TempSweepCodes.WouldRemove)
                        drainRows.Add(row);
                    else
                        drainTruncated = true;
                }
                return (drainRows, count, bytes, lost, drainTruncated);
            }
            finally
            {
                draining = false;
                count = savedCount;
                bytes = savedBytes;
                entryBudget = savedEntries;
                byteBudget = savedRoom;
            }
        }

        IEnumerable<Candidate> Inventory()
        {
            foreach (var name in Roots)
            {
                var root = Path.Combine(workRoot, name);
                foreach (var path in Children(root))
                {
                    var leaf = Path.GetFileName(path);
                    var match = EvidenceName.Match(name == SlotReceipts ? "task-" + leaf : leaf);
                    if (!match.Success || name == SlotReceipts && leaf.Length != 32)
                        continue;
                    var id = match.Groups["id"].Value;
                    Guid? owner = id.Length == 32
                        ? Guid.TryParseExact(id, "N", out var parsed) && fullIds.Contains(parsed) ? parsed : null
                        : owners[id].Take(2).ToArray() is [var unique] ? unique : null;
                    foreach (var entry in EvidenceCandidates(root, leaf, path, owner, settings.Emergency))
                        yield return entry;
                }
            }

            foreach (var leaf in tempNames)
            {
                var match = DebugPipeName.Match(leaf);
                if (match.Success && int.TryParse(match.Groups["pid"].Value, out var pid))
                    yield return new(tempRoot, leaf, Path.Combine(tempRoot, leaf), Diagnostics, null, pid);
            }
        }

        async Task<TempSweepCandidate?> EvaluateAsync(Candidate candidate)
        {
            TempSweepCandidate Keep(string reason, long size = 0, DateTime? newest = null) =>
                new(candidate.Name, candidate.Family, TempSweepCodes.Kept, reason, size, newest, Root: candidate.Root);

            if (IsExempt(candidate.Path, exemptions))
                return Keep("exempt");
            if (candidate.Owner is null && candidate.Pid is null)
                return Keep("owner_not_terminal");
            if (candidate.Pid is { } pid && !PidDead(pid))
                return Keep(TempSweepCodes.LiveProcess);
            if (!RunnerCompletedCardWorkspaceRemoval.UnlinkedPath(candidate.Root))
                return Keep("outside_scope");

            try
            {
                if (candidate.Pid is null && ReadLinuxLeaf(candidate.Root).Kind != 0x4000)
                    return Keep("outside_scope");
                if (candidate.Family == Heavy && ReadLinuxLeaf(Path.GetDirectoryName(candidate.Path)!).Kind != 0x4000)
                    return Keep("outside_scope");
                var leaf = ReadLinuxLeaf(candidate.Path);
                if (leaf.Kind == 0xa000)
                    return Keep(TempSweepCodes.Symlink);
                if (ownerUid(candidate.Path) != runnerUid)
                    return Keep(TempSweepCodes.ForeignOwner);
                var directory = leaf.Kind == 0x4000;
                if (candidate.Family == Diagnostics ? leaf.Kind != 0x1000
                    : candidate.Family == Receipts ? !directory : !directory && leaf.Kind != 0x8000)
                    return Keep(TempSweepCodes.UnprovenContent);
                var minimumHours = candidate.Family == Receipts
                    ? Math.Max(request.MinAgeHours, settings.ReceiptAgeHours) : request.MinAgeHours;
                if (Path.GetFileName(candidate.Root) == SlotReceipts)
                    minimumHours = Math.Max(minimumHours, Math.Clamp(SlotReceiptAgeDays, 1, 3650) * 24);
                var minimumAge = TimeSpan.FromHours(minimumHours);
                if (!directory && leaf.ModifiedUtc > now - minimumAge)
                    return Keep(TempSweepCodes.TooYoung, leaf.Size, leaf.ModifiedUtc);

                var entries = directory
                    ? await InventoryAsync(candidate.Path, leaf.Identity, ct, allowLinks: true, metadataOnly: true,
                        refuseEntry: path => IsProtectedName(Path.GetFileName(path))) : [];
                if (entries.Any(entry => ownerUid(Path.Combine(candidate.Path, entry.Path)) != runnerUid))
                    return Keep(TempSweepCodes.ForeignOwner);
                var newest = entries.Where(entry => !entry.Directory).Select(entry => entry.ModifiedUtc)
                    .Max() ?? entries.Select(entry => entry.ModifiedUtc ?? leaf.ModifiedUtc).Append(leaf.ModifiedUtc).Max();
                var size = leaf.Size + entries.Sum(entry => entry.Size);
                if (newest > now - minimumAge)
                    return Keep(TempSweepCodes.TooYoung, size, newest);
                if (size > byteBudget - bytes)
                {
                    if (!draining)
                        Note(candidate.Family, size);
                    return Keep(TempSweepCodes.TickBound, size, newest);
                }

                void RequireNoHolder(HolderScan scan)
                {
                    if (!scan.Complete)
                        throw new Refusal(TempSweepCodes.HolderScanUnknown, candidate.Path);
                    if (scan.Holders.Count > 0 || candidate.Pid is { } currentPid && !PidDead(currentPid))
                        throw new Refusal(TempSweepCodes.LiveProcess, candidate.Path);
                }

                async Task ConfirmDispositionAsync(CancellationToken token)
                {
                    if (candidate.Owner is { } owner && (!execute || authorize is null) && !await terminal(owner, token))
                        throw new Refusal("owner_not_terminal", candidate.Path);
                    if (execute)
                        RequireNoHolder(holders.Scan(candidate.Path, token));
                }

                RequireNoHolder(inspectHolders(candidate.Path));
                // CARD-2915. A zero-byte entry is counted here and removed only after families that have bytes.
                if (!draining && size == 0)
                {
                    Note(candidate.Family, size);
                    deferred.Add(candidate);
                    return null;
                }
                if (count >= entryBudget)
                {
                    if (!draining)
                    {
                        Note(candidate.Family, size);
                        truncated = true;
                    }
                    return Keep(TempSweepCodes.TickBound, size, newest);
                }
                if (execute)
                {
                    if (ReadLinuxLeaf(candidate.Path) != leaf)
                        return Keep(TempSweepCodes.ChangedSinceInventory, size, newest);
                    void ConfirmBeforeUnlink() => RequireNoHolder(holders.ScanForUnlink(candidate.Path, ct));
                    async Task RemoveAsync()
                    {
                        if (directory)
                            await DeleteOwnedAsync(candidate.Path, leaf.Identity, entries, null, null, ct,
                                allowLinks: true, metadataOnly: true, beforeDisposition: ConfirmDispositionAsync,
                                expectedLeaf: leaf, refuseEntry: path => IsProtectedName(Path.GetFileName(path)),
                                authorizeUnlink: authorize is null ? null : token => authorize(candidate.Owner, candidate.Path, token),
                                confirmBeforeUnlink: ConfirmBeforeUnlink);
                        else
                        {
                            await ConfirmDispositionAsync(ct);
                            if (authorize is not null)
                                await authorize(candidate.Owner, candidate.Path, ct);
                            DeleteLinuxLeaf(candidate.Path, leaf, confirmBeforeUnlink: ConfirmBeforeUnlink);
                        }
                    }

                    if (dispositions is not null)
                        await dispositions.RemoveAsync(request, candidate.Path, candidate.Family, leaf, size, RemoveAsync, ct);
                    else
                        await RemoveAsync();
                }
                else
                    await ConfirmDispositionAsync(ct);
                if (!draining)
                    Note(candidate.Family, size);
                return new(candidate.Name, candidate.Family, execute ? TempSweepCodes.Removed : TempSweepCodes.WouldRemove,
                    Bytes: size, NewestWriteUtc: newest, Root: candidate.Root);
            }
            catch (Refusal refusal)
            {
                return Keep(refusal.Reason);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                return Keep(TempSweepCodes.UnprovenContent);
            }
        }
    }

    internal Task<(List<TempSweepCandidate> Rows, int Count, long Bytes, bool AuthorityLost, bool Truncated)> DrainDeferredAsync(
        int slots, long room, CancellationToken ct) =>
        _drainDeferred?.Invoke(Math.Max(slots, 0), Math.Max(room, 0), ct)
        ?? Task.FromResult((new List<TempSweepCandidate>(), 0, 0L, false, false));

    private static IEnumerable<Candidate> EvidenceCandidates(string root, string leaf, string path, Guid? owner, bool emergency)
    {
        // A child is examined only after establishing that its task directory itself is a genuine directory.
        // The native delete subsequently pins each component and checks its own mount and inode.
        var receipts = new Candidate(root, leaf, path, Receipts, owner);
        if (!emergency) yield return receipts;
        if (owner.HasValue && Path.GetFileName(root) != SlotReceipts)
            foreach (var child in Children(path))
            {
                var name = Path.GetFileName(child);
                if (IsHeavyName(name))
                    yield return new(root, leaf + "/" + name, child, Heavy, owner);
            }
        if (emergency) yield return receipts;
    }

    private static bool IsHeavyName(string name) => !RunnerTempSweep.HasControl(name)
        && (name.StartsWith("bin-", StringComparison.Ordinal)
            || name is "bin" or "obj" or "node_modules" or ".playwright" or "candidate" or "source" or "dotnet-final" or "master-guard-source.tar");

    internal static bool IsProtectedName(string name) => ProtectedNames.Contains(name)
        || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase);

    private static List<string> Children(string path)
    {
        try
        {
            return RunnerCompletedCardWorkspaceRemoval.UnlinkedPath(path) && Directory.Exists(path)
                ? Directory.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal).ToList() : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    internal static bool IsExempt(string path, IEnumerable<string> exemptions) =>
        exemptions.Any(exempt => path == exempt || path.StartsWith(exempt + "/", StringComparison.Ordinal)
            || exempt.StartsWith(path + "/", StringComparison.Ordinal));

    private static bool PidDead(int pid) => Kill(pid, 0) == -1 && Marshal.GetLastPInvokeError() == 3;

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);
}
