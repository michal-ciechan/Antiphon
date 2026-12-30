using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.TestHelpers.IndexDriverFixture;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class LandIndexCustodyTests
{
    [Test]
    public Task Restart_joins_the_interrupted_driver_tree() => RestartAsync(interruptJoin: false);

    [Test]
    public Task Restart_after_gate_exit_joins_the_blocked_driver_before_admission()
    {
        NativeWindowsGate.Require("Windows index descendants do not inherit the journal lock.");
        return RestartAsync(interruptJoin: true);
    }

    private static async Task RestartAsync(bool interruptJoin)
    {
        await using var harness = new LandingSafetyHarness();
        await harness.InitializeAsync();
        var fixture = harness.Fixture;
        Seed(fixture.Source);
        await harness.AddSourceAsync();
        var repo = fixture.Repository;
        var ready = Ready(repo);
        var request = new LandProtocolCrashWorker.Request(fixture.Root, fixture.TaskId, Cut, Ready(fixture.Root));
        var prepared = CrashWorkerProcess.Prepare(new(LandProtocolCrashWorker.Marker, JsonSerializer.Serialize(request),
            "ANTIPHON_C448_TEST_CONNECTION", harness.Schema.ConnectionString,
            "/*/*/LandIndexCustodyTests/Restart_joins_the_interrupted_driver_tree", ready, Cut),
            typeof(LandIndexCustodyTests).Assembly, TestWorkerModes.Modes);
        await using var crash = CrashWorkerProcess.Start(prepared);
        using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var view = await CrashWorkerProcess.ObserveAsync(crash.Process, ready, Cut, budget.Token);
        view.Outcome.ShouldBe("accepted", crash.Process.HasExited ? await crash.Stderr : view.Error);
        view.Pid.ShouldBe(crash.Process.Id);
        var driver = Read(repo, "run");
        using var child = Process.GetProcessById(driver.Pid);
        using var leaf = Process.GetProcessById(driver.Leaf!.Value);
        var operation = (await harness.OperationAsync()).ShouldNotBeNull();
        using var root = operation.ChildProcessId is int pid ? Process.GetProcessById(pid) : null;
        var entries = Directory.GetFiles(Children(repo));
        var journal = entries.Length == 1 ? JsonNode.Parse(File.ReadAllText(entries[0])) : null;
        try
        {
            root.ShouldNotBeNull();
            if (OperatingSystem.IsWindows())
            {
                // Observe and clean up the exact processes even if Windows recycles a PID.
                _ = root.SafeHandle;
                _ = child.SafeHandle;
                _ = leaf.SafeHandle;
            }
            crash.Process.Kill(entireProcessTree: false);
            await crash.Process.WaitForExitAsync(budget.Token);
            Alive(child).ShouldBeTrue();
            Alive(leaf).ShouldBeTrue();
            if (interruptJoin)
            {
                // Recovery signals the gate first. Interrupt it there while the driver
                // is blocked on its own child, then start the next recovery.
                root.Kill(entireProcessTree: false);
                await root.WaitForExitAsync(budget.Token);
            }
            var log = new ListLogger<RepositoryMutationLease>();
            var leases = new RepositoryMutationLease(fixture.Git, logger: log);
            await leases.RecoverAtStartupAsync([repo], budget.Token);
            var details = $"gate exited={root.HasExited}, journals={Directory.GetFiles(Children(repo)).Length}, "
                + $"lock={RepositoryChildLock.Read(entries.Single())}, log={string.Join(", ", log.Entries.Select(e => e.Message))}";
            Alive(child).ShouldBeFalse($"restart left the index driver running ({details})");
            Alive(leaf).ShouldBeFalse($"restart left the index driver's child running ({details})");
            Alive(root).ShouldBeFalse();
            operation.ChildOperation.ShouldNotBeNull().ShouldContain("index");
            operation.ChildProcessStartTicks.GetValueOrDefault().ShouldBeGreaterThan(0L);
            driver.JournalPid.ShouldBe(operation.ChildProcessId);
            journal.ShouldNotBeNull();
            journal["StartTicks"]!.GetValue<long>().ShouldBe(operation.ChildProcessStartTicks.GetValueOrDefault());
            journal["TaskId"]!.GetValue<Guid>().ShouldBe(fixture.TaskId);
            Directory.GetFiles(Children(repo)).ShouldBeEmpty(details);
            if (OperatingSystem.IsLinux())
            {
                driver.OwnedTemp.ShouldBeTrue();
                Directory.Exists(driver.Temp).ShouldBeFalse();
            }
            await using var acquired = await leases.TryAcquireAsync(repo, budget.Token);
            acquired.ShouldNotBeNull();
            if (interruptJoin)
            {
                Alive(child).ShouldBeFalse("a new writer acquired the repository with the old index driver running");
                Alive(leaf).ShouldBeFalse("a new writer acquired the repository with the old driver's child running");
            }
        }
        finally
        {
            Stop(root);
            Stop(child);
            Stop(leaf);
        }
    }

    [Test]
    [Arguments("cancel")]
    [Arguments("timeout")]
    public async Task Stop_joins_the_recorded_build_tree(string reason)
    {
        using var repo = new ScratchGitRepo();
        Seed(repo.Path);
        var clock = new FakeTimeProvider();
        var slots = new IndexDriverFixture();
        var generator = Generator(repo.Path, "build", clock, slots);
        using var caller = new CancellationTokenSource();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var owner = Process.GetCurrentProcess();
        var running = generator.RegenerateAsync(repo.Path, caller.Token);
        try
        {
            var view = await CrashWorkerProcess.ObserveAsync(owner, Ready(repo.Path), Cut, budget.Token, running);
            view.Outcome.ShouldBe("accepted", running.IsCompletedSuccessfully ? running.Result.Reason : view.Error);
            var build = Read(repo.Path, "build");
            using var child = Process.GetProcessById(build.Pid);
            using var leaf = Process.GetProcessById(build.Leaf!.Value);
            try
            {
                Alive(child).ShouldBeTrue();
                Alive(leaf).ShouldBeTrue();
                if (reason == "cancel")
                {
                    caller.Cancel();
                    await Should.ThrowAsync<OperationCanceledException>(() => running.WaitAsync(budget.Token));
                }
                else
                {
                    clock.Advance(TimeSpan.FromSeconds(DerivedImpactIndexRegen.BudgetSeconds));
                    (await running.WaitAsync(budget.Token)).Reason.ShouldBe("timeout");
                }
                Alive(child).ShouldBeFalse();
                Alive(leaf).ShouldBeFalse();
                slots.Releases.ShouldBe(1);
                build.JournalPid.ShouldNotBeNull("the build must see its durable identity before working");
                Directory.GetFiles(Children(repo.Path)).ShouldBeEmpty();
                if (OperatingSystem.IsLinux())
                {
                    build.OwnedTemp.ShouldBeTrue();
                    Directory.Exists(build.Temp).ShouldBeFalse();
                }
            }
            finally { Stop(child); Stop(leaf); }
        }
        finally
        {
            caller.Cancel();
            try { await running; } catch (OperationCanceledException) { }
        }
    }

    [Test]
    public async Task Probe_build_and_driver_share_a_private_lease()
    {
        using var repo = new ScratchGitRepo();
        Seed(repo.Path);
        var slots = new IndexDriverFixture();
        var generator = Generator(repo.Path, "", TimeProvider.System, slots);
        var result = await generator.RegenerateAsync(repo.Path, CancellationToken.None);
        result.Succeeded.ShouldBeTrue(result.Reason);
        slots.Releases.ShouldBe(1);
        var steps = new[] { "--list-sdks", "build", "run" }.Select(verb => Read(repo.Path, verb)).ToArray();
        if (OperatingSystem.IsLinux())
        {
            steps.ShouldAllBe(step => step.OwnedTemp);
            var temp = steps.Select(step => step.Temp).Distinct().Single();
            Directory.Exists(temp).ShouldBeFalse();
        }
        else steps.ShouldAllBe(step => step.Temp == Environment.GetEnvironmentVariable("TMPDIR"));
        steps.ShouldAllBe(step => step.JournalPid != null);
        Directory.GetFiles(Children(repo.Path)).ShouldBeEmpty();
        foreach (var step in steps) RequiresPrivateSdk(step);
    }

    [Test]
    public async Task Verifier_build_uses_the_same_private_sdk_policy()
    {
        using var repo = new ScratchGitRepo();
        Seed(repo.Path);
        var verifier = new LandingVerifier
        {
            RunProcess = (cwd, observer, ct, file, args) => AgentTaskLandService.RunProcessAsync(cwd, observer, ct,
                start =>
                {
                    ConfigurePayload(start, repo.Path, "");
                    return Process.Start(start);
                }, file, args),
        };
        var result = await verifier.VerifyAsync(repo.Path, null, CancellationToken.None);
        result.Passed.ShouldBeTrue(result.Description);
        RequiresPrivateSdk(Read(repo.Path, "build"));
    }

    private static void RequiresPrivateSdk(Observation step)
    {
        step.SharedCompilation.ShouldBe("false");
        step.NodeReuseDisabled.ShouldBe("1");
        step.UseBuildServer.ShouldBe("0");
        step.NoBuildServer.ShouldBe("1");
    }

    [Test]
    public async Task Restart_spares_a_reused_pid()
    {
        using var repo = new ScratchGitRepo();
        var taskId = Guid.NewGuid();
        using var other = Process.Start(new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false, ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep 180" },
        })!;
        try
        {
            using (var journal = await RepositoryChildJournal.BeginAsync(repo.Path,
                new(taskId, "land-index-regen"), CancellationToken.None))
                await journal.StartedAsync(other.Id, other.StartTime.ToUniversalTime().Ticks - 1, CancellationToken.None);
            var path = Directory.GetFiles(Children(repo.Path)).Single();
            var stale = JsonNode.Parse(File.ReadAllText(path))!;
            if (LinuxProcessIdentity.TryRead(other.Id) is { } live)
                stale["KernelIdentity"] = (live with { StartTicks = live.StartTicks - 1 }).ToJournalIdentity();
            File.WriteAllText(path, stale.ToJsonString());
            var leases = new RepositoryMutationLease(new LandingGitFixture.FixtureGit(repo.Path, taskId));
            await leases.RecoverAtStartupAsync([repo.Path], CancellationToken.None);
            Alive(other).ShouldBeTrue("only the PID matched");
            File.Exists(path).ShouldBeFalse();
        }
        finally { Stop(other); }
    }

    private static void Seed(string path)
    {
        var project = Path.Combine(path, DerivedImpactIndexRegen.ProjectRelative);
        Directory.CreateDirectory(Path.GetDirectoryName(project)!);
        File.WriteAllText(project, "<Project />");
        Directory.CreateDirectory(Path.Combine(path, "tests"));
        File.WriteAllText(Path.Combine(path, DerivedImpactIndexRegen.RelativePath), "{}");
        if (!File.Exists(Path.Combine(path, "fixture-owner.txt"))) File.WriteAllText(Path.Combine(path, "fixture-owner.txt"), "fixture");
    }

    private static bool Alive(Process process) => OperatingSystem.IsLinux()
        ? LinuxProcessIdentity.ObserveJournal(process.Id, null)
            != LinuxChildState.Dead
        : !process.HasExited;

    private static void Stop(Process? process)
    {
        if (process is null || !Alive(process)) return;
        process.Kill(entireProcessTree: true);
        process.WaitForExit(2000);
    }
}
