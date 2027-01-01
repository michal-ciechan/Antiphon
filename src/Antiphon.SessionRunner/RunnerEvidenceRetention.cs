using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Antiphon.SessionRunner.Contracts;
using static Antiphon.SessionRunner.RunnerWorkspaceNoFollowDelete;

namespace Antiphon.SessionRunner;

/// <summary>Runner-owned evidence roots and stale CLR debug FIFOs. Keep every candidate whose custody is uncertain.</summary>
internal sealed class RunnerEvidenceRetention(
    string workRoot, string tempRoot, Func<string, int?> ownerUid,
    int runnerUid, TimeProvider clock, Func<Guid, CancellationToken, Task<bool>> terminal,
    TempSweepTick tick,
    Func<Guid?, string, CancellationToken, Task>? authorize, RunnerTempSweepDispositionJournal? dispositions,
    CancellationToken cancellation)
{
    internal int SlotReceiptAgeDays { get; init; } = 7;
    internal const string Receipts = "task-evidence";
    internal const string Heavy = "task-evidence-heavy";
    internal const string Diagnostics = "dotnet-ipc";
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

    private readonly WorkspaceSlotWalk _deadline = new(clock, TimeSpan.FromMinutes(5), cancellation);
    private readonly DateTime _now = clock.GetUtcNow().UtcDateTime;
    private readonly HashSet<string> _exemptions = tick.Request.Evidence!.Exemptions.ToHashSet(StringComparer.Ordinal);
    private readonly List<Candidate> _empty = [];
    private bool Expired => tick.Expired || _deadline.Expired;

    internal async Task SweepAsync(IReadOnlyList<string> tempNames, CancellationToken ct)
    {
        var settings = tick.Request.Evidence!;
        var owners = settings.Owners.Where(id => id != Guid.Empty).Distinct().ToLookup(id => id.ToString("N")[..8], StringComparer.Ordinal);
        var fullIds = settings.Owners.ToHashSet();
        foreach (var candidate in Inventory())
        {
            if (await EvaluateAsync(candidate, deferred: false, ct) is { } row)
                tick.Record(row, evidence: true);
        }

        IEnumerable<Candidate> Inventory()
        {
            foreach (var name in Roots)
            {
                if (!tick.CanList(_deadline)) yield break;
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
                    {
                        if (!tick.CanList(_deadline)) yield break;
                        yield return entry;
                    }
                }
            }

            // The listing shares one root. A selected pipe still gets the full path
            // and descriptor checks in the final pass.
            if (!tick.CanList(_deadline)) yield break;
            if (!RunnerCompletedCardWorkspaceRemoval.UnlinkedPath(tempRoot))
            {
                tick.Complete = false;
                yield break;
            }
            foreach (var leaf in tempNames)
            {
                if (!tick.CanList(_deadline)) yield break;
                var match = DebugPipeName.Match(leaf);
                if (match.Success && int.TryParse(match.Groups["pid"].Value, out var pid))
                    yield return new(tempRoot, leaf, Path.Combine(tempRoot, leaf), Diagnostics, null, pid);
            }
        }
    }

    internal async Task SweepEmptyAsync(CancellationToken ct)
    {
        foreach (var candidate in _empty)
        {
            if (Expired || !tick.Admit(0))
            {
                tick.Truncated = true;
                break;
            }
            if (await EvaluateAsync(candidate, deferred: true, ct) is { } row)
                tick.Record(row, evidence: true);
        }
    }

    private async Task<TempSweepCandidate?> EvaluateAsync(Candidate candidate, bool deferred, CancellationToken ct)
    {
        var execute = tick.Request.Mode == TempSweepModes.Execute;
        TempSweepCandidate Keep(string reason, long size = 0, DateTime? newest = null) =>
            new(candidate.Name, candidate.Family, TempSweepCodes.Kept, reason, size, newest, Root: candidate.Root);

        if (IsExempt(candidate.Path, _exemptions))
            return Keep("exempt");
        if (candidate.Owner is null && candidate.Pid is null)
            return Keep("owner_not_terminal");
        if (candidate.Pid is { } pid && !PidDead(pid))
            return Keep(TempSweepCodes.LiveProcess);
        if ((candidate.Pid is null || deferred) && !RunnerCompletedCardWorkspaceRemoval.UnlinkedPath(candidate.Root))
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
                ? Math.Max(tick.Request.MinAgeHours, tick.Request.Evidence!.ReceiptAgeHours) : tick.Request.MinAgeHours;
            if (Path.GetFileName(candidate.Root) == SlotReceipts)
                minimumHours = Math.Max(minimumHours, Math.Clamp(SlotReceiptAgeDays, 1, 3650) * 24);
            var minimumAge = TimeSpan.FromHours(minimumHours);

            var entries = directory
                ? await InventoryAsync(candidate.Path, leaf.Identity, ct, allowLinks: true, metadataOnly: true,
                    refuseEntry: path => IsProtectedName(Path.GetFileName(path))) : [];
            var newest = leaf.ModifiedUtc;
            var size = leaf.Size;
            if (entries.Length > 0)
            {
                if (entries.Any(entry => ownerUid(Path.Combine(candidate.Path, entry.Path)) != runnerUid))
                    return Keep(TempSweepCodes.ForeignOwner);
                newest = entries.Where(entry => !entry.Directory).Select(entry => entry.ModifiedUtc)
                    .Max() ?? entries.Select(entry => entry.ModifiedUtc ?? leaf.ModifiedUtc).Append(leaf.ModifiedUtc).Max();
                size += entries.Sum(entry => entry.Size);
            }
            if (newest > _now - minimumAge)
                return Keep(TempSweepCodes.TooYoung, size, newest);
            if (!deferred)
            {
                tick.Found(candidate.Family, size);
                if (size == 0)
                {
                    // Retain only names that could get a turn. Revalidate their metadata
                    // when selected, without retaining large directory inventories.
                    if (_empty.Count < tick.Remaining)
                        _empty.Add(candidate);
                    else
                        tick.Truncated = true;
                    return null;
                }
                if (!tick.Admit(size))
                    return Keep(TempSweepCodes.TickBound, size, newest);
            }
            else if (size != 0)
                return Keep(TempSweepCodes.ChangedSinceInventory, size, newest);

            void RequireTime()
            {
                if (Expired)
                    throw new Refusal(TempSweepCodes.TickBudget, candidate.Path);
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
                RequireTime();
                if (execute)
                    RequireNoHolder(tick.Holders.Scan(candidate.Path, token));
            }

            RequireTime();
            RequireNoHolder(tick.InspectHolders(candidate.Path));
            RequireTime();
            if (execute)
            {
                if (ReadLinuxLeaf(candidate.Path) != leaf)
                    return Keep(TempSweepCodes.ChangedSinceInventory, size, newest);
                void ConfirmBeforeUnlink()
                {
                    RequireTime();
                    RequireNoHolder(tick.Holders.ScanForUnlink(candidate.Path, ct));
                    RequireTime();
                }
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
                    await dispositions.RemoveAsync(tick.Request, candidate.Path, candidate.Family, leaf, size, RemoveAsync, ct);
                else
                    await RemoveAsync();
            }
            else
                await ConfirmDispositionAsync(ct);

            return new(candidate.Name, candidate.Family, execute ? TempSweepCodes.Removed : TempSweepCodes.WouldRemove,
                Bytes: size, NewestWriteUtc: newest, Root: candidate.Root);
        }
        catch (Refusal refusal)
        {
            if (refusal.Reason == TempSweepCodes.UnprovenContent)
                tick.Complete = false;
            return Keep(refusal.Reason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            tick.Complete = false;
            return Keep(TempSweepCodes.UnprovenContent);
        }
    }

    private IEnumerable<Candidate> EvidenceCandidates(string root, string leaf, string path, Guid? owner, bool emergency)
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

    private List<string> Children(string path)
    {
        try
        {
            if (!Directory.Exists(path))
                return [];
            if (RunnerCompletedCardWorkspaceRemoval.UnlinkedPath(path))
                return Directory.EnumerateFileSystemEntries(path).Order(StringComparer.Ordinal).ToList();
            tick.Complete = false;
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            tick.Complete = false;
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
