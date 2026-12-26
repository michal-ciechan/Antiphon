using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

// CARD-2743. Only the supervisor knows whether its new console is still inside a job.
[Category("Unit")]
public sealed class QualificationJobTests
{
    private const int Pid = 5100;
    private const string Run = "c2743";

    private sealed class Launch : IDisposable
    {
        public readonly QualificationWorld World = QualificationWorld.Create(Run);
        public readonly QualificationStartOptions Options;

        public Launch()
        {
            var task = World.Directory("one task");
            var record = Path.Combine(task, "launch-record.json");
            File.WriteAllText(record, "{}"); // The real launch must stop at expectedSha, before git or a slot.
            Options = QualificationStartOptions.Parse(["--task-root", task, "--launch-record", record,
                "--log-root", World.Directory("logs"), "--state-root", World.Directory("state"), "--run-id", Run], "pwsh");
            World.Processes.Set(Pid, "alive");
            World.Processes.CurrentPid = Pid;
        }

        public string FileInTask(string name) => Path.Combine(Options.TaskRoot, name);
        public JsonNode Read(string name) => JsonNode.Parse(File.ReadAllText(FileInTask(name)))!;
        public int Supervise() => QualificationSupervise.Run(QualificationSuperviseOptions.Parse(Options.SharedArguments().ToArray()), World.Host(), World.Files);

        public int Start(string? job, string mismatch = "", string? exit = null)
        {
            World.Seams.OnStart = _ =>
            {
                var identity = new JsonObject { ["runId"] = mismatch == "run" ? "other" : Run, ["pid"] = mismatch == "pid" ? Pid + 1 : Pid,
                    ["processStartedAt"] = QualificationProcessWorld.StartedText(mismatch == "time" ? Pid + 1 : Pid), ["job"] = job };
                File.WriteAllText(FileInTask("supervisor-identity.json"), identity.ToJsonString());
                var child = new QualificationFakeChild(Pid, QualificationProcessWorld.Started(Pid));
                if (exit != null)
                {
                    World.Processes.Set(Pid, "absent");
                    File.WriteAllText(FileInTask("commission-exit.txt"), exit);
                    child.WaitForExit(TimeSpan.Zero);
                }
                return child;
            };
            return QualificationStartSupervisor.Run(Options, World.Host(), World.Files);
        }

        public IEnumerable<string> SupervisorArguments() => new[] { ScriptHarnessProcessFixture.ResolveDotnet(),
            Path.Combine(AppContext.BaseDirectory, "antiphon-scripts", "Antiphon.Scripts.dll"), "qualification-supervise" }.Concat(Options.SharedArguments());

        public void Dispose() => World.Dispose();
    }

    [Test]
    public void Only_a_process_in_no_job_is_proven_outside()
    {
        QualificationJob.Classify(false, null).ShouldBe(new QualificationJob("none"));
        QualificationJob.Classify(false, null).Outside.ShouldBeTrue();
        QualificationJob.Classify(true, 0x2800).ShouldBe(new QualificationJob("kill-on-close", 0x2800));
        QualificationJob.Classify(true, 0x800).ShouldBe(new QualificationJob("job", 0x800));
        QualificationJob.Classify(true, null).ShouldBe(new QualificationJob("unknown"));
    }

    [Test]
    [Arguments("kill-on-close", 8192)]
    [Arguments("job", 0)]
    [Arguments("unknown", -1)]
    public void Unproven_supervisor_refuses_before_launch(string job, int flags)
    {
        using var launch = new Launch();
        var world = launch.World;
        world.Seams.JobAnswer = new QualificationJob(job, flags < 0 ? null : flags);
        var code = launch.Supervise();
        world.Seams.Starts.Count.ShouldBe(0, "only the launch child can request the release slot");
        world.Launcher.Launches.Count.ShouldBe(0);
        code.ShouldBe(1);
        File.Exists(launch.FileInTask("launch-child.json")).ShouldBeFalse();
        File.ReadAllText(launch.FileInTask("supervisor.log")).ShouldContain("REFUSED job=" + job);
        var identity = launch.Read("supervisor-identity.json");
        identity["job"]!.GetValue<string>().ShouldBe(job);
        (identity["jobLimitFlags"]?.GetValue<int>()).ShouldBe(flags < 0 ? (int?)null : flags);
        QualificationObserve.Run(new QualificationObserveOptions { TaskRoot = launch.Options.TaskRoot, StateRoot = launch.Options.StateRoot }, world.Host(), world.Files);
        world.LastJson()["supervisorJob"]!.GetValue<string>().ShouldBe(job);
    }

    [Test]
    [Arguments("kill-on-close", "in-job")]
    [Arguments("job", "in-job")]
    [Arguments("unknown", "unproven")]
    [Arguments(null, "unproven")]
    public void Starter_reports_refusal_even_while_child_is_alive(string? job, string proof)
    {
        using var launch = new Launch();
        launch.World.Seams.CliArgv = [@"C:\it's here\scripts.exe"];
        launch.Start(job).ShouldBe(1);
        var record = launch.Read("start-supervisor.json");
        record["jobProof"]!.GetValue<string>().ShouldBe(proof);
        (record["supervisorJob"]?.GetValue<string>()).ShouldBe(job);
        var output = launch.World.Out;
        output.ShouldContain("Invoke-CimMethod -ClassName Win32_Process -MethodName Create");
        output.ShouldContain(@"""C:\it''s here\scripts.exe"" qualification-start-supervisor");
        output.ShouldContain("--task-root <fresh-task-dir>");
        output.ShouldContain("--run-id <fresh-run-id>");
        output.ShouldContain(@"--launch-record <fresh-task-dir>\launch-record.json");
        output.ShouldNotContain("ends when that job closes");
    }

    [Test]
    [Arguments("run")]
    [Arguments("pid")]
    [Arguments("time")]
    public void Foreign_identity_cannot_prove_a_finished_launch(string mismatch)
    {
        using var launch = new Launch();
        launch.Start("none", mismatch, "0").ShouldBe(1);
        var record = launch.Read("start-supervisor.json");
        record["observation"]!.GetValue<string>().ShouldBe("identity-mismatch");
        record["jobProof"]!.GetValue<string>().ShouldBe("unproven");
    }

    [Test]
    public void Stale_completion_cannot_credit_a_new_launch()
    {
        using var launch = new Launch();
        File.WriteAllText(launch.FileInTask("commission-exit.txt"), "0");
        launch.Start("none").ShouldBe(1);
        launch.World.Seams.Starts.Count.ShouldBe(0);
    }

    [Test]
    [Arguments(null, 0)]
    [Arguments("0", 0)]
    [Arguments("2", 1)]
    public void Starter_binds_the_actual_child_and_its_outcome(string? exit, int expected)
    {
        using var launch = new Launch();
        launch.Start("none", exit: exit).ShouldBe(expected);
        var record = launch.Read("start-supervisor.json");
        record["jobProof"]!.GetValue<string>().ShouldBe("outside");
        record["runId"]!.GetValue<string>().ShouldBe(Run);
        record["supervisorPid"]!.GetValue<int>().ShouldBe(Pid);
        record["supervisorStartedAt"]!.GetValue<string>().ShouldBe(QualificationProcessWorld.StartedText(Pid));
        launch.World.Seams.JobProbes.ShouldBe(0, "the starter cannot answer for its child");
    }

    [Test]
    public void Unix_uses_setsid_without_a_job_probe()
    {
        using var launch = new Launch();
        launch.World.Probe.PlatformName = "linux";
        launch.World.Seams.JobAnswer = new QualificationJob("unknown");
        launch.Supervise().ShouldBe(0);
        launch.World.Seams.JobProbes.ShouldBe(0);
        launch.World.Seams.Starts.Single().Arguments.ShouldContain("qualification-launch");
        using var starter = new Launch();
        starter.World.Probe.PlatformName = "linux";
        starter.Start(null).ShouldBe(0);
        starter.World.Seams.Starts.Single().Arguments.ShouldContain("setsid");
        starter.Read("start-supervisor.json")["jobProof"]!.GetValue<string>().ShouldBe("not-applicable");
    }

    [Test]
    [Arguments(null, "clean")]
    [Arguments("", "clean")]
    [Arguments("clean", "clean")]
    [Arguments("selected", "selected")]
    public void Launch_environment_excludes_agent_state(string? mode, string expected)
    {
        using var launch = new Launch();
        var world = launch.World;
        var inherited = world.Seams.Variables;
        if (mode != null) inherited[RcPrerequisiteBuild.Variable] = mode;
        inherited.ContainsKey(RcPrerequisiteBuild.Variable).ShouldBe(mode != null);
        inherited.GetValueOrDefault(RcPrerequisiteBuild.Variable).ShouldBe(mode);
        inherited["PATH"] = "tools";
        inherited["ANTIPHON_BUILD_SLOTS_URL"] = "slot-url";
        foreach (var key in new[] { "ANTIPHON_TASK_TOKEN", "ANTIPHON_SESSION_ID", "ANTIPHON_TASK_ID", "CLAUDE_CODE_OAUTH_TOKEN",
            "ANTHROPIC_API_KEY", "OPENAI_API_KEY", "C589_SLOT_WAIT_SECONDS", "ANTIPHON_BUILD_MEMORY_POLICY_OPTOUT" })
            inherited[key] = "sentinel-value";
        launch.Supervise().ShouldBe(0);
        var child = world.Seams.Starts.Single();
        var environment = new Dictionary<string, string>(inherited);
        foreach (var pair in child.Environment)
            if (pair.Value == null) environment.Remove(pair.Key); else environment[pair.Key] = pair.Value;
        environment.ContainsValue("sentinel-value").ShouldBeFalse();
        environment["PATH"].ShouldBe("tools");
        environment["ANTIPHON_BUILD_SLOTS_URL"].ShouldBe("slot-url");
        environment[QualificationSupervise.RunIdVariable].ShouldBe(Run);
        environment[RcPrerequisiteBuild.Variable].ShouldBe(expected);
        (world.Out + world.Error + File.ReadAllText(launch.FileInTask("supervisor.log")) + string.Join(" ", child.Arguments)).ShouldNotContain("sentinel-value");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Windows_refuses_inside_a_kill_on_close_job()
    {
        WindowsUnitSkipRoster.SkipOnLinux(nameof(QualificationJobTests), nameof(Windows_refuses_inside_a_kill_on_close_job));
        using var launch = new Launch();
        using var job = new ScriptHarnessWindowsProcessFixture.OuterJob(suspendSentinel: true);
        using var supervisor = job.StartAssigned(QualificationDetach.CommandLine(launch.SupervisorArguments()));
        try
        {
            supervisor.Join(TimeSpan.FromSeconds(10));
            supervisor.ReadProbeExit()!.Value.ExitCode.ShouldBe(1);
            var identity = launch.Read("supervisor-identity.json");
            identity["pid"]!.GetValue<int>().ShouldBe(supervisor.Pid);
            identity["job"]!.GetValue<string>().ShouldBe("kill-on-close");
            (identity["jobLimitFlags"]!.GetValue<int>() & 0x2000).ShouldBe(0x2000);
            File.ReadAllText(launch.FileInTask("supervisor.log")).ShouldContain("REFUSED job=kill-on-close");
            File.Exists(launch.FileInTask("launch-child.json")).ShouldBeFalse();
            job.Contains(job.Sentinel).ShouldBeTrue();
            job.Sentinel.Executing().ShouldBeTrue();
            job.Handle.Dispose();
            job.Sentinel.Join(TimeSpan.FromSeconds(5));
            job.Sentinel.Executing().ShouldBeFalse("the suspended control cannot exit on its own");
        }
        finally
        {
            if (supervisor.Executing()) supervisor.Terminate();
            supervisor.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Windows_accepts_outside_every_job()
    {
        WindowsUnitSkipRoster.SkipOnLinux(nameof(QualificationJobTests), nameof(Windows_accepts_outside_every_job));
        using var launch = new Launch();
        // The Windows test host itself runs in a job. Use the operator's CIM route for this fixture only.
        // Join the supervisor, which waits for its own harmless launch child before exiting.
        var script = "$ErrorActionPreference='Stop'\n"
            + "$r = " + QualificationStartSupervisor.OutsideCommand(launch.SupervisorArguments(), launch.Options.TaskRoot) + "\n"
            + "if ($r.ReturnValue) { throw 'supervisor creation failed' }\n"
            + "$p = Get-Process -Id $r.ProcessId -ErrorAction SilentlyContinue\n"
            + "if ($p) { try {\n"
            + "  if (!$p.WaitForExit(15000)) { $p.Kill($true); if (!$p.WaitForExit(5000)) { throw 'join failed' }; throw 'supervisor timeout' }\n"
            + "  if ($p.ExitCode) { throw 'supervisor refused' }\n"
            + "} finally { $p.Dispose() } }\n"
            + "Write-Output $r.ProcessId";
        var host = NightlyHost.Production(TextWriter.Null, TextWriter.Null);
        host.Qualification.ShouldBeOfType<QualificationOs>();
        var result = host.Launch(new NightlyLaunch(ScriptHarnessProcessFixture.ResolveInstalledPowerShell(),
            ["-NoProfile", "-NonInteractive", "-Command", script], launch.Options.TaskRoot, TimeoutMilliseconds: 30000, CaptureOutput: true));
        result.ExitCode.ShouldBe(0);
        var identity = launch.Read("supervisor-identity.json");
        identity["pid"]!.GetValue<int>().ShouldBe(int.Parse(result.StandardOutputText.Trim()));
        identity["job"]!.GetValue<string>().ShouldBe("none");
        launch.Read("launch-child.json")["runId"]!.GetValue<string>().ShouldBe(Run);
        File.ReadAllText(launch.FileInTask("commission-exit.txt")).Trim().ShouldBe("2");
        File.ReadAllText(launch.FileInTask("commission-console.log")).ShouldContain("expectedSha");
    }
}
