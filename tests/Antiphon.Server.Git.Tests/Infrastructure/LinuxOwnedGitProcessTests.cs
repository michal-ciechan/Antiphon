using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Text;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class LinuxOwnedGitProcessTests
{
    [Test]
    [Arguments("landing", "closed")]
    [Arguments("landing", "pipe")]
    [Arguments("landing", "ignore-term")]
    [Arguments("landing", "unconfirmed")]
    [Arguments("card", "closed")]
    [Arguments("worktree", "closed")]
    [Timeout(30_000)]
    [NativeLinuxOnly("Linux Git hooks can leave a reparented process with or without redirected output.")]
    public async Task Cancelled_git_joins_the_double_forked_hook(string caller, string mode, CancellationToken ct)
    {
        using var repo = new ScratchGitRepo("c1852");
        using var safety = DescendantLeakScope.Create();
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var hook = caller == "worktree" ? "post-checkout" : "pre-commit";
        var ready = Path.Combine(repo.Path, "orphan.pid");
        if (caller != "landing") await repo.CommitFileAsync("seed", "seed");
        // The intermediate exits before the outer hook reports the orphan's PID.
        // Keep the hook and the orphan independently bounded even on a failed assertion.
        var redirect = mode == "pipe" ? "" : " >/dev/null 2>&1";
        var trap = mode == "ignore-term" ? "trap \"\" TERM; " : "";
        await ScratchGitRepo.WriteExecutableHookAsync(Path.Combine(repo.Path, ".git/hooks", hook),
            $"#!/bin/sh\nexport {DescendantLeakScope.Variable}={safety.Token}\n" +
            $"sh -c '{trap}sleep 45 </dev/null{redirect} & echo $! > \"$1.tmp\"' hook '{ready}'\n" +
            $"mv '{ready}.tmp' '{ready}'\nexec sleep 45\n");

        var settings = Options.Create(new GitSettings { WorktreeBasePath = repo.WorktreeRoot });
        Task call;
        if (caller == "card")
        {
            var cards = new CardFileRepository(new GitProcessGate(), settings, NullLogger<CardFileRepository>.Instance);
            const string relative = "cards/card.md";
            var directory = Directory.CreateDirectory(Path.Combine(repo.Path, "cards")).FullName;
            await File.WriteAllTextAsync(Path.Combine(repo.Path, relative), "one", ct);
            call = cards.CommitAsync(repo.Path, directory, new Dictionary<string, string?> { [relative] = "one" },
                "sync", cancel.Token);
        }
        else if (caller == "worktree")
        {
            var manager = new WorktreeManager(settings, TimeProvider.System, NullLogger<WorktreeManager>.Instance);
            call = manager.CreateAsync(repo.Path, "task-deadbeef", "HEAD", cancel.Token);
        }
        else if (mode == "unconfirmed")
            call = new UnconfirmedGit(ready).RunAsync(repo.Path, ["commit", "--allow-empty", "-m", "hook"], cancel.Token);
        else
            call = new LandingGit().RunAsync(repo.Path, ["commit", "--allow-empty", "-m", "hook"], cancel.Token);

        try
        {
            var text = await LiveFixtureText.WaitForTextAsync(ready, value =>
                int.TryParse(value, out var pid) && File.Exists($"/proc/{pid}/comm")
                && File.ReadAllText($"/proc/{pid}/comm").Trim() == "sleep",
                TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(10), cancellationToken: ct);
            var orphan = int.Parse(text, CultureInfo.InvariantCulture);
            OwnedProcessContainmentFixture.IsAlive(orphan).ShouldBeTrue();
            if (mode == "ignore-term")
            {
                var ignored = File.ReadLines($"/proc/{orphan}/status").Single(line => line.StartsWith("SigIgn:"));
                (Convert.ToUInt64(ignored.Split(':')[1].Trim(), 16) & (1UL << 14)).ShouldNotBe(0UL);
            }
            var children = Path.Combine(repo.Path, ".git/antiphon/children");
            if (caller != "card") Directory.GetFiles(children).Length.ShouldBe(1);
            cancel.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => call);
            if (mode == "unconfirmed")
            {
                OwnedProcessContainmentFixture.IsAlive(orphan).ShouldBeTrue();
                var record = Directory.GetFiles(children).Single();
                RepositoryChildLock.Read(record).ShouldBe(ChildLockState.Held);
                foreach (var options in new[] { Array.Empty<string>(), new[] { "--execute" } })
                {
                    var result = RepositoryRecoveryCommand.Run(repo.Path, options);
                    result.Exit.ShouldBe(3, result.Output);
                    result.Output.ShouldContain("retained (");
                    result.Output.ShouldNotContain("recovered (");
                    File.Exists(record).ShouldBeTrue();
                }
                safety.KillAll();
                RepositoryChildLock.Read(record).ShouldBe(ChildLockState.Free, "the parent closed its copy");
                return;
            }
            OwnedProcessContainmentFixture.IsAlive(orphan).ShouldBeFalse("before fixture rescue");
            if (caller != "card") Directory.GetFiles(children).ShouldBeEmpty();
        }
        finally
        {
            cancel.Cancel();
            try { await call; } catch (OperationCanceledException) { }
        }
    }

    // A member was seen and then became unreadable before it could be signalled.
    private sealed class UnconfirmedGit(string ready) : LandingGit
    {
        internal override OwnedChildMarker CreateOwnedMarker(Action<string> log)
        {
            var marker = base.CreateOwnedMarker(log);
            var read = marker.ReadEnviron;
            var seen = false;
            string? target = null;
            marker.ReadEnviron = path =>
            {
                target ??= $"/proc/{File.ReadAllText(ready).Trim()}/environ";
                if (path == target)
                {
                    if (seen) throw new UnauthorizedAccessException();
                    seen = true;
                }
                return read(path);
            };
            return marker;
        }
    }

    [Test]
    [Arguments("git-credential-cache--daemon")]
    [Arguments("git-fsmonitor--daemon")]
    [Arguments("ssh")]
    [Timeout(10_000)]
    [NativeLinuxOnly("Marked processes with shared Git and SSH helper names outlive the Git command.")]
    public async Task Shared_helpers_survive_cancellation(string helper, CancellationToken ct)
    {
        using var safety = DescendantLeakScope.Create();
        using var marker = OwnedChildMarker.Create(_ => { });
        var start = new ProcessStartInfo("/bin/bash") { UseShellExecute = false };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add($"exec -a {helper} /bin/sleep 30");
        safety.Apply(start);
        marker.Apply(start);
        using var child = Process.Start(start).ShouldNotBeNull();
        try
        {
            marker.Attach(child, _ => { });
            using var ready = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ready.CancelAfter(TimeSpan.FromSeconds(5));
            while (File.ReadAllText($"/proc/{child.Id}/comm").Trim() != "sleep")
                await Task.Delay(10, ready.Token);
            var privateStart = new ProcessStartInfo("/bin/sleep", "30") { UseShellExecute = false };
            safety.Apply(privateStart);
            marker.Apply(privateStart);
            using var owned = Process.Start(privateStart).ShouldNotBeNull();
            marker.TerminateMembers(child.Id, _ => { });
            owned.HasExited.ShouldBeTrue("the same sweep must end a private child");
            child.HasExited.ShouldBeFalse("a shared helper may inherit the invocation marker");
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync(ct);
        }
    }

    [Test]
    public async Task A_readable_exact_marker_cannot_authorize_a_foreign_user()
    {
        var io = new FakeProc { DisjointUserIds = _ => true };
        using var members = Census(io);
        await members.SignalAsync(new(0, null, 50), Deadline(), default);
        io.Signals.ShouldBeEmpty();
    }

    [Test]
    [Timeout(10_000)]
    [NativeLinuxOnly("Linux managed process pipes; Windows transport belongs to S3.")]
    public async Task Disposal_closes_all_used_streams(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) { Skip.Test("Linux managed pipes"); return; }
        using var adapter = new LinuxOwnedGitProcess(new EmptyMembers());
        using var owner = new OwnedGitProcess(adapter);
        owner.Start(new ProcessStartInfo("/bin/cat")
        {
            UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        }).State.ShouldBe(OwnedGitLaunchState.Started);
        var input = owner.StandardInput;
        var output = owner.StandardOutput;
        var error = owner.StandardError;
        var inputPipe = input.BaseStream;
        var outputPipe = output.BaseStream;
        var errorPipe = error.BaseStream;
        var inputHandle = ((PipeStream)inputPipe).SafePipeHandle;
        var outputHandle = ((PipeStream)outputPipe).SafePipeHandle;
        var errorHandle = ((PipeStream)errorPipe).SafePipeHandle;
        try
        {
            await input.WriteLineAsync("roundtrip".AsMemory(), ct);
            await input.FlushAsync(ct);
            (await output.ReadLineAsync(ct)).ShouldBe("roundtrip");
            input.Close();
            (await owner.WaitForRootExitAsync(ct)).ShouldBeTrue();
            owner.Dispose();
            // AnonymousPipeClientStream.CanRead describes its direction even after close.
            // Assert actual native-handle closure and rejected I/O on each retained pipe.
            inputHandle.IsClosed.ShouldBeTrue("Dispose must close used stdin");
            outputHandle.IsClosed.ShouldBeTrue("Dispose must close used stdout");
            errorHandle.IsClosed.ShouldBeTrue("Dispose must close used stderr");
            Should.Throw<ObjectDisposedException>(() => inputPipe.WriteByte(0));
            Should.Throw<ObjectDisposedException>(() => outputPipe.ReadByte());
            Should.Throw<ObjectDisposedException>(() => errorPipe.ReadByte());
        }
        finally { input.Dispose(); output.Dispose(); error.Dispose(); }
    }

    [Test]
    [Timeout(10_000)]
    [NativeLinuxOnly("The existing production marker factory selects the shared Linux census.")]
    public async Task Existing_marker_factory_observes_live_then_empty_membership(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) { Skip.Test("Linux marker census"); return; }
        using var safety = DescendantLeakScope.Create();
        using var marker = OwnedChildMarker.Create(_ => { });
        var start = new ProcessStartInfo("/bin/sleep") { UseShellExecute = false };
        start.ArgumentList.Add("120");
        safety.Apply(start);
        marker.Apply(start);
        // A process of another user (a container that starts on the same host) stays unreadable for its whole life.
        // The census must then answer unknown, and this test is only about its own child.
        var read = marker.ReadEnviron;
        marker.ReadEnviron = path =>
        {
            try { return read(path); }
            catch (UnauthorizedAccessException) { return []; }
        };
        using var child = Process.Start(start);
        child.ShouldNotBeNull();
        try
        {
            marker.Attach(child, _ => { });
            marker.RootStartTime.ShouldNotBeNull();
            marker.AnyAlive().ShouldBe(true);
            child.Kill();
            await child.WaitForExitAsync(ct);
            marker.AnyAlive().ShouldBe(false);
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    /// <summary>
    /// Linux answers ESRCH for the environ of a process that is exiting. The release of a journal asks only once, so one
    /// foreign process that dies during that look must not leave the answer open.
    /// </summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void A_process_that_dies_during_the_look_does_not_decide_the_marker_answer(bool ownedHolder)
    {
        const int owned = 500;
        var looks = 0;
        var io = new FakeProc();
        // Each of the first two looks meets another short-lived process.
        io.Entries = Looks();
        IEnumerable<string> Looks()
        {
            looks++;
            if (looks <= 2) yield return (100 + looks).ToString(CultureInfo.InvariantCulture);
            else if (ownedHolder) yield return owned.ToString(CultureInfo.InvariantCulture);
        }
        io.EnvironmentRead = _ => looks <= 2 ? throw new IOException("No such process") : io.EnvironmentBytes;

        OwnedChildMarker.AnyEnvironCarries("mine", 50, io).ShouldBe(ownedHolder);
        looks.ShouldBe(3);
    }

    [Test]
    [Arguments("denied")]
    [Arguments("dying")]
    [Arguments("hidden")]
    public void A_marker_answer_that_stays_unknown_is_never_empty(string fault)
    {
        var io = new FakeProc { Hidden = fault == "hidden", EnvironmentBytes = [] };
        if (fault == "denied") io.EnvironmentRead = _ => throw new UnauthorizedAccessException();
        if (fault == "dying") io.EnvironmentRead = _ => throw new IOException("No such process");
        var watch = Stopwatch.StartNew();

        OwnedChildMarker.AnyEnvironCarries("mine", 50, io).ShouldBeNull();

        io.StatReads.ShouldBeGreaterThan(1, "it looks again");
        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10), "it does not look forever");
    }

    [Test]
    public async Task Environ_denied_for_the_same_live_process_stays_unknown()
    {
        var io = new FakeProc { EnvironmentRead = _ => throw new UnauthorizedAccessException() };
        using var members = Census(io);
        (await members.ProbeAsync(new(0, null, 50), Deadline(), default)).State
            .ShouldBe(OwnedGitMembershipState.Unknown);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(false, true)]
    [Arguments(true, true)]
    [Timeout(10_000)]
    [NativeLinuxOnly("Real Linux double fork, setsid, legacy kill and independent safety marker; Windows is S3.")]
    public async Task Termination_kills_reparented_member_before_rescue(bool closed, bool rootExited, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) { Skip.Test("Linux orphan topology"); return; }
        using var fixture = new OwnedProcessContainmentFixture();
        await using var owner = new OwnedGitProcess(new LinuxOwnedGitProcess());
        using (TestTiming.BeginPhase(TestPhaseKind.ProcessSpawn, "spawn"))
            owner.Start(fixture.StartInfo(closed)).State.ShouldBe(OwnedGitLaunchState.Started);
        await fixture.ReadyAsync(ct);
        fixture.Survivor.ShouldNotBeNull();
        fixture.Survivor!.ParentPid.ShouldNotBe(fixture.IntermediatePid);
        OwnedProcessContainmentFixture.IsAlive(fixture.IntermediatePid).ShouldBeFalse();
        fixture.StartStrangers();
        if (rootExited)
        {
            owner.StandardInput.Close();
            (await owner.WaitForRootExitAsync(ct)).ShouldBeTrue();
        }
        OwnedGitCleanup result;
        using (TestTiming.BeginPhase(TestPhaseKind.ProcessWait, "cleanup"))
            result = await owner.TerminateAndJoinAsync(TimeSpan.FromSeconds(6));
        // Review 8f467d8d CP-9: keep the whole verdict so a Deadline/Unknown result names its cause.
        result.Joined.ShouldBeTrue($"rootExited={result.RootExited} members={result.Members.State}/{result.Members.Survivors} " +
            $"reason={result.Reason} signals={result.SignalsAttempted} duration={result.Duration} probe={result.ProbeDuration} " +
            $"survivorAlive={OwnedProcessContainmentFixture.IsAlive(fixture.SurvivorPid)}");
        result.Members.State.ShouldBe(OwnedGitMembershipState.Empty);
        OwnedProcessContainmentFixture.IsAlive(fixture.SurvivorPid).ShouldBeFalse("before independent rescue/release");
        foreach (var stranger in fixture.Strangers) stranger.HasExited.ShouldBeFalse();
        (await owner.StandardOutput.ReadToEndAsync(ct)).ShouldBeEmpty();
        (await owner.StandardError.ReadToEndAsync(ct)).ShouldBeEmpty();
    }

    [Test]
    [Timeout(45_000)]
    [NativeLinuxOnly("A foreign-UID Git process must be visible in the Linux census.")]
    public async Task Unrelated_foreign_uid_git_does_not_prevent_join(CancellationToken ct)
    {
        if (File.ReadLines("/proc/self/status").Single(line => line.StartsWith("Uid:", StringComparison.Ordinal))
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains("999"))
        {
            Skip.Test("The second-UID witness needs a test user distinct from UID 999.");
            return;
        }
        using var fixture = new OwnedProcessContainmentFixture();
        await using var owner = new OwnedGitProcess(new LinuxOwnedGitProcess());
        using (TestTiming.BeginPhase(TestPhaseKind.ProcessSpawn, "spawn"))
            owner.Start(fixture.StartInfo(closed: true)).State.ShouldBe(OwnedGitLaunchState.Started);
        await fixture.ReadyAsync(ct);
        var rootTicks = owner.Root.ShouldNotBeNull().LinuxStartTicks.ShouldNotBeNull();

        var start = new ProcessStartInfo("docker")
        {
            UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        string[] arguments = ["run", "--rm", "-i", "--pull=never", "--user", "999:999", "--pid=host",
            "--network", "none", "--cap-drop", "ALL", "--entrypoint", "/usr/bin/timeout", "node:22-bookworm",
            "30", "/bin/sh", "-c", "printf '%s %s\\n' \"$$\" \"$(readlink /proc/self/ns/pid)\"; exec git hash-object --stdin"];
        foreach (var argument in arguments) start.ArgumentList.Add(argument);

        Process launched;
        try
        {
            using var phase = TestTiming.BeginPhase(TestPhaseKind.ProcessSpawn, "spawn");
            launched = Process.Start(start) ?? throw new InvalidOperationException("Docker did not start");
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 2)
        {
            Skip.Test("Docker is required for the second-UID witness.");
            return;
        }
        using var foreign = launched;
        try
        {
            var ready = await foreign.StandardOutput.ReadLineAsync(ct);
            if (ready is null)
            {
                var error = await foreign.StandardError.ReadToEndAsync(ct);
                if (error.Contains("No such image", StringComparison.Ordinal)
                    || error.Contains("Cannot connect to the Docker daemon", StringComparison.Ordinal))
                {
                    Skip.Test("The second-UID witness needs local Docker with node:22-bookworm cached.");
                    return;
                }
                throw new InvalidOperationException("The foreign Git fixture exited before reporting its PID.");
            }

            var fields = ready.Split(' ');
            fields.Length.ShouldBe(2);
            if (fields[1] != new FileInfo("/proc/self/ns/pid").LinkTarget)
            {
                Skip.Test("The Docker daemon must share the test runner's PID namespace.");
                return;
            }
            var pid = int.Parse(fields[0], CultureInfo.InvariantCulture);
            using (var readiness = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                readiness.CancelAfter(TimeSpan.FromSeconds(5));
                while ((await File.ReadAllTextAsync($"/proc/{pid}/comm", readiness.Token)).Trim() != "git")
                    await Task.Delay(10, readiness.Token);
            }
            File.ReadLines($"/proc/{pid}/status").Single(line => line.StartsWith("Uid:", StringComparison.Ordinal))
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).ShouldBe(["Uid:", "999", "999", "999", "999"]);
            LinuxProcOperations.ReadIdentityFile(pid).ShouldNotBeNull().StartTicks.ShouldBeGreaterThanOrEqualTo(rootTicks);
            try
            {
                using var stream = File.OpenRead($"/proc/{pid}/environ");
                Skip.Test("The second-UID witness requires the kernel to deny the environment read.");
                return;
            }
            catch (UnauthorizedAccessException) { }

            owner.StandardInput.Close();
            (await owner.WaitForRootExitAsync(ct)).ShouldBeTrue();
            OwnedGitCleanup result;
            using (TestTiming.BeginPhase(TestPhaseKind.ProcessWait, "cleanup"))
                result = await owner.TerminateAndJoinAsync(TimeSpan.FromSeconds(6));
            OwnedProcessContainmentFixture.IsAlive(fixture.SurvivorPid).ShouldBeFalse("before fixture rescue");
            OwnedProcessContainmentFixture.IsAlive(pid).ShouldBeTrue("the unrelated Git process must remain alive");
            result.Joined.ShouldBeTrue($"rootExited={result.RootExited} members={result.Members.State}/{result.Members.Survivors} " +
                $"reason={result.Reason} signals={result.SignalsAttempted} duration={result.Duration}");
        }
        finally
        {
            foreign.StandardInput.Close();
            await foreign.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(35));
        }
    }

    [Test]
    [Timeout(15_000)]
    [NativeLinuxOnly("Linux procfs must keep a live child visible after its environment becomes unreadable.")]
    public async Task Previously_proved_unreadable_child_prevents_native_join(CancellationToken ct)
    {
        using var safety = DescendantLeakScope.Create();
        await using var owner = new OwnedGitProcess(new LinuxOwnedGitProcess());
        var control = OwnedTempRoot.CreateOwned();
        var restrict = Path.Combine(control, "restrict");
        var release = Path.Combine(control, "release");
        LinuxProcIdentity? child = null;
        var started = false;
        try
        {
            var start = new ProcessStartInfo("/bin/sh")
            {
                UseShellExecute = false, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            string[] arguments = ["-c", """ "$@" </dev/null & read -r line """, "containment-root",
                "pwsh", "-NoProfile", "-NonInteractive", "-Command", """
                $ErrorActionPreference = 'Stop'
                Add-Type -TypeDefinition @'
                using System;
                using System.Runtime.InteropServices;
                public static class ProcPermissionFixture
                {
                    [DllImport("libc", EntryPoint = "prctl")]
                    private static extern int Prctl(int option, UIntPtr arg2, UIntPtr arg3, UIntPtr arg4, UIntPtr arg5);
                    public static bool Restrict() =>
                        Prctl(4, UIntPtr.Zero, UIntPtr.Zero, UIntPtr.Zero, UIntPtr.Zero) == 0; // PR_SET_DUMPABLE
                }
                '@
                $control = $env:ANTIPHON_TEST_CONTAINMENT_CONTROL
                $clock = [Diagnostics.Stopwatch]::StartNew()
                $restricted = $false
                [Console]::WriteLine($PID)
                while ($clock.Elapsed.TotalSeconds -lt 20 -and ![IO.File]::Exists("$control/release")) {
                    if (!$restricted -and [IO.File]::Exists("$control/restrict")) {
                        if (![ProcPermissionFixture]::Restrict()) { throw 'PR_SET_DUMPABLE failed' }
                        $restricted = $true
                        [Console]::WriteLine('restricted')
                    }
                    Start-Sleep -Milliseconds 10
                }
                """];
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            start.Environment["ANTIPHON_TEST_CONTAINMENT_CONTROL"] = control;
            safety.Apply(start);
            using (TestTiming.BeginPhase(TestPhaseKind.ProcessSpawn, "spawn"))
                started = owner.Start(start).State == OwnedGitLaunchState.Started;
            started.ShouldBeTrue();

            var root = owner.Root.ShouldNotBeNull();
            string? line;
            using (TestTiming.BeginPhase(TestPhaseKind.ProcessWait, "wait"))
                line = await owner.StandardOutput.ReadLineAsync(ct);
            int.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                .ShouldBeTrue("the fixture must report its child PID");
            child = LinuxProcOperations.ReadIdentityFile(pid).ShouldNotBeNull();
            child.Alive.ShouldBeTrue();
            child.ParentPid.ShouldBe(root.Pid);
            (await owner.ProbeMembersAsync(Deadline(), ct)).Survivors.ShouldBe(2);

            File.WriteAllText(restrict, "");
            (await owner.StandardOutput.ReadLineAsync(ct)).ShouldBe("restricted");
            try
            {
                using var stream = File.OpenRead($"/proc/{pid}/environ");
                Skip.Test("The native fixture requires the kernel to deny the environment read.");
                return;
            }
            catch (UnauthorizedAccessException) { }

            owner.StandardInput.Close();
            (await owner.WaitForRootExitAsync(ct)).ShouldBeTrue();
            OwnedGitCleanup result;
            using (TestTiming.BeginPhase(TestPhaseKind.ProcessWait, "cleanup"))
                result = await owner.TerminateAndJoinAsync(TimeSpan.FromSeconds(2));

            var surviving = LinuxProcOperations.ReadIdentityFile(pid).ShouldNotBeNull();
            surviving.Alive.ShouldBeTrue("the owned child must survive until the cleanup verdict");
            surviving.StartTicks.ShouldBe(child.StartTicks);
            surviving.ParentPid.ShouldNotBe(root.Pid);
            result.RootExited.ShouldBeTrue();
            result.Joined.ShouldBeFalse();
            result.Members.Survivors.ShouldBe(1);
            result.SignalsAttempted.ShouldBe(0);
        }
        finally
        {
            using var phase = TestTiming.BeginPhase(TestPhaseKind.FixtureTeardown, "cleanup");
            try
            {
                File.WriteAllText(release, "");
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                if (started)
                {
                    owner.StandardInput.Close();
                    await owner.WaitForRootExitAsync(cleanup.Token);
                }
                while (child is not null && LinuxProcOperations.ReadIdentityFile(child.Pid) is { Alive: true } current
                    && current.StartTicks == child.StartTicks)
                    await Task.Delay(10, cleanup.Token);
            }
            finally
            {
                safety.KillAll();
                OwnedTempRoot.Release(control);
            }
        }
    }

    [Test]
    [Timeout(10_000)]
    [NativeLinuxOnly("A real Linux fork is released after the census and before the first signal.")]
    public async Task A_child_born_during_signaling_is_joined_by_a_later_pass(CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) { Skip.Test("Linux late fork"); return; }
        using var fixture = new OwnedProcessContainmentFixture();
        var io = new LateForkOperations(fixture);
        await using var owner = new OwnedGitProcess(new LinuxOwnedGitProcess(new LinuxOwnedGitMembers(io)));
        owner.Start(fixture.StartInfo(true)).State.ShouldBe(OwnedGitLaunchState.Started);
        await fixture.ReadyAsync(ct);
        var result = await owner.TerminateAndJoinAsync(TimeSpan.FromSeconds(6));
        fixture.LatePid.ShouldBeGreaterThan(1);
        result.Joined.ShouldBeTrue();
        OwnedProcessContainmentFixture.IsAlive(fixture.LatePid).ShouldBeFalse("late member must die before rescue");
        OwnedProcessContainmentFixture.IsAlive(fixture.SurvivorPid).ShouldBeFalse();
        io.SignalPasses.ShouldBeGreaterThan(1);
    }

    [Test]
    [Arguments("ANTIPHON_REPOSITORY_CHILD=mine\0", true)]
    [Arguments("OTHER=x\0ANTIPHON_REPOSITORY_CHILD=mine\0NEXT=y\0", true)]
    [Arguments("XANTIPHON_REPOSITORY_CHILD=mine\0", false)]
    [Arguments("OTHER=ANTIPHON_REPOSITORY_CHILD=mine\0", false)]
    [Arguments("ANTIPHON_REPOSITORY_CHILD=mine-more\0", false)]
    [Arguments("ANTIPHON_REPOSITORY_CHILD=other\0", false)]
    public async Task Only_exact_nul_delimited_marker_fields_are_members(string environment, bool live)
    {
        var io = new FakeProc { EnvironmentBytes = Encoding.UTF8.GetBytes(environment) };
        using var members = Census(io);
        var result = await members.ProbeAsync(null, Deadline(), default);
        result.State.ShouldBe(live ? OwnedGitMembershipState.Live : OwnedGitMembershipState.Empty);
        await members.SignalAsync(null, Deadline(), default);
        io.Signals.Count.ShouldBe(live ? 1 : 0);
    }

    [Test]
    [Arguments("hidden")]
    [Arguments("listing")]
    [Arguments("stat")]
    [Arguments("environment")]
    [Arguments("truncated")]
    [Arguments("unterminated")]
    [Arguments("entries")]
    [Arguments("members")]
    [Arguments("deadline")]
    public async Task Incomplete_observation_is_unknown_never_empty(string fault)
    {
        var io = new FakeProc();
        var clock = new TestClock();
        if (fault == "hidden") io.Hidden = true;
        if (fault == "listing") io.ListFailure = true;
        if (fault == "stat") io.Stat = _ => throw new UnauthorizedAccessException();
        if (fault == "environment") io.EnvironmentRead = _ => throw new UnauthorizedAccessException();
        if (fault == "truncated") io.EnvironmentBytes = new byte[LinuxOwnedGitMembers.MaxEnvironmentBytes + 1];
        if (fault == "unterminated") io.EnvironmentBytes = Encoding.UTF8.GetBytes("ANTIPHON_REPOSITORY_CHILD=mine");
        if (fault == "entries")
        {
            io.Entries = Enumerable.Range(100, LinuxOwnedGitMembers.MaxEntries + 2)
                .Where(x => x != Environment.ProcessId).Take(LinuxOwnedGitMembers.MaxEntries + 1).Select(x => x.ToString());
            io.EnvironmentBytes = [];
        }
        if (fault == "members") io.Entries = Enumerable.Range(100, LinuxOwnedGitMembers.MaxMembers + 2)
            .Where(x => x != Environment.ProcessId).Take(LinuxOwnedGitMembers.MaxMembers + 1).Select(x => x.ToString());
        if (fault == "deadline") io.EnvironmentRead = _ => { clock.Advance(); return io.EnvironmentBytes; };
        using var members = Census(io);
        var result = await members.ProbeAsync(null, new(clock, TimeSpan.FromSeconds(1)), default);
        result.State.ShouldBe(OwnedGitMembershipState.Unknown);
        if (fault == "members") result.Survivors.ShouldBe(LinuxOwnedGitMembers.MaxMembers);
        io.StatReads.ShouldBeLessThanOrEqualTo(LinuxOwnedGitMembers.MaxEntries * 2);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    [Arguments(4)]
    public async Task Replacement_at_each_identity_read_prevents_a_signal(int boundary)
    {
        var io = new FakeProc();
        // First observation must establish the expected identity; boundary 1 replaces
        // it immediately after that read, boundary 2 after the marker, 3/4 before kill.
        if (boundary == 1)
            io.EnvironmentRead = _ => { io.Stat = pid => new(pid, 1, 999, 'S'); return io.EnvironmentBytes; };
        else
            io.Stat = pid => new(pid, 1, io.StatReads >= boundary ? 999 : 100, 'S');
        using var members = Census(io);
        await members.SignalAsync(null, Deadline(), default);
        io.Signals.ShouldBeEmpty();
    }

    [Test]
    [Arguments("marker")]
    [Arguments("gone")]
    [Arguments("unreadable")]
    [Arguments("truncated")]
    [Arguments("zombie")]
    public async Task Changed_marker_or_unavailable_identity_is_never_signaled(string change)
    {
        var io = new FakeProc();
        io.EnvironmentRead = read => read == 1 ? io.EnvironmentBytes : change switch
        {
            "gone" => throw new FileNotFoundException(),
            "unreadable" => throw new UnauthorizedAccessException(),
            "truncated" => new byte[LinuxOwnedGitMembers.MaxEnvironmentBytes + 1],
            _ => Encoding.UTF8.GetBytes("ANTIPHON_REPOSITORY_CHILD=someone-else\0")
        };
        if (change == "zombie") io.Stat = pid => new(pid, 1, 100, io.StatReads >= 3 ? 'Z' : 'S');
        using var members = Census(io);
        await members.SignalAsync(null, Deadline(), default);
        io.Signals.ShouldBeEmpty();
    }

    [Test]
    public async Task Gone_zombie_older_and_invalid_pids_cannot_be_writers()
    {
        var io = new FakeProc
        {
            Entries = ["1", "0", "-1", "bad", Environment.ProcessId.ToString(), "100", "101", "102"],
            Stat = pid => pid == 100 ? null : new(pid, 1, 99, pid == 101 ? 'Z' : 'S'),
            EnvironmentRead = _ => throw new UnauthorizedAccessException()
        };
        using var members = Census(io);
        (await members.ProbeAsync(new(40, null, 100), Deadline(), default)).State.ShouldBe(OwnedGitMembershipState.Empty);
        await members.SignalAsync(new(40, null, 100), Deadline(), default);
        io.Signals.ShouldBeEmpty();
        io.EnvironmentReads.ShouldBe(0);
    }

    [Test]
    public async Task Unknown_root_lower_bound_cannot_exempt_an_unreadable_process()
    {
        var io = new FakeProc { EnvironmentRead = _ => throw new UnauthorizedAccessException() };
        using var members = Census(io);
        (await members.ProbeAsync(new(40, null, null), Deadline(), default)).State.ShouldBe(OwnedGitMembershipState.Unknown);
        members.CaptureRoot(100, null).LinuxStartTicks.ShouldBe(100L);
        io.Stat = _ => throw new UnauthorizedAccessException();
        members.CaptureRoot(100, null).LinuxStartTicks.ShouldBeNull();
    }

    [Test]
    [Arguments("unrelated", nameof(OwnedGitMembershipState.Empty))]
    [Arguments("descendant", nameof(OwnedGitMembershipState.Live))]
    [Arguments("shared-uid", nameof(OwnedGitMembershipState.Unknown))]
    [Arguments("unreadable-status", nameof(OwnedGitMembershipState.Unknown))]
    [Arguments("changed-parent", nameof(OwnedGitMembershipState.Unknown))]
    [Arguments("marker-only", nameof(OwnedGitMembershipState.Unknown))]
    [Arguments("unknown-root-start", nameof(OwnedGitMembershipState.Unknown))]
    public async Task Permission_denial_requires_stable_separate_credentials_and_root_identity(
        string shape, string expected)
    {
        var descendant = shape == "descendant";
        var io = new FakeProc
        {
            Entries = descendant ? ["100", "40"] : ["100"],
            Stat = pid => new(pid, descendant && pid == 100 ? 40 : 1, pid, 'S'),
            EnvironmentRead = read => read == 1 ? throw new UnauthorizedAccessException() : [],
            DisjointUserIds = _ => shape == "unreadable-status"
                ? throw new UnauthorizedAccessException() : shape != "shared-uid"
        };
        if (shape == "changed-parent")
            io.Stat = pid => new(pid, io.StatReads == 1 ? 1 : 2, pid, 'S');
        var root = new OwnedGitRoot(shape == "marker-only" ? 0 : 40, null, shape == "unknown-root-start" ? null : 40);
        using var members = Census(io);
        var result = await members.ProbeAsync(root, Deadline(), default);
        result.State.ToString().ShouldBe(expected);
        result.Survivors.ShouldBe(descendant ? 2 : 0);
    }

    [Test]
    public async Task Known_unreadable_child_prevents_empty_after_root_exit()
    {
        var io = new FakeProc
        {
            Entries = ["100", "40", "101"],
            Stat = pid => new(pid, pid == 100 ? 40 : 1, pid, 'S'),
            EnvironmentRead = _ => throw new UnauthorizedAccessException(),
            DisjointUserIds = _ => true,
            OnSignal = pid =>
            {
                if (pid == 100) throw new UnauthorizedAccessException();
            }
        };
        var root = new OwnedGitRoot(40, null, 40);
        using var members = Census(io);

        (await members.SignalAsync(root, Deadline(), default)).ShouldBe(2);
        io.Signals.ShouldBe([100, 40]);

        // The root is gone, but the denied child has the same PID and start ticks.
        io.Entries = ["100", "101"];
        io.Stat = pid => pid == 40 ? null : new(pid, 1, pid, 'S');
        var reparented = await members.ProbeAsync(root, Deadline(), default);
        reparented.State.ShouldBe(OwnedGitMembershipState.Live);
        reparented.Survivors.ShouldBe(1);
        (await members.SignalAsync(root, Deadline(), default)).ShouldBe(0);

        // An omitted entry or an unreadable stat is not proof of death.
        io.Entries = ["101"];
        (await members.ProbeAsync(root, Deadline(), default)).State.ShouldBe(OwnedGitMembershipState.Live);
        io.Stat = pid => pid == 100 ? throw new UnauthorizedAccessException() : new(pid, 1, pid, 'S');
        (await members.ProbeAsync(root, Deadline(), default)).State.ShouldBe(OwnedGitMembershipState.Unknown);
        io.Stat = pid => new(pid, 1, pid, 'S');
        (await members.ProbeAsync(root, Deadline(), default)).State.ShouldBe(OwnedGitMembershipState.Live);

        // The PID now belongs to an unrelated foreign-UID process, like PID 101 throughout.
        io.Entries = ["100", "101"];
        io.Stat = pid => new(pid, 1, pid == 100 ? 1100 : pid, 'S');
        var replaced = await members.ProbeAsync(root, Deadline(), default);
        replaced.State.ShouldBe(OwnedGitMembershipState.Empty);
        replaced.Survivors.ShouldBe(0);
    }

    [Test]
    public async Task Reused_pid_keeps_newly_proved_child_after_stat_failure()
    {
        var child = new LinuxProcIdentity(100, 40, 100, 'S');
        var io = new FakeProc
        {
            Entries = ["100", "40"],
            Stat = pid => pid == child.Pid ? child : new(pid, 1, 40, 'S'),
            EnvironmentBytes = []
        };
        var root = new OwnedGitRoot(40, null, 40);
        using var members = Census(io);
        (await members.ProbeAsync(root, Deadline(), default)).Survivors.ShouldBe(2);

        // The census proves the replacement by ancestry before the remembered PID's reread fails.
        child = child with { StartTicks = 200 };
        var childStatReads = 0;
        io.Stat = pid => pid != child.Pid ? new(pid, 1, 40, 'S')
            : ++childStatReads == 1 ? child : throw new IOException();
        (await members.ProbeAsync(root, Deadline(), default)).State.ShouldBe(OwnedGitMembershipState.Unknown);
        childStatReads.ShouldBe(2);

        child = child with { ParentPid = 1 };
        io.Entries = ["100"];
        io.Stat = pid => pid == child.Pid ? child : null;
        io.EnvironmentRead = _ => throw new UnauthorizedAccessException();
        io.DisjointUserIds = _ => true;
        var surviving = await members.ProbeAsync(root, Deadline(), default);
        surviving.State.ShouldBe(OwnedGitMembershipState.Live);
        surviving.Survivors.ShouldBe(1);
        (await members.SignalAsync(root, Deadline(), default)).ShouldBe(0);
        io.Signals.ShouldBeEmpty();

        io.Stat = _ => null;
        (await members.ProbeAsync(root, Deadline(), default)).State.ShouldBe(OwnedGitMembershipState.Empty);
    }

    [Test]
    public async Task Ancestry_backstop_revalidates_unmarked_children_and_every_parent()
    {
        var io = new FakeProc { Entries = ["100", "101"], EnvironmentBytes = [] };
        io.Stat = pid => new(pid, pid == 100 ? 1 : 100, pid, 'S');
        using var members = Census(io);
        await members.SignalAsync(new(100, null, 100), Deadline(), default);
        io.Signals.ShouldBe([100, 101]);
        io.Signals.Clear();
        io.StatReads = 0;
        io.Stat = pid => new(pid, pid == 100 ? 1 : 100, pid == 100 && io.StatReads > 2 ? 900 : pid, 'S');
        await members.SignalAsync(new(100, null, 100), Deadline(), default);
        io.Signals.ShouldBeEmpty();
    }

    [Test]
    public async Task Signal_then_fresh_complete_empty_probe_is_required()
    {
        var io = new FakeProc();
        using var members = Census(io);
        (await members.ProbeAsync(null, Deadline(), default)).State.ShouldBe(OwnedGitMembershipState.Live);
        (await members.SignalAsync(null, Deadline(), default)).ShouldBe(1);
        // A successful kill request is not proof; the process is still observable.
        (await members.ProbeAsync(null, Deadline(), default)).State.ShouldBe(OwnedGitMembershipState.Live);
        io.Stat = _ => null;
        (await members.ProbeAsync(null, Deadline(), default)).State.ShouldBe(OwnedGitMembershipState.Empty);
    }

    private static LinuxOwnedGitMembers Census(FakeProc io)
    {
        var members = new LinuxOwnedGitMembers(io);
        members.SetMarker("mine");
        return members;
    }
    private static OwnedGitDeadline Deadline() => new(TimeProvider.System, TimeSpan.FromSeconds(6));
    private sealed class TestClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        internal void Advance() => _ticks += TimeSpan.FromSeconds(2).Ticks;
    }
    private sealed class FakeProc : ILinuxProcOperations
    {
        internal bool Hidden, ListFailure;
        internal int StatReads, EnvironmentReads;
        internal IEnumerable<string> Entries = ["100"];
        internal byte[] EnvironmentBytes = Encoding.UTF8.GetBytes("ANTIPHON_REPOSITORY_CHILD=mine\0");
        internal Func<int, LinuxProcIdentity?> Stat = pid => new(pid, 1, 100, 'S');
        internal Func<int, bool> DisjointUserIds = _ => false;
        internal Func<int, byte[]>? EnvironmentRead;
        internal Action<int>? OnSignal;
        internal readonly List<int> Signals = [];
        public bool HidesProcesses() => Hidden;
        public IEnumerable<string> EnumerateEntries() => ListFailure ? throw new IOException() : Entries;
        public LinuxProcIdentity? ReadIdentity(int pid) { StatReads++; return Stat(pid); }
        public bool HasDisjointUserIds(int pid) => DisjointUserIds(pid);
        public ValueTask<byte[]> ReadEnvironmentAsync(int pid, CancellationToken token) =>
            ValueTask.FromResult(EnvironmentRead?.Invoke(++EnvironmentReads) ?? EnvironmentBytes);
        public ValueTask SignalAsync(int pid, CancellationToken token)
        {
            Signals.Add(pid);
            OnSignal?.Invoke(pid);
            return ValueTask.CompletedTask;
        }
    }
    private sealed class LateForkOperations(OwnedProcessContainmentFixture fixture) : ILinuxProcOperations
    {
        private readonly LinuxProcOperations _native = new();
        internal int SignalPasses;
        public bool HidesProcesses() => _native.HidesProcesses();
        public IEnumerable<string> EnumerateEntries() => _native.EnumerateEntries();
        public LinuxProcIdentity? ReadIdentity(int pid) => _native.ReadIdentity(pid);
        public bool HasDisjointUserIds(int pid) => _native.HasDisjointUserIds(pid);
        public ValueTask<byte[]> ReadEnvironmentAsync(int pid, CancellationToken token) => _native.ReadEnvironmentAsync(pid, token);
        public async ValueTask SignalAsync(int pid, CancellationToken token)
        {
            if (SignalPasses++ == 0) await fixture.ReleaseLateForkAsync(token);
            await _native.SignalAsync(pid, token);
        }
    }

    private sealed class EmptyMembers : ILinuxOwnedGitMembers
    {
        public OwnedGitRoot CaptureRoot(int pid, DateTime? startUtc) => new(pid, startUtc, null);
        public void SetMarker(string marker) { }
        public ValueTask<OwnedGitMembers> ProbeAsync(OwnedGitRoot? root, OwnedGitDeadline deadline,
            CancellationToken cancellationToken) => ValueTask.FromResult(new OwnedGitMembers(OwnedGitMembershipState.Empty));
        public ValueTask<int> SignalAsync(OwnedGitRoot? root, OwnedGitDeadline deadline,
            CancellationToken cancellationToken) => ValueTask.FromResult(0);
        public void Dispose() { }
    }
}
