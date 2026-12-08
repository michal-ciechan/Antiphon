using System.Diagnostics;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C0824SlotScratch;

namespace Antiphon.SessionRunner.Tests;

/// <summary>CARD-0824 S1 CP-1. Lease to the exact tree, the warm keep-list, and the Free slot shape.</summary>
// CARD-1722: n=5 Linux per-case p95 <= 5.200s; max(60s Git floor, 2*p95).
// Full measured table: 2026-11-06-ab37b2cf-git-timeout-budgets plan; Windows rc collection pending.
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)]
[NativeLinuxOnly("CARD-0824 Linux-only by construction: S1 workspace slots are Linux/server2 only and the git fault seam runs /bin/sh")]
public sealed class C0824WorkspaceSlotResetTests
{
    private enum LooseFanout { Directory, Symlink, SeparatelySelectedSymlink }

    [Test]
    public Task C2126_Release_preserves_standalone_git_alternate_used_by_an_external_tag(CancellationToken ct) =>
        ReleasePreservesExternalTagAsync("nested/objects", "nested", ct);

    [Test]
    public async Task C2368_ReleasePreservesLooseOnlyAlternateUnderCheckpointProject(CancellationToken ct)
    {
        const string store = "tests/X/bin-row/artifacts/obj/Antiphon.Server.Git";
        await ReleasePreservesExternalTagAsync(store, "tests/X/bin-row", ct);
        await ReleasePreservesExternalTagAsync(store, "tests/X/bin-row", ct, LooseFanout.Symlink);
        await ReleasePreservesExternalTagAsync(store, "tests/X/bin-row", ct, LooseFanout.SeparatelySelectedSymlink);
    }

    private static async Task ReleasePreservesExternalTagAsync(string relativeStore, string ignoredRoot,
        CancellationToken ct, LooseFanout layout = LooseFanout.Directory)
    {
        using var scratch = Create();
        var request = scratch.RequestA();
        const string trackedAnchor = "tracked.txt";
        if (layout == LooseFanout.SeparatelySelectedSymlink)
        {
            var tracked = relativeStore + "/" + trackedAnchor;
            Git(scratch.Origin, "checkout", BranchA);
            Plant(scratch.Origin, tracked, "split the ignored selection");
            Git(scratch.Origin, "add", "-f", "--", tracked);
            Git(scratch.Origin, "commit", "-m", "track file inside alternate root");
            request = Request(TaskA, BranchA, ScratchGit.Head(scratch.Origin));
        }
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(request, ct);
        var external = Path.Combine(scratch.Root, "external.git");
        Git(scratch.Root, "init", "--bare", "-q", external);
        const string content = "unpublished fixture object";
        Plant(scratch.Root, "blob", content);
        var objectId = Git(external, "hash-object", "-w", Path.Combine(scratch.Root, "blob")).Trim();
        File.Delete(Path.Combine(scratch.Root, "blob"));
        const string tag = "refs/tags/only-object";
        Git(external, "update-ref", tag, objectId);
        var alternate = Path.Combine(lease.Path, relativeStore);
        var fanout = Path.Combine(alternate, objectId[..2]);
        var payload = layout == LooseFanout.Directory ? fanout : Path.Combine(alternate, "payload");
        Directory.CreateDirectory(alternate);
        Directory.Move(Path.Combine(external, "objects", objectId[..2]), payload);
        if (layout != LooseFanout.Directory)
            Directory.CreateSymbolicLink(fanout, "payload");
        File.WriteAllText(Path.Combine(external, "objects", "info", "alternates"), alternate + "\n");
        Git(external, "cat-file", "-p", tag).ShouldBe(content);
        string[] expectedEntries = layout switch
        {
            LooseFanout.Directory => [fanout],
            LooseFanout.Symlink => [fanout, payload],
            _ => [fanout, payload, Path.Combine(alternate, trackedAnchor)]
        };
        Directory.GetFileSystemEntries(alternate).Order(StringComparer.Ordinal)
            .ShouldBe(expectedEntries.Order(StringComparer.Ordinal));
        var status = Git(lease.Path, "status", "--porcelain", "-z", "--ignored=matching");
        if (layout == LooseFanout.SeparatelySelectedSymlink)
        {
            status.ShouldContain("!! " + relativeStore + "/" + objectId[..2] + "\0");
            status.ShouldContain("!! " + relativeStore + "/payload/\0");
        }
        else
            status.ShouldContain("!! " + ignoredRoot + "/\0");

        var outcome = await Release(pool, lease, TaskA);

        var after = GitExit(external, "cat-file", "-p", tag);
        after.Exit.ShouldBe(0, "the external tag must still resolve its only copy after slot release");
        after.Stdout.ShouldBe(content);
        if (layout != LooseFanout.Directory)
            new DirectoryInfo(fanout).LinkTarget.ShouldBe("payload");
        File.Exists(Path.Combine(payload, objectId[2..])).ShouldBeTrue();
        outcome.Outcome.ShouldBe("quarantined");
        var quarantine = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        quarantine.Path.ShouldBe(lease.Path);
        quarantine.Error.ShouldContain("protected_repository");
    }

    [Test]
    public async Task C2368_ReleaseQuarantinesAndRetainsReplacedReferenceAssembly(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        const string refs = "tests/X/bin-row/artifacts/obj/refs";
        CopyReferenceAssembly(lease.Path, refs);
        var assembly = Directory.GetFiles(Path.Combine(lease.Path, refs)).ShouldHaveSingleItem();
        var replacement = Path.Combine(scratch.Root, "replacement.dll");
        byte[] replacementBytes = [0x4d, 0x5a, 1, 2, 3];
        await File.WriteAllBytesAsync(replacement, replacementBytes, ct);
        var swapped = false;
        pool.BeforeReferenceAssemblyUnlink = path =>
        {
            path.ShouldBe(assembly);
            File.Move(replacement, path, overwrite: true);
            swapped = true;
        };

        var outcome = await Release(pool, lease, TaskA);

        swapped.ShouldBeTrue();
        File.Exists(assembly).ShouldBeTrue("the replacement inode must survive reset");
        File.ReadAllBytes(assembly).ShouldBe(replacementBytes);
        outcome.Outcome.ShouldBe("quarantined");
        var quarantine = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        quarantine.Path.ShouldBe(lease.Path);
        quarantine.Error.ShouldContain("changed_since_inventory");
    }

    [Test]
    public async Task C2368_ColdReleaseClearsOutputUnderTrackedGitNamedProject(CancellationToken ct)
    {
        using var scratch = Create();
        const string project = "src/Antiphon.Server.Git";
        const string projectFile = project + "/Antiphon.Server.Git.csproj";
        Plant(scratch.Origin, projectFile, "<Project />");
        var published = ScratchGit.CommitPath(scratch.Origin, projectFile, "track Git-named project", "c0824");
        Git(scratch.Origin, "checkout", BranchA);
        Git(scratch.Origin, "cherry-pick", published);
        var tip = Git(scratch.Origin, "rev-parse", "HEAD").Trim();
        Git(scratch.Origin, "checkout", "main");
        var service = scratch.Service();
        using var pool = new RunnerWorkspaceSlotPool(service, Settings(), 1, scratch.Clock, scratch.FileSystem,
            disk: scratch.Disk);
        service.SlotPool = pool;
        var probe = pool.SelectedProcesses.ShouldBeOfType<ProcWorkspaceSlotProcessProbe>();
        var lease = await pool.LeaseAsync(Request(TaskA, BranchA, tip), ct);
        CopyReferenceAssembly(lease.Path, project + "/obj/Debug/refs");
        var symbols = Path.ChangeExtension(typeof(C0824WorkspaceSlotResetTests).Assembly.Location, ".pdb");
        File.Copy(symbols, Path.Combine(lease.Path, project, "obj/Debug/refs", Path.GetFileName(symbols)));
        Plant(lease.Path, project + "/obj/Debug/refs/reference.xml", "<?xml version=\"1.0\"?><doc/>");
        Plant(lease.Path, project + "/bin/Debug/output.dll", "cold output");
        Git(lease.Path, "ls-files", "--error-unmatch", "--", projectFile).Trim().ShouldBe(projectFile);
        var status = Git(lease.Path, "status", "--porcelain", "-z", "--ignored=matching");
        status.ShouldContain("!! " + project + "/obj/\0");
        status.ShouldContain("!! " + project + "/bin/\0");
        var reset = await pool.ColdResetAsync(new PhoneHomeWorkspaceSlotColdResetRequest(
            Guid.NewGuid(), [lease.SlotId], false, "c2368", "exercise cold output under tracked project"), ct);
        reset.Slots.ShouldHaveSingleItem().Outcome.ShouldBe("pending");
        var idle = probe.Scan(lease.Path, ct);
        idle.Complete.ShouldBeTrue();
        idle.Holders.ShouldBeEmpty();

        var outcome = await Release(pool, lease, TaskA);

        var ledger = pool.Ledger();
        outcome.Outcome.ShouldBe("released", ledger.QuarantinedDirectories.SingleOrDefault()?.Error);
        ledger.QuarantinedDirectories.ShouldBeEmpty();
        var free = ledger.Slot(lease.SlotId).ShouldNotBeNull();
        free.State.ShouldBe(WorkspaceSlotStates.Free);
        free.Path.ShouldBe(lease.Path);
        free.LastResetKind.ShouldBe("cold");
        Directory.Exists(Path.Combine(lease.Path, project, "obj")).ShouldBeFalse();
        Directory.Exists(Path.Combine(lease.Path, project, "bin")).ShouldBeFalse();
        File.ReadAllText(Path.Combine(lease.Path, projectFile)).ShouldBe("<Project />");

        var next = await pool.LeaseAsync(scratch.RequestB(), ct);
        next.SlotId.ShouldBe(lease.SlotId);
        next.Path.ShouldBe(lease.Path);
        ScratchGit.Head(next.Path).ShouldBe(scratch.ShaB);
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
    }

    [Test]
    [Arguments("nested", false)]
    [Arguments("tests/X/bin-row/artifacts/obj/Antiphon.Server.Git", true)]
    public async Task C2126_Release_preserves_split_bare_repository(string relativePath, bool cold, CancellationToken ct)
    {
        using var scratch = Create();
        var trackedHead = relativePath + "/HEAD";
        Plant(scratch.Origin, trackedHead, "ref: refs/heads/main\n");
        Git(scratch.Origin, "add", "-f", trackedHead);
        Git(scratch.Origin, "commit", "-m", "track outer copy of bare HEAD");
        var published = Git(scratch.Origin, "rev-parse", "HEAD").Trim();
        Git(scratch.Origin, "checkout", BranchA);
        Git(scratch.Origin, "cherry-pick", published);
        var tip = Git(scratch.Origin, "rev-parse", "HEAD").Trim();
        Git(scratch.Origin, "checkout", "main");
        RunnerWorkspaceSlotPool pool = scratch.Pool();
        var lease = await pool.LeaseAsync(Request(TaskA, BranchA, tip), ct);
        var bare = Path.Combine(lease.Path, relativePath);
        Git(bare, "init", "--bare", "-q", "--initial-branch=main");
        var onlyCopy = Path.Combine(scratch.Root, "object-content");
        File.WriteAllText(onlyCopy, "unpublished Git object");
        var objectId = Git(bare, "hash-object", "-w", onlyCopy).Trim();
        File.Delete(onlyCopy);
        Git(lease.Path, "status", "--porcelain", "-z").ShouldBeEmpty();
        Git(lease.Path, "ls-files", "--error-unmatch", "--", trackedHead).Trim().ShouldBe(trackedHead);
        var objects = relativePath + "/objects/";
        Git(lease.Path, "status", "--porcelain", "-z", "--ignored=matching").Split('\0')
            .ShouldContain(entry => entry.StartsWith("!! ", StringComparison.Ordinal) &&
                entry.EndsWith('/') && objects.StartsWith(entry.Substring(3), StringComparison.Ordinal));
        if (cold)
        {
            // The tracked HEAD splits status below obj/. A pending cold reset selects the ignored object store.
            var reset = await pool.ColdResetAsync(new PhoneHomeWorkspaceSlotColdResetRequest(
                Guid.NewGuid(), [lease.SlotId], false, "c2368", "exercise custody below obj"), ct);
            reset.Slots.ShouldHaveSingleItem().Outcome.ShouldBe("pending");
        }

        var outcome = await Release(pool, lease, TaskA);

        var objectPath = Path.Combine(bare, "objects", objectId[..2], objectId[2..]);
        File.Exists(objectPath).ShouldBeTrue("the only copy of the Git object must survive");
        File.ReadAllText(Path.Combine(bare, "HEAD")).ShouldBe("ref: refs/heads/main\n");
        Git(bare, "cat-file", "-p", objectId).ShouldBe("unpublished Git object");
        outcome.Outcome.ShouldBe("quarantined");
        var quarantine = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        quarantine.Path.ShouldBe(lease.Path);
        quarantine.Error.ShouldContain("protected_repository");
    }

    [Test]
    public async Task C2126_Published_checkout_preserves_an_ignored_nested_repository(CancellationToken ct)
    {
        foreach (var separateGitDir in new[] { false, true })
        {
            using var scratch = Create();
            var pool = scratch.Pool();
            var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
            var nested = Directory.CreateDirectory(Path.Combine(lease.Path, "nested")).FullName;
            if (separateGitDir)
                Git(nested, "init", "-q", "--separate-git-dir", Path.Combine(scratch.Root, "nested-admin"));
            else
                Git(nested, "init", "-q");

            var gitEntry = Path.Combine(nested, ".git");
            File.Exists(gitEntry).ShouldBe(separateGitDir);
            Directory.Exists(gitEntry).ShouldBe(!separateGitDir);
            var originalPointer = separateGitDir ? File.ReadAllText(gitEntry) : null;
            Plant(nested, "unpublished.txt", "only copy");
            var commit = ScratchGit.CommitPath(nested, "unpublished.txt", "local-only nested work", "c0824");
            Git(lease.Path, "status", "--porcelain", "-z").ShouldBeEmpty();
            Git(lease.Path, "status", "--porcelain", "-z", "--ignored=matching").ShouldContain("!! nested/\0");

            Plant(scratch.Origin, "nested", "published file");
            Git(scratch.Origin, "add", "-f", "--", "nested");
            Git(scratch.Origin, "commit", "-m", "add file at ignored path");

            var outcome = await Release(pool, lease, TaskA);

            File.ReadAllText(Path.Combine(nested, "unpublished.txt")).ShouldBe("only copy");
            ScratchGit.Head(nested).ShouldBe(commit);
            if (separateGitDir)
                File.ReadAllText(gitEntry).ShouldBe(originalPointer);
            else
                Directory.Exists(gitEntry).ShouldBeTrue();
            outcome.Outcome.ShouldBe("quarantined");
            var quarantine = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
            quarantine.Path.ShouldBe(lease.Path);
            quarantine.Error.ShouldContain("protected_repository");
        }
    }

    [Test]
    public async Task C2126_Invalid_git_path_bytes_do_not_select_the_tracked_replacement_name(CancellationToken ct)
    {
        using var scratch = Create();
        const string trackedName = "residue-\uFFFD";
        Plant(scratch.Origin, trackedName, "tracked file");
        Git(scratch.Origin, "add", "--", trackedName);
        Git(scratch.Origin, "commit", "-m", "add valid UTF-8 filename");
        var published = Git(scratch.Origin, "rev-parse", "HEAD").Trim();
        Git(scratch.Origin, "checkout", BranchA);
        Git(scratch.Origin, "cherry-pick", published);
        var taskTip = Git(scratch.Origin, "rev-parse", "HEAD").Trim();
        Git(scratch.Origin, "checkout", "main");
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(Request(TaskA, BranchA, taskTip), ct);
        File.AppendAllText(Path.Combine(scratch.Clone, ".git", "info", "exclude"), "\nresidue-*\n");

        await RawFileAsync(lease.Path, "printf 'raw fixture' > \"$(printf 'residue-\\377')\" ", ct);
        try
        {
            Git(lease.Path, "status", "--porcelain", "-z").ShouldBeEmpty();
            var outcome = await Release(pool, lease, TaskA);

            var tracked = Path.Combine(lease.Path, trackedName);
            File.Exists(tracked).ShouldBeTrue("the decoded alias must never identify another file");
            File.ReadAllText(tracked).ShouldBe("tracked file");
            outcome.Outcome.ShouldBe("quarantined");
        }
        finally
        {
            await RawFileAsync(lease.Path, "unlink \"$(printf 'residue-\\377')\" ", CancellationToken.None);
        }
    }

    [Test]
    public async Task C2126_Ignored_bare_repository_is_preserved(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var nested = Directory.CreateDirectory(Path.Combine(lease.Path, "nested")).FullName;
        Git(nested, "init", "--bare", "-q");
        Plant(nested, "unpublished.txt", "only copy");
        Git(lease.Path, "status", "--porcelain", "-z").ShouldBeEmpty();

        Plant(scratch.Origin, "nested", "published file");
        Git(scratch.Origin, "add", "-f", "--", "nested");
        Git(scratch.Origin, "commit", "-m", "add file at ignored bare repository path");

        var outcome = await Release(pool, lease, TaskA);

        File.Exists(Path.Combine(nested, "unpublished.txt")).ShouldBeTrue("the ignored bare repository must survive");
        File.ReadAllText(Path.Combine(nested, "unpublished.txt")).ShouldBe("only copy");
        File.Exists(Path.Combine(nested, "HEAD")).ShouldBeTrue();
        Directory.Exists(Path.Combine(nested, "objects")).ShouldBeTrue();
        outcome.Outcome.ShouldBe("quarantined");
    }

    private static async Task RawFileAsync(string fixture, string script, CancellationToken ct)
    {
        var start = new ProcessStartInfo("/bin/sh") { WorkingDirectory = fixture, UseShellExecute = false };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(script);
        using var child = Process.Start(start)!;
        await child.WaitForExitAsync(ct);
        child.ExitCode.ShouldBe(0);
    }

    [Test]
    public async Task C0824_LeaseResetsToExactShaFromUnrelatedState(CancellationToken ct)
    {
        // V-1. A's lease leaves its own branch, a pushed commit and ignored residue; B's lease must be
        // exactly B. (A tracked or untracked dirty tree never reaches a lease: V-4 and V-6b quarantine it.)
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(a.Path, "a2.txt", "pushed by A");
        ScratchGit.CommitPath(a.Path, "a2.txt", "A work", "c0824");
        ScratchGit.Push(a.Path, "refs/heads/" + BranchA + ":refs/heads/" + BranchA);
        Plant(a.Path, "notes.log", "ignored residue");
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("released");

        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        b.Path.ShouldBe(scratch.Slot("ws-01"));
        ScratchGit.Head(b.Path).ShouldBe(scratch.ShaB);
        ScratchGit.HeadRef(b.Path).ShouldBe("refs/heads/" + BranchB);
        Git(b.Path, "status", "--porcelain=v1", "-z", "--untracked-files=all").ShouldBeEmpty();
        File.Exists(Path.Combine(b.Path, "a2.txt")).ShouldBeFalse();
        File.Exists(Path.Combine(b.Path, "notes.log")).ShouldBeFalse();
    }

    [Test]
    public async Task C0824_VerifyQuarantinesSilentCheckout(CancellationToken ct)
    {
        // V-1b. A checkout that exits 0 and does nothing must never be handed out.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        await Release(pool, a, TaskA);
        scratch.Faults.Add(new GitFault((dir, args) => dir == a.Path && args is ["-c", "core.longpaths=true", "checkout", ..]
            && args.Contains("-B"), "", 1, 0));

        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        b.Path.ShouldNotBe(a.Path, "returned directory != quarantined one");
        ScratchGit.Head(b.Path).ShouldBe(scratch.ShaB);
        var quarantined = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        quarantined.Path.ShouldBe(a.Path);
        Directory.Exists(a.Path).ShouldBeTrue();
    }

    [Test]
    public async Task C0824_ResetClearsMergeRebaseAndSequencerState(CancellationToken ct)
    {
        // Each verb's own marker gates its abort; a shape it does not clear gets the full abort-then-quit sweep.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var gitDir = GitDir(a.Path);
        File.WriteAllText(Path.Combine(gitDir, "MERGE_HEAD"), scratch.ShaA + "\n");
        Directory.CreateDirectory(Path.Combine(gitDir, "rebase-merge"));
        Directory.CreateDirectory(Path.Combine(gitDir, "sequencer"));
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("released");

        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        b.Path.ShouldBe(a.Path);
        foreach (var gone in new[] { "MERGE_HEAD", "rebase-merge", "sequencer" })
            Path.Exists(Path.Combine(GitDir(b.Path), gone)).ShouldBeFalse(gone + " absent");
    }

    [Test]
    public async Task C0824_WarmResetWipesEveryNonKeepListClass(CancellationToken ct)
    {
        // V-2. Every wiped class planted by A is gone for B; the accepted Q-3 residue survives.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var gitDir = GitDir(a.Path);
        Plant(a.Path, ".claude/settings.local.json", "{\"deny\":true}");
        File.AppendAllText(Path.Combine(scratch.Clone, ".git", "info", "exclude"), "\n.claude/settings.local.json\n");
        Plant(a.Path, ".antiphon/inbox/m.md", "inbox");
        Plant(a.Path, ".antiphon/checkpoints/x/report.json", "{}");
        Plant(a.Path, "bin-c1/x", "alt output");
        Plant(a.Path, "src/P/bin-ws/y", "alt output");
        Directory.CreateDirectory(Path.Combine(a.Path, "nested"));
        Plant(a.Path, "nested/n.txt", "ignored residue");
        Git(scratch.Clone, "config", "extensions.worktreeConfig", "true");
        Git(a.Path, "config", "--worktree", "core.fileMode", "false");
        File.Exists(Path.Combine(gitDir, "config.worktree")).ShouldBeTrue();
        // An empty cherry-pick leaves CHERRY_PICK_HEAD on a clean tree.
        GitExit(a.Path, "cherry-pick", scratch.ShaA).Exit.ShouldNotBe(0);
        File.Exists(Path.Combine(gitDir, "CHERRY_PICK_HEAD")).ShouldBeTrue();
        Git(a.Path, "update-ref", "refs/worktree/x", "HEAD");
        Git(a.Path, "update-ref", "refs/bisect/bad", "HEAD");
        Plant(a.Path, ".playwright/state", "pw");
        Plant(a.Path, "TestResults/t.trx", "trx");
        Plant(a.Path, "run.log", "log");
        Plant(a.Path, "src/P/bin/notes.txt", "inside the keep-list");
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("released");

        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        b.Path.ShouldBe(a.Path);
        foreach (var gone in new[] { ".claude/settings.local.json", ".antiphon", "bin-c1", "src/P/bin-ws", "nested", ".playwright", "TestResults", "run.log" })
            Path.Exists(Path.Combine(b.Path, gone)).ShouldBeFalse(gone + " absent");
        File.Exists(Path.Combine(GitDir(b.Path), "config.worktree")).ShouldBeFalse("config.worktree absent");
        File.Exists(Path.Combine(GitDir(b.Path), "CHERRY_PICK_HEAD")).ShouldBeFalse("CHERRY_PICK_HEAD absent");
        GitExit(b.Path, "rev-parse", "-q", "--verify", "refs/worktree/x").Exit.ShouldNotBe(0, "refs/worktree/x absent");
        GitExit(b.Path, "rev-parse", "-q", "--verify", "refs/bisect/bad").Exit.ShouldNotBe(0, "refs/bisect/bad absent");
        File.ReadAllText(Path.Combine(b.Path, "src/P/bin/notes.txt")).ShouldBe("inside the keep-list", "Q-3 accepted residue");
    }

    [Test]
    public async Task C0824_WarmResetKeepsNativeOutputByteAndMtime(CancellationToken ct)
    {
        // V-27. Native output survives a warm reset byte for byte with its mtime; no OutputPath anywhere.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var kept = new[] { "src/P/bin/Debug/a.dll", "src/P/obj/project.assets.json", "node_modules/x/i", "client/dist/i.js" };
        foreach (var path in kept)
            Plant(a.Path, path, "native " + path, OldMtime);
        var before = Tree(a.Path);
        await Release(pool, a, TaskA);
        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        var after = Tree(b.Path);
        foreach (var path in kept)
            after.GetValueOrDefault(path).ShouldBe(before[path], path);
        lock (scratch.Argv)
        {
            scratch.Argv.SelectMany(argv => argv.Skip(1))
                .Any(arg => arg.Contains("OutputPath", StringComparison.OrdinalIgnoreCase) || arg == "-o" || arg.Contains("bin-ws", StringComparison.Ordinal))
                .ShouldBeFalse();
        }
    }

    [Test]
    public async Task C0824_FreeSlotDetachedAtPublishedShaWithNoTaskRefs(CancellationToken ct)
    {
        // V-11. A Free slot is detached at the published tip with no reflog and no task refs.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        await Release(pool, a, TaskA);
        GitExit(a.Path, "symbolic-ref", "-q", "HEAD").Exit.ShouldBe(1);
        ScratchGit.Head(a.Path).ShouldBe(scratch.Base);
        GitExit(a.Path, "merge-base", "--is-ancestor", "HEAD", "refs/remotes/origin/main").Exit.ShouldBe(0);
        GitExit(a.Path, "reflog", "show", "--format=%H", "HEAD").Stdout.Trim().ShouldBeEmpty();
        GitExit(a.Path, "rev-parse", "-q", "--verify", "refs/heads/" + BranchA).Exit.ShouldNotBe(0);
        GitExit(a.Path, "rev-parse", "-q", "--verify", "refs/remotes/origin/" + BranchA).Exit.ShouldNotBe(0);
        var admin = Directory.EnumerateFiles(GitDir(a.Path)).Select(Path.GetFileName).ToHashSet();
        admin.ShouldContain(RunnerWorkspaceBindingStore.OwnerStampFileName);
        admin.Except(["HEAD", "ORIG_HEAD", "commondir", "gitdir", "index", RunnerWorkspaceBindingStore.OwnerStampFileName]).ShouldBeEmpty();
        var slot = pool.Ledger().Slot("ws-01").ShouldNotBeNull();
        slot.State.ShouldBe(WorkspaceSlotStates.Free);
    }

    [Test]
    public async Task C0824_EvidenceRetainedBeforeWipe(CancellationToken ct)
    {
        // V-38. Evidence classes are copied byte-identically before the clean, within the cap.
        using var scratch = Create();
        var pool = scratch.Pool(Settings(settings => settings.EvidenceCapBytes = 1024));
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(a.Path, ".antiphon/reports/r.md", "report");
        Plant(a.Path, ".antiphon/checkpoints/c1/report.json", "{\"ok\":true}");
        Plant(a.Path, ".antiphon/inbox/big.bin", new string('b', 4096));
        Plant(a.Path, ".antiphon/reports/large.md", new string('L', 2048));
        var retained = pool.RetainedRoot + "/" + TaskA.ToString("N") + "/" + a.Generation;
        var seenBeforeClean = false;
        pool.PhaseCut = phase =>
        {
            if (phase == "before-clean")
                seenBeforeClean = File.Exists(retained + "/.antiphon/reports/r.md")
                                  && File.Exists(retained + "/.antiphon/checkpoints/c1/report.json");
        };
        await Release(pool, a, TaskA);
        seenBeforeClean.ShouldBeTrue("retained before the clean");
        File.ReadAllText(retained + "/.antiphon/reports/r.md").ShouldBe("report");
        File.ReadAllText(retained + "/.antiphon/checkpoints/c1/report.json").ShouldBe("{\"ok\":true}");
        File.Exists(retained + "/.antiphon/inbox/big.bin").ShouldBeFalse();
        File.Exists(retained + "/.antiphon/reports/large.md").ShouldBeFalse();
        pool.Ledger().Attention.ShouldContain(item => item.Key == WorkspaceSlotCodes.EvidenceTruncated);
    }

    [Test]
    public async Task C0824_ResetNeverTouchesOutsideSlot(CancellationToken ct)
    {
        // V-44. Siblings of the slot (another slot, a legacy mirror, a temp root) are untouched.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        a.Path.ShouldBe(scratch.Slot("ws-01"));
        Plant(scratch.Worktrees + "/ws-02", "keep.txt", "other slot");
        Plant(scratch.Worktrees + "/task-deadbeef", "x", "legacy");
        Plant(scratch.Work + "/tmp-c723-x", "y", "temp root");
        var before = Tree(scratch.Work + "/worktrees/ws-02").Concat(Tree(scratch.Work + "/worktrees/task-deadbeef")).Concat(Tree(scratch.Work + "/tmp-c723-x")).ToList();
        await Release(pool, a, TaskA);
        await pool.LeaseAsync(scratch.RequestB(), ct);
        var after = Tree(scratch.Work + "/worktrees/ws-02").Concat(Tree(scratch.Work + "/worktrees/task-deadbeef")).Concat(Tree(scratch.Work + "/tmp-c723-x")).ToList();
        after.ShouldBe(before);
    }

    [Test]
    public async Task C0824_PoolBoundedAcrossSequentialAndConcurrentLeases(CancellationToken ct)
    {
        // V-45. Capacity 2 + headroom 2: ten sequential cycles and four concurrent leases use at most four directories.
        using var scratch = Create();
        var pool = scratch.Pool();
        for (var i = 0; i < 10; i++)
        {
            var lease = await pool.LeaseAsync(i % 2 == 0 ? scratch.RequestA() : scratch.RequestB(), ct);
            (await Release(pool, lease, i % 2 == 0 ? TaskA : TaskB)).Outcome.ShouldBe("released");
        }

        var tasks = new[] { (TaskA, BranchA, scratch.ShaA), (TaskB, BranchB, scratch.ShaB), (TaskC, BranchC, scratch.ShaC) }
            .Select(item => pool.LeaseAsync(Request(item.Item1, item.Item2, item.Item3), ct)).ToList();
        ScratchGit.CreateBranch(scratch.Origin, "feat/card-task-dddddddd", scratch.Base);
        tasks.Add(pool.LeaseAsync(Request(Guid.Parse("dddddddd-0000-4000-8000-000000000004"), "feat/card-task-dddddddd", scratch.Base), ct));
        var leases = await Task.WhenAll(tasks);
        leases.Select(lease => lease.SlotId).Distinct().Count().ShouldBe(4);
        var directories = Directory.EnumerateDirectories(scratch.Worktrees).Select(Path.GetFileName).ToList();
        directories.Count(name => name!.StartsWith("ws-", StringComparison.Ordinal)).ShouldBeLessThanOrEqualTo(4);
        directories.Count(name => name!.StartsWith("task-", StringComparison.Ordinal)).ShouldBe(0);
    }

    [Test]
    public async Task C0824_ReviewLeaseIsExactTreeNeverSubjectBranch(CancellationToken ct)
    {
        // V-46. A Review task leases its own branch at the subject sha; naming the leased subject branch is refused.
        using var scratch = Create();
        var pool = scratch.Pool();
        var subject = await pool.LeaseAsync(scratch.RequestA(), ct);
        ScratchGit.CreateBranch(scratch.Origin, "feat/card-task-eeeeeeee", scratch.ShaA);
        var reviewTask = Guid.Parse("eeeeeeee-0000-4000-8000-000000000005");
        var review = await pool.LeaseAsync(Request(reviewTask, "feat/card-task-eeeeeeee", scratch.ShaA), ct);
        review.Path.ShouldNotBe(subject.Path);
        ScratchGit.Head(review.Path).ShouldBe(scratch.ShaA);
        ScratchGit.HeadRef(review.Path).ShouldBe("refs/heads/feat/card-task-eeeeeeee");
        Git(review.Path, "status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignored=matching").ShouldBeEmpty();
        var refusal = await Should.ThrowAsync<PhoneHomeAdmissionException>(() =>
            pool.LeaseAsync(Request(reviewTask, BranchA, scratch.ShaA), ct));
        refusal.Message.ShouldContain(WorkspaceSlotCodes.BranchCheckedOut);
    }

    [Test]
    public async Task C0824_FlagOffRunnerKeepsTaskMirror(CancellationToken ct)
    {
        // V-12r. The flag defaults off; with it off a mirror request is the legacy task-<id> worktree add -B.
        new PhoneHomeWorkspaceSlotSettings().Enabled.ShouldBeFalse();
        new PhoneHomeSettings().WorkspaceSlots.Enabled.ShouldBeFalse();
        using var scratch = Create();
        var service = scratch.Service();
        var result = await service.MirrorAsync(new PhoneHomeWorkspaceMirrorRequest(BranchA, scratch.ShaA, "task-aaaaaaaa"), ct);
        result.Path.ShouldBe(scratch.Worktrees + "/task-aaaaaaaa");
        result.SlotId.ShouldBeNull();
        lock (scratch.Argv)
            scratch.Argv.ShouldContain(argv => argv.Skip(1).SequenceEqual(new[] { "worktree", "add", "-B", BranchA, scratch.Worktrees + "/task-aaaaaaaa", scratch.ShaA }));
        Directory.Exists(scratch.Work + "/workspace-slots").ShouldBeFalse();
        var slotRefused = await Should.ThrowAsync<PhoneHomeAdmissionException>(() => service.MirrorAsync(
            new PhoneHomeWorkspaceMirrorRequest(BranchB, scratch.ShaB, "task-bbbbbbbb",
                Binding: new PhoneHomeWorkspaceMirrorBinding(TaskB, 1, Guid.NewGuid(), "runner-a"), Slot: true), ct));
        slotRefused.Message.ShouldBe(WorkspaceSlotCodes.Disabled);
        Directory.Exists(scratch.Work + "/workspace-slots").ShouldBeFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C1961_WarmReleaseClearsNestedKeepNamesUnderRejectedIgnoredParents(
        bool projectIntermediate, CancellationToken ct)
    {
        // W-B1. A warm release deletes an ignored parent whose only survivor was a nested keep-list name,
        // and leaves native obj/bin byte- and mtime-identical. The keep-list itself is unchanged.
        using var scratch = Create();
        RunnerWorkspaceSlotPool pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        const string output = "tests/X/bin-row";
        const string intermediate = output + "/artifacts/obj";
        Plant(a.Path, intermediate + "/f.dll", "nested dll", OldMtime);
        if (projectIntermediate)
        {
            CopyReferenceAssembly(a.Path, intermediate + "/Antiphon.Server.Git/refs");
        }
        else
        {
            CopyReferenceAssembly(a.Path, output + "/refs");
            CopyReferenceAssembly(a.Path, intermediate + "/refs");
        }
        Plant(a.Path, ".antiphon/control-x/coordinator-y/bin/ssh", "ssh", OldMtime);
        var kept = new[] { "src/P/obj/project.assets.json", "src/P/bin/Debug/a.dll" };
        foreach (var path in kept)
            Plant(a.Path, path, "native " + path, OldMtime);
        var before = Tree(a.Path);
        Git(a.Path, "status", "--porcelain", "-z").ShouldBeEmpty();
        Git(a.Path, "status", "--porcelain", "-z", "--ignored=matching")
            .ShouldContain("!! " + output + "/\0");

        var response = await Release(pool, a, TaskA);
        var ledger = pool.Ledger();
        var quarantine = ledger.QuarantinedDirectories.SingleOrDefault();
        response.Outcome.ShouldBe("released", quarantine is null
            ? "slot=" + ledger.Slot(a.SlotId)?.Path
            : quarantine.Class + "/" + quarantine.Reason + " " + quarantine.Error + " quarantines=1 path=" + quarantine.Path);
        ledger.QuarantinedDirectories.ShouldBeEmpty();
        var free = ledger.Slot(a.SlotId).ShouldNotBeNull();
        free.State.ShouldBe(WorkspaceSlotStates.Free);
        free.Path.ShouldBe(a.Path);
        Path.Exists(Path.Combine(a.Path, output)).ShouldBeFalse(output + " absent");
        Path.Exists(Path.Combine(a.Path, ".antiphon/control-x")).ShouldBeFalse(".antiphon/control-x absent");
        var after = Tree(a.Path);
        foreach (var path in kept)
            after.GetValueOrDefault(path).ShouldBe(before[path], path);
        lock (scratch.Argv)
        {
            if (OperatingSystem.IsLinux())
                scratch.Argv.ShouldNotContain(argv => argv.Contains("clean") && argv.Contains("-ffdx"));
            else
                scratch.Argv.ShouldContain(argv => argv.Skip(1).SequenceEqual(
                    new[] { "-c", "core.longpaths=true", "--literal-pathspecs", "clean", "-ffdx", "--", "tests/X/bin-row/" }));
        }

        WorkspaceSlotResetPolicy.KeepList.ShouldBe(new[] { "**/obj/", "**/bin/", "**/node_modules/", "/client/dist/" });

        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        b.SlotId.ShouldBe(a.SlotId);
        b.Path.ShouldBe(a.Path);
        ScratchGit.Head(b.Path).ShouldBe(scratch.ShaB);
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
    }

    private static void CopyReferenceAssembly(string root, string relativeDirectory)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, relativeDirectory));
        var assembly = typeof(C0824WorkspaceSlotResetTests).Assembly.Location;
        File.Copy(assembly, Path.Combine(directory.FullName, Path.GetFileName(assembly)));
    }

    [Test]
    public async Task C1961_UntrackedFileBesideResidueStillQuarantinesUntouched(CancellationToken ct)
    {
        // W-B2. An untracked file is custody/dirty before any clean, and the residue bytes stay.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var dll = Path.Combine(a.Path, "tests/X/bin-row/artifacts/obj/f.dll");
        Plant(a.Path, "tests/X/bin-row/artifacts/obj/f.dll", "nested dll", OldMtime);
        Plant(a.Path, ".antiphon/control-x/coordinator-y/bin/ssh", "ssh", OldMtime);
        Plant(a.Path, "src/P/obj/project.assets.json", "native assets", OldMtime);
        Plant(a.Path, "src/P/bin/Debug/a.dll", "native dll", OldMtime);
        Plant(a.Path, "work.txt", "left by the task");
        var dllBytes = File.ReadAllBytes(dll);
        var workBytes = File.ReadAllBytes(Path.Combine(a.Path, "work.txt"));
        var response = await Release(pool, a, TaskA);
        response.Outcome.ShouldBe("quarantined");
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Class.ShouldBe("custody");
        entry.Reason.ShouldBe("dirty");
        entry.Path.ShouldBe(a.Path);
        File.ReadAllBytes(dll).ShouldBe(dllBytes);
        File.ReadAllBytes(Path.Combine(a.Path, "work.txt")).ShouldBe(workBytes);
    }
}
