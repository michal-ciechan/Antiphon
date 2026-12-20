using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using Antiphon.TestSupport;

namespace Antiphon.Tests.Checkpoints;

// CARD-1241: files outside the write roots are stamped before the build slot, re-checked once it is
// granted and verified after its release; inside the slot the build stamps its write roots and what
// the ledger does not hold.
[Category("Unit")]
// Group-110 round 14 (the git seam): git is answered by InMemoryCheckpointGit over the real fixture tree, the graph by
// ScriptedGraphEvaluator and the rows by a FakeDriver, so the class starts no child and carries no spawn limiter. The
// file stamps, stat stamps and ledger decisions stay real. CheckpointGitFidelityTests keeps the fake equal to git.
public sealed class CheckpointConfinementLedgerTests : CheckpointTestBase
{
    private readonly Dictionary<string, InMemoryCheckpointGit> _repos = new(StringComparer.Ordinal);

    // Ignored node_modules files outside the write roots: enough that the ledger holds a large ignored tree and every
    // per-entry check (stat stamp, admission hash, after-release verify) runs over many entries; the tests name up to
    // f0015. The count is volume, not a threshold: the ledger code has none, and each check compares against it. Each
    // file costs a write, an age, stats and hashes per run, which at 2,000 dominated this class, and at 200 was still
    // most of its file-system kernel time (group-110 round 18): 32 is twice the named files and keeps every check a loop.
    // Timeouts are provisional (test performance standards R5): one class run with 200 files on the HP laptop (Windows,
    // on battery, the slowest host seen; 20 tests ran, the Linux-only one skipped): 167 s in all, the strict two-run
    // test 24.6 s, the next 16.8 s; Linux container 30 s for the class. 90 s for the strict test and 60 s for the rest
    // leave room for the spawn-lane contention of a full run; the next rc qualification's TRX gives the p95 to set them
    // near 2x of.
    private const int IgnoredFiles = 32;
    private static readonly string[] Arguments = ["build", "App/App.csproj", "--property:OutputPath=bin-probe/"];
    private static readonly string Sha = new('a', 40);

    [Test]
    public void fixture_text_is_normalized_before_git_can_stage_it()
    {
        var root = TempDir();
        Write(root, "App/App.csproj", "<Project>\r\n</Project>\r\n");
        File.ReadAllText(Path.Combine(root, "App", "App.csproj"))
            .ShouldBe("<Project>\n</Project>\n");
    }

    [Test]
    [Timeout(60_000)]
    public Task ignored_tree_outside_write_roots_is_stamped_before_the_slot_not_inside_it(CancellationToken cancellationToken)
    {
        // red: Prepare ignores the ledger and stamps the whole ignored tree (IgnoredFiles entries) inside the slot again.
        var root = BeginRepo();
        var ledger = Capture(root);
        ledger.Files.Keys.Count(path => path.StartsWith("node_modules/", StringComparison.Ordinal)).ShouldBe(IgnoredFiles);
        ledger.Files.ShouldContainKey("App/Marker.cs");
        ledger.Files.ShouldContainKey("notes.txt");
        ledger.Files.ShouldNotContainKey("App/obj/stale.txt");

        var inSlot = Prepare(root, ledger, cancellationToken);
        inSlot.Untracked.Keys.ShouldNotContain(path => path.StartsWith("node_modules/", StringComparison.Ordinal));
        inSlot.Untracked.ShouldNotContainKey("notes.txt");
        inSlot.Untracked.ShouldContainKey("App/obj/stale.txt");
        inSlot.Content.ShouldBeEmpty();

        // Without a ledger the build keeps today's full stamp, so the fixture tree is reachable.
        var unledgered = Prepare(root, null, cancellationToken);
        unledgered.Untracked.Keys.Count(path => path.StartsWith("node_modules/", StringComparison.Ordinal)).ShouldBe(IgnoredFiles);
        unledgered.Content.ShouldContainKey("App/Marker.cs");
        return Task.CompletedTask;
    }

    [Test]
    [Timeout(60_000)]
    public Task tracked_file_under_a_write_root_is_stamped_inside_the_slot_not_in_the_ledger(CancellationToken cancellationToken)
    {
        // red: the ledger takes tracked paths under the write roots too (Review 06ff09f8 D2 scope), or the
        // in-slot capture drops them, so a tracked obj/ file is stamped in neither place or in both.
        var root = BeginRepo();
        Write(root, "App/obj/tracked.txt", "force-added under a write root\n");
        GitFor(root).Add("App/obj/tracked.txt", force: true);
        GitFor(root).Commit();
        var ledger = Capture(root);
        ledger.Tracked.ShouldContain("App/obj/tracked.txt");
        ledger.Files.ShouldNotContainKey("App/obj/tracked.txt");
        ledger.Files.ShouldContainKey("App/Marker.cs");

        var inSlot = Prepare(root, ledger, cancellationToken);
        inSlot.Content.Keys.ToArray().ShouldBe(new[] { "App/obj/tracked.txt" });
        return Task.CompletedTask;
    }

    [Test]
    [Timeout(60_000)]
    public Task changed_file_under_an_output_root_is_still_refused_inside_the_slot(CancellationToken cancellationToken)
    {
        // red: the in-slot baseline drops write-root files, so the changed obj/ file passes.
        var root = BeginRepo();
        var ledger = Capture(root);
        var baseline = Prepare(root, ledger, cancellationToken);
        File.WriteAllText(Path.Combine(root, "App", "obj", "stale.txt"), "rewritten by the build");

        var settled = BuildConfinement.Settle(baseline);
        settled.Kind.ShouldBe("tampered", settled.Detail);
        settled.Paths.ShouldContain("App/obj/stale.txt");
        settled.Detail.ShouldContain("TAMPERED App/obj/stale.txt", Case.Sensitive);
        BuildConfinement.VerifyLedger(ledger).Kind.ShouldBeNull("the write root is checked inside the slot, not by the ledger");
        return Task.CompletedTask;
    }

    [Test]
    [Timeout(60_000)]
    public Task untracked_source_file_added_during_the_build_is_still_refused(CancellationToken cancellationToken)
    {
        // red: Settle treats a path absent from the in-slot baseline as covered by the ledger.
        var root = BeginRepo();
        var ledger = Capture(root);
        var baseline = Prepare(root, ledger, cancellationToken);
        File.WriteAllText(Path.Combine(root, "App", "Extra.cs"), "namespace App; public static class Extra { }\n");

        var settled = BuildConfinement.Settle(baseline);
        settled.Kind.ShouldBe("tampered", settled.Detail);
        settled.Paths.ToArray().ShouldBe(new[] { "App/Extra.cs" }, settled.Detail);
        return Task.CompletedTask;
    }

    [Test]
    [Timeout(60_000)]
    public Task non_output_file_changed_before_slot_release_is_refused()
    {
        // red: the ledger is not re-stamped after release, so ignored, untracked and tracked changes pass.
        var root = BeginRepo();
        var ledger = Capture(root);
        File.WriteAllText(Path.Combine(root, "node_modules", "pkg", "f0007.js"), "changed\n");
        File.Delete(Path.Combine(root, "notes.txt"));
        File.AppendAllText(Path.Combine(root, "App", "Marker.cs"), "// changed\n");

        var verified = BuildConfinement.VerifyLedger(ledger);
        verified.Kind.ShouldBe("tampered");
        verified.Paths.ToArray().ShouldBe(new[] { "App/Marker.cs", "node_modules/pkg/f0007.js", "notes.txt" }, verified.Detail);
        verified.Detail.ShouldContain("restore --source=" + ledger.Head + " --staged --worktree -- 'App/Marker.cs'", Case.Sensitive);
        return Task.CompletedTask;
    }

    [Test]
    [Timeout(60_000)]
    public async Task scheduler_stamps_non_output_files_before_the_slot_and_verifies_after_release(CancellationToken cancellationToken)
    {
        // red: the ledger is taken inside the lease (capture sees Held) or verified before release (f0002 passes).
        // The build itself writes f0001: a write during the slot wait that moves its stat stamp is refused before launch (next test).
        var root = BeginRepo();
        var slots = new RecordingSlotClient(
            onAcquire: () => { },
            onRelease: () => File.WriteAllText(Path.Combine(root, "node_modules", "pkg", "f0002.js"), "changed at release\n"));
        var driver = new LedgerDriver(GitFor, slots, () => File.WriteAllText(Path.Combine(root, "node_modules", "pkg", "f0001.js"), "changed by the build\n"));
        var (run, exit) = await RunScheduledAsync(root, driver, slots, cancellationToken);

        driver.LedgerCaptures.ToArray().ShouldBe(new[] { false }, "the ledger is stamped once, before the slot is held");
        driver.BuildLedgers.ToArray().ShouldBe(new[] { true }, "the build receives the ledger");
        exit.ShouldNotBe(0);
        var report = JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(Path.Combine(run, "report.json")), ReportWriter.Json)!;
        var build = report.Builds.Single();
        build.State.ShouldBe("failed");
        build.SlotReason.ShouldBe("refused: tampered");
        var log = File.ReadAllText(Path.Combine(run, "builds", "bin-c1241", "build.log"));
        log.ShouldContain("TAMPERED node_modules/pkg/f0001.js", Case.Sensitive);
        log.ShouldContain("TAMPERED node_modules/pkg/f0002.js", Case.Sensitive);
        report.Rows.Single().State.ShouldNotBe("green");
    }

    [Test]
    [Timeout(60_000)]
    public async Task file_changed_during_the_slot_wait_and_restored_by_the_build_is_refused_before_launch(CancellationToken cancellationToken)
    {
        // red (Review 06ff09f8 D1): A -> B while the build waits for its slot, then the build writes A back; the
        // after-release check compares A with the pre-slot A and the build succeeds over the user's newer B.
        var root = BeginRepo();
        var user = Path.Combine(root, "node_modules", "pkg", "f0003.js");
        var original = File.ReadAllText(user);
        var slots = new RecordingSlotClient(
            onAcquire: () => File.WriteAllText(user, "newer user bytes written during the slot wait\n"),
            onRelease: () => { });
        var driver = new LedgerDriver(GitFor, slots, () => File.WriteAllText(user, original));
        var (run, exit) = await RunScheduledAsync(root, driver, slots, cancellationToken);

        driver.LedgerCaptures.ToArray().ShouldBe(new[] { false });
        driver.BuildLedgers.ShouldBeEmpty("the build is refused once the slot is granted, before it starts");
        File.ReadAllText(user).ShouldBe("newer user bytes written during the slot wait\n");
        exit.ShouldNotBe(0);
        var report = JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(Path.Combine(run, "report.json")), ReportWriter.Json)!;
        var build = report.Builds.Single();
        build.State.ShouldBe("failed");
        build.SlotReason.ShouldBe("refused: tampered");
        var log = File.ReadAllText(Path.Combine(run, "builds", "bin-c1241", "build.log"));
        log.ShouldContain("TAMPERED node_modules/pkg/f0003.js", Case.Sensitive);
        report.Rows.Single().State.ShouldNotBe("green");
    }

    [NativeLinuxOnly("the statx stamp (inode and ctime) is read on Linux only")]
    [Test]
    [Timeout(60_000)]
    public Task unchanged_ledger_entries_are_not_hashed_when_the_slot_is_granted()
    {
        // red: admission hashes each ledger entry again instead of the entries whose stat stamp changed.
        if (!OperatingSystem.IsLinux()) Skip.Test("the statx stamp (inode and ctime) is read on Linux only");
        var root = BeginRepo();
        AgeWorktree(root);
        var ledger = Capture(root);
        ledger.Files.Count.ShouldBeGreaterThan(IgnoredFiles);
        ledger.Stats.Values.ShouldAllBe(stat => stat.HasIdentityAndChangeTime);

        var unchanged = BuildConfinement.AdmitLedger(ledger);
        unchanged.Settlement.Kind.ShouldBeNull(unchanged.Settlement.Detail);
        unchanged.Hashed.ShouldBe(0, "no ledger entry changed, so none is hashed inside the slot");

        File.WriteAllText(Path.Combine(root, "node_modules", "pkg", "f0007.js"), "changed while waiting\n");
        var changed = BuildConfinement.AdmitLedger(ledger);
        changed.Hashed.ShouldBe(1, "only the entry whose stat stamp changed is hashed");
        changed.Settlement.Kind.ShouldBe("tampered");
        changed.Settlement.Paths.ToArray().ShouldBe(new[] { "node_modules/pkg/f0007.js" }, changed.Settlement.Detail);
        return Task.CompletedTask;
    }

    [Test]
    [Timeout(60_000)]
    public Task entry_modified_just_before_the_ledger_is_hashed_when_the_slot_is_granted()
    {
        // red: an entry modified within the racy window is skipped on an equal stat stamp, although a second
        // write in the same timestamp tick would leave size, inode and timestamps equal. The complete stamp keeps
        // each ctime old, so the mtime alone puts notes.txt inside the window.
        var root = BeginRepo();
        AgeWorktree(root);
        File.WriteAllText(Path.Combine(root, "notes.txt"), "user notes written just before the ledger\n");
        var complete = Capture(root, path => LedgerStat.Portable(path) with { Device = 1, Inode = 1, Changed = 1 });

        var admitted = BuildConfinement.AdmitLedger(complete);
        admitted.Hashed.ShouldBe(1, "only the recently modified entry is hashed");
        admitted.Settlement.Kind.ShouldBeNull(admitted.Settlement.Detail);

        // red (Review 9f1c8a2e D2): the portable stamp (non-Linux, or the statx fallback) has no identity and no
        // change time, so admission hashes each captured entry, not only the recent one.
        var portable = Capture(root, LedgerStat.Portable);
        var outside = NonOutputFiles(root);
        outside.Length.ShouldBeGreaterThan(IgnoredFiles);
        portable.Files.Keys.Order(StringComparer.Ordinal).ToArray().ShouldBe(outside);
        var hashed = BuildConfinement.AdmitLedger(portable);
        hashed.Hashed.ShouldBe(outside.Length, "each non-output file of the fixture is hashed once at admission");
        hashed.Settlement.Kind.ShouldBeNull(hashed.Settlement.Detail);
        return Task.CompletedTask;
    }

    [Test]
    [Timeout(60_000)]
    public async Task portable_stat_rewrite_keeping_size_and_mtime_during_the_slot_wait_is_refused_before_launch(CancellationToken cancellationToken)
    {
        // red (Review 157c4013 D1): the portable stamp holds type, size and mtime only; B written with A's size and
        // A's mtime restored matches it, so admission skips the hash and the build writes A back over B.
        var root = BeginRepo();
        AgeWorktree(root);
        var user = Path.Combine(root, "node_modules", "pkg", "f0011.js");
        var slots = new RecordingSlotClient(
            onAcquire: () => RewriteKeepingSizeAndMtime(user, "module.exports = 99;\n"),
            onRelease: () => { });
        var driver = new LedgerDriver(GitFor, slots, () => RewriteKeepingSizeAndMtime(user, "module.exports = 11;\n"), LedgerStat.Portable);
        var (run, exit) = await RunScheduledAsync(root, driver, slots, cancellationToken);

        driver.BuildLedgers.ShouldBeEmpty("the portable stamp does not show the rewrite, so admission hashes the entry");
        File.ReadAllText(user).ShouldBe("module.exports = 99;\n");
        exit.ShouldNotBe(0);
        var report = JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(Path.Combine(run, "report.json")), ReportWriter.Json)!;
        report.Builds.Single().SlotReason.ShouldBe("refused: tampered");
        File.ReadAllText(Path.Combine(run, "builds", "bin-c1241", "build.log"))
            .ShouldContain("TAMPERED node_modules/pkg/f0011.js", Case.Sensitive);
        report.Rows.Single().State.ShouldNotBe("green");
    }

    [Test]
    [Timeout(60_000)]
    public async Task rewrite_keeping_size_and_mtime_on_the_real_file_system_is_refused_before_launch(CancellationToken cancellationToken)
    {
        // red: admission trusts a stamp that a timestamp-preserving rewrite leaves equal. On Linux the statx ctime
        // moves with the rewrite and its mtime restore; elsewhere the portable stamp has no ctime and is hashed.
        var root = BeginRepo();
        AgeWorktree(root);
        var user = Path.Combine(root, "node_modules", "pkg", "f0012.js");
        var slots = new RecordingSlotClient(
            onAcquire: () => RewriteKeepingSizeAndMtime(user, "module.exports = 98;\n"),
            onRelease: () => { });
        var driver = new LedgerDriver(GitFor, slots, () => RewriteKeepingSizeAndMtime(user, "module.exports = 12;\n"));
        var (run, exit) = await RunScheduledAsync(root, driver, slots, cancellationToken);

        driver.BuildLedgers.ShouldBeEmpty("the rewrite is refused once the slot is granted, before the build starts");
        File.ReadAllText(user).ShouldBe("module.exports = 98;\n");
        exit.ShouldNotBe(0);
        File.ReadAllText(Path.Combine(run, "builds", "bin-c1241", "build.log"))
            .ShouldContain("TAMPERED node_modules/pkg/f0012.js", Case.Sensitive);
        if (OperatingSystem.IsLinux())
        {
            var recorded = driver.Captured.ShouldNotBeNull().Stats["node_modules/pkg/f0012.js"];
            var now = LedgerStat.Of(user);
            now.Changed.ShouldNotBe(recorded.Changed, "the rewrite and the mtime restore move the ctime");
            (now with { Changed = recorded.Changed }).ShouldBe(recorded, "type, device, inode, size and mtime are kept");
        }
    }

    [Test]
    [Timeout(60_000)]
    public Task stat_without_a_change_time_hashes_each_entry_at_admission()
    {
        // red: a stamp without a change time is trusted on equal identity, size and mtime, so A -> B keeping
        // size and mtime is not hashed and not refused.
        var root = BeginRepo();
        AgeWorktree(root);
        var ledger = Capture(root, path => LedgerStat.Of(path) with { Changed = 0 });

        var unchanged = BuildConfinement.AdmitLedger(ledger);
        unchanged.Settlement.Kind.ShouldBeNull(unchanged.Settlement.Detail);
        unchanged.Hashed.ShouldBe(ledger.Files.Count, "a stamp without a change time does not show an entry unchanged");

        RewriteKeepingSizeAndMtime(Path.Combine(root, "node_modules", "pkg", "f0013.js"), "module.exports = 97;\n");
        var changed = BuildConfinement.AdmitLedger(ledger);
        changed.Settlement.Kind.ShouldBe("tampered");
        changed.Settlement.Paths.ToArray().ShouldBe(new[] { "node_modules/pkg/f0013.js" }, changed.Settlement.Detail);
        return Task.CompletedTask;
    }

    [Test]
    [Timeout(60_000)]
    public Task entry_with_a_change_time_inside_the_racy_window_is_hashed_at_admission()
    {
        // red: the racy window looks at the mtime only, so an entry with an old mtime and a ctime in the same
        // tick as the capture is skipped on an equal stamp, although a rewrite in that tick keeps the ctime.
        var root = BeginRepo();
        AgeWorktree(root);
        var recent = LedgerStat.Now();
        var ledger = Capture(root, path =>
        {
            var stat = LedgerStat.Portable(path) with { Device = 1, Inode = 1 };
            return stat with { Changed = path.EndsWith("notes.txt", StringComparison.Ordinal) ? recent : stat.Modified };
        });

        var admitted = BuildConfinement.AdmitLedger(ledger);
        admitted.Hashed.ShouldBe(1, "only the entry whose ctime is inside the racy window is hashed");
        admitted.Settlement.Kind.ShouldBeNull(admitted.Settlement.Detail);
        return Task.CompletedTask;
    }

    [Test]
    [Timeout(60_000)]
    public Task shared_mapping_style_change_with_an_unchanged_stat_is_refused_at_admission_only_in_strict_mode()
    {
        // Review 9f1c8a2e D1: a store through a shared memory mapping can change the bytes and leave the stat stamp
        // equal; the stat provider here returns the stamp it first read whatever the content. Default admission
        // accepts A -> B (the stated limit); strict admission hashes each entry and refuses it.
        // red: strict admission still skips entries on their stat stamp.
        var root = BeginRepo();
        AgeWorktree(root);
        var ledger = Capture(root, FrozenStat());
        var user = Path.Combine(root, "node_modules", "pkg", "f0014.js");
        var original = File.ReadAllText(user);
        File.WriteAllText(user, "module.exports = 'B';\n");

        var stat = BuildConfinement.AdmitLedger(ledger);
        stat.Hashed.ShouldBe(0, "default admission trusts an unchanged, aged, complete stamp");
        stat.Settlement.Kind.ShouldBeNull("default admission does not see a change its stat stamp does not show");

        var strict = BuildConfinement.AdmitLedger(ledger, strict: true);
        strict.Hashed.ShouldBe(ledger.Files.Count, "strict admission hashes each ledger entry");
        strict.Settlement.Kind.ShouldBe("tampered");
        strict.Settlement.Paths.ToArray().ShouldBe(new[] { "node_modules/pkg/f0014.js" }, strict.Settlement.Detail);

        File.WriteAllText(user, original);
        BuildConfinement.VerifyLedger(ledger).Kind.ShouldBeNull("A written back leaves no difference for the after-release hash");
        return Task.CompletedTask;
    }

    [Test]
    [Timeout(90_000)]
    public async Task strict_admission_hash_in_the_manifest_refuses_the_build_before_launch(CancellationToken cancellationToken)
    {
        // red: build.admissionHash: strict does not reach admission, so a change the stat stamp does not show is
        // admitted and the build writes A back over B. The default run beside it admits that change (Review 9f1c8a2e D1).
        var (defaultRun, defaultDriver, defaultUser, defaultOriginal) = await RunWithUnseenChangeAsync(null, cancellationToken);
        defaultDriver.BuildLedgers.ToArray().ShouldBe(new[] { true }, "default admission launches the build");
        File.ReadAllText(defaultUser).ShouldBe(defaultOriginal, "the build wrote A back over B");
        var defaultReport = JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(Path.Combine(defaultRun, "report.json")), ReportWriter.Json)!;
        defaultReport.Builds.Single().State.ShouldBe("ok");
        var defaultLog = Path.Combine(defaultRun, "builds", "bin-c1241", "build.log"); // the fake build writes none
        (File.Exists(defaultLog) ? File.ReadAllText(defaultLog) : "").ShouldNotContain("TAMPERED");

        var (strictRun, strictDriver, strictUser, _) = await RunWithUnseenChangeAsync("strict", cancellationToken);
        strictDriver.BuildLedgers.ShouldBeEmpty("strict admission hashes the entry and refuses before the build starts");
        File.ReadAllText(strictUser).ShouldBe("module.exports = 'B';\n");
        var strictReport = JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(Path.Combine(strictRun, "report.json")), ReportWriter.Json)!;
        strictReport.Builds.Single().State.ShouldBe("failed");
        strictReport.Builds.Single().SlotReason.ShouldBe("refused: tampered");
        File.ReadAllText(Path.Combine(strictRun, "builds", "bin-c1241", "build.log"))
            .ShouldContain("TAMPERED node_modules/pkg/f0015.js", Case.Sensitive);
        strictReport.Rows.Single().State.ShouldNotBe("green");
    }

    [Test]
    [Timeout(60_000)]
    public Task ledger_entry_unreadable_after_release_is_refused_unreadable_not_tampered()
    {
        // red (CARD-1358): an entry whose after-release read is refused is printed TAMPERED with a restore command,
        // although no content difference was observed.
        var root = BeginRepo();
        var unreadable = false;
        var ledger = Capture(root, stamp: StalledStamp("node_modules/pkg/f0005.js", () => unreadable));
        unreadable = true;

        var verified = BuildConfinement.VerifyLedger(ledger);
        verified.Kind.ShouldBe("unreadable", verified.Detail);
        verified.Paths.ToArray().ShouldBe(new[] { "node_modules/pkg/f0005.js" }, verified.Detail);
        verified.Detail.ShouldStartWith("refused: unreadable");
        verified.Detail.ShouldContain("UNREADABLE node_modules/pkg/f0005.js: ", Case.Sensitive);
        verified.Detail.ShouldContain("read-stalled", Case.Sensitive);
        verified.Detail.ShouldNotContain("TAMPERED");
        verified.Detail.ShouldNotContain("restore --source");
        return Task.CompletedTask;
    }

    [Test]
    [Timeout(60_000)]
    public Task tampered_entry_beside_an_unreadable_entry_is_still_refused_tampered()
    {
        // red (CARD-1358): the unreadable entry is printed TAMPERED with a restore command beside the real change.
        var root = BeginRepo();
        var unreadable = false;
        var ledger = Capture(root, stamp: StalledStamp("node_modules/pkg/f0005.js", () => unreadable));
        unreadable = true;
        File.WriteAllText(Path.Combine(root, "node_modules", "pkg", "f0006.js"), "changed while waiting\n");

        var settlement = BuildConfinement.AdmitLedger(ledger, strict: true).Settlement;
        settlement.Kind.ShouldBe("tampered", settlement.Detail);
        settlement.Paths.ToArray().ShouldBe(new[] { "node_modules/pkg/f0005.js", "node_modules/pkg/f0006.js" }, settlement.Detail);
        settlement.Detail.ShouldStartWith("refused: tampered");
        settlement.Detail.ShouldContain("TAMPERED node_modules/pkg/f0006.js\nmanual command: git -C ", Case.Sensitive);
        settlement.Detail.ShouldContain("status --short -- 'node_modules/pkg/f0006.js'", Case.Sensitive);
        settlement.Detail.ShouldContain("UNREADABLE node_modules/pkg/f0005.js: ", Case.Sensitive);
        settlement.Detail.ShouldNotContain("TAMPERED node_modules/pkg/f0005.js");
        settlement.Detail.ShouldNotContain("'node_modules/pkg/f0005.js'");
        settlement.Detail.ShouldContain("manual restore required", Case.Sensitive);
        return Task.CompletedTask;
    }

    [Test]
    [Timeout(60_000)]
    public Task in_slot_baseline_entry_unreadable_at_settlement_is_refused_unreadable(CancellationToken cancellationToken)
    {
        // red (CARD-1358): the in-slot baseline reports an entry it could not re-read as TAMPERED.
        var root = BeginRepo();
        var ledger = Capture(root);
        var baseline = Prepare(root, ledger, cancellationToken);

        var settled = BuildConfinement.Settle(baseline, StalledStamp("App/obj/stale.txt", () => true));
        settled.Kind.ShouldBe("unreadable", settled.Detail);
        settled.Paths.ToArray().ShouldBe(new[] { "App/obj/stale.txt" }, settled.Detail);
        settled.Detail.ShouldContain("UNREADABLE App/obj/stale.txt: ", Case.Sensitive);
        settled.Detail.ShouldNotContain("TAMPERED");
        return Task.CompletedTask;
    }

    [Test]
    [Timeout(60_000)]
    public async Task scheduler_reports_an_unreadable_ledger_entry_as_unreadable(CancellationToken cancellationToken)
    {
        // red (CARD-1358): report.json says refused: tampered and build.log prints TAMPERED for an entry the
        // after-release read could not stamp. The entry is readable at capture and admission; the build makes it stall.
        var root = BeginRepo();
        var unreadable = false;
        var slots = new RecordingSlotClient(onAcquire: () => { }, onRelease: () => { });
        var driver = new LedgerDriver(GitFor, slots, () => unreadable = true, stamp: StalledStamp("node_modules/pkg/f0005.js", () => unreadable));
        var (run, exit) = await RunScheduledAsync(root, driver, slots, cancellationToken,
            clock: new ControlledTimeProvider(), secondRow: true);

        slots.Grants.ShouldBe(1);
        slots.Releases.ShouldBe(1);
        driver.BuildLedgers.ToArray().ShouldBe(new[] { true }, "the entry was readable at capture and at admission, so the build launched");
        driver.TestRuns.ShouldBe(0);
        exit.ShouldBe(2);
        AssertUnreadableBuild(run, "granted", "CP-1", "CP-2");
    }

    [Test]
    [Arguments("admission")]
    [Arguments("capture")]
    public async Task C2647_unreadable_before_launch_reports_failed_build(string phase, CancellationToken cancellationToken)
    {
        var root = BeginRepo();
        var unreadable = phase == "capture";
        var slots = new RecordingSlotClient(onAcquire: () => unreadable = true, onRelease: () => { });
        var driver = new LedgerDriver(GitFor, slots, () => { }, stamp: StalledStamp("node_modules/pkg/f0005.js", () => unreadable));
        var (run, exit) = await RunScheduledAsync(root, driver, slots, cancellationToken,
            admissionHash: "strict", clock: new ControlledTimeProvider());

        driver.LedgerCaptures.ToArray().ShouldBe(new[] { false }, "capture once outside the lease");
        slots.Grants.ShouldBe(phase == "admission" ? 1 : 0);
        slots.Releases.ShouldBe(phase == "admission" ? 1 : 0);
        driver.BuildLedgers.ShouldBeEmpty();
        driver.TestRuns.ShouldBe(0);
        exit.ShouldBe(2);
        AssertUnreadableBuild(run, phase == "admission" ? "granted" : "", "CP-1");
    }

    private static void AssertUnreadableBuild(string run, string slot, params string[] rowIds)
    {
        const string reason = "refused: unreadable";
        var log = File.ReadAllText(Path.Combine(run, "builds", "bin-c1241", "build.log"));
        log.ShouldContain("UNREADABLE node_modules/pkg/f0005.js: ", Case.Sensitive);
        log.ShouldNotContain("TAMPERED");
        var state = new RunStateStore().TryRead(Path.Combine(run, "state.json")).ShouldNotBeNull();
        var producer = state.Builds.Single();
        producer.Id.ShouldBe("bin-c1241");
        producer.State.ShouldBe("failed");
        producer.AdmissionExitCode.ShouldBe(2);
        producer.Slot.ShouldBe(slot);
        producer.SlotReason.ShouldBe(reason);
        producer.WaitedSeconds.ShouldBe(0);

        var report = JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(Path.Combine(run, "report.json")), ReportWriter.Json)!;
        report.RunId.ShouldBe(Path.GetFileName(run));
        report.ExitCode.ShouldBe(2);
        report.Verdict.ShouldBe("RED");
        report.Source.BuildSource.ShouldBe("unknown");
        ReportValidator.Validate(report, Sha).ShouldBe("report_failed");
        var build = report.Builds.Single();
        build.Id.ShouldBe("bin-c1241");
        build.State.ShouldBe("failed");
        build.Slot.ShouldBe(slot);
        build.SlotReason.ShouldBe(reason);
        build.WaitedSeconds.ShouldBe(0);
        build.Source.BuildSource.ShouldBe("unknown");

        var markdown = File.ReadAllLines(Path.Combine(run, "report.md"));
        state.Rows.Count.ShouldBe(rowIds.Length);
        report.Rows.Count.ShouldBe(rowIds.Length);
        foreach (var id in rowIds)
        {
            var progress = state.Rows.Single(item => item.Id == id);
            progress.State.ShouldBe("build-failed", id);
            progress.ExitCode.ShouldBe(2);
            progress.Slot.ShouldBe(slot);
            progress.SlotReason.ShouldBe(reason);
            progress.WaitedSeconds.ShouldBe(0);
            progress.ExecutedSeconds.ShouldBe(0);
            progress.WallSeconds.ShouldBe(0);

            var row = report.Rows.Single(item => item.Id == id);
            row.Build.ShouldBe("bin-c1241");
            row.State.ShouldBe("build-failed", id);
            row.ExitCode.ShouldBe(2);
            row.Slot.ShouldBe(slot.Length == 0 ? null : slot);
            row.SlotReason.ShouldBe(reason);
            row.WaitedSeconds.ShouldBe(0);
            row.ExecutedSeconds.ShouldBe(0);
            row.WallSeconds.ShouldBe(0);
            row.Source.BuildSource.ShouldBe("unknown");
            row.Executed.ShouldBe(0);
            row.Passed.ShouldBe(0);
            row.Failed.ShouldBe(0);
            row.Skipped.ShouldBe(0);
            row.Trx.ShouldBeNull();
            File.Exists(Path.Combine(run, "rows", id, "run.trx")).ShouldBeFalse();
            if (slot == "granted")
            {
                var line = markdown.Single(text => text.StartsWith($"CHECKPOINT {id} ", StringComparison.Ordinal));
                line.ShouldContain(" build=failed ", Case.Sensitive);
                line.ShouldContain(" executed=0 passed=0 failed=0 skipped=0 trx=n/a ", Case.Sensitive);
                line.ShouldContain(" slot=granted waited=0s slot-reason=refused: unreadable ", Case.Sensitive);
            }
        }
    }

    [Test]
    public void admission_hash_other_than_stat_or_strict_is_rejected()
    {
        // red: an unknown build.admissionHash value loads and runs with the default stat admission.
        var root = TempDir();
        ManifestLoader.LoadYaml("schemaVersion: 1\nbuild:\n  admissionHash: strict\n", root).Build.AdmissionHash.ShouldBe("strict");
        ManifestLoader.LoadYaml("schemaVersion: 1\n", root).Build.AdmissionHash.ShouldBeNull();
        var rejected = Should.Throw<ManifestValidationException>(() => ManifestLoader.LoadYaml("schemaVersion: 1\nbuild:\n  admissionHash: fast\n", root));
        rejected.Field.ShouldBe("admissionHash");
    }

    private const string Probe = "A/bin-cut-a/native/probe.dll";
    private const string Second = "A/bin-cut-a/native/second.dll";
    private const string Extra = "A/bin-cut-a/unrecorded.txt";
    private const string Sibling = "A/bin-cut-a-old/native/probe.dll";

    [Test]
    [Arguments("strict")]
    [Arguments("portable")]
    [Arguments("stalled")]
    [Arguments("changed")]
    public async Task C2645_Sealed_output_reuses_only_capture(string variant, CancellationToken cancellationToken)
    {
        var git = ProducerRepo();
        var root = git.Root;
        string Relative(string path) => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
        var factory = ProducerChildren(variant == "changed");
        var reads = new List<(string Path, string Phase)>();
        var inSlot = new List<string>();
        var process = new ProcessDriver(factory)
        {
            Git = git, GraphEvaluator = new ScriptedGraphEvaluator(),
            StandaloneStamp = path =>
            {
                inSlot.Add(Relative(path));
                return BuildConfinement.Stamp(path);
            },
        };
        var afterA = false;
        var slots = new RecordingSlotClient(() => { }, () =>
        {
            if (afterA || factory.Runs.Count == 0) return;
            afterA = true;
            Write(root, Extra, "added after the row");
            if (variant == "stalled")
                CheckpointCleanSourceFixture.CreateHardLink(Path.Combine(root, Second), Path.Combine(TempDir(), "alias"));
        });
        var stalled = StalledStamp(Probe, () => variant == "stalled" && slots.Held);
        LedgerStat Stat(string path) => variant == "portable" && Relative(path) == Second
            ? LedgerStat.Portable(path) with { Device = 1, Inode = 1, Modified = 1, Changed = 1 }
            : LedgerStat.Portable(path);
        LedgerDriver driver = null!;
        driver = new LedgerDriver(_ => git, slots, () => { }, Stat, path =>
        {
            if (afterA)
                reads.Add((Relative(path), driver.Capturing ? "capture" : slots.Held ? "admission" : "released"));
            return stalled(path);
        });
        driver.UseScriptedProcess(process);
        string[] Phases(string path) => reads.Where(read => read.Path == path).Select(read => read.Phase).ToArray();

        var (report, log) = await RunProducersAsync(git, driver, slots, variant == "portable" ? null : "strict", cancellationToken);
        var ledger = driver.Captured.ShouldNotBeNull(log);
        driver.LedgerCaptures.ShouldBe([false, false]);
        factory.Builds.Select(child => child.ProjectName).ShouldBe(variant == "stalled" ? new[] { "A" } : new[] { "A", "B" });
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("first"u8));
        ledger.Files[Probe].ShouldBe("file|5|" + digest);
        inSlot.ShouldNotContain(Probe);
        var build = report.Builds.Single(item => item.Id == "bin-cut-b");
        if (variant is "stalled" or "changed")
        {
            AssertRefused(report, log, factory, variant == "stalled" ? "unreadable" : "tampered");
            if (variant == "stalled")
            {
                ledger.Files[Second].ShouldBe("unreadable|selected file has multiple links");
                Phases(Second).ShouldNotContain("admission");
                log.ShouldContain("UNREADABLE " + Second + ": selected file has multiple links");
                log.ShouldContain("UNREADABLE " + Probe + ": receipt-read-refused: read-stalled");
                log.ShouldNotContain("TAMPERED");
                log.ShouldNotContain("manual restore");
                log.ShouldNotContain("restore --source");
            }
            else
                File.ReadAllText(Path.Combine(root, Probe)).ShouldBe("other");
        }
        else
        {
            report.ExitCode.ShouldBe(0, log);
            build.State.ShouldBe("ok");
            build.Source.BuildSource.ShouldBe("verified");
            report.Rows.Single(row => row.Id == "CP-B").State.ShouldBe("green");
            factory.Runs.Count.ShouldBe(2);
            inSlot.ShouldContain("B/obj/stale.txt");
            foreach (var path in new[] { Sibling, "A/Marker.cs", "notes.txt", "node_modules/pkg/file.js", Extra })
                Phases(path).ShouldBe(["capture", "admission", "released"], path);
            if (variant == "portable")
                Phases(Second).ShouldBe(["capture", "released"]);
        }

        var probeReads = Phases(Probe);
        probeReads.Count(phase => phase == "admission").ShouldBe(1);
        probeReads.Count(phase => phase == "released").ShouldBe(variant == "stalled" ? 0 : 1);
        if (variant == "strict")
        {
            reads.Clear();
            var (next, _) = await RunProducersAsync(git, driver, slots, "strict", cancellationToken, fresh: true);
            next.ExitCode.ShouldBe(0);
            Phases(Probe).ShouldBe(["capture", "admission", "released"], "retained output belongs to a different run");
        }
        probeReads.Count(phase => phase == "capture").ShouldBe(0, "B must use A's verified file digest at capture");
    }

    [Test]
    public async Task C2645_Producer_digest_survives_until_admission(CancellationToken cancellationToken)
    {
        var git = ProducerRepo();
        var factory = ProducerChildren(false);
        var driver = new ProcessDriver(factory) { Git = git, GraphEvaluator = new ScriptedGraphEvaluator() };
        var slots = new RecordingSlotClient(() => { }, () => { });
        var probe = Path.Combine(git.Root, Probe);
        var injected = false;
        git.BeforeRead = operation =>
        {
            if (operation != nameof(git.OtherPaths) || injected || factory.Runs.Count == 0) return;
            injected = true;
            slots.Held.ShouldBeFalse("B has not yet acquired its slot");
            RewriteKeepingSizeAndMtime(probe, "other");
        };
        var (report, log) = await RunProducersAsync(git, driver, slots, "strict", cancellationToken);
        injected.ShouldBeTrue();
        File.ReadAllText(probe).ShouldBe("other");
        factory.Builds.Select(child => child.ProjectName).ShouldBe(["A"], "B must refuse the replacement before launch");
        AssertRefused(report, log, factory, "tampered");
    }

    private static void AssertRefused(ReportModel report, string log, ScriptedBuildProcessFactory factory, string reason)
    {
        report.ExitCode.ShouldBe(2, log);
        var build = report.Builds.Single(item => item.Id == "bin-cut-b");
        build.State.ShouldBe("failed");
        build.SlotReason.ShouldBe("refused: " + reason, log);
        build.Source.BuildSource.ShouldNotBe("verified");
        var row = report.Rows.Single(item => item.Id == "CP-B");
        row.State.ShouldNotBe("green");
        row.Source.BuildSource.ShouldNotBe("verified");
        factory.Runs.Count.ShouldBe(1);
        if (reason == "tampered")
            log.ShouldContain("TAMPERED " + Probe, Case.Sensitive);
    }

    private InMemoryCheckpointGit ProducerRepo()
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.FixtureSetup, "seed");
        var root = TempDir();
        var git = new InMemoryCheckpointGit(root);
        Write(root, ".gitignore", "bin-*/\nobj/\nnode_modules/\n.antiphon/\n.checkpoint-test-root.json\n");
        foreach (var name in new[] { "A", "B" })
            Write(root, $"{name}/{name}.csproj", "<Project />");
        Write(root, "A/Marker.cs", "// tracked");
        git.AddAll();
        git.Commit();
        Write(root, Sibling, "old");
        Write(root, "B/obj/stale.txt", "intermediate");
        Write(root, "node_modules/pkg/file.js", "package");
        Write(root, "notes.txt", "notes");
        return git;
    }

    private static ScriptedBuildProcessFactory ProducerChildren(bool overwrite) => new()
    {
        Build = child =>
        {
            using var phase = TestTiming.BeginPhase(TestPhaseKind.Filesystem, "prepare");
            if (child.ProjectName == "A")
            {
                child.WriteOutput("native/probe.dll", "first");
                child.WriteOutput("native/second.dll", "second");
            }
            else if (overwrite)
                child.Write(Probe, "other");
            return child.Succeeded();
        },
        Run = child => child.PassingRun(child.Arguments.Contains("/*/*/ATests/*") ? "ATests.one" : "BTests.one"),
    };

    private static async Task<(ReportModel Report, string Log)> RunProducersAsync(InMemoryCheckpointGit git, IDriver driver,
        RecordingSlotClient slots, string? admissionHash, CancellationToken cancellationToken, bool fresh = false)
    {
        using var phase = TestTiming.BeginPhase(TestPhaseKind.OurCode, "checkpoint-tool");
        using var tracked = CheckpointCleanupContext.AnswerTrackedPathsInThisFlow(git);
        var source = new SourceObservation(Sha, 0, new string('1', 64), DateTimeOffset.UtcNow, "known");
        var runtime = new CheckpointApp.Runtime
        {
            Driver = driver, Slots = slots, Git = git, SourceCapture = _ => source,
            HostSnapshotText = "fixture", GitSnapshotText = "fixture", EnvironmentLookup = _ => null,
        };
        var manifest = new CheckpointManifest { Build = new BuildDefaults { AdmissionHash = admissionHash } };
        foreach (var name in fresh ? new[] { "B" } : new[] { "A", "B" })
        {
            var id = fresh ? "bin-fresh" : "bin-cut-" + name.ToLowerInvariant();
            manifest.Builds.Add(new BuildSpec { Id = id, Project = $"{name}/{name}.csproj", OutputPath = id + "/" });
            manifest.Checkpoints.Add(new CheckpointSpec
            {
                Id = "CP-" + name, Build = id, After = ["all"], Filter = $"/*/*/{name}Tests/*", MinExecuted = 1, EstimatedMinutes = 1,
            });
        }
        var run = CheckpointApp.CreateRun(manifest, new RunRequest
        {
            Commit = Sha, Branch = "fixture", KeepOutputs = true, Slots = "off", Serial = true,
            Source = new SourceEvidence { SourceMode = SourceEvidence.StrictMode },
        }, git.Root, runtime);
        var exit = await CheckpointApp.ExecuteAsync(run, cancellationToken, runtime);
        var report = JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(Path.Combine(run, "report.json")), ReportWriter.Json)!;
        report.ExitCode.ShouldBe(exit);
        if (!fresh)
        {
            var a = report.Builds.Single(build => build.Id == "bin-cut-a");
            a.State.ShouldBe("ok", a.SlotReason);
            a.Source.BuildSource.ShouldBe("verified");
            report.Rows.Single(row => row.Id == "CP-A").State.ShouldBe("green");
        }
        return (report, File.ReadAllText(Path.Combine(run, "builds", manifest.Builds.Last().Id, "build.log")));
    }

    // A -> B during the slot wait that the stat stamp does not show; the build writes A back.
    private async Task<(string Run, LedgerDriver Driver, string User, string Original)> RunWithUnseenChangeAsync(
        string? admissionHash, CancellationToken cancellationToken)
    {
        var root = BeginRepo();
        AgeWorktree(root);
        var user = Path.Combine(root, "node_modules", "pkg", "f0015.js");
        var original = File.ReadAllText(user);
        var acquires = 0;
        var slots = new RecordingSlotClient(
            onAcquire: () => { if (acquires++ == 0) File.WriteAllText(user, "module.exports = 'B';\n"); }, // the build's slot, not the row's
            onRelease: () => { });
        var driver = new LedgerDriver(GitFor, slots, () => File.WriteAllText(user, original), FrozenStat());
        var (run, _) = await RunScheduledAsync(root, driver, slots, cancellationToken, admissionHash);
        return (run, driver, user, original);
    }

    // A complete stat stamp (identity and an old ctime) that keeps the value first read for each path, as a
    // write through a shared memory mapping can leave it.
    private static Func<string, LedgerStat> FrozenStat()
    {
        var frozen = new Dictionary<string, LedgerStat>(StringComparer.Ordinal);
        return path => frozen.TryGetValue(path, out var stat)
            ? stat
            : frozen[path] = LedgerStat.Portable(path) with { Device = 1, Inode = 1, Changed = 1 };
    }

    // The fixture files outside .git and the App/obj write root, repository-relative and sorted.
    private static string[] NonOutputFiles(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/'))
            .Where(relative => !relative.StartsWith(".git/", StringComparison.Ordinal) && !relative.StartsWith("App/obj/", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static async Task<(string Run, int Exit)> RunScheduledAsync(
        string root, LedgerDriver driver, RecordingSlotClient slots, CancellationToken cancellationToken, string? admissionHash = null,
        TimeProvider? clock = null, bool secondRow = false)
    {
        var source = new SourceObservation(Sha, 0, new string('1', 64), DateTimeOffset.UtcNow, "known");
        var manifest = new CheckpointManifest
        {
            Build = new BuildDefaults { AdmissionHash = admissionHash },
            Builds = [new BuildSpec { Id = "bin-c1241", Project = "App/App.csproj", OutputPath = "bin-c1241/" }],
            Checkpoints = [new CheckpointSpec
            {
                Id = "CP-1", After = ["all"], Build = "bin-c1241",
                Filter = "/*/*/ExampleSurfaceTests/*", MinExecuted = 1, EstimatedMinutes = 1,
            }],
        };
        if (secondRow)
            manifest.Checkpoints.Add(new CheckpointSpec
            {
                Id = "CP-2", After = ["all"], Build = "bin-c1241",
                Filter = "/*/*/OtherSurfaceTests/*", MinExecuted = 1, EstimatedMinutes = 1,
            });
        var run = CheckpointApp.CreateRun(manifest, new RunRequest
        {
            Commit = Sha, Branch = "fixture", KeepOutputs = true, Slots = "off",
        }, root, new CheckpointApp.Runtime { SourceCapture = _ => source });

        var exit = await CheckpointApp.ExecuteAsync(run, cancellationToken, new CheckpointApp.Runtime
        {
            Driver = driver, Slots = slots, SourceCapture = _ => source, TimeProvider = clock,
            // No host or git snapshot children (no test reads host.txt or git.txt).
            HostSnapshotText = "fixture", GitSnapshotText = "fixture",
            // The fixture is not an owned executor. An ambient task id with no token
            // returns owner-unverified before the scheduler runs.
            EnvironmentLookup = _ => null,
        });
        return (run, exit);
    }

    // Moves the modification time of the worktree files outside .git an hour back, outside the racy window,
    // then waits the window out: setting the mtime moves the ctime to now, and a ctime inside the window is hashed.
    // The wait is needed only where the real stamp carries a change time (Linux statx). Without one (the portable
    // stamp: Windows), admission hashes every entry whatever the clock, so no outcome there waits on it.
    private static void AgeWorktree(string root)
    {
        var old = DateTime.UtcNow.AddHours(-1);
        var git = Path.Combine(root, ".git") + Path.DirectorySeparatorChar;
        string? aged = null;
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            if (!file.StartsWith(git, StringComparison.Ordinal))
                File.SetLastWriteTimeUtc(aged = file, old);
        if (aged is null || LedgerStat.Of(aged).HasIdentityAndChangeTime)
            Thread.Sleep(TimeSpan.FromMilliseconds(BuildConfinement.RacyWindow / 1_000_000 + 250));
    }

    private string BeginRepo()
    {
        var root = TempDir();
        var git = new InMemoryCheckpointGit(root, "card1241");
        _repos[git.Root] = git;
        Write(root, ".gitignore", "bin-*/\nobj/\nnode_modules/\n.antiphon/\n.checkpoint-test-root.json\n");
        Write(root, "App/App.csproj", """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>net9.0</TargetFramework>
                <DefaultItemExcludes>$(DefaultItemExcludes);bin-*/**</DefaultItemExcludes>
              </PropertyGroup>
            </Project>
            """);
        Write(root, "App/Marker.cs", "namespace App; public static class Marker { public static int Value => 1; }\n");
        git.AddAll();
        git.Commit();
        for (var i = 0; i < IgnoredFiles; i++)
            Write(root, $"node_modules/pkg/f{i:D4}.js", "module.exports = " + i + ";\n");
        Write(root, "App/obj/stale.txt", "pre-existing intermediate\n");
        Write(root, "notes.txt", "user notes, untracked\n");
        return root;
    }

    // Writes same-sized bytes and puts the previous modification time back (utimes, touch -r).
    private static void RewriteKeepingSizeAndMtime(string path, string content)
    {
        var modified = File.GetLastWriteTimeUtc(path);
        new FileInfo(path).Length.ShouldBe(content.Length);
        File.WriteAllText(path, content);
        File.SetLastWriteTimeUtc(path, modified);
    }

    private BuildConfinement.Ledger Capture(string root, Func<string, LedgerStat>? stat = null, Func<string, string>? stamp = null)
    {
        var captured = BuildConfinement.CaptureLedger(root, Arguments, stat, stamp, GitFor(root));
        captured.Refusal.ShouldBeNull(captured.Detail);
        return captured.Value.ShouldNotBeNull();
    }

    // The real content stamp, except the named entry, which answers as a read the reader refused as stalled once
    // the flag is set (CARD-1358): the ledger never sees a hash, only the refusal reason.
    private static Func<string, string> StalledStamp(string relative, Func<bool> unreadable)
    {
        var suffix = Path.DirectorySeparatorChar + relative.Replace('/', Path.DirectorySeparatorChar);
        return path => unreadable() && path.EndsWith(suffix, StringComparison.Ordinal)
            ? "unreadable|receipt-read-refused: read-stalled: 0 of 7864320 bytes; no progress within 3s"
            : BuildConfinement.Stamp(path);
    }

    private BuildConfinement.Baseline Prepare(string root, BuildConfinement.Ledger? ledger, CancellationToken cancellationToken)
    {
        // The graph answer is incidental here: scripted, no references (group-110).
        var prepared = BuildConfinement.Prepare(root, Arguments, null, cancellationToken, ledger, graphEvaluator: new ScriptedGraphEvaluator(),
            git: GitFor(root));
        prepared.Refusal.ShouldBeNull(prepared.Detail);
        return prepared.Baseline.ShouldNotBeNull();
    }

    private static void Write(string root, string relative, string content)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // LF bytes on every host, whatever the source file's line endings (the fixture text is a raw string literal).
        File.WriteAllText(path, content.ReplaceLineEndings("\n"));
    }

    // The in-memory repository holding a path (a repository root or a working directory under it).
    private InMemoryCheckpointGit GitFor(string path)
    {
        var full = Path.GetFullPath(path);
        return _repos.Values.Single(git => full.Equals(git.Root, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(git.Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    private sealed class RecordingSlotClient(Action onAcquire, Action onRelease) : IBuildSlotClient
    {
        public bool Held { get; private set; }
        public int Grants { get; private set; }
        public int Releases { get; private set; }

        public Task<SlotSession> ProbeAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new SlotSession("granted", 4));

        public Task<SlotLease> AcquireAsync(SlotSession session, string label, CancellationToken cancellationToken)
        {
            onAcquire();
            Grants++;
            Held = true;
            return Task.FromResult(new SlotLease
            {
                State = "granted",
                MaxCpuCount = 4,
                ReleaseAsync = _ =>
                {
                    Held = false;
                    Releases++;
                    onRelease();
                    return Task.CompletedTask;
                },
            });
        }
    }

    // Capture is real. The default fake skips Prepare/Settle, while the producer cases script the child below ProcessDriver.
    private sealed class LedgerDriver(Func<string, InMemoryCheckpointGit> gitFor, RecordingSlotClient slots, Action onBuild,
        Func<string, LedgerStat>? stat = null, Func<string, string>? stamp = null) : IConfinedDriver
    {
        private readonly FakeDriver _inner = new();
        public int TestRuns => _inner.Count(CheckpointFixtures.IsRun);
        public List<bool> LedgerCaptures { get; } = [];
        public List<bool> BuildLedgers { get; } = [];
        public BuildConfinement.Ledger? Captured { get; private set; }
        public bool Capturing { get; private set; }

        public void UseScriptedProcess(ProcessDriver driver) => _inner.When(_ => true, driver.RunAsync);

        public BuildConfinement.LedgerCapture CaptureLedger(DriverRequest request)
        {
            LedgerCaptures.Add(slots.Held);
            Capturing = true;
            var captured = BuildConfinement.CaptureLedger(request.WorkingDirectory, request.Arguments, stat, stamp, gitFor(request.WorkingDirectory),
                request.VerifiedOutputs, request.StrictAdmission);
            Capturing = false;
            Captured = captured.Value;
            return captured;
        }

        public Task<DriverResult> RunAsync(DriverRequest request, CancellationToken cancellationToken)
        {
            if (CheckpointFixtures.IsBuild(request))
            {
                BuildLedgers.Add(request.Ledger is not null);
                onBuild();
            }
            return _inner.RunAsync(request, cancellationToken);
        }

        public void Kill(bool entireProcessTree) => _inner.Kill(entireProcessTree);
    }
}
