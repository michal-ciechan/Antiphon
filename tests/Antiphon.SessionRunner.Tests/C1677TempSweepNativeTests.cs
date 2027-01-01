using System.Diagnostics;
using System.Net.Sockets;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using static Antiphon.SessionRunner.Tests.C1677TempSweepTests;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-1677 S2 CP-8 (linux-native). A real symlinked temp entry is refused and its target kept, an inner
/// symlink is unlinked without following it, and a real child whose cwd is in an old family entry keeps it
/// through the real fail-closed /proc scan (V-49, V-49b, V-50). Review 12ba9a25 D-1: a family name carrying a line
/// break or any control character is unregistered and kept. Review 12ba9a25 D-2/A-2: the production statx owner seam,
/// and a tree changed between the delete inventory and the delete is refused.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(10_000)]
public sealed class C1677TempSweepNativeTests
{
    [Test]
    [Arguments(TempSweepModes.DryRun, true)]
    [Arguments(TempSweepModes.Execute, true)]
    [Arguments(TempSweepModes.Execute, false)]
    [NativeLinuxOnly("CARD-2914 exercises the Linux evidence sweep with a real Unix socket and an aliased directory")]
    public async Task Diagnostic_sockets_stay_reachable_through_the_shared_directory(
        string mode, bool evidence, CancellationToken ct)
    {
        var root = ShortSocketRoot.Create("c2914");
        try
        {
            var temp = Directory.CreateDirectory(Path.Combine(root, "tmp")).FullName;
            var alias = Directory.CreateSymbolicLink(Path.Combine(root, "other"), temp).FullName;
            // The listener's PID need not be visible in the sweeping container.
            var name = $"dotnet-diagnostic-{int.MaxValue}-1-socket";
            var path = Path.Combine(temp, name);
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(Path.Combine(alias, name)));
            listener.Listen(1);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-49));

            async Task ConnectThroughSweepPathAsync()
            {
                using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await client.ConnectAsync(new UnixDomainSocketEndPoint(path), ct);
                using var peer = await listener.AcceptAsync(ct);
                (await client.SendAsync(new byte[] { 42 }, SocketFlags.None, ct)).ShouldBe(1);
                var received = new byte[1];
                (await peer.ReceiveAsync(received, SocketFlags.None, ct)).ShouldBe(1);
                received[0].ShouldBe((byte)42);
            }

            await ConnectThroughSweepPathAsync();
            var sweep = RunnerTempSweep.CreateDefault(Path.Combine(root, "retiring"), temp);
            var request = new PhoneHomeTempSweepRequest(mode, Guid.NewGuid(), 24, 128, 12L << 30,
                Evidence: evidence ? new([], 168, []) : null);
            var response = await sweep.SweepAsync(request, ct);

            response.Complete.ShouldBeTrue(response.Detail);
            Path.Exists(path).ShouldBeTrue("a missing local PID cannot rule out a listener on a shared mount");
            await ConnectThroughSweepPathAsync();
            response.Candidates.ShouldBeEmpty();
            response.Unregistered.ShouldBeEmpty();
            response.Removed.ShouldBe(0);
        }
        finally { ShortSocketRoot.Delete(root); }
    }

    [Test]
    [NativeLinuxOnly("CARD-1677 Linux-only by construction: a real symlinked /tmp entry")]
    public async Task Symlinked_entry_is_refused_and_its_target_kept(CancellationToken ct)
    {
        // V-49 (G-99).
        using var s = new Scratch();
        var target = s.Root + "/outside";
        Directory.CreateDirectory(target);
        File.WriteAllText(target + "/keep.txt", "keep");
        s.Age(target, TimeSpan.FromHours(100));
        var name = "c487-probe-" + Hex32();
        Directory.CreateSymbolicLink(s.Tmp + "/" + name, target);
        var response = await s.Sweep().SweepAsync(Request(), ct);
        var candidate = Single(response, name);
        candidate.Verdict.ShouldBe(TempSweepCodes.Kept);
        candidate.Reason.ShouldBe(TempSweepCodes.Symlink);
        new DirectoryInfo(s.Tmp + "/" + name).LinkTarget.ShouldBe(target);
        File.ReadAllText(target + "/keep.txt").ShouldBe("keep");
    }

    [Test]
    [NativeLinuxOnly("CARD-1677 Linux-only by construction: a real symlink inside a swept /tmp entry")]
    public async Task Inner_symlink_is_not_followed(CancellationToken ct)
    {
        // V-49b (G-100). The entry goes; the link is unlinked itself and the outside file stays.
        using var s = new Scratch();
        var outside = s.Root + "/outside";
        Directory.CreateDirectory(outside);
        File.WriteAllText(outside + "/keep.txt", "keep");
        s.Age(outside, TimeSpan.FromHours(100));
        var name = "c1514-" + Hex32();
        var path = s.Entry(name, TimeSpan.FromHours(49));
        Directory.CreateSymbolicLink(path + "/link", outside);
        s.Age(path, TimeSpan.FromHours(49));
        var response = await s.Sweep().SweepAsync(Request(), ct);
        var candidate = Single(response, name);
        candidate.Verdict.ShouldBe(TempSweepCodes.Removed, candidate.Reason + " " + candidate.Detail);
        Directory.Exists(path).ShouldBeFalse();
        File.ReadAllText(outside + "/keep.txt").ShouldBe("keep");
    }

    [Test]
    [NativeLinuxOnly("CARD-1677 Linux-only by construction: a real /proc cwd holder of a /tmp entry")]
    public async Task Real_cwd_holder_keeps_the_entry(CancellationToken ct)
    {
        // V-50 (G-88, real probe).
        using var s = new Scratch();
        var name = "antiphon-c514-pty-" + Hex32();
        var path = s.Entry(name, TimeSpan.FromHours(49));
        var psi = new ProcessStartInfo { FileName = "sleep", WorkingDirectory = path, UseShellExecute = false };
        psi.ArgumentList.Add("30");
        using var child = Process.Start(psi)!;
        try
        {
            var probe = new ProcWorkspaceSlotProcessProbe();
            for (var i = 0; i < 100 && probe.Scan(path).Holders.Count == 0; i++)
                await Task.Delay(50, ct);
            var response = await s.Sweep(holders: probe).SweepAsync(Request(), ct);
            KeptIntact(response, name, TempSweepCodes.LiveProcess, path);
            Single(response, name).Holders.ShouldNotBeNull().ShouldContain(h => h.Pid == child.Id && h.Kind == "cwd");
        }
        finally
        {
            try { child.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            child.WaitForExit(10_000);
        }
    }

    [Test]
    [NativeLinuxOnly("CARD-1677 Linux-only by construction: real /tmp entries whose names carry a line break")]
    public async Task Family_name_with_a_line_break_is_unregistered_and_kept(CancellationToken ct)
    {
        // Review 12ba9a25 D-1. Every registered sample with a trailing \n, \r or \r\n, or a leading \n, as an old,
        // owned, unheld entry (claude-scratch switched on, its mirror absent): none is a candidate, every one is
        // reported unregistered with its line break escaped, and every byte stays. An exact name beside them goes.
        using var s = new Scratch();
        var variants = new List<string>();
        foreach (var family in RunnerTempSweep.RegisteredFamilies)
            foreach (var name in new[] { family.Sample + "\n", family.Sample + "\r", family.Sample + "\r\n", "\n" + family.Sample })
            {
                s.Entry(name, TimeSpan.FromHours(49));
                variants.Add(name);
            }
        s.Age(s.Tmp + "/" + RunnerTempSweep.ClaudeContainer, TimeSpan.FromHours(49));
        s.Age(s.Tmp + "/\n" + RunnerTempSweep.ClaudeContainer, TimeSpan.FromHours(49));
        var control = "c1514-" + Hex32();
        var controlPath = s.Entry(control, TimeSpan.FromHours(49));
        var flags = new Dictionary<string, bool> { [RunnerTempSweep.ClaudeScratch] = true };

        var response = await s.Sweep().SweepAsync(Request(families: flags), ct);

        Single(response, control).Verdict.ShouldBe(TempSweepCodes.Removed, "control: the sweep is live");
        Directory.Exists(controlPath).ShouldBeFalse();
        response.Candidates.ShouldNotContain(c => c.Name.Any(char.IsControl));
        response.Removed.ShouldBe(1);
        foreach (var name in variants)
        {
            var label = name.Replace("\r", "\\r").Replace("\n", "\\n");
            Directory.Exists(s.Tmp + "/" + name).ShouldBeTrue(label);
            Directory.EnumerateFiles(s.Tmp + "/" + name).Count().ShouldBe(3, label);
        }
        response.Unregistered.Sum(u => u.Count).ShouldBe(variants.Count);
        response.Unregistered.ShouldAllBe(u => !u.Prefix.Any(char.IsControl));
        response.Unregistered.ShouldContain(u => u.Prefix == @"c1514-<hex>\x0a");
        response.Unregistered.ShouldContain(u => u.Prefix == RunnerTempSweep.ClaudeContainer + @"/-work-worktrees-task-<hex>\x0a");
        s.Probed.ShouldBeEmpty("no mirror is probed for a name that is not a registered family");
    }

    [Test]
    [NativeLinuxOnly("CARD-1677 Linux-only by construction: real /tmp entries whose names carry control characters")]
    public async Task Control_character_name_is_refused_before_any_family_match(CancellationToken ct)
    {
        // Review 12ba9a25 D-1 (defence in depth). A family that would match anything, line breaks included, still never
        // sees a name carrying a control character: it is unregistered and kept. A plain name beside them goes.
        using var s = new Scratch();
        string[] names = ["ctl-a\nb", "ctl-tab\t", "ctl-\u0001", "ctl-\u007f", "ctl-end\n"];
        foreach (var name in names)
            s.Entry(name, TimeSpan.FromHours(500));
        var controlPath = s.Entry("ctl-plain", TimeSpan.FromHours(500));
        var broad = new TempFamily("broad", @"^[\s\S]+\z", null, null, "x");

        var response = await s.Sweep(families: [broad]).SweepAsync(Request(), ct);

        Single(response, "ctl-plain").Verdict.ShouldBe(TempSweepCodes.Removed, "control: the broad family is live");
        Directory.Exists(controlPath).ShouldBeFalse();
        response.Candidates.ShouldHaveSingleItem();
        foreach (var name in names)
            Directory.EnumerateFiles(s.Tmp + "/" + name).Count().ShouldBe(3, name.Replace("\n", "\\n"));
        response.Unregistered.Sum(u => u.Count).ShouldBe(names.Length);
        response.Unregistered.ShouldAllBe(u => !u.Prefix.Any(char.IsControl));
    }
    [Test]
    [NativeLinuxOnly("CARD-1677 Linux-only by construction: the real statx owner seam of the production temp sweep")]
    public async Task Production_owner_seam_reads_each_entrys_own_uid(CancellationToken ct)
    {
        // Review 12ba9a25 D-2(b). The real statx owner lookup and effective uid that RunnerTempSweep.CreateDefault
        // composes, bound to the test root (never /tmp). The effective uid equals /proc/self/status; a file this test
        // made reads that uid; the root-owned / and /proc read 0 (a foreign-owned entry cannot be made without root, so
        // root-owned paths are only read); a link to / reads its own uid, not its target's. The production composition
        // then reports an old owned entry holding that link would_remove (DryRun): a wrong statx offset or a followed
        // link would refuse it as foreign_owner or owner_unknown. Both factories compose the real /proc holder probe
        // (asserted by type); the sweeps here use a scripted empty holder scan, because one probe run walks every
        // thread and descriptor on the host (about 0.7 s on loaded server2), so 14 runs alone outlived the 10 s limit.
        using var s = new Scratch();
        var euid = TempSweepNative.EffectiveUid();
        euid.ShouldBe(ProcStatusEffectiveUid());
        euid.ShouldNotBe(0, "this witness needs a non-root runner: root owns / and /proc too");
        var name = "c502-exit-cap-" + Hex32();
        var path = s.Entry(name, TimeSpan.FromHours(49));
        foreach (var file in Directory.EnumerateFiles(path))
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddHours(-100));
        Directory.CreateSymbolicLink(path + "/root-link", "/");

        TempSweepNative.LstatUid(path + "/f0.bin").ShouldBe(euid);
        TempSweepNative.LstatUid(path).ShouldBe(euid);
        TempSweepNative.LstatUid("/").ShouldBe(0);
        TempSweepNative.LstatUid("/proc").ShouldBe(0);
        TempSweepNative.LstatUid(path + "/root-link").ShouldBe(euid, "lstat: the link itself, never its target");
        TempSweepNative.LstatUid(path + "/absent").ShouldBeNull();
        TempSweepNative.LstatKind(path + "/f0.bin").ShouldBe(0x8000);
        TempSweepNative.LstatKind(path).ShouldBe(0x4000);
        TempSweepNative.LstatKind(path + "/root-link").ShouldBe(0xA000);

        RunnerTempSweep.CreateDefault(s.Root + "/retiring", s.Tmp).Holders.ShouldBeOfType<ProcWorkspaceSlotProcessProbe>();
        var sweep = RunnerTempSweep.CreateDefault(s.Root + "/retiring", s.Tmp, holders: s.Holders);
        sweep.TempRoot.ShouldBe(s.Tmp);
        var response = await sweep.SweepAsync(Request(execute: false), ct);
        var candidate = Single(response, name);
        candidate.Verdict.ShouldBe(TempSweepCodes.WouldRemove, candidate.Reason + " " + candidate.Detail);
        s.Holders.Calls.ShouldBeGreaterThan(0, "the composed sweep consults its holder scan");
        Directory.EnumerateFiles(path).Count().ShouldBe(3);

        // CARD-1896 V-5: the real production factory must use the configured log root,
        // and a tracked session remains protected even when no process holds its log.
        using var git = C1677RetentionScratch.Create();
        var settings = new SessionRunnerSettings { SessionLogPath = s.Root + "/session-logs" };
        Directory.CreateDirectory(settings.SessionLogPath);
        await using var runtime = new SessionRunnerRuntime(Options.Create(settings), NullLogger<SessionRunnerRuntime>.Instance);
        var active = Guid.NewGuid();
        var old = Guid.NewGuid();
        var tracked = new SessionRunnerRuntime.RunnerSession(active, settings, new SessionRunnerEventHub(), NullLogger.Instance);
        tracked.MarkLaunchFinishedForTests();
        runtime.AdoptSessionForTests(tracked);
        runtime.List().ShouldContain(session => session.SessionId == active);
        foreach (var id in new[] { active, old })
        {
            var log = Path.Combine(settings.SessionLogPath, id.ToString("N") + ".ansi.log");
            File.WriteAllText(log, "ansi");
            File.SetLastWriteTimeUtc(log, DateTime.UtcNow.AddDays(-10));
        }
        RunnerTempSweep.CreateForRunner(git.Retiring, s.Tmp, settings, runtime, git.Service()).Holders
            .ShouldBeOfType<ProcWorkspaceSlotProcessProbe>();
        var composed = RunnerTempSweep.CreateForRunner(git.Retiring, s.Tmp, settings, runtime, git.Service(), holders: s.Holders);
        var logs = await composed.SweepAsync(C1896TempSweepPolicyTests.Enabled("session-ansi"), ct);
        Single(logs, active.ToString("N") + ".ansi.log").Reason.ShouldBe(TempSweepCodes.LiveProcess);
        Single(logs, old.ToString("N") + ".ansi.log").Verdict.ShouldBe(TempSweepCodes.Removed);
        File.ReadAllText(Path.Combine(settings.SessionLogPath, active.ToString("N") + ".ansi.log")).ShouldBe("ansi");
        File.Exists(Path.Combine(settings.SessionLogPath, old.ToString("N") + ".ansi.log")).ShouldBeFalse();

        // A launch can own the identity before it enters the session census.
        // Holding its real gate must keep the log even without a tracked session or fd.
        var launching = Guid.NewGuid();
        var launchingLog = Path.Combine(settings.SessionLogPath, launching.ToString("N") + ".ansi.log");
        File.WriteAllText(launchingLog, "launch");
        File.SetLastWriteTimeUtc(launchingLog, DateTime.UtcNow.AddDays(-10));
        var launchGate = runtime.LaunchGateForTest(launching);
        await launchGate.WaitAsync(ct);
        string? launchRefusal;
        try
        {
            launchGate.CurrentCount.ShouldBe(0);
            runtime.List().ShouldNotContain(session => session.SessionId == launching);
            var launchSweep = await composed.SweepAsync(C1896TempSweepPolicyTests.Enabled("session-ansi"), ct);
            launchRefusal = Single(launchSweep, launching.ToString("N") + ".ansi.log").Reason;
        }
        finally { launchGate.Release(); }

        // CARD-1896 V-4: explicit owner registration, then a real clean published clone.
        // The owner must be gone; dirty and unpublished work survive even after that.
        const string scratchName = "antiphon-review-1234abcd";
        var scratch = s.Tmp + "/" + scratchName;
        Directory.CreateDirectory(scratch);
        var owner = git.Worktrees + "/task-1234abcd";
        Directory.CreateDirectory(owner);
        File.WriteAllText(scratch + "/.antiphon-scratch-owner", owner);
        C1677RetentionScratch.Git(git.Root, "clone", git.OriginGit, scratch + "/master");
        s.Age(scratch, TimeSpan.FromDays(30));
        var clones = C1896TempSweepPolicyTests.Enabled("review-clone");
        Single(await composed.SweepAsync(clones, ct), scratchName).Reason.ShouldBe(TempSweepCodes.MirrorPresent);
        Directory.Delete(owner);
        File.WriteAllText(scratch + "/master/unpublished.txt", "keep");
        s.Age(scratch, TimeSpan.FromDays(30));
        Single(await composed.SweepAsync(clones, ct), scratchName).Reason.ShouldBe("scratch_dirty");
        File.ReadAllText(scratch + "/master/unpublished.txt").ShouldBe("keep");
        C1677RetentionScratch.Git(scratch + "/master", "-c", "user.name=fixture", "-c", "user.email=fixture@example.invalid",
            "add", "unpublished.txt");
        C1677RetentionScratch.Git(scratch + "/master", "-c", "user.name=fixture", "-c", "user.email=fixture@example.invalid",
            "commit", "-m", "unpublished");
        s.Age(scratch, TimeSpan.FromDays(30));
        Single(await composed.SweepAsync(clones, ct), scratchName).Reason.ShouldBe("scratch_unpublished");
        Directory.Exists(scratch).ShouldBeTrue();
        C1677RetentionScratch.Git(scratch + "/master", "push", "origin", "main");
        ScratchGit.UpdateIndex(scratch + "/master", "--assume-unchanged", "unpublished.txt");
        File.WriteAllText(scratch + "/master/unpublished.txt", "hidden edit");
        s.Age(scratch, TimeSpan.FromDays(30));
        var hiddenRefusal = Single(await composed.SweepAsync(clones with { Mode = TempSweepModes.DryRun }, ct), scratchName).Reason;
        File.ReadAllText(scratch + "/master/unpublished.txt").ShouldBe("hidden edit");
        ScratchGit.UpdateIndex(scratch + "/master", "--no-assume-unchanged", "unpublished.txt");
        C1677RetentionScratch.Git(scratch + "/master", "checkout", "--", "unpublished.txt");
        s.Age(scratch, TimeSpan.FromDays(30));
        Single(await composed.SweepAsync(clones with { Mode = TempSweepModes.DryRun }, ct), scratchName)
            .Verdict.ShouldBe(TempSweepCodes.WouldRemove);
        Directory.Exists(scratch).ShouldBeTrue();
        Single(await composed.SweepAsync(clones, ct), scratchName).Verdict.ShouldBe(TempSweepCodes.Removed);
        Directory.Exists(scratch).ShouldBeFalse();
        new[] { launchRefusal, hiddenRefusal }.ShouldBe(new[] { TempSweepCodes.LiveProcess, "scratch_index_hidden" });
        File.ReadAllText(launchingLog).ShouldBe("launch");
    }

    [Test]
    [NativeLinuxOnly("CARD-1677 Linux-only by construction: a real directory swapped for a symlink after the delete inventory")]
    public async Task Tree_changed_after_the_delete_inventory_is_refused(CancellationToken ct)
    {
        // Review 12ba9a25 A-2 (the surviving plain-recursive-delete mutant). Between the delete-time inventory and the
        // validated delete, an inner directory is swapped for a symlink to a directory outside the sweep root holding a
        // canary. The no-follow primitive re-inventories, sees the change and refuses: the entry is kept as
        // changed_since_inventory, the link is still there and the canary survives. A plain Directory.Delete(recursive)
        // removes the entry and reports removed.
        using var s = new Scratch();
        var outside = s.Root + "/outside";
        Directory.CreateDirectory(outside);
        File.WriteAllText(outside + "/canary.txt", "canary");
        var name = "c1514-" + Hex32();
        var path = s.Entry(name, TimeSpan.FromHours(49));
        Directory.CreateDirectory(path + "/inner");
        File.WriteAllText(path + "/inner/f.txt", "x");
        s.Age(path, TimeSpan.FromHours(49));
        var sweep = s.Sweep();
        var swaps = 0;
        sweep.AfterDeleteInventory = entry =>
        {
            swaps++;
            Directory.Delete(entry + "/inner", recursive: true);
            Directory.CreateSymbolicLink(entry + "/inner", outside);
        };

        var response = await sweep.SweepAsync(Request(), ct);

        swaps.ShouldBe(1, "the swap ran between the delete inventory and the delete");
        var candidate = Single(response, name);
        candidate.Verdict.ShouldBe(TempSweepCodes.Kept, candidate.Detail);
        candidate.Reason.ShouldBe(TempSweepCodes.ChangedSinceInventory, candidate.Detail);
        response.Removed.ShouldBe(0);
        Directory.Exists(path).ShouldBeTrue();
        new DirectoryInfo(path + "/inner").LinkTarget.ShouldBe(outside);
        File.ReadAllText(outside + "/canary.txt").ShouldBe("canary");
    }

    [Test]
    [NativeLinuxOnly("CARD-1981 the SDK temp leak was observed on Linux only")]
    public async Task C1981_dotnet_sdk_empty_accepts_only_the_exact_shape(CancellationToken ct)
    {
        // The exact empty mode-0700 uid-1654 directory is the only candidate. A file, a non-empty
        // directory, mode 0755, a foreign owner, age under 1 hour, a symlink, and an owner that
        // merely equals a non-1654 runner are kept. The family stays off unless its flag is set.
        const UnixFileMode Mode0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        const UnixFileMode Mode0755 = Mode0700 | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        using var s = new Scratch();
        var exact = Empty(s, "Ab12Cd", Mode0700, TimeSpan.FromHours(2));
        var filled = Empty(s, "Bb12Cd", Mode0700, TimeSpan.FromHours(2));
        File.WriteAllText(filled + "/keep.txt", "keep");
        s.Age(filled, TimeSpan.FromHours(2));
        var loose = Empty(s, "Cb12Cd", Mode0755, TimeSpan.FromHours(2));
        var foreign = Empty(s, "Db12Cd", Mode0700, TimeSpan.FromHours(2));
        var young = Empty(s, "Eb12Cd", Mode0700, TimeSpan.FromMinutes(30));
        var outside = s.Root + "/outside";
        Directory.CreateDirectory(outside);
        File.WriteAllText(outside + "/keep.txt", "keep");
        Directory.CreateSymbolicLink(s.Tmp + "/Fb12Cd", outside);
        var file = s.Tmp + "/Hb12Cd";
        File.WriteAllBytes(file, []);
        File.SetUnixFileMode(file, Mode0700);
        s.Age(file, TimeSpan.FromHours(2));
        s.Owner = path => path.EndsWith("/Db12Cd", StringComparison.Ordinal) ? 1000 : Uid;

        var enabled = new PhoneHomeTempSweepRequest(TempSweepModes.DryRun, Guid.NewGuid(), 1, 200, 21_474_836_480,
            new Dictionary<string, bool> { ["dotnet-sdk-empty"] = true });
        var dry = await s.Sweep().SweepAsync(enabled, ct);
        dry.Candidates.ShouldContain(c => c.Name == "Ab12Cd", "the exact empty 0700 uid-1654 directory is not a candidate");
        var accepted = Single(dry, "Ab12Cd");
        accepted.Verdict.ShouldBe(TempSweepCodes.WouldRemove, accepted.Reason + " " + accepted.Detail);
        accepted.Family.ShouldBe("dotnet-sdk-empty");
        Directory.Exists(exact).ShouldBeTrue();
        Kept(dry, "Bb12Cd", TempSweepCodes.UnprovenContent, "not-empty");
        Kept(dry, "Cb12Cd", TempSweepCodes.UnprovenContent, "mode");
        Kept(dry, "Db12Cd", TempSweepCodes.ForeignOwner, null);
        Kept(dry, "Eb12Cd", TempSweepCodes.TooYoung, null);
        Kept(dry, "Fb12Cd", TempSweepCodes.Symlink, null);
        Kept(dry, "Hb12Cd", TempSweepCodes.UnprovenContent, "not-a-directory");
        File.ReadAllText(outside + "/keep.txt").ShouldBe("keep");
        Directory.Exists(loose).ShouldBeTrue();
        Directory.Exists(foreign).ShouldBeTrue();
        Directory.Exists(young).ShouldBeTrue();
        File.Exists(file).ShouldBeTrue();

        var executed = await s.Sweep().SweepAsync(enabled with { Mode = TempSweepModes.Execute }, ct);
        Single(executed, "Ab12Cd").Verdict.ShouldBe(TempSweepCodes.Removed);
        Directory.Exists(exact).ShouldBeFalse();
        File.Exists(filled + "/keep.txt").ShouldBeTrue();

        var sameUid = Empty(s, "Gb12Cd", Mode0700, TimeSpan.FromHours(2));
        var runnerUid = new RunnerTempSweep(s.Tmp, RunnerTempSweep.RegisteredFamilies, new FakeHolderScan(), _ => 1000, 1000,
            s.Clock, new TempSweepLimits(), _ => false);
        var uid = await runnerUid.SweepAsync(enabled, ct);
        var uidCandidate = Single(uid, "Gb12Cd");
        uidCandidate.Verdict.ShouldBe(TempSweepCodes.Kept);
        uidCandidate.Reason.ShouldBe(TempSweepCodes.ForeignOwner);
        uidCandidate.Detail.ShouldBe("uid");
        Directory.Exists(sameUid).ShouldBeTrue();

        var omitted = Empty(s, "Ib12Cd", Mode0700, TimeSpan.FromHours(49));
        var defaults = await s.Sweep().SweepAsync(Request(), ct);
        var disabled = Single(defaults, "Ib12Cd");
        disabled.Verdict.ShouldBe(TempSweepCodes.Kept);
        disabled.Reason.ShouldBe(TempSweepCodes.FamilyDisabled);
        Directory.Exists(omitted).ShouldBeTrue();

        var family = RunnerTempSweep.RegisteredFamilies.Single(item => item.Id == "dotnet-sdk-empty");
        family.Pattern.ShouldBe("^[A-Za-z0-9]{6}\\z");
        family.DefaultEnabled.ShouldBeFalse();
        family.MinAgeHours.ShouldBe(1);
        family.Producer.ShouldBeNull();
        family.Sample.ShouldBe("Ab12Cd");
    }

    private static string Empty(Scratch scratch, string name, UnixFileMode mode, TimeSpan age)
    {
        var path = scratch.Tmp + "/" + name;
        Directory.CreateDirectory(path);
        File.SetUnixFileMode(path, mode);
        scratch.Age(path, age);
        return path;
    }

    private static void Kept(PhoneHomeTempSweepResponse response, string name, string reason, string? detail)
    {
        var candidate = Single(response, name);
        candidate.Verdict.ShouldBe(TempSweepCodes.Kept, candidate.Reason + " " + candidate.Detail);
        candidate.Reason.ShouldBe(reason, candidate.Detail);
        if (detail is not null)
            candidate.Detail.ShouldBe(detail);
    }

    private static int ProcStatusEffectiveUid()
    {
        var line = File.ReadLines("/proc/self/status").Single(l => l.StartsWith("Uid:", StringComparison.Ordinal));
        return int.Parse(line.Split('\t', StringSplitOptions.RemoveEmptyEntries)[2], System.Globalization.CultureInfo.InvariantCulture);
    }
}
