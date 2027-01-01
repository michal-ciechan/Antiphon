using static Antiphon.SessionRunner.RunnerWorkspaceNoFollowDelete;

namespace Antiphon.SessionRunner;

public sealed partial class RunnerWorkspaceSlotPool
{
    // All four rechecks share the census deadline and one metadata inventory. Unlike
    // whole-tree disposal, logical output bytes count against this pass's limit too.
    private sealed class QuarantineTrimPass(TimeProvider clock, CancellationToken ct)
    {
        internal WorkspaceSlotWalk Walk { get; } = new(clock, TimeSpan.FromSeconds(60), ct);
        internal InventoryBudget Budget { get; } = new(metadataOnly: true, ignoredBuildOutput: null);
    }

    private static bool HasSettledOwner(QuarantinedDirectoryRecord entry) =>
        entry.SettledLeaseGeneration is > 0 && entry.Locked && entry.TaskId is { } task && task != Guid.Empty
        && !string.IsNullOrWhiteSpace(entry.Branch) && entry.Head is { } head && IsFullSha(head);

    private static bool EvidenceName(string name) =>
        name.Equals(".antiphon", StringComparison.OrdinalIgnoreCase)
        || name.Equals(".git", StringComparison.OrdinalIgnoreCase)
        || name.Equals("TestResults", StringComparison.OrdinalIgnoreCase)
        || name.Equals("logs", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".trx", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".binlog", StringComparison.OrdinalIgnoreCase)
        || name.Contains(".log.", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".log", StringComparison.OrdinalIgnoreCase);

    // Intersect the released-slot disk probe (exact roots, no dependencies or hard links)
    // with whole ignored directories and tracked project siblings. Never clean other status
    // records here. A dirty index, unrelated private files and local history belong to the owner.
    private async Task<HashSet<string>> IgnoredProjectOutputAsync(string path, IReadOnlySet<string> candidates,
        IReadOnlySet<string>? knownIgnored, CancellationToken ct)
    {
        if (knownIgnored is null)
        {
            var status = await SlotGitAsync(path, ct, "--no-optional-locks", "-c", "core.fsmonitor=false",
                "status", "--no-renames", "--porcelain=v1", "-z", "--untracked-files=all", "--ignored=matching");
            if (status.ExitCode != 0 || status.Stdout.Length > 0 && !status.Stdout.EndsWith('\0'))
                throw new Refusal("dirty_or_status_unknown", path);
            knownIgnored = StatusEntries(status.Stdout).Where(item => item.Code == "!!" && item.Path.EndsWith('/'))
                .Select(item => item.Path[..^1]).ToHashSet(StringComparer.Ordinal);
        }
        var ignored = candidates.Select(candidate => candidate.TrimEnd('/')).Where(knownIgnored.Contains)
            .ToHashSet(StringComparer.Ordinal);
        if (ignored.Count == 0) return ignored;

        var index = await SlotGitAsync(path, ct, "ls-files", "--stage", "-z");
        if (index.ExitCode != 0 || !index.Stdout.EndsWith('\0'))
            throw new Refusal("dirty_or_status_unknown", path);
        var projects = new HashSet<string>(StringComparer.Ordinal);
        foreach (var record in index.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = record.IndexOf('\t');
            if (tab < 1) throw new Refusal("dirty_or_status_unknown", path);
            var file = record[(tab + 1)..];
            if (record[tab - 1] == '0' && record.StartsWith("100", StringComparison.Ordinal)
                && Path.GetExtension(file) is ".csproj" or ".fsproj" or ".vbproj")
                projects.Add(Path.GetDirectoryName(file)!);
            // The index includes assume-unchanged, skip-worktree and unmerged paths.
            for (var name = file; !string.IsNullOrEmpty(name); name = Path.GetDirectoryName(name))
                ignored.Remove(name);
        }
        ignored.RemoveWhere(root => !projects.Contains(Path.GetDirectoryName(root)!)
            || Path.GetFileName(root) is not ("bin" or "obj") || root.Split('/').Any(EvidenceName));
        return ignored;
    }

    private async Task TrimQuarantineAsync(QuarantinedDirectoryRecord entry, Owned owned, LinuxLock? checkpoint,
        QuarantineTrimPass pass, CancellationToken ct, IReadOnlySet<string>? knownIgnored = null)
    {
        if (pass.Walk.Expired) return;
        var admin = await InventoryAsync(owned.AdminDir, null, ct, metadataOnly: true,
            protectRepositoriesUnder: owned.AdminDir, registration: true);
        if (admin.Length > 256 || ProtectedRegistration(admin, checkpoint) || !admin.Any(file => file.Path == "locked"))
            throw new Refusal("registration_busy_or_protected", owned.AdminDir);

        var size = _disk.Measure(owned.Path, pass.Walk, collectOutput: true);
        if (size.Bytes is not long total || size.Output is null) return;
        var pending = entry.OutputTrim;
        if (size.Output.Count == 0 && pending is null) return;
        var roots = await IgnoredProjectOutputAsync(owned.Path, size.Output, knownIgnored, ct);
        var plan = new List<(string Root, LinuxLeaf Leaf, Entry[] Entries)>();
        long bytes = 0;
        foreach (var root in roots)
        {
            if (pending is not null && !pending.Roots.ContainsKey(root)) continue;
            if (pass.Walk.Expired) return;
            var path = Path.Combine(owned.Path, root);
            var leaf = ReadLinuxLeaf(path, ReadMountId);
            if (leaf.Kind != 0x4000 || WorkspaceSlotNestedRepositories.AncestorSignatures(path, owned.Path).Count > 0)
                continue;
            var files = await InventoryAsync(path, leaf.Identity, ct, allowLinks: true, metadataOnly: true,
                readMount: ReadMountId, protectRepositoriesUnder: owned.Path, sharedBudget: pass.Budget);
            if (files.Any(file => file.Hash == "link" || EvidenceName(Path.GetFileName(file.Path)))
                || WorkspaceSlotNestedRepositories.Signatures(files, skipRoot: false).Count > 0)
                continue;
            plan.Add((root, leaf, files));
            bytes += files.Where(file => !file.Directory).Sum(file => file.Size);
        }

        // Keep output in place until deletion. A quarantined directory is never reused.
        // On restart take fresh proofs for each remaining root, never a deletion path from the journal.
        if (pending is not null)
        {
            var remaining = plan.ToDictionary(item => item.Root, item => item.Leaf.Identity, StringComparer.Ordinal);
            foreach (var (root, identity) in pending.Roots)
            {
                if (remaining.TryGetValue(root, out var current) ? current != identity
                    : !IsLinuxEntryAbsent(Path.Combine(owned.Path, root)))
                    throw new Refusal("changed_since_inventory", owned.Path);
            }
            if (bytes > pending.Bytes) throw new Refusal("changed_since_inventory", owned.Path);
        }
        if (pass.Walk.Expired || bytes > total) return;
        if (pending is null)
        {
            if (plan.Count == 0) return;
            pending = new(bytes, plan.ToDictionary(item => item.Root, item => item.Leaf.Identity, StringComparer.Ordinal));
            await MutateAsync(state =>
            {
                var row = state.QuarantinedDirectories.Single(item => item.DirId == entry.DirId);
                if (!row.IsOpen || row.AutoRemovalStarted || row.OutputTrim is not null || row.TrimmedOutputBytes is not null)
                    throw new Refusal("quarantine_changed", owned.Path);
                row.OutputTrim = pending;
            });
        }

        foreach (var (root, leaf, files) in plan)
        {
            if (pass.Walk.Expired) return;
            await DeleteOwnedAsync(Path.Combine(owned.Path, root), leaf.Identity, files, BeforeTrimEntry, null, ct,
                metadataOnly: true, expectedLeaf: leaf, readMount: ReadMountId, protectRepositoriesUnder: owned.Path);
        }
        PhaseCut?.Invoke("before-quarantine-trim-receipt");
        await MutateAsync(state =>
        {
            var row = state.QuarantinedDirectories.Single(item => item.DirId == entry.DirId);
            row.TrimmedOutputBytes = pending.Bytes;
            row.Bytes = total - bytes;
            row.OutputTrim = null;
        });
        _logger?.LogInformation("Workspace slot quarantine {DirId} retained after trimming {TrimmedOutputBytes} bytes",
            entry.DirId, pending.Bytes);
    }
}
