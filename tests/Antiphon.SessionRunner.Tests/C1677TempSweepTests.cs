using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-1677 S2 CP-7 (portable). The /tmp sweep against an injected temp root under a scratch directory, with
/// a fake clock, a scripted owner-uid seam and a scripted holder scan: only a registered, old, owned, unheld,
/// undenied top-level entry is removed (Execute) or reported would_remove (DryRun); every other name keeps
/// its bytes. Each refusal case violates one condition, with every other fact eligible (S-6, M-14).
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)] // Hang guard. Sweep verdicts are the deadline.
public sealed class C1677TempSweepTests
{
    internal const int Uid = 1654;
    internal static readonly DateTimeOffset Now = new(2026, 11, 3, 12, 0, 0, TimeSpan.Zero);

    internal sealed class Scratch : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "c1677-tmp-" + Guid.NewGuid().ToString("N"));
        public string Tmp => Root + "/tmp";
        public FakeHolderScan Holders { get; } = new();
        /// <summary>The scripted owner uid, always called with '/' separators: on Windows the engine walks
        /// <see cref="FileSystemInfo.FullName"/>, which normalises every separator to a backslash (run 766e3df5 group 1).</summary>
        public Func<string, int?> Owner { get; set; } = _ => Uid;
        public HashSet<string> Present { get; } = new(StringComparer.Ordinal);
        public List<string> Probed { get; } = [];
        public FakeTimeProvider Clock { get; } = new(Now);

        public Scratch() => Directory.CreateDirectory(Tmp);

        public RunnerTempSweep Sweep(TempSweepLimits? limits = null, IReadOnlyList<TempFamily>? families = null,
            IWorkspaceHolderScan? holders = null) =>
            new(Tmp, families ?? RunnerTempSweep.RegisteredFamilies, holders ?? Holders, path => Owner(path.Replace('\\', '/')), Uid, Clock,
                limits ?? new TempSweepLimits(), path =>
                {
                    Probed.Add(path);
                    return Present.Contains(path);
                }, retiringRoot: Root + "/worktrees-retiring");

        /// <summary>An entry with <paramref name="files"/> files written <paramref name="age"/> ago (directories too).</summary>
        public string Entry(string name, TimeSpan age, int files = 3, int size = 64)
        {
            var path = Tmp + "/" + name;
            Directory.CreateDirectory(path);
            for (var i = 0; i < files; i++)
                File.WriteAllBytes(path + "/f" + i + ".bin", new byte[size]);
            Age(path, age);
            return path;
        }

        /// <summary>Sets every file and directory under (and including) the path to <paramref name="age"/> ago.</summary>
        public void Age(string path, TimeSpan age)
        {
            var at = Now.UtcDateTime - age;
            if (Directory.Exists(path))
            {
                foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                    File.SetLastWriteTimeUtc(file, at);
                foreach (var directory in Directory.EnumerateDirectories(path, "*", SearchOption.AllDirectories)
                             .OrderByDescending(d => d.Length))
                    Directory.SetLastWriteTimeUtc(directory, at);
                Directory.SetLastWriteTimeUtc(path, at);
            }
            else
                File.SetLastWriteTimeUtc(path, at);
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static PhoneHomeTempSweepRequest Request(bool execute = true, int maxEntries = 200, long maxBytes = 21_474_836_480,
        Dictionary<string, bool>? families = null) =>
        new(execute ? TempSweepModes.Execute : TempSweepModes.DryRun, Guid.NewGuid(), 48, maxEntries, maxBytes,
            families ?? new Dictionary<string, bool> { [RunnerTempSweep.ClaudeScratch] = false });

    internal static string Hex32() => Guid.NewGuid().ToString("N");

    internal static TempSweepCandidate Single(PhoneHomeTempSweepResponse response, string name) =>
        response.Candidates.Where(c => c.Name == name).ShouldHaveSingleItem();

    internal static void KeptIntact(PhoneHomeTempSweepResponse response, string name, string reason, string path, int files = 3)
    {
        var candidate = Single(response, name);
        candidate.Verdict.ShouldBe(TempSweepCodes.Kept);
        candidate.Reason.ShouldBe(reason, candidate.Detail);
        Directory.Exists(path).ShouldBeTrue();
        Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Count().ShouldBe(files);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Old_registered_entry_is_swept(bool execute, CancellationToken ct)
    {
        // V-40.
        using var s = new Scratch();
        var name = "c487-probe-" + Hex32();
        var path = s.Entry(name, TimeSpan.FromHours(49));
        var response = await s.Sweep().SweepAsync(Request(execute), ct);
        var candidate = Single(response, name);
        candidate.Family.ShouldBe("c487-probe");
        candidate.Bytes.ShouldBe(3 * 64);
        if (execute)
        {
            candidate.Verdict.ShouldBe(TempSweepCodes.Removed, candidate.Detail);
            Directory.Exists(path).ShouldBeFalse();
            response.Removed.ShouldBe(1);
            response.RemovedBytes.ShouldBe(3 * 64);
        }
        else
        {
            candidate.Verdict.ShouldBe(TempSweepCodes.WouldRemove);
            Directory.EnumerateFiles(path).Count().ShouldBe(3);
        }
        var expectedScans = execute ? 2 : 1;
        // Linux rechecks each of the three files and the directory at unlink.
        if (execute && OperatingSystem.IsLinux())
            expectedScans += 4;
        s.Holders.Calls.ShouldBe(expectedScans);
    }

    [Test]
    public async Task C2269_unregistered_task_scratch_is_held(CancellationToken ct)
    {
        using var scratch = new Scratch();
        var age = TimeSpan.FromHours(49);
        const string master = "antiphon-1f38be41-master", stage = "antiphon-36404b5a-s1-MMedzmA0";
        var a = scratch.Entry(master, age, 1, 7);
        var b = scratch.Entry(stage, age, 1, 11);
        var enabled = RunnerTempSweep.RegisteredFamilies.ToDictionary(f => f.Id, _ => true);
        foreach (var (entries, gib) in new[] { (128, 12L), (200, 20L) })
        {
            var response = await scratch.Sweep().SweepAsync(
                Request(execute: false, maxEntries: entries, maxBytes: gib << 30, families: enabled), ct);
            response.Complete.ShouldBeTrue();
            response.Candidates.Count.ShouldBe(2);
            KeptIntact(response, master, "unregistered_task_scratch", a, 1);
            KeptIntact(response, stage, "unregistered_task_scratch", b, 1);
            Single(response, master).Bytes.ShouldBe(7);
            Single(response, stage).Bytes.ShouldBe(11);
            response.Unregistered.Count.ShouldBe(0);
            response.Removed.ShouldBe(0);
            response.RemovedBytes.ShouldBe(0);
        }
        foreach (var name in new[] { master, stage })
            RunnerTempSweep.RegisteredFamilies.Any(f => f.Container == null && f.Regex.IsMatch(name)).ShouldBeFalse();

        var limited = await scratch.Sweep(new TempSweepLimits { MaxReportedKept = 1 })
            .SweepAsync(Request(execute: false), ct);
        limited.Candidates.Count.ShouldBe(1);
        limited.Truncated.ShouldBeTrue();

        const string dotted = "antiphon-77ea6da9-master.zN4vha";
        scratch.Entry(dotted, age, 1, 5);
        scratch.Entry("unrelated/" + master, age, 1, 3);
        scratch.Entry(stage + "X", age, 1, 2);
        var mixed = await scratch.Sweep().SweepAsync(Request(execute: false), ct);
        Single(mixed, dotted).Family.ShouldBe(RunnerTempSweep.MasterClone);
        Single(mixed, dotted).Reason.ShouldBe("owner_not_terminal");
        mixed.Candidates.Count.ShouldBe(3);
        mixed.Unregistered.Sum(row => row.Count).ShouldBe(2);
        mixed.Unregistered.Sum(row => row.Bytes).ShouldBe(5);

        using var small = new Scratch();
        small.Entry(master, age, 1, 7);
        small.Entry(stage + "/one/two", age, files: 0);
        var partial = await small.Sweep(new TempSweepLimits { UnregisteredWalkEntries = 4 })
            .SweepAsync(Request(execute: false), ct);
        Single(partial, master).Bytes.ShouldBe(7);
        Single(partial, master).Reason.ShouldBe("unregistered_task_scratch");
        Single(partial, stage).Reason.ShouldBe("scratch_measurement_incomplete");
        Single(partial, stage).Bytes.ShouldBe(0);

        foreach (var miss in new[] { "x" + master, "nested/" + master, master + "\n", master.ToUpperInvariant(),
            master.Replace('f', 'F'), stage[..^1], stage + "X", stage[..^1] + "é", stage + "\n" })
            RunnerTempSweep.TaskScratch.IsMatch(miss).ShouldBeFalse(miss);

        var target = small.Entry("sentinel", age, 1, 13);
        var link = FileAttributes.Directory | FileAttributes.ReparsePoint;
        RunnerTempSweep.Descend(link).ShouldBeFalse();
        int budget = 10;
        RunnerTempSweep.MeasureUnregistered(target, ref budget, p => p == target ? link : File.GetAttributes(p))
            .ShouldBe((0L, true));
        RunnerTempSweep.MeasureUnregistered(target, ref budget).ShouldBe((13L, true));
        RunnerTempSweep.MeasureUnregistered(target + "/missing", ref budget).ShouldBe((0L, false));

        if (OperatingSystem.IsLinux())
        {
            using var native = new Scratch();
            var tree = native.Entry(master, age, 1, 7);
            var late = native.Entry(master + "/nested", age, 1, 11) + "/f0.bin";
            var runner = RunnerTempSweep.CreateDefault(native.Root + "/retiring", native.Tmp);
            var before = await runner.SweepAsync(Request(execute: false), ct);
            Single(before, master).Bytes.ShouldBe(18);
            budget = 5;
            RunnerTempSweep.MeasureUnregistered("/dev/null", ref budget).ShouldBe((0L, true));
            // The parent file is counted before descending. Lose only the nested file's
            // native type, after its managed attributes succeeded.
            var measured = RunnerTempSweep.MeasureUnregistered(tree, ref budget, path =>
            {
                var attributes = File.GetAttributes(path);
                if (path == late)
                    File.Move(path, native.Root + "/moved");
                return attributes;
            });
            TempSweepNative.LstatKind(late).ShouldBe(-1);
            budget.ShouldBe(0);
            measured.ShouldBe((7L, false));
        }
    }

    [Test]
    public async Task Unregistered_name_is_reported_and_kept(CancellationToken ct)
    {
        // V-41 (G-85). An old name of no registered family is never a candidate; its bytes are reported.
        using var s = new Scratch();
        var name = "g104-" + Hex32();
        var path = s.Entry(name, TimeSpan.FromHours(200), files: 2, size: 100);
        var control = s.Entry("c1514-" + Hex32(), TimeSpan.FromHours(49));
        var response = await s.Sweep().SweepAsync(Request(), ct);
        response.Candidates.ShouldNotContain(c => c.Name == name);
        var row = response.Unregistered.ShouldHaveSingleItem();
        row.Prefix.ShouldBe("g104-<hex>");
        row.Count.ShouldBe(1);
        row.Bytes.ShouldBe(200);
        row.BytesComplete.ShouldBeTrue();
        Directory.EnumerateFiles(path).Count().ShouldBe(2);
        Directory.Exists(control).ShouldBeFalse("the registered control beside it is swept");
    }

    [Test]
    public async Task Unregistered_random_and_process_names_aggregate_by_prefix(CancellationToken ct)
    {
        // CARD-1896 V-1, CARD-1981. Six-character names match dotnet-sdk-empty. That family
        // stays off unless flagged, so they are kept as family_disabled and never walked.
        // Short process IDs stay one unregistered prefix row.
        using var s = new Scratch();
        string[] names = ["B0txQx", "ZNWW6w", "clr-debug-pipe-123-456-in", "clr-debug-pipe-789-321-in"];
        foreach (var name in names)
            s.Entry(name, TimeSpan.FromHours(200), files: 1, size: 7);

        var response = await s.Sweep().SweepAsync(Request(), ct);

        response.Candidates.Count.ShouldBe(2);
        foreach (var name in new[] { "B0txQx", "ZNWW6w" })
        {
            var row = response.Candidates.Single(c => c.Name == name);
            row.Verdict.ShouldBe(TempSweepCodes.Kept);
            row.Reason.ShouldBe(TempSweepCodes.FamilyDisabled);
            row.Family.ShouldBe(RunnerTempSweep.DotnetSdkEmpty);
        }
        response.Unregistered.Count.ShouldBe(1);
        var pipes = response.Unregistered.Single();
        pipes.Prefix.ShouldBe("clr-debug-pipe-<n>-<n>-in");
        pipes.Count.ShouldBe(2);
        pipes.Bytes.ShouldBe(14);
        pipes.BytesComplete.ShouldBeTrue();
        foreach (var name in names)
            File.ReadAllBytes(s.Tmp + "/" + name + "/f0.bin").Length.ShouldBe(7);
        s.Holders.Calls.ShouldBe(0, "family_disabled returns before the holder scan");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Entry_limit_admits_one_largest_entry_per_family_before_second_turn(bool execute, CancellationToken ct)
    {
        // CARD-1896 V-2. Two older tiny entries must not starve either large family;
        // neither may the largest family take its second turn before all families get one.
        using var s = new Scratch();
        var tinyOld = "rcspeed-" + Hex32();
        var tinyLarge = "rcspeed-" + Hex32();
        var largest = "c1514-" + Hex32();
        var secondInFamily = "c1514-" + Hex32();
        var otherFamily = "c487-probe-" + Hex32();
        s.Entry(tinyOld, TimeSpan.FromHours(200), files: 1, size: 1);
        s.Entry(tinyLarge, TimeSpan.FromHours(190), files: 1, size: 2);
        s.Entry(largest, TimeSpan.FromHours(100), files: 1, size: 1000);
        s.Entry(secondInFamily, TimeSpan.FromHours(90), files: 1, size: 900);
        s.Entry(otherFamily, TimeSpan.FromHours(80), files: 1, size: 800);

        var response = await s.Sweep().SweepAsync(Request(execute, maxEntries: 3), ct);

        var verdict = execute ? TempSweepCodes.Removed : TempSweepCodes.WouldRemove;
        response.Candidates.Where(c => c.Verdict == verdict).Select(c => c.Name)
            .ShouldBe(new[] { largest, otherFamily, tinyLarge });
        response.Removed.ShouldBe(3);
        response.RemovedBytes.ShouldBe(1802);
        foreach (var name in new[] { largest, otherFamily, tinyLarge })
            Directory.Exists(s.Tmp + "/" + name).ShouldBe(!execute);
        foreach (var name in new[] { tinyOld, secondInFamily })
            KeptIntact(response, name, TempSweepCodes.TickBound, s.Tmp + "/" + name, files: 1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Entry_over_remaining_byte_budget_does_not_starve_a_fitting_family(bool execute, CancellationToken ct)
    {
        // CARD-1896 V-3. A candidate too large for this tick remains intact; a later
        // family that fits must still receive its turn within the same byte bound.
        using var s = new Scratch();
        var oversized = "c487-probe-" + Hex32();
        var fitting = "c1514-" + Hex32();
        var largePath = s.Entry(oversized, TimeSpan.FromHours(200), files: 1, size: 200);
        var smallPath = s.Entry(fitting, TimeSpan.FromHours(100), files: 1, size: 80);

        var response = await s.Sweep().SweepAsync(Request(execute, maxBytes: 100), ct);

        KeptIntact(response, oversized, TempSweepCodes.TickBound, largePath, files: 1);
        Single(response, fitting).Verdict.ShouldBe(execute ? TempSweepCodes.Removed : TempSweepCodes.WouldRemove);
        response.Removed.ShouldBe(1);
        response.RemovedBytes.ShouldBe(80);
        Directory.Exists(smallPath).ShouldBe(!execute);
    }

    [Test]
    [Arguments("new-top-file")]
    [Arguments("new-nested-file")]
    public async Task Newest_file_write_decides_age(string shape, CancellationToken ct)
    {
        // V-42 (G-86, G-87). The directory mtime is 49 h old; one file is 1 h old.
        using var s = new Scratch();
        var name = "c502-exit-cap-" + Hex32();
        var path = s.Tmp + "/" + name;
        Directory.CreateDirectory(path + "/a/b");
        File.WriteAllText(path + "/top.txt", "x");
        File.WriteAllText(path + "/a/b/c.txt", "x");
        s.Age(path, TimeSpan.FromHours(49));
        File.SetLastWriteTimeUtc(shape == "new-top-file" ? path + "/top.txt" : path + "/a/b/c.txt", Now.UtcDateTime.AddHours(-1));
        Directory.GetLastWriteTimeUtc(path).ShouldBe(Now.UtcDateTime.AddHours(-49));
        var response = await s.Sweep().SweepAsync(Request(), ct);
        KeptIntact(response, name, TempSweepCodes.TooYoung, path, files: 2);
        Single(response, name).NewestWriteUtc.ShouldBe(Now.UtcDateTime.AddHours(-1));
    }

    [Test]
    [Arguments("holder")]
    [Arguments("scan-unknown")]
    public async Task Holder_keeps_the_entry(string shape, CancellationToken ct)
    {
        // V-43 (G-88, G-89).
        using var s = new Scratch();
        var name = "antiphon-bridge-queue-" + Hex32();
        var path = s.Entry(name, TimeSpan.FromHours(72));
        s.Holders.Next = shape == "holder"
            ? _ => new HolderScan(true, [new WorkspaceSlotHolder(4242, "/usr/bin/sleep", "cwd")])
            : _ => new HolderScan(false, []);
        var response = await s.Sweep().SweepAsync(Request(), ct);
        KeptIntact(response, name, shape == "holder" ? TempSweepCodes.LiveProcess : TempSweepCodes.HolderScanUnknown, path);
        if (shape == "holder")
            Single(response, name).Holders.ShouldNotBeNull().ShouldHaveSingleItem().Pid.ShouldBe(4242);
    }

    [Test]
    [Arguments("antiphon-pty-hosts")]
    [Arguments("antiphon-pty-<hex>")]
    [Arguments("CoreFxPipe_x")]
    [Arguments("dotnet-diagnostic-1-2-socket")]
    [Arguments(".X11-unix")]
    [Arguments("systemd-private-x")]
    [Arguments("node-compile-cache")]
    [Arguments(".codex")]
    public async Task Denied_names_are_kept_under_a_broad_family(string name, CancellationToken ct)
    {
        // V-44 (G-90..G-97). No shipped family matches a denied name (M-14), so a broad family is injected.
        using var s = new Scratch();
        name = name.Replace("<hex>", Hex32(), StringComparison.Ordinal);
        var path = s.Entry(name, TimeSpan.FromHours(500));
        var control = "control-" + Hex32();
        var controlPath = s.Entry(control, TimeSpan.FromHours(500));
        var response = await s.Sweep(families: [new TempFamily("broad", "^.*$", null, null, "x")]).SweepAsync(Request(), ct);
        KeptIntact(response, name, TempSweepCodes.Denied, path);
        Single(response, control).Verdict.ShouldBe(TempSweepCodes.Removed, "the broad family itself is live");
        Directory.Exists(controlPath).ShouldBeFalse();
    }

    [Test]
    public async Task Foreign_owned_descendant_keeps_the_entry(CancellationToken ct)
    {
        // V-45 (G-98).
        using var s = new Scratch();
        var name = "antiphon-land-verify-" + Hex32();
        var path = s.Entry(name, TimeSpan.FromHours(49));
        Directory.CreateDirectory(path + "/deep");
        File.WriteAllText(path + "/deep/theirs.txt", "x");
        s.Age(path, TimeSpan.FromHours(49));
        s.Owner = p => p.EndsWith("/deep/theirs.txt", StringComparison.Ordinal) ? Uid + 1 : Uid;
        var response = await s.Sweep().SweepAsync(Request(), ct);
        KeptIntact(response, name, TempSweepCodes.ForeignOwner, path, files: 4);
    }

    [Test]
    [Arguments("entry")]
    [Arguments("descendant")]
    public async Task Undeterminable_owner_keeps_the_entry(string where, CancellationToken ct)
    {
        // Fail closed: an owner the platform cannot read (null, as off Linux) never counts as the runner's.
        using var s = new Scratch();
        var name = "antiphon-land-verify-" + Hex32();
        var path = s.Entry(name, TimeSpan.FromHours(49));
        Directory.CreateDirectory(path + "/deep");
        File.WriteAllText(path + "/deep/unknown.txt", "x");
        s.Age(path, TimeSpan.FromHours(49));
        s.Owner = where == "entry"
            ? p => p == path.Replace('\\', '/') ? null : Uid
            : p => p.EndsWith("/deep/unknown.txt", StringComparison.Ordinal) ? null : Uid;
        var response = await s.Sweep().SweepAsync(Request(), ct);
        KeptIntact(response, name, TempSweepCodes.OwnerUnknown, path, files: 4);
    }

    [Test]
    [Arguments("entries")]
    [Arguments("bytes")]
    public async Task Per_tick_bounds(string bound, CancellationToken ct)
    {
        // V-46 (G-101, G-102). Oldest first; the rest are kept as tick_bound.
        using var s = new Scratch();
        var count = bound == "entries" ? 5 : 3;
        var paths = Enumerable.Range(0, count)
            .Select(i => s.Entry("c1514-" + Hex32(), TimeSpan.FromHours(100 - i)))
            .ToList();
        var limits = bound == "entries" ? new TempSweepLimits(MaxEntries: 2) : new TempSweepLimits(MaxBytes: 3 * 64 * 3 / 2);
        var response = await s.Sweep(limits).SweepAsync(Request(), ct);
        var expected = bound == "entries" ? 2 : 1;
        response.Removed.ShouldBe(expected);
        for (var i = 0; i < count; i++)
            Directory.Exists(paths[i]).ShouldBe(i >= expected, paths[i]);
        response.Candidates.Count(c => c.Reason == TempSweepCodes.TickBound).ShouldBe(count - expected);
    }

    [Test]
    public async Task Inventory_limit_keeps_the_entry(CancellationToken ct)
    {
        // V-46b (G-103).
        using var s = new Scratch();
        var name = "c487-probe-" + Hex32();
        var path = s.Entry(name, TimeSpan.FromHours(49), files: 11);
        var response = await s.Sweep(new TempSweepLimits(InventoryEntries: 10)).SweepAsync(Request(), ct);
        KeptIntact(response, name, TempSweepCodes.InventoryLimit, path, files: 11);
    }

    [Test]
    [Arguments("flag-off")]
    [Arguments("mirror-present")]
    [Arguments("retiring-present")]
    [Arguments("eligible")]
    public async Task Claude_scratch_needs_flag_and_no_mirror(string shape, CancellationToken ct)
    {
        // V-47 (G-104..G-106). Depth 2 under claude-1654; the container itself always stays.
        using var s = new Scratch();
        var name = "claude-1654/-work-worktrees-task-a1677001";
        var path = s.Entry(name, TimeSpan.FromHours(49));
        s.Age(s.Tmp + "/claude-1654", TimeSpan.FromHours(49));
        var work = s.Root.Replace('\\', '/');
        if (shape == "mirror-present")
            s.Present.Add(work + "/worktrees/task-a1677001");
        if (shape == "retiring-present")
            s.Present.Add(work + "/worktrees-retiring/task-a1677001.*");
        var flags = new Dictionary<string, bool> { [RunnerTempSweep.ClaudeScratch] = shape != "flag-off" };
        var response = await s.Sweep().SweepAsync(Request(families: flags), ct);
        switch (shape)
        {
            case "flag-off":
                KeptIntact(response, name, TempSweepCodes.FamilyDisabled, path);
                break;
            case "mirror-present":
            case "retiring-present":
                KeptIntact(response, name, TempSweepCodes.MirrorPresent, path);
                break;
            default:
                Single(response, name).Verdict.ShouldBe(TempSweepCodes.Removed, Single(response, name).Detail);
                Directory.Exists(path).ShouldBeFalse();
                s.Probed.ShouldBe([work + "/worktrees/task-a1677001", work + "/worktrees-retiring/task-a1677001.*"]);
                break;
        }
        Directory.Exists(s.Tmp + "/claude-1654").ShouldBeTrue();
        response.Candidates.ShouldNotContain(c => c.Name == "claude-1654");
    }

    [Test]
    public async Task Only_top_level_entries_are_considered(CancellationToken ct)
    {
        // V-47b (G-107).
        using var s = new Scratch();
        var nested = "x-unregistered/c487-probe-" + Hex32();
        var path = s.Entry(nested, TimeSpan.FromHours(49));
        s.Age(s.Tmp + "/x-unregistered", TimeSpan.FromHours(49));
        var response = await s.Sweep().SweepAsync(Request(), ct);
        response.Candidates.ShouldBeEmpty();
        response.Unregistered.ShouldHaveSingleItem().Prefix.ShouldBe("x-unregistered");
        Directory.EnumerateFiles(path).Count().ShouldBe(3);
    }
}
