using System.Diagnostics;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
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
public sealed class C0824WorkspaceSlotResetTests
{
    [Test]
    public async Task C2505_StandaloneAlternateStoreIsDeleted(CancellationToken ct)
    {
        // CARD-2505 (operator F5): a standalone object store with no repository signature is build-shaped output.
        // Only a work tree (.git) or bare (HEAD + objects) signature is custody; this store is deleted.
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var external = Path.Combine(scratch.Root, "external.git");
        Git(scratch.Root, "init", "--bare", "-q", external);
        const string content = "unpublished fixture object";
        Plant(scratch.Root, "blob", content);
        var objectId = Git(external, "hash-object", "-w", Path.Combine(scratch.Root, "blob")).Trim();
        File.Delete(Path.Combine(scratch.Root, "blob"));
        const string tag = "refs/tags/only-object";
        Git(external, "update-ref", tag, objectId);
        var alternate = Path.Combine(lease.Path, "nested", "objects");
        var objectDirectory = objectId[..2];
        Directory.CreateDirectory(alternate);
        Directory.Move(Path.Combine(external, "objects", objectDirectory), Path.Combine(alternate, objectDirectory));
        File.WriteAllText(Path.Combine(external, "objects", "info", "alternates"), alternate + "\n");
        Git(external, "cat-file", "-p", tag).ShouldBe(content);
        Git(lease.Path, "status", "--porcelain", "-z", "--ignored=matching").ShouldContain("!! nested/\0");

        var outcome = await Release(pool, lease, TaskA);

        outcome.Outcome.ShouldBe("released", OpenRows(pool));
        pool.Ledger().QuarantinedDirectories.Count(entry => entry.IsOpen).ShouldBe(0);
        Path.Exists(Path.Combine(lease.Path, "nested")).ShouldBeFalse("the standalone store is deleted");
        GitExit(external, "cat-file", "-p", tag).Exit.ShouldNotBe(0, "the external tag lost its borrowed object");
    }

    /// <summary>A real unpushed commit on refs/heads/main of the bare repository at <paramref name="bare"/>.</summary>
    private static string PlantUnpushedRef(string bare)
    {
        var tree = Git(bare, "hash-object", "-t", "tree", "-w", "/dev/null").Trim();
        var commit = Git(bare, "-c", "user.name=c2505", "-c", "user.email=c2505@localhost",
            "commit-tree", tree, "-m", "unpushed").Trim();
        Git(bare, "update-ref", "refs/heads/main", commit);
        return commit;
    }

    private static void AssertNestedCustody(RunnerWorkspaceSlotPool pool, string reason)
    {
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Class.ShouldBe("custody", entry.Error);
        entry.Reason.ShouldBe(reason, entry.Error);
    }

    [Test]
    public async Task C2943_A_cold_reset_keeps_a_repository_inside_kept_output(CancellationToken ct)
    {
        // bin/ survives a release and may lie in a free slot; only the cold reset deletes it, and no checkout comes before.
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        (await Release(pool, lease, TaskA)).Outcome.ShouldBe("released");
        var nested = Directory.CreateDirectory(Path.Combine(lease.Path, "bin", "repo")).FullName;
        Git(nested, "init", "-q", "--initial-branch=main");
        Plant(nested, "only.txt", "only copy");
        NestedGit(nested, "add", "only.txt");
        NestedGit(nested, "commit", "-q", "-m", "no remote");

        var reset = await pool.ColdResetAsync(new PhoneHomeWorkspaceSlotColdResetRequest(Guid.NewGuid(),
            [lease.SlotId], false, "rc", "rc qualification"), ct);

        reset.Slots.ShouldHaveSingleItem().Outcome.ShouldBe("quarantined");
        File.ReadAllText(Path.Combine(nested, "only.txt")).ShouldBe("only copy");
        AssertNestedCustody(pool, "nested_unpushed");
    }

    [Test]
    public async Task C2943_A_checkout_never_replaces_a_repository_inside_kept_output(CancellationToken ct)
    {
        // Off Linux the two names differ in case only, which is one place there.
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var nested = Directory.CreateDirectory(Path.Combine(lease.Path, OperatingSystem.IsLinux() ? "out" : "OUT", "P", "bin", "repo")).FullName;
        Git(nested, "init", "-q", "--initial-branch=main");
        Plant(nested, "only.txt", "only copy");
        NestedGit(nested, "add", "only.txt");
        NestedGit(nested, "commit", "-q", "-m", "no remote");
        Plant(scratch.Origin, "out/P/bin", "published file");
        Git(scratch.Origin, "add", "-f", "--", "out/P/bin");
        Git(scratch.Origin, "commit", "-m", "add a file in the place of the output folder");

        var outcome = await Release(pool, lease, TaskA);

        File.ReadAllText(Path.Combine(nested, "only.txt")).ShouldBe("only copy");
        outcome.Outcome.ShouldBe("quarantined");
        // Linux refuses in the checkout itself, which does not overwrite ignored files.
        if (!OperatingSystem.IsLinux()) AssertNestedCustody(pool, "nested_unpushed");
    }

    [Test]
    public async Task C2943_A_refused_release_leaves_the_branch_to_another_slot(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var nested = PlantRepository(lease.Path, "nested", "repo");

        (await Release(pool, lease, TaskA)).Outcome.ShouldBe("quarantined");
        var next = await pool.LeaseAsync(scratch.RequestA(), ct);

        next.Path.ShouldNotBe(lease.Path);
        File.ReadAllText(Path.Combine(nested, "only.txt")).ShouldBe("only copy");
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().Path.ShouldBe(lease.Path);
    }

    [Test]
    public async Task C2943_A_lease_refused_after_its_checkout_gets_its_branch_in_another_slot(CancellationToken ct)
    {
        NativeWindowsGate.Require("CARD-2943: only the walk off Linux refuses between the checkout and the clean");
        // What a new .gitignore would do: the checkout of the next task's branch brings up what refuses.
        using var scratch = Create();
        var pool = scratch.Pool();
        var first = await pool.LeaseAsync(scratch.RequestA(), ct);
        (await Release(pool, first, TaskA)).Outcome.ShouldBe("released");
        string? nested = null;
        scratch.Faults.Add(new GitFault((cwd, args) =>
        {
            if (nested is null && cwd == first.Path && args.Contains("checkout") && args.Contains("-B"))
                nested = PlantRepository(first.Path, "nested", "repo");
            return false;
        }, "never"));

        var next = await pool.LeaseAsync(scratch.RequestB(), ct);

        nested.ShouldNotBeNull("the checkout of the lease must be reached");
        next.Path.ShouldNotBe(first.Path);
        File.ReadAllText(Path.Combine(nested, "only.txt")).ShouldBe("only copy");
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().Path.ShouldBe(first.Path);
    }

    private static string PlantRepository(string slot, params string[] directory)
    {
        var nested = Directory.CreateDirectory(Path.Combine([slot, .. directory])).FullName;
        Git(nested, "init", "-q", "--initial-branch=main");
        Plant(nested, "only.txt", "only copy");
        NestedGit(nested, "add", "only.txt");
        NestedGit(nested, "commit", "-q", "-m", "no remote");
        return nested;
    }

    [Test]
    [Arguments("Pushed")]
    [Arguments("Removed")]
    public async Task C2943_Only_an_accepted_loss_deletes_a_repository_in_a_folder_set_aside(string disposition, CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var nested = PlantRepository(lease.Path, "src", "P", "bin", "repo");
        scratch.Faults.Add(new GitFault((cwd, args) => cwd == lease.Path && args.Contains("rev-list"), "history unreadable"));
        (await Release(pool, lease, TaskA)).Outcome.ShouldBe("quarantined");
        scratch.Faults.Clear();
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();

        var refused = await pool.ReleaseQuarantineAsync(new(entry.DirId, disposition, "operator checked"), ct);

        refused.Outcome.ShouldBe("refused");
        refused.Detail.ShouldNotBeNull().ShouldStartWith("nested_unpushed: ");
        File.ReadAllText(Path.Combine(nested, "only.txt")).ShouldBe("only copy");
        (await pool.ReleaseQuarantineAsync(new(entry.DirId, "AcceptLoss", "not needed"), ct)).Outcome.ShouldBe("removed");
        Directory.Exists(lease.Path).ShouldBeFalse();
    }

    [Test]
    public async Task C2943_A_folder_set_aside_is_released_however_full_it_is(CancellationToken ct)
    {
        // A disposal refuses above 100,000 entries or 20 GiB. That many files take Windows a minute to make, so there the
        // case only proves the decision.
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var full = OperatingSystem.IsLinux() ? 100_100 : 500;
        var output = Directory.CreateDirectory(Path.Combine(lease.Path, "src", "P", "bin", "full")).FullName;
        for (var i = 0; i < full; i++)
        {
            if (i % 1_000 == 0) output = Directory.CreateDirectory(Path.Combine(lease.Path, "src", "P", "bin", "full", i.ToString())).FullName;
            File.Create(Path.Combine(output, i + ".o")).Dispose();
        }
        if (OperatingSystem.IsLinux())
            using (var sparse = File.Create(Path.Combine(output, "sparse"))) sparse.SetLength(21 * FakeDisk.GiB);
        var nested = PlantRepository(lease.Path, "src", "P", "bin", "full", "0", "repo");
        scratch.Faults.Add(new GitFault((cwd, args) => cwd == lease.Path && args.Contains("rev-list"), "history unreadable"));
        (await Release(pool, lease, TaskA)).Outcome.ShouldBe("quarantined");
        scratch.Faults.Clear();
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();

        var refused = await pool.ReleaseQuarantineAsync(new(entry.DirId, "Pushed", "operator checked"), ct);
        refused.Outcome.ShouldBe("refused");
        refused.Detail.ShouldNotBeNull().ShouldStartWith("nested_unpushed: ");

        ReadOnlyDirectory.Delete(nested);
        pool.QuarantineSearchLimit = TimeSpan.Zero;
        var late = await pool.ReleaseQuarantineAsync(new(entry.DirId, "Pushed", "operator checked"), ct);
        late.Outcome.ShouldBe("refused");
        late.Detail.ShouldNotBeNull().ShouldEndWith("the release may be repeated");

        pool.QuarantineSearchLimit = TimeSpan.FromMinutes(2);
        (await pool.ReleaseQuarantineAsync(new(entry.DirId, "Pushed", "operator checked"), ct)).Outcome.ShouldBe("removed");
        Directory.Exists(lease.Path).ShouldBeFalse();
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: only Linux has names that are not valid Unicode")]
    [Arguments("Pushed", false)]
    [Arguments("Pushed", true)]
    [Arguments("Removed", false)]
    [Arguments("Removed", true)]
    public async Task C2943_A_repository_under_an_undecodable_name_survives_the_release(string disposition, bool sibling, CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var output = Directory.CreateDirectory(Path.Combine(lease.Path, "src", "P", "bin")).FullName;
        // The byte 0xff. The sibling's name holds the character that .NET shows in its place.
        const string Enter = "d=$(printf 'bad\\377'); cd \"$d\" && ";
        Shell(output, "mkdir \"$(printf 'bad\\377')\"" + (sibling ? " && mkdir \"$(printf 'bad\\357\\277\\275')\"" : ""));
        Shell(output, Enter + "git init -q . && printf 'only copy' > only.txt && git add only.txt"
            + " && git -c user.name=fixture -c user.email=fixture@example.invalid commit -q -m 'no remote'");
        var commit = Shell(output, Enter + "git rev-parse HEAD");
        scratch.Faults.Add(new GitFault((cwd, args) => cwd == lease.Path && args.Contains("rev-list"), "history unreadable"));
        (await Release(pool, lease, TaskA)).Outcome.ShouldBe("quarantined");
        scratch.Faults.Clear();
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();

        var refused = await pool.ReleaseQuarantineAsync(new(entry.DirId, disposition, "operator checked"), ct);

        refused.Outcome.ShouldBe("refused");
        refused.Detail.ShouldBe("nested_unknown: src/P/bin holds a name that is not valid UTF-8");
        Shell(output, Enter + "cat only.txt").ShouldBe("only copy");
        Shell(output, Enter + "git rev-parse HEAD").ShouldBe(commit);
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().IsOpen.ShouldBeTrue();
        // .NET cannot delete the folder either, so the fixture would fail on it.
        Shell(output, "find . -mindepth 1 -delete");

        static string Shell(string directory, string script)
        {
            var start = new ProcessStartInfo("/bin/sh", ["-c", script])
            {
                WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
            using var process = Process.Start(start).ShouldNotBeNull();
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            process.ExitCode.ShouldBe(0, script + ": " + error.GetAwaiter().GetResult());
            return output.Trim();
        }
    }

    [Test]
    public async Task C2943_A_long_refusal_still_names_a_branch_that_could_not_be_detached(CancellationToken ct)
    {
        NativeWindowsGate.Require("CARD-2943: Linux detaches before anything else, so it has only one reason to name");
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        scratch.Faults.Add(GitFault.In(lease.Path, "checkout", new string('x', 5_000)));
        scratch.Faults.Add(new GitFault((cwd, args) => cwd == lease.Path && args.Contains("update-ref") && args.Contains("--no-deref"), "HEAD is locked"));

        (await Release(pool, lease, TaskA)).Outcome.ShouldBe("quarantined");

        var error = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().Error;
        error.ShouldStartWith("checkout: xxx");
        error.ShouldEndWith("; detach: HEAD is locked");
        error.Length.ShouldBeLessThanOrEqualTo(4_096);
    }

    [Test]
    public async Task C2943_What_a_link_in_a_slot_points_to_survives_the_release(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var outside = Directory.CreateDirectory(Path.Combine(scratch.Root, "outside")).FullName;
        Plant(outside, "only.txt", "only copy");
        Directory.CreateDirectory(Path.Combine(lease.Path, "bin-c2943"));
        using var link = DirectoryLink.TryCreate(Path.Combine(lease.Path, "bin-c2943", "link"), outside).ShouldNotBeNull();

        var outcome = await Release(pool, lease, TaskA);

        File.ReadAllText(Path.Combine(outside, "only.txt")).ShouldBe("only copy");
        // Linux unlinks it without following; elsewhere the walk cannot judge it and sets the slot aside.
        outcome.Outcome.ShouldBe(OperatingSystem.IsLinux() ? "released" : "quarantined");
        if (!OperatingSystem.IsLinux()) AssertNestedCustody(pool, "nested_unknown");
    }

    [Test]
    public async Task C2126_Release_preserves_split_bare_repository(CancellationToken ct)
    {
        using var scratch = Create();
        Plant(scratch.Origin, "nested/HEAD", "ref: refs/heads/main\n");
        Git(scratch.Origin, "add", "-f", "nested/HEAD");
        Git(scratch.Origin, "commit", "-m", "track outer copy of bare HEAD");
        var published = Git(scratch.Origin, "rev-parse", "HEAD").Trim();
        Git(scratch.Origin, "checkout", BranchA);
        Git(scratch.Origin, "cherry-pick", published);
        var tip = Git(scratch.Origin, "rev-parse", "HEAD").Trim();
        Git(scratch.Origin, "checkout", "main");
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(Request(TaskA, BranchA, tip), ct);
        var bare = Path.Combine(lease.Path, "nested");
        Git(bare, "init", "--bare", "-q", "--initial-branch=main");
        var onlyCopy = Path.Combine(scratch.Root, "object-content");
        File.WriteAllText(onlyCopy, "unpublished Git object");
        var objectId = Git(bare, "hash-object", "-w", onlyCopy).Trim();
        File.Delete(onlyCopy);
        // CARD-2505 D-9: an unreferenced object alone is deletable; an unpushed ref makes this real custody.
        var commit = PlantUnpushedRef(bare);
        Git(lease.Path, "status", "--porcelain", "-z").ShouldBeEmpty();
        Git(lease.Path, "status", "--porcelain", "-z", "--ignored=matching")
            .ShouldContain("!! nested/objects/");

        var outcome = await Release(pool, lease, TaskA);

        var objectPath = Path.Combine(bare, "objects", objectId[..2], objectId[2..]);
        File.Exists(objectPath).ShouldBeTrue("the only copy of the Git object must survive");
        File.ReadAllText(Path.Combine(bare, "HEAD")).ShouldBe("ref: refs/heads/main\n");
        Git(bare, "cat-file", "-p", objectId).ShouldBe("unpublished Git object");
        Git(bare, "rev-parse", "refs/heads/main").Trim().ShouldBe(commit);
        outcome.Outcome.ShouldBe("quarantined");
        AssertNestedCustody(pool, "nested_unpushed");
    }

    [Test]
    public async Task C2126_Published_checkout_preserves_an_ignored_nested_repository(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var nested = Directory.CreateDirectory(Path.Combine(lease.Path, "nested")).FullName;
        Git(nested, "init", "-q");
        Plant(nested, "unpublished.txt", "only copy");
        Git(lease.Path, "status", "--porcelain", "-z").ShouldBeEmpty();

        Plant(scratch.Origin, "nested", "published file");
        Git(scratch.Origin, "add", "-f", "--", "nested");
        Git(scratch.Origin, "commit", "-m", "add file at ignored path");

        var outcome = await Release(pool, lease, TaskA);

        File.Exists(Path.Combine(nested, "unpublished.txt")).ShouldBeTrue("the only copy survives checkout");
        File.ReadAllText(Path.Combine(nested, "unpublished.txt")).ShouldBe("only copy");
        Directory.Exists(Path.Combine(nested, ".git")).ShouldBeTrue();
        outcome.Outcome.ShouldBe("quarantined");
        AssertNestedCustody(pool, "nested_dirty");
    }

    [Test]
    [NativeLinuxOnly("Linux-only by construction: uses Unix file modes, /proc, libc or a shell")]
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

        await RawFileAsync(lease.Path, """printf 'raw fixture' > "$(printf 'residue-\377')" """, ct);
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
            await RawFileAsync(lease.Path, """unlink "$(printf 'residue-\377')" """, CancellationToken.None);
        }
    }

    [Test]
    public async Task C2126_Ignored_bare_repository_is_preserved(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var nested = Directory.CreateDirectory(Path.Combine(lease.Path, "nested")).FullName;
        Git(nested, "init", "--bare", "-q", "--initial-branch=main");
        Plant(nested, "unpublished.txt", "only copy");
        var commit = PlantUnpushedRef(nested);
        Git(lease.Path, "status", "--porcelain", "-z").ShouldBeEmpty();

        Plant(scratch.Origin, "nested", "published file");
        Git(scratch.Origin, "add", "-f", "--", "nested");
        Git(scratch.Origin, "commit", "-m", "add file at ignored bare repository path");

        var outcome = await Release(pool, lease, TaskA);

        File.Exists(Path.Combine(nested, "unpublished.txt")).ShouldBeTrue("the ignored bare repository must survive");
        File.ReadAllText(Path.Combine(nested, "unpublished.txt")).ShouldBe("only copy");
        File.Exists(Path.Combine(nested, "HEAD")).ShouldBeTrue();
        Directory.Exists(Path.Combine(nested, "objects")).ShouldBeTrue();
        Git(nested, "rev-parse", "refs/heads/main").Trim().ShouldBe(commit);
        outcome.Outcome.ShouldBe("quarantined");
        AssertNestedCustody(pool, "nested_unpushed");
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
        // Each verb's own marker gates its quit; a shape it does not clear gets the full sweep.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var gitDir = GitDir(a.Path);
        File.WriteAllText(Path.Combine(gitDir, "MERGE_HEAD"), scratch.ShaA + "\n");
        Directory.CreateDirectory(Path.Combine(gitDir, "rebase-merge"));
        Directory.CreateDirectory(Path.Combine(gitDir, "sequencer"));
        var aborted = new List<string>();
        scratch.Faults.Add(new GitFault((_, args) =>
        {
            if (args.Contains("--abort")) aborted.Add(string.Join(' ', args));
            return false;
        }, "never"));
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("released");

        var b = await pool.LeaseAsync(scratch.RequestB(), ct);
        b.Path.ShouldBe(a.Path);
        foreach (var gone in new[] { "MERGE_HEAD", "rebase-merge", "sequencer" })
            Path.Exists(Path.Combine(GitDir(b.Path), gone)).ShouldBeFalse(gone + " absent");
        aborted.ShouldBeEmpty("an abort checks out what the sequencer started from, after the slot was looked through");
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
        Plant(a.Path, ".antiphon/launcher/antiphon-scripts", "the kept CLI build was checked");
        Plant(a.Path, "bin-c1/x", "alt output");
        Plant(a.Path, "src/P/bin-ws/y", "alt output");
        Plant(a.Path, "src/P/bin-launcher/z", "only the checkout's own launcher cache stays");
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
        foreach (var gone in new[] { ".claude/settings.local.json", ".antiphon", "bin-c1", "src/P/bin-ws", "src/P/bin-launcher", "nested", ".playwright", "TestResults", "run.log" })
            Path.Exists(Path.Combine(b.Path, gone)).ShouldBeFalse(gone + " absent");
        File.Exists(Path.Combine(GitDir(b.Path), "config.worktree")).ShouldBeFalse("config.worktree absent");
        File.Exists(Path.Combine(GitDir(b.Path), "CHERRY_PICK_HEAD")).ShouldBeFalse("CHERRY_PICK_HEAD absent");
        GitExit(b.Path, "rev-parse", "-q", "--verify", "refs/worktree/x").Exit.ShouldNotBe(0, "refs/worktree/x absent");
        GitExit(b.Path, "rev-parse", "-q", "--verify", "refs/bisect/bad").Exit.ShouldNotBe(0, "refs/bisect/bad absent");
        File.ReadAllText(Path.Combine(b.Path, "src/P/bin/notes.txt")).ShouldBe("inside the keep-list", "Q-3 accepted residue");
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: the checked clean of a slot does not run on Windows yet")]
    public async Task C0824_WarmResetKeepsNativeOutputByteAndMtime(CancellationToken ct)
    {
        // V-27. Native output survives a warm reset byte for byte with its mtime; no OutputPath anywhere.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        var kept = new[] { "src/P/bin/Debug/a.dll", "src/P/obj/project.assets.json", "node_modules/x/i", "client/dist/i.js", "bin-launcher/antiphon-scripts/current", "bin-launcher/antiphon-scripts/build/bin/a.dll" };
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
    [NativeLinuxOnly("CARD-2943: Windows cleans a slot with plain git clean and does not keep a nested repository yet")]
    public async Task C1961_WarmReleaseClearsNestedKeepNamesUnderRejectedIgnoredParents(CancellationToken ct)
    {
        // W-B1. A warm release deletes an ignored parent whose only survivor was a nested keep-list name,
        // and leaves native obj/bin byte- and mtime-identical. The keep-list itself is unchanged.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(a.Path, "tests/X/bin-row/artifacts/obj/f.dll", "nested dll", OldMtime);
        Plant(a.Path, ".antiphon/control-x/coordinator-y/bin/ssh", "ssh", OldMtime);
        var kept = new[] { "src/P/obj/project.assets.json", "src/P/bin/Debug/a.dll" };
        foreach (var path in kept)
            Plant(a.Path, path, "native " + path, OldMtime);
        var before = Tree(a.Path);
        var response = await Release(pool, a, TaskA);
        var ledger = pool.Ledger();
        var quarantine = ledger.QuarantinedDirectories.SingleOrDefault();
        response.Outcome.ShouldBe("released", quarantine is null
            ? "slot=" + ledger.Slot("ws-01")?.Path
            : quarantine.Class + "/" + quarantine.Reason + " " + quarantine.Error + " slot=" + ledger.Slot("ws-01")?.Path);
        ledger.QuarantinedDirectories.ShouldBeEmpty();
        ledger.Slot("ws-01")!.Path.ShouldBe(a.Path);
        Path.Exists(Path.Combine(a.Path, "tests/X/bin-row")).ShouldBeFalse("tests/X/bin-row absent");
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

        WorkspaceSlotResetPolicy.KeepList.ShouldBe(new[] { "**/obj/", "**/bin/", "**/node_modules/", "/client/dist/", "/bin-launcher/" });
        WorkspaceSlotResetPolicy.KeepListFor(windows: true).ShouldBe(new[] { "**/obj/", "**/bin/", "**/node_modules/", "/client/dist/" });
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

    // CARD-2368 rc supplements (G-5..G-7). The producer fix renames fresh checkpoint output; these pin that the
    // unchanged reset guard still protects real Git custody under the legacy names. Each asserts its own preserved
    // bytes or Git resolution, and the exact refusal of the single ignored candidate.

    [Test]
    public async Task C2368_NestedGitFilePreservesOnlyCopy(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var admin = Path.Combine(scratch.Root, "nested-admin");
        var nested = Path.Combine(lease.Path, "nested");
        Git(lease.Path, "init", "-q", "--separate-git-dir", admin, nested);
        Plant(nested, "unpublished.txt", "only copy");
        Git(nested, "add", "unpublished.txt");
        Git(nested, "-c", "user.name=c2368", "-c", "user.email=c2368@localhost", "commit", "-q", "-m", "only copy");
        var nestedHead = Git(nested, "rev-parse", "HEAD").Trim();
        var gitFile = Path.Combine(nested, ".git");
        File.Exists(gitFile).ShouldBeTrue("the nested checkout's .git is a pointer file");
        var gitFileBytes = File.ReadAllBytes(gitFile);
        Git(lease.Path, "status", "--porcelain", "-z", "--ignored=matching").ShouldContain("!! nested/\0");

        Plant(scratch.Origin, "nested", "published file");
        Git(scratch.Origin, "add", "-f", "--", "nested");
        Git(scratch.Origin, "commit", "-m", "add file at the ignored nested checkout path");

        var outcome = await Release(pool, lease, TaskA);

        File.Exists(gitFile).ShouldBeTrue("the nested gitfile is preserved");
        File.ReadAllBytes(gitFile).ShouldBe(gitFileBytes);
        File.ReadAllText(Path.Combine(nested, "unpublished.txt")).ShouldBe("only copy");
        Git(nested, "rev-parse", "HEAD").Trim().ShouldBe(nestedHead);
        outcome.Outcome.ShouldBe("quarantined");
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Error.ShouldContain("nested_unpushed");
        entry.Error.ShouldContain(nestedHead);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [NativeLinuxOnly("CARD-2943: needs the right to create a symbolic link, which a Windows test user may lack")]
    public async Task C2505_LegacyArtifactsAlternateIsDeleted(bool linkedFanout, CancellationToken ct)
    {
        // CARD-2505 (operator F5): an object store under build output is deleted; a linked fanout loses only its link.
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        (await pool.ColdResetAsync(new PhoneHomeWorkspaceSlotColdResetRequest(Guid.NewGuid(), [lease.SlotId], false,
            "c2368", "legacy artifacts alternate"), ct)).Slots.ShouldHaveSingleItem().Outcome.ShouldBe("pending");
        var external = Path.Combine(scratch.Root, "external.git");
        Git(scratch.Root, "init", "--bare", "-q", external);
        const string content = "unpublished fixture object";
        Plant(scratch.Root, "blob", content);
        var objectId = Git(external, "hash-object", "-w", Path.Combine(scratch.Root, "blob")).Trim();
        File.Delete(Path.Combine(scratch.Root, "blob"));
        const string tag = "refs/tags/only-object";
        Git(external, "update-ref", tag, objectId);
        var project = Path.Combine(lease.Path, "bin-c2368", "artifacts", "obj", "Antiphon.Server.Git");
        Directory.CreateDirectory(project);
        var fanout = Path.Combine(project, objectId[..2]);
        if (linkedFanout)
        {
            var store = Path.Combine(scratch.Root, "fanout-store", objectId[..2]);
            Directory.CreateDirectory(Path.GetDirectoryName(store)!);
            Directory.Move(Path.Combine(external, "objects", objectId[..2]), store);
            File.CreateSymbolicLink(fanout, store);
        }
        else
        {
            Directory.Move(Path.Combine(external, "objects", objectId[..2]), fanout);
        }

        File.WriteAllText(Path.Combine(external, "objects", "info", "alternates"), project + "\n");
        Git(external, "cat-file", "-p", tag).ShouldBe(content);
        Git(lease.Path, "status", "--porcelain", "-z", "--ignored=matching").ShouldContain("!! bin-c2368/\0");

        var outcome = await Release(pool, lease, TaskA);

        outcome.Outcome.ShouldBe("released", OpenRows(pool));
        pool.Ledger().QuarantinedDirectories.Count(entry => entry.IsOpen).ShouldBe(0);
        Path.Exists(Path.Combine(lease.Path, "bin-c2368")).ShouldBeFalse("the legacy artifacts tree is deleted");
        if (linkedFanout)
        {
            var store = Path.Combine(scratch.Root, "fanout-store", objectId[..2]);
            Directory.Exists(store).ShouldBeTrue("only the link was unlinked, never its outside target");
            File.Exists(Path.Combine(store, objectId[2..])).ShouldBeTrue("the outside object file is untouched");
        }
    }

    [Test]
    public async Task C2505_LegacyRefsStoreIsDeleted(CancellationToken ct)
    {
        // CARD-2505: a refs-only store has no repository signature and is deleted.
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(lease.Path, "bin-c2368/refs/heads/keep", scratch.ShaA + "\n");
        Git(lease.Path, "status", "--porcelain", "-z", "--ignored=matching").ShouldContain("!! bin-c2368/\0");

        var outcome = await Release(pool, lease, TaskA);

        outcome.Outcome.ShouldBe("released", OpenRows(pool));
        pool.Ledger().QuarantinedDirectories.Count(entry => entry.IsOpen).ShouldBe(0);
        Path.Exists(Path.Combine(lease.Path, "bin-c2368")).ShouldBeFalse("the refs-only store is deleted");
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows cleans a slot with plain git clean and does not keep a nested repository yet")]
    public async Task C2420_BuildOutputRefsCleanWhileRealRepositoriesStayProtected(CancellationToken ct)
    {
        // CARD-2420. Dependency and SDK reference folders reuse the refs name. A warm clean of those
        // trees must not quarantine, while a nested checkout and a bare repository still do.
        await AssertDependencyAndBuildRefsWarmClean(ct);
        await AssertNestedRepositoryStaysProtected(ct);
        await AssertBareRepositoryStaysProtected(ct);
    }

    private static async Task AssertDependencyAndBuildRefsWarmClean(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(lease.Path, "node_modules/ajv/lib/refs/data.json", "{}");
        Plant(lease.Path, "src/P/bin/Debug/net9.0/refs/System.Runtime.dll", "dll");
        // bin-* is ignored and is not a keep-list segment, so warm clean inventories it. The inner
        // shapes are the ones the guard was tripping: package refs, and Debug/Release/net* refs.
        Plant(lease.Path, "bin-c2420/node_modules/ajv/lib/refs/data.json", "{}");
        Plant(lease.Path, "bin-c2420/Debug/net9.0/refs/System.Runtime.dll", "dll");
        Plant(lease.Path, "bin-c2420/Release/net8.0/refs/System.Runtime.dll", "dll");

        var outcome = await Release(pool, lease, TaskA);

        outcome.Outcome.ShouldBe("released", OpenRows(pool));
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        File.ReadAllText(Path.Combine(lease.Path, "node_modules/ajv/lib/refs/data.json")).ShouldBe("{}");
        File.ReadAllText(Path.Combine(lease.Path, "src/P/bin/Debug/net9.0/refs/System.Runtime.dll")).ShouldBe("dll");
        Directory.Exists(Path.Combine(lease.Path, "bin-c2420")).ShouldBeFalse("the non-keep output tree is removed");
        var again = await pool.LeaseAsync(scratch.RequestB(), ct);
        again.Path.ShouldBe(lease.Path, OpenRows(pool));
    }

    private static async Task AssertNestedRepositoryStaysProtected(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var nested = Directory.CreateDirectory(Path.Combine(lease.Path, "nested")).FullName;
        Git(nested, "init", "-q");
        Plant(nested, "unpublished.txt", "only copy");
        Git(lease.Path, "status", "--porcelain", "-z", "--ignored=matching").ShouldContain("!! nested/\0");

        var outcome = await Release(pool, lease, TaskA);

        File.ReadAllText(Path.Combine(nested, "unpublished.txt")).ShouldBe("only copy");
        Directory.Exists(Path.Combine(nested, ".git")).ShouldBeTrue();
        outcome.Outcome.ShouldBe("quarantined");
        AssertNestedCustody(pool, "nested_dirty");
    }

    private static async Task AssertBareRepositoryStaysProtected(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var bare = Directory.CreateDirectory(Path.Combine(lease.Path, "nested")).FullName;
        Git(bare, "init", "--bare", "-q", "--initial-branch=main");
        Plant(bare, "unpublished.txt", "only copy");
        var commit = PlantUnpushedRef(bare);
        Git(lease.Path, "status", "--porcelain", "-z", "--ignored=matching").ShouldContain("!! nested/\0");

        var outcome = await Release(pool, lease, TaskA);

        File.ReadAllText(Path.Combine(bare, "unpublished.txt")).ShouldBe("only copy");
        File.Exists(Path.Combine(bare, "HEAD")).ShouldBeTrue();
        Directory.Exists(Path.Combine(bare, "objects")).ShouldBeTrue();
        Directory.Exists(Path.Combine(bare, "refs")).ShouldBeTrue();
        Git(bare, "rev-parse", "refs/heads/main").Trim().ShouldBe(commit);
        outcome.Outcome.ShouldBe("quarantined");
        AssertNestedCustody(pool, "nested_unpushed");
    }

    // CARD-2420 round 2. The shapes that quarantined server2 slots on 2026-12-15 (rc30 cold reset): npm ci writes
    // client/node_modules/ajv/lib/refs, and PreserveCompilationContext writes bin/Debug/<tfm>/refs for projects that
    // reference MVC.Testing. Both trees are gitignored keep-list paths, so only a cold clean reaches them.
    private static readonly string[] PackageAndSdkRefs =
    [
        "client/node_modules/ajv/lib/refs/json-schema-draft-07.json",
        "client/node_modules/ajv/lib/refs/data.json",
        "tests/Antiphon.Tests/bin/Debug/net9.0/refs/Microsoft.AspNetCore.Mvc.Testing.dll",
        "tests/Antiphon.DockerStack.Fixture/bin/Debug/net9.0/refs/System.Runtime.dll",
    ];

    private static readonly string[] PackageAndSdkRoots =
        ["client/node_modules", "tests/Antiphon.Tests/bin", "tests/Antiphon.DockerStack.Fixture/bin"];

    private static void PlantPackageAndSdkRefs(string slot)
    {
        foreach (var path in PackageAndSdkRefs)
            Plant(slot, path, "native", OldMtime);
        foreach (var root in PackageAndSdkRoots)
            Git(slot, "status", "--porcelain", "-z", "--ignored=matching").ShouldContain("!! " + root + "/\0");
    }

    private static void PackageAndSdkRefsAbsent(string slot)
    {
        foreach (var root in PackageAndSdkRoots)
            Path.Exists(Path.Combine(slot, root)).ShouldBeFalse(root + " is removed by the cold clean");
    }

    [Test]
    public async Task C2420_DirectColdResetDeletesPackageAndSdkRefs(CancellationToken ct)
    {
        // The 03:18Z rows: a Free slot reset at once by the all-runner cold reset.
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        PlantPackageAndSdkRefs(lease.Path);
        (await Release(pool, lease, TaskA)).Outcome.ShouldBe("released", "a warm clean keeps the keep-list trees");
        File.Exists(Path.Combine(lease.Path, PackageAndSdkRefs[0])).ShouldBeTrue();

        var response = await pool.ColdResetAsync(new PhoneHomeWorkspaceSlotColdResetRequest(Guid.NewGuid(),
            [lease.SlotId], false, "rc", "rc qualification"), ct);

        response.Slots.ShouldHaveSingleItem().Outcome.ShouldBe("cold_reset", OpenRows(pool));
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        PackageAndSdkRefsAbsent(lease.Path);
        pool.Ledger().Slot(lease.SlotId)!.State.ShouldBe(WorkspaceSlotStates.Free);
    }

    [Test]
    public async Task C2420_PendingColdResetReleaseDeletesPackageAndSdkRefs(CancellationToken ct)
    {
        // The 03:44-03:54Z rows: a Leased slot carries coldResetPending and goes cold at release.
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        (await pool.ColdResetAsync(new PhoneHomeWorkspaceSlotColdResetRequest(Guid.NewGuid(), [lease.SlotId], false,
            "rc", "rc qualification"), ct)).Slots.ShouldHaveSingleItem().Outcome.ShouldBe("pending");
        PlantPackageAndSdkRefs(lease.Path);

        var outcome = await Release(pool, lease, TaskA);

        outcome.Outcome.ShouldBe("released", OpenRows(pool));
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        PackageAndSdkRefsAbsent(lease.Path);
        (await pool.LeaseAsync(scratch.RequestB(), ct)).Path.ShouldBe(lease.Path, OpenRows(pool));
    }

    [Test]
    public async Task C2505_SlotRootUnderBinDeletesBinLabelRefs(CancellationToken ct)
    {
        // Review 07e26040, inverted by CARD-2505: a slot root under a bin segment cleans package and SDK refs,
        // and a refs-only bin-c2368 store below it is not a repository signature, so it is deleted too.
        using var scratch = Create(parentSegment: "bin");
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        lease.Path.Split('/').ShouldContain("bin", "the slot root itself sits under a bin segment");
        (await pool.ColdResetAsync(new PhoneHomeWorkspaceSlotColdResetRequest(Guid.NewGuid(), [lease.SlotId], false,
            "rc", "rc qualification"), ct)).Slots.ShouldHaveSingleItem().Outcome.ShouldBe("pending");
        PlantPackageAndSdkRefs(lease.Path);

        (await Release(pool, lease, TaskA)).Outcome.ShouldBe("released", OpenRows(pool));
        PackageAndSdkRefsAbsent(lease.Path);

        var again = await pool.LeaseAsync(scratch.RequestB(), ct);
        again.Path.ShouldBe(lease.Path, OpenRows(pool));
        Plant(again.Path, "bin-c2368/refs/heads/keep", scratch.ShaA + "\n");
        Git(again.Path, "status", "--porcelain", "-z", "--ignored=matching").ShouldContain("!! bin-c2368/\0");

        var outcome = await Release(pool, again, TaskB);

        outcome.Outcome.ShouldBe("released", OpenRows(pool));
        pool.Ledger().QuarantinedDirectories.Count(entry => entry.IsOpen).ShouldBe(0);
        Path.Exists(Path.Combine(again.Path, "bin-c2368")).ShouldBeFalse("the refs-only store is deleted");
    }

    // CARD-2505 nested custody. A real nested repository (a .git with HEAD, a gitdir: file, or HEAD + objects)
    // is deleted only when every ref is pushed to its own remote-tracking refs and its status is clean.

    private const string NestedIdentityName = "user.name=c2505";
    private const string NestedIdentityEmail = "user.email=c2505@localhost";

    private static string NestedGit(string directory, params string[] args) =>
        Git(directory, ["-c", NestedIdentityName, "-c", NestedIdentityEmail, .. args]);

    /// <summary>F1/F2: lease/nested/repo with one commit pushed to scratch-local nested-origin.git.</summary>
    private static (string Repo, string Origin, string Sha) PushedNestedRepository(C0824SlotScratch scratch, string slot)
    {
        var origin = Path.Combine(scratch.Root, "nested-origin.git");
        Git(scratch.Root, "init", "--bare", "-q", "--initial-branch=main", origin);
        var repo = Directory.CreateDirectory(Path.Combine(slot, "nested", "repo")).FullName;
        Git(repo, "init", "-q", "--initial-branch=main");
        Plant(repo, "README.md", "nested");
        Plant(repo, ".gitignore", "*.ignored\n");
        NestedGit(repo, "add", "README.md", ".gitignore");
        NestedGit(repo, "commit", "-q", "-m", "pushed");
        Git(repo, "remote", "add", "origin", origin);
        Git(repo, "push", "-q", "origin", "main");
        Git(slot, "status", "--porcelain", "-z", "--ignored=matching").ShouldContain("!! nested/\0");
        return (repo, origin, Git(repo, "rev-parse", "HEAD").Trim());
    }

    [Test]
    public async Task C2505_NestedRepositoryWithUnpushedCommitQuarantines(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var (repo, _, pushed) = PushedNestedRepository(scratch, lease.Path);
        Plant(repo, "second.txt", "only copy");
        NestedGit(repo, "add", "second.txt");
        NestedGit(repo, "commit", "-q", "-m", "not pushed");
        var unpushed = Git(repo, "rev-parse", "HEAD").Trim();

        var outcome = await Release(pool, lease, TaskA);

        outcome.Outcome.ShouldBe("quarantined");
        AssertNestedCustody(pool, "nested_unpushed");
        var error = pool.Ledger().QuarantinedDirectories.Single().Error;
        error.ShouldContain("nested/repo");
        error.ShouldContain(unpushed);
        Git(repo, "cat-file", "-t", unpushed).Trim().ShouldBe("commit");
        Git(repo, "cat-file", "-t", pushed).Trim().ShouldBe("commit");
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows keeps even a pushed and clean nested repository until the checked clean runs there")]
    public async Task C2505_PushedCleanNestedRepositoryIsDeleted(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var (repo, origin, pushed) = PushedNestedRepository(scratch, lease.Path);
        Plant(repo, "build.ignored", "ignored output");
        Git(repo, "status", "--porcelain").ShouldBeEmpty();

        var outcome = await Release(pool, lease, TaskA);

        outcome.Outcome.ShouldBe("released", OpenRows(pool));
        pool.Ledger().QuarantinedDirectories.Count(entry => entry.IsOpen).ShouldBe(0);
        Path.Exists(Path.Combine(lease.Path, "nested")).ShouldBeFalse("a pushed and clean nested repository is deleted");
        Git(origin, "rev-parse", "refs/heads/main").Trim().ShouldBe(pushed, "the nested remote is never touched");
        (await pool.LeaseAsync(scratch.RequestB(), ct)).Path.ShouldBe(lease.Path, OpenRows(pool));
    }

    [Test]
    public async Task C2505_NestedRepositoryWithoutRemoteQuarantines(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var repo = Directory.CreateDirectory(Path.Combine(lease.Path, "nested", "repo")).FullName;
        Git(repo, "init", "-q", "--initial-branch=main");
        Plant(repo, "only.txt", "only copy");
        NestedGit(repo, "add", "only.txt");
        NestedGit(repo, "commit", "-q", "-m", "no remote");
        var head = Git(repo, "rev-parse", "HEAD").Trim();

        var outcome = await Release(pool, lease, TaskA);

        outcome.Outcome.ShouldBe("quarantined");
        AssertNestedCustody(pool, "nested_unpushed");
        Git(repo, "rev-parse", "HEAD").Trim().ShouldBe(head);
        File.ReadAllText(Path.Combine(repo, "only.txt")).ShouldBe("only copy");
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows keeps even a pushed and clean nested repository until the checked clean runs there")]
    public async Task C2505_CleanLinkedWorktreeOfPushedRepositoryIsDeleted(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var origin = Path.Combine(scratch.Root, "nested-origin.git");
        Git(scratch.Root, "init", "--bare", "-q", "--initial-branch=main", origin);
        var ext = Path.Combine(scratch.Root, "ext");
        Git(scratch.Root, "clone", "-q", origin, ext);
        Plant(ext, "README.md", "ext");
        NestedGit(ext, "add", "README.md");
        NestedGit(ext, "commit", "-q", "-m", "pushed");
        Git(ext, "push", "-q", "origin", "HEAD:refs/heads/main");
        var head = Git(ext, "rev-parse", "HEAD").Trim();
        var main = Git(ext, "rev-parse", "refs/heads/main").Trim();
        var worktree = Path.Combine(lease.Path, "nested", "wt");
        Directory.CreateDirectory(Path.Combine(lease.Path, "nested"));
        Git(ext, "worktree", "add", "-q", "--detach", worktree, "HEAD");
        File.Exists(Path.Combine(worktree, ".git")).ShouldBeTrue("the linked worktree's .git is a gitdir: file");

        var outcome = await Release(pool, lease, TaskA);

        outcome.Outcome.ShouldBe("released", OpenRows(pool));
        Path.Exists(worktree).ShouldBeFalse("a clean linked worktree of a pushed repository is deleted");
        Git(ext, "rev-parse", "HEAD").Trim().ShouldBe(head);
        Git(ext, "rev-parse", "refs/heads/main").Trim().ShouldBe(main);
    }

    [Test]
    public async Task C2505_UnreadableNestedRepositoryQuarantines(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        Plant(lease.Path, "nested/broken/.git", "gitdir: /nonexistent-c2505\n");
        Plant(lease.Path, "nested/broken/data.txt", "only copy");
        var gitFile = Path.Combine(lease.Path, "nested", "broken", ".git");
        var gitFileBytes = File.ReadAllBytes(gitFile);

        var outcome = await Release(pool, lease, TaskA);

        outcome.Outcome.ShouldBe("quarantined");
        AssertNestedCustody(pool, "nested_unknown");
        File.ReadAllBytes(gitFile).ShouldBe(gitFileBytes);
        File.ReadAllText(Path.Combine(lease.Path, "nested", "broken", "data.txt")).ShouldBe("only copy");
    }

    [Test]
    public async Task C2505_BuildAndPackageGitNamesAreDeleted(CancellationToken ct)
    {
        // The names the removed rule refused (refs, packed-refs, objects, *.git, pack, info/alternates, a lone HEAD)
        // are build and package output without a repository signature, so a warm release deletes them.
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        string[] planted =
        [
            "bin-c2505/refs/heads/keep",
            "bin-c2505/packed-refs",
            "bin-c2505/Debug/net9.0/refs/System.Runtime.dll",
            "bin-c2505/node_modules/ajv/lib/refs/data.json",
            "bin-c2505/node_modules/pkg/lib/objects/index.js",
            "bin-c2505/cache/x.pack",
            "bin-c2505/info/alternates",
            "bin-c2505/Foo.git/x",
            "bin-c2505/HEAD",
            ".antiphon/checkpoint-obj/p/Antiphon.Checkpoints.Git/a.dll",
            "bin-c2505-tool/obj/Antiphon.Checkpoints.Git/a.dll",
        ];
        foreach (var path in planted)
            Plant(lease.Path, path, path == "bin-c2505/refs/heads/keep" ? scratch.ShaA + "\n" : "output");
        var status = Git(lease.Path, "status", "--porcelain", "-z", "--ignored=matching");
        foreach (var top in new[] { "bin-c2505/", ".antiphon/", "bin-c2505-tool/" })
            status.ShouldContain("!! " + top + "\0");

        var outcome = await Release(pool, lease, TaskA);

        outcome.Outcome.ShouldBe("released", OpenRows(pool));
        pool.Ledger().QuarantinedDirectories.ShouldBeEmpty();
        foreach (var top in new[] { "bin-c2505", ".antiphon", "bin-c2505-tool" })
            Path.Exists(Path.Combine(lease.Path, top)).ShouldBeFalse(top + " is deleted");
        (await pool.LeaseAsync(scratch.RequestB(), ct)).Path.ShouldBe(lease.Path, OpenRows(pool));
    }

    [Test]
    [NativeLinuxOnly("Linux-only by construction: uses Unix file modes, /proc, libc or a shell")]
    public async Task C2505_NestedCustodyIgnoresRepositoryFsmonitor(CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var (repo, _, _) = PushedNestedRepository(scratch, lease.Path);
        var marker = Path.Combine(scratch.Root, "fsmonitor-ran");
        var monitor = Path.Combine(scratch.Root, "fsmonitor.sh");
        File.WriteAllText(monitor, "#!/bin/sh\ntouch '" + marker + "'\nexit 1\n");
        File.SetUnixFileMode(monitor, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // Last git call in the nested repository: any later status there would run the monitor.
        Git(repo, "config", "core.fsmonitor", monitor);

        var outcome = await Release(pool, lease, TaskA);

        outcome.Outcome.ShouldBe("released", OpenRows(pool));
        File.Exists(marker).ShouldBeFalse("custody runs in the isolated inspection child, never the repository's fsmonitor");
    }

    /// <summary>
    /// D-1 (Review c19d28dd): a repository-defined clean filter is never run by custody. The nested repository
    /// (or its submodule) maps every path to filter x through in-tree .gitattributes or info/attributes, its own
    /// config defines filter.x.clean, and a tracked file's stat no longer matches the index, so any status there
    /// would run the filter. Custody reads the filter drivers first and quarantines without running status.
    /// </summary>
    [Test]
    [Arguments("gitattributes")]
    [Arguments("info-attributes")]
    [Arguments("submodule")]
    [NativeLinuxOnly("Linux-only by construction: uses Unix file modes, /proc, libc or a shell")]
    public async Task C2505_NestedCustodyNeverRunsRepositoryFilters(string vector, CancellationToken ct)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var (repo, origin, _) = PushedNestedRepository(scratch, lease.Path);
        var filtered = repo;
        if (vector == "gitattributes")
        {
            Plant(repo, ".gitattributes", "* filter=x\n");
            NestedGit(repo, "add", ".gitattributes");
            NestedGit(repo, "commit", "-q", "-m", "attributes");
            Git(repo, "push", "-q", "origin", "main");
        }
        else if (vector == "info-attributes")
        {
            Plant(repo, ".git/info/attributes", "* filter=x\n");
        }
        else
        {
            var subOrigin = Path.Combine(scratch.Root, "sub-origin.git");
            Git(scratch.Root, "init", "--bare", "-q", "--initial-branch=main", subOrigin);
            var seed = Path.Combine(scratch.Root, "sub-seed");
            Git(scratch.Root, "clone", "-q", subOrigin, seed);
            Plant(seed, "data.txt", "sub");
            Plant(seed, ".gitattributes", "* filter=x\n");
            NestedGit(seed, "add", "data.txt", ".gitattributes");
            NestedGit(seed, "commit", "-q", "-m", "sub");
            Git(seed, "push", "-q", "origin", "HEAD:refs/heads/main");
            NestedGit(repo, "-c", "protocol.file.allow=always", "submodule", "add", "-q", subOrigin, "sub");
            NestedGit(repo, "commit", "-q", "-m", "submodule");
            Git(repo, "push", "-q", "origin", "main");
            filtered = Path.Combine(repo, "sub");
            File.Exists(Path.Combine(filtered, ".git")).ShouldBeTrue("the submodule's .git is a gitdir: file");
        }
        Git(repo, "status", "--porcelain").ShouldBeEmpty();
        var pushed = Git(origin, "rev-parse", "refs/heads/main").Trim();
        var marker = Path.Combine(scratch.Root, "filter-ran");
        var filter = Path.Combine(scratch.Root, "filter.sh");
        File.WriteAllText(filter, "#!/bin/sh\ntouch '" + marker + "'\ncat\n");
        File.SetUnixFileMode(filter, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        // Last git call in the nested repositories: any later status there would run the clean filter.
        Git(filtered, "config", "filter.x.clean", filter);
        var tracked = Path.Combine(filtered, vector == "submodule" ? "data.txt" : "README.md");
        File.SetLastWriteTimeUtc(tracked, File.GetLastWriteTimeUtc(tracked).AddMinutes(-7));

        var outcome = await Release(pool, lease, TaskA);

        File.Exists(marker).ShouldBeFalse(vector + ": custody must never run a repository-defined filter");
        outcome.Outcome.ShouldBe("quarantined", OpenRows(pool));
        AssertNestedCustody(pool, "nested_unknown");
        File.Exists(tracked).ShouldBeTrue();
        Git(origin, "rev-parse", "refs/heads/main").Trim().ShouldBe(pushed, "the nested remote is never touched");
    }

    [Test]
    [NativeLinuxOnly("Linux-only by construction: uses Unix file modes, /proc, libc or a shell")]
    public async Task C2370_Lease_reuses_a_free_slot_whose_head_reflog_is_not_writable(CancellationToken ct)
    {
        // V-1. A free slot whose logs/HEAD is readable and not writable is leased again at the same path.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("released");
        var kept = a.Path;
        var reflog = PlantReachableReflog(kept);
        File.SetUnixFileMode(reflog, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        try
        {
            var b = await pool.LeaseAsync(scratch.RequestB(), ct);
            b.Path.ShouldBe(kept, OpenRows(pool));
            pool.Ledger().QuarantinedDirectories.Count(entry => entry.IsOpen).ShouldBe(0);
            using var rewritten = new FileStream(
                Path.Combine(GitDir(b.Path), "logs", "HEAD"),
                FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            rewritten.CanWrite.ShouldBeTrue();
        }
        finally
        {
            RestoreWritable(reflog);
        }
    }

    [Test]
    [NativeLinuxOnly("Linux-only by construction: uses Unix file modes, /proc, libc or a shell")]
    public async Task C2370_Unreadable_head_reflog_still_quarantines(CancellationToken ct)
    {
        // V-2. Mode 0000 is not read, so the marker file stays and the slot is still quarantined.
        // CARD-2689: the free-slot preservation check reads logs/HEAD, so it quarantines before the reset.
        using var scratch = Create();
        var pool = scratch.Pool();
        var a = await pool.LeaseAsync(scratch.RequestA(), ct);
        (await Release(pool, a, TaskA)).Outcome.ShouldBe("released");
        var kept = a.Path;
        var reflog = Path.Combine(GitDir(kept), "logs", "HEAD");
        Directory.CreateDirectory(Path.GetDirectoryName(reflog)!);
        File.WriteAllBytes(reflog, new byte[] { 0xA5 });
        File.SetUnixFileMode(reflog, UnixFileMode.None);
        try
        {
            var b = await pool.LeaseAsync(scratch.RequestB(), ct);
            b.Path.ShouldNotBe(kept);
            var row = pool.Ledger().QuarantinedDirectories.Where(entry => entry.IsOpen).ShouldHaveSingleItem();
            row.Class.ShouldBe("custody");
            row.Reason.ShouldBe("unpushed");
            row.Path.ShouldBe(kept);
            row.Error.ShouldContain("HEAD reflog is unreadable");
            Directory.EnumerateFiles(Path.GetDirectoryName(reflog)!).Select(Path.GetFileName).ShouldContain("HEAD");
            File.GetUnixFileMode(reflog).ShouldBe(UnixFileMode.None);
            File.SetUnixFileMode(reflog, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.ReadAllBytes(reflog).ShouldBe(new byte[] { 0xA5 });
        }
        finally
        {
            RestoreWritable(reflog);
        }
    }

    [Test]
    [NativeLinuxOnly("Linux-only by construction: uses Unix file modes, /proc, libc or a shell")]
    public async Task C2370_Release_succeeds_when_head_reflog_is_not_writable(CancellationToken ct)
    {
        // V-3. Release detaches a leased branch. A non-writable logs/HEAD must not quarantine that release.
        using var scratch = Create();
        var pool = scratch.Pool();
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        Git(lease.Path, "symbolic-ref", "-q", "HEAD").Trim().ShouldBe("refs/heads/" + BranchA);
        var reflog = Path.Combine(GitDir(lease.Path), "logs", "HEAD");
        File.Exists(reflog).ShouldBeTrue();
        File.SetUnixFileMode(reflog, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        try
        {
            var outcome = await Release(pool, lease, TaskA);
            outcome.Outcome.ShouldBe("released", OpenRows(pool));
            pool.Ledger().QuarantinedDirectories.Count(entry => entry.IsOpen).ShouldBe(0);
        }
        finally
        {
            RestoreWritable(reflog);
        }
    }

    [Test]
    [NativeLinuxOnly("Linux-only by construction: uses Unix file modes, /proc, libc or a shell")]
    public async Task C2370_Symlinked_logs_leaves_the_outside_head_and_quarantines(CancellationToken ct)
    {
        // A symlinked logs directory, and a symlinked logs/HEAD, each point at an outside
        // directory that holds a readable non-writable HEAD. The outside file stays, and the
        // slot quarantines instead of unlinking through the link. CARD-2689: the free-slot preservation
        // check refuses the linked history first, so the quarantine is custody/unpushed.
        await LeaseOverOutsideHeadLink(ct, linkLogsDirectory: true);
        await LeaseOverOutsideHeadLink(ct, linkLogsDirectory: false);
    }

    private static async Task LeaseOverOutsideHeadLink(CancellationToken ct, bool linkLogsDirectory)
    {
        using var scratch = Create();
        var pool = scratch.Pool();
        var released = await pool.LeaseAsync(scratch.RequestA(), ct);
        (await Release(pool, released, TaskA)).Outcome.ShouldBe("released");
        var kept = released.Path;
        var head = Git(kept, "rev-parse", "HEAD").Trim();
        head.Length.ShouldBe(40);
        var outside = Path.Combine(scratch.Root, "outside-logs");
        Directory.CreateDirectory(outside);
        var outsideHead = Path.Combine(outside, "HEAD");
        var unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var marker = $"{head} {head} runner <runner@example.invalid> {unix} +0000\toutside-head\n";
        File.WriteAllText(outsideHead, marker);
        File.SetUnixFileMode(outsideHead, UnixFileMode.UserRead | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        var logs = Path.Combine(GitDir(kept), "logs");
        string link;
        if (linkLogsDirectory)
        {
            if (Directory.Exists(logs) && (File.GetAttributes(logs) & FileAttributes.ReparsePoint) == 0)
                ReadOnlyDirectory.Delete(logs);
            link = logs;
            File.CreateSymbolicLink(link, outside);
            var show = GitExit(kept, "reflog", "show", "--format=%H", "HEAD");
            show.Exit.ShouldBe(0);
            show.Stdout.Trim().ShouldBe(head);
        }
        else
        {
            Directory.CreateDirectory(logs);
            link = Path.Combine(logs, "HEAD");
            if (File.Exists(link))
                File.Delete(link);
            File.CreateSymbolicLink(link, outside);
        }

        try
        {
            string? leasedPath = null;
            Exception? thrown = null;
            try
            {
                leasedPath = (await pool.LeaseAsync(scratch.RequestB(), ct)).Path;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                thrown = ex;
            }

            var shape = linkLogsDirectory ? "symlinked logs" : "symlinked logs/HEAD";
            var survived = File.Exists(outsideHead) ? File.ReadAllText(outsideHead) : "<missing>";
            survived.ShouldBe(marker, shape + " deleted the outside HEAD");
            thrown.ShouldBeNull();
            leasedPath.ShouldNotBeNull().ShouldNotBe(kept);
            var row = pool.Ledger().QuarantinedDirectories.Where(entry => entry.IsOpen).ShouldHaveSingleItem();
            row.Class.ShouldBe("custody");
            row.Reason.ShouldBe("unpushed");
            row.Path.ShouldBe(kept);
            row.Error.ShouldContain(linkLogsDirectory ? "reflogs is unreadable" : "HEAD reflog is unreadable");
        }
        finally
        {
            RestoreWritable(outsideHead);
            try
            {
                File.Delete(link);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static string PlantReachableReflog(string slotPath)
    {
        var head = Git(slotPath, "rev-parse", "HEAD").Trim();
        head.Length.ShouldBe(40);
        var reflog = Path.Combine(GitDir(slotPath), "logs", "HEAD");
        Directory.CreateDirectory(Path.GetDirectoryName(reflog)!);
        var unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        File.WriteAllText(reflog, $"{head} {head} runner <runner@example.invalid> {unix} +0000\tcard-2370\n");
        var show = GitExit(slotPath, "reflog", "show", "--format=%H", "HEAD");
        show.Exit.ShouldBe(0);
        show.Stdout.Trim().ShouldBe(head);
        return reflog;
    }

    [Test]
    public async Task C2403_CleanPushedReleaseSurvivesOneIncompleteResetScan(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ScriptedResetScan();
        var pool = scratch.Pool(processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        scans.Arm(new HolderScan(true, []), new HolderScan(false, []));

        var outcome = await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA) { TaskSettled = true }, ct);

        outcome.Outcome.ShouldBe("released");
        pool.Ledger().Slot(lease.SlotId)!.Path.ShouldBe(lease.Path);
        pool.Ledger().QuarantinedDirectories.Count(entry => entry.IsOpen).ShouldBe(0);
        scans.UnlinkScans.ShouldBe(0);
    }

    [Test]
    public async Task C2403_NamedHolderDuringResetStillQuarantines(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ScriptedResetScan();
        var pool = scratch.Pool(Settings(settings => settings.ScheduledExecute = true), processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        // CARD-2688: a holder that is gone is rechecked, so the named holder is this live process.
        scans.Arm(new HolderScan(true, []), new HolderScan(false, [new WorkspaceSlotHolder(Environment.ProcessId, "sleep", "cwd")]));

        var outcome = await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA) { TaskSettled = true }, ct);

        outcome.Outcome.ShouldBe("quarantined");
        Directory.Exists(lease.Path).ShouldBeTrue();
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().Error.ShouldContain("pid=" + Environment.ProcessId);
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().IsOpen.ShouldBeTrue();
        scans.UnlinkScans.ShouldBe(0);
    }

    [Test]
    public async Task C2403_UnpushedCommitStillQuarantines(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ScriptedResetScan();
        var pool = scratch.Pool(Settings(settings => settings.ScheduledExecute = true), processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        ScratchGit.CheckoutNewBranch(lease.Path, "side");
        Plant(lease.Path, "side.txt", "side work");
        ScratchGit.CommitPath(lease.Path, "side.txt", "side", "c0824");
        ScratchGit.CheckoutBranch(lease.Path, BranchA);
        ScratchGit.DeleteBranch(lease.Path, "side");
        ScratchGit.Push(lease.Path, "refs/heads/" + BranchA + ":refs/heads/" + BranchA);
        scans.Arm();

        var outcome = await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA) { TaskSettled = true }, ct);

        outcome.Outcome.ShouldBe("quarantined");
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Class.ShouldBe("custody");
        entry.Reason.ShouldBe("unpushed");
        Directory.Exists(lease.Path).ShouldBeTrue();
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().IsOpen.ShouldBeTrue();
        scans.UnlinkScans.ShouldBe(0);
    }

    [Test]
    [NativeLinuxOnly("CARD-2943: Windows does not recheck or remove a quarantined folder yet")]
    public async Task C2403_SettledScanIncompleteQuarantineAutoReleasesWhenScanCompletes(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ScriptedResetScan();
        var pool = scratch.Pool(Settings(settings => settings.ScheduledExecute = true), processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        scans.ArmExhausted();

        var outcome = await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA) { TaskSettled = true }, ct);

        outcome.Outcome.ShouldBe("quarantined");
        Directory.Exists(lease.Path).ShouldBeTrue();
        var quarantined = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        quarantined.Class.ShouldBe("filesystem");
        quarantined.Reason.ShouldBe("reset");
        quarantined.Error.ShouldContain("scan incomplete");
        quarantined.Error.ShouldNotContain("pid=");
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem().IsOpen.ShouldBeTrue();
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.IsOpen.ShouldBeFalse();
        entry.Disposition.ShouldBe("Pushed");
        Directory.Exists(lease.Path).ShouldBeFalse();
        scans.UnlinkScans.ShouldBe(0);
    }

    [Test]
    public async Task C2403_ScanIncompleteQuarantineStaysOpenWhenAutoReleaseDisabled(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ScriptedResetScan();
        var pool = scratch.Pool(Settings(settings => settings.AutoReleaseVerifiedQuarantines = false), processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        scans.ArmExhausted();

        var outcome = await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA) { TaskSettled = true }, ct);

        outcome.Outcome.ShouldBe("quarantined");
        scratch.Clock.Advance(TimeSpan.FromMinutes(15));
        await pool.MaintainAsync(ct);
        var row = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        row.IsOpen.ShouldBeTrue();
        row.Outcome.ShouldBe("automatic: auto_release_disabled");
        Directory.Exists(lease.Path).ShouldBeTrue();
        scans.UnlinkScans.ShouldBe(0);
    }

    [Test]
    public async Task C2403_ExhaustedIncompleteScanRecordsProbeDetail(CancellationToken ct)
    {
        using var scratch = Create();
        var scans = new ScriptedResetScan();
        var pool = scratch.Pool(processes: scans);
        var lease = await pool.LeaseAsync(scratch.RequestA(), ct);
        var observed = new HolderScan(false, [], new HolderScanObservation(5000, 142, false, "probe-stderr"));
        scans.ArmExhausted(observed);

        var outcome = await pool.ReleaseAsync(new(lease.SlotId, lease.Generation, TaskA) { TaskSettled = true }, ct);

        outcome.Outcome.ShouldBe("quarantined");
        Directory.Exists(lease.Path).ShouldBeTrue();
        var entry = pool.Ledger().QuarantinedDirectories.ShouldHaveSingleItem();
        entry.Error.ShouldContain("scan incomplete");
        entry.Error.ShouldContain("exit=142");
        entry.Error.ShouldContain("budgetMs=5000");
        entry.Error.ShouldContain("timedOut=false");
        entry.Error.ShouldContain("stderr=probe-stderr");
        entry.Error.ShouldNotContain("pid=");
        scans.UnlinkScans.ShouldBe(0);
    }

    [Test]
    [NativeLinuxOnly("Linux-only by construction: uses Unix file modes, /proc, libc or a shell")]
    public async Task C2403_ProbeCapturesExitAndStderr(CancellationToken ct)
    {
        var root = Path.Combine(Path.GetTempPath(), "c2403-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var script = Path.Combine(root, "probe");
        try
        {
            File.WriteAllText(script, "#!/bin/sh\nprintf 'probe-stderr' >&2\nexit 1\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var probe = new ProcWorkspaceSlotProcessProbe(budget: TimeSpan.FromSeconds(2), observer: script);
            var scan = probe.Scan(root, ct);
            scan.Observation.ShouldNotBeNull();
            scan.Complete.ShouldBeFalse();
            scan.Holders.ShouldBeEmpty();
            scan.Observation.ExitCode.ShouldBe(1);
            scan.Observation.TimedOut.ShouldBeFalse();
            scan.Observation.Stderr.ShouldContain("probe-stderr");
        }
        finally
        {
            try { ReadOnlyDirectory.Delete(root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    [Test]
    [NativeLinuxOnly("Linux-only by construction: uses Unix file modes, /proc, libc or a shell")]
    public async Task C2403_ProbeTimeoutIsIncomplete(CancellationToken ct)
    {
        var root = Path.Combine(Path.GetTempPath(), "c2403-probe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var script = Path.Combine(root, "probe");
        ProcWorkspaceSlotProcessProbe? probe = null;
        try
        {
            File.WriteAllText(script, "#!/bin/sh\nexec /bin/sleep 30\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            probe = new ProcWorkspaceSlotProcessProbe(budget: TimeSpan.FromMilliseconds(200), observer: script);
            var scan = probe.Scan(root, ct);
            scan.Observation.ShouldNotBeNull();
            scan.Observation.TimedOut.ShouldBeTrue();
            scan.Complete.ShouldBeFalse();
            probe.LastChild.ShouldNotBeNull().HasExited.ShouldBeTrue();
        }
        finally
        {
            var child = probe?.LastChild;
            if (child is { HasExited: false })
            {
                try { child.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }

            try { ReadOnlyDirectory.Delete(root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Post-lease holder results. Scans before <see cref="ScriptedResetScan.Arm"/> stay complete and empty.</summary>
    private sealed class ScriptedResetScan : IWorkspaceSlotProcessProbe, IWorkspaceHolderScan
    {
        private readonly Queue<HolderScan> _scripted = new();
        private bool _armed;

        public int UnlinkScans { get; private set; }

        public void Arm(params HolderScan[] scans)
        {
            _armed = true;
            foreach (var scan in scans)
                _scripted.Enqueue(scan);
        }

        public void ArmExhausted(HolderScan? incomplete = null)
        {
            var miss = incomplete ?? new HolderScan(false, []);
            Arm(new HolderScan(true, []), miss, miss, miss, miss);
        }

        public HolderScan Scan(string path) => Scan(path, CancellationToken.None);

        public HolderScan Scan(string path, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!_armed || _scripted.Count == 0)
                return new HolderScan(true, []);
            return _scripted.Dequeue();
        }

        public HolderScan ScanForUnlink(string path, CancellationToken ct)
        {
            UnlinkScans++;
            return new HolderScan(true, []);
        }

        public IReadOnlyList<WorkspaceSlotHolder> Holders(string path) => Scan(path).Holders;
    }

    private static string OpenRows(RunnerWorkspaceSlotPool pool) =>
        string.Join(" | ", pool.Ledger().QuarantinedDirectories.Where(entry => entry.IsOpen).Select(entry =>
            entry.Class + "/" + entry.Reason + " " + entry.Path + " " + entry.Error));

    private static void RestoreWritable(string path)
    {
        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
        }
    }
}
