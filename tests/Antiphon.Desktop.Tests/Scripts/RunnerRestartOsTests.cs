using System.Diagnostics;
using System.IO.Abstractions;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-0420: the production platform of the desktop runner restart (Antiphon.Nightly.RunnerRestartOs, the C# of
/// New-RunnerRestartPlatform in the deleted scripts/session-runner-restart-health.ps1; unit 30 of the 2026-11-22 plan) on a
/// temporary checkout root: the PID census and its refusals, control fakes, probes against loopback stubs, and this
/// process's identity. The single-process stop uses a test-owned child waiting on stdin.
/// The rows of the deleted RunnerRestartScriptCompatibilityTests that drove the real platform from a
/// PowerShell entry keep their names where their subject stayed (the call-operator scope case is now the identity guard).
/// The runner port 17204 is never contacted.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class RunnerRestartOsTests
{
    /// <summary>A production platform with members replaced, as the PowerShell cases replaced the platform's closures.</summary>
    private sealed class PartialPlatform : IRunnerRestartPlatform
    {
        private readonly IRunnerRestartPlatform _inner;

        public PartialPlatform(IRunnerRestartPlatform inner)
        {
            _inner = inner;
            OnProbe = inner.Probe;
            OnProbeBuild = inner.ProbeBuild;
            OnIdentity = inner.Identity;
            OnVerify = inner.Verify;
            OnCensus = inner.Census;
            OnControl = inner.Control;
        }

        public Func<double, RunnerProbeResult> OnProbe { get; set; }
        public Func<JsonNode?> OnProbeBuild { get; set; }
        public Func<RunnerProcessIdentity?> OnIdentity { get; set; }
        public Func<RunnerProcessIdentity?, bool> OnVerify { get; set; }
        public Func<RunnerCensus> OnCensus { get; set; }
        public Action<string, RunnerProcessIdentity?> OnControl { get; set; }

        public double? CommandOrigin => _inner.CommandOrigin;
        public IFileSystem Files => _inner.Files;
        public string LogPath => _inner.LogPath;
        public double Now() => _inner.Now();
        public string Utc() => _inner.Utc();
        public void Sleep(double milliseconds) => _inner.Sleep(milliseconds);
        public RunnerProbeResult Probe(double budgetMilliseconds) => OnProbe(budgetMilliseconds);
        public JsonNode? ProbeBuild() => OnProbeBuild();
        public RunnerProcessIdentity? Identity() => OnIdentity();
        public bool Verify(RunnerProcessIdentity? identity) => OnVerify(identity!);
        public RunnerCensus Census() => OnCensus();
        public RunnerProcessIdentity? Process(int pid) => _inner.Process(pid);
        public void Control(string operation, RunnerProcessIdentity? identity) => OnControl(operation, identity);
    }

    private static NightlyHost Host(NightlyFixture fixture, QualificationTestHost? trees = null, INightlyLauncher? launcher = null,
        Action<TimeSpan>? sleep = null, FakeProcessTable? processes = null) => new()
    {
        Clock = new FakeTimeProvider(NightlyFixture.DefaultNow), Git = new FakeGit().Run, Launcher = launcher ?? new RecordingLauncher(),
        Processes = processes ?? new FakeProcessTable(), Probe = new FakeHostProbe(), Out = fixture.Out, Error = fixture.Error, Trace = TextWriter.Null,
        Qualification = trees ?? new QualificationTestHost(),
        Sleep = sleep ?? Thread.Sleep,
    };

    private static RunnerRestartOs Platform(NightlyFixture fixture, NightlyHost host, int port = RunnerRestartOs.RunnerPort, RunnerProcessSeams? seams = null) =>
        new(fixture.Root, host, new FileSystem(), Stopwatch.StartNew(), port, seams);

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Hung_http_response_is_canceled_at_wait_deadline(bool hang)
    {
        if (!hang && !OperatingSystem.IsWindows())
            Skip.Test("CARD-1669: a 200 reaches Identity, and RunnerProcesses.ListeningOwner reads the iphlpapi.dll TCP owner table, which exists only on Windows");
        using var fixture = NightlyFixture.Create("runner-restart-os");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clients = new List<TcpClient>();
        var requests = 0;
        var server = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(cts.Token);
                    lock (clients) clients.Add(client);
                    var buffer = new byte[4096];
                    var read = await client.GetStream().ReadAsync(buffer, cts.Token);
                    if (read == 0) continue;
                    Interlocked.Increment(ref requests);
                    accepted.TrySetResult();
                    if (!hang) await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), cts.Token);
                }
            }
            catch (Exception) when (cts.IsCancellationRequested) { }
        });
        try
        {
            var platform = new PartialPlatform(Platform(fixture, Host(fixture), port))
            {
                OnProbeBuild = () => null,
                OnCensus = () => new RunnerCensus(null, null),
                OnVerify = identity => identity?.Pid == Environment.ProcessId,
                OnControl = (_, _) => throw new InvalidOperationException("forbidden fixture mutation"),
            };
            var result = RunnerRestart.Restart(RunnerRestartOptions.Parse(["--wait-only", "--timeout-sec", "2"], fixture.Root), platform, TextWriter.Null);
            accepted.Task.IsCompletedSuccessfully.ShouldBeTrue("hung endpoint accepted actual health request");
            result.Outcome.ShouldBe(hang ? "wait-expired" : "healthy", result.ToJsonText());
            if (hang)
            {
                result.WaitElapsedMs!.Value.ShouldBeGreaterThanOrEqualTo(2000);
                result.WaitElapsedMs!.Value.ShouldBeLessThanOrEqualTo(3000);
            }
            using var after = new TcpClient();
            await after.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            var before = Volatile.Read(ref requests);
            await after.GetStream().WriteAsync(Encoding.ASCII.GetBytes("GET /health HTTP/1.1\r\nHost: localhost\r\n\r\n"), cts.Token);
            while (Volatile.Read(ref requests) <= before) await Task.Delay(10, cts.Token);
        }
        finally
        {
            cts.Cancel();
            listener.Stop();
            await server;
            lock (clients) foreach (var client in clients) client.Dispose();
        }
    }

    [Test]
    public void Missing_logs_is_an_absent_pid_without_creating_the_directory()
    {
        using var fixture = NightlyFixture.Create("runner-restart-os");
        var logs = fixture.PathOf("logs");
        Directory.Exists(logs).ShouldBeFalse("fixture must start without logs");
        var real = Platform(fixture, Host(fixture));
        var census = real.Census();
        census.Supervisor.ShouldBeNull("missing logs must mean absent PIDs");
        census.Wrapper.ShouldBeNull("missing logs must mean absent PIDs");
        Directory.Exists(logs).ShouldBeFalse("PID census created logs");

        var controls = new List<string>();
        var platform = new PartialPlatform(real)
        {
            OnControl = (operation, _) => controls.Add(operation),
            OnProbe = _ => new RunnerProbeResult(200, "fixture-healthy"),
            OnProbeBuild = () => null,
            OnIdentity = () => new RunnerProcessIdentity(Environment.ProcessId, "fixture", "fixture"),
            OnVerify = _ => true,
        };
        var result = RunnerRestart.Restart(RunnerRestartOptions.Parse(["--timeout-sec", "1"], fixture.Root), platform, TextWriter.Null);
        result.Outcome.ShouldBe("healthy", result.ToJsonText());
        controls.ShouldBe(["write-state", "stop-service", "start-task"]);
        Directory.Exists(logs).ShouldBeFalse();
    }

    [Test]
    [Arguments("directory")]
    [Arguments("locked")]
    [Arguments("invalid")]
    [Arguments("overflow")]
    [Arguments("zero")]
    [Arguments("wrapper-directory")]
    [Arguments("hard-directory")]
    [Arguments("hard-invalid")]
    [Arguments("wait-directory")]
    [Arguments("wait-invalid")]
    [Arguments("missing")]
    [Arguments("live")]
    public void Pid_read_errors_stop_restart_before_any_control(string state)
    {
        using var fixture = NightlyFixture.Create("runner-restart-os");
        var logs = Directory.CreateDirectory(fixture.PathOf("logs")).FullName;
        var pidPath = Path.Combine(logs, "session-runner.supervisor.pid");
        FileStream? held = null;
        switch (state.StartsWith("hard-", StringComparison.Ordinal) || state.StartsWith("wait-", StringComparison.Ordinal) ? state.Split('-')[^1] : state)
        {
            case "directory": Directory.CreateDirectory(pidPath); break;
            case "locked":
                File.WriteAllText(pidPath, Environment.ProcessId.ToString());
                held = new FileStream(pidPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                break;
            case "invalid": File.WriteAllText(pidPath, "not-a-pid"); break;
            case "overflow": File.WriteAllText(pidPath, "999999999999999999999"); break;
            case "zero": File.WriteAllText(pidPath, "0"); break;
            case "wrapper-directory":
                File.WriteAllText(pidPath, Environment.ProcessId.ToString());
                pidPath = Path.Combine(logs, "session-runner.service.pid");
                Directory.CreateDirectory(pidPath);
                break;
            case "live": File.WriteAllText(pidPath, Environment.ProcessId.ToString()); break;
        }
        RunnerRestartResult result;
        var controls = new List<string>();
        try
        {
            var platform = new PartialPlatform(Platform(fixture, Host(fixture)))
            {
                OnControl = (operation, _) => controls.Add(operation),
                OnProbe = _ => new RunnerProbeResult(200, "fixture-healthy"),
                OnProbeBuild = () => null,
                OnIdentity = () => new RunnerProcessIdentity(Environment.ProcessId, "fixture", "fixture"),
                OnVerify = _ => true,
            };
            string[] arguments = state.StartsWith("hard-", StringComparison.Ordinal) ? ["--timeout-sec", "1", "--hard"]
                : state.StartsWith("wait-", StringComparison.Ordinal) ? ["--timeout-sec", "1", "--wait-only"] : ["--timeout-sec", "1"];
            result = RunnerRestart.Restart(RunnerRestartOptions.Parse(arguments, fixture.Root), platform, TextWriter.Null);
        }
        finally
        {
            held?.Dispose();
        }
        var pidExists = File.Exists(pidPath) || Directory.Exists(pidPath);
        if (state is "missing" or "live")
        {
            result.Outcome.ShouldBe("healthy", result.ToJsonText());
            controls.ShouldBe(state == "missing" ? ["write-state", "stop-service", "start-task"] : ["write-state", "stop-service"]);
            pidExists.ShouldBe(state == "live");
        }
        else
        {
            result.Outcome.ShouldBe("action-failed", result.ToJsonText());
            result.ExitCode.ShouldBe(1);
            result.Error.ShouldNotBeNullOrWhiteSpace();
            controls.ShouldBeEmpty();
            pidExists.ShouldBeTrue();
        }
    }

    // Debug 4ca0643a (2026-11-12) was a PowerShell scope failure of the platform's closures under the call operator; the
    // C# platform has no such scope. What the case also proved stays: the census names the recorded supervisor, stop-service
    // leaves a runner at another executable path alone, a changed identity refuses the stop, and Verify accepts only this
    // checkout's Debug executable at the same start.
    [Test]
    public void Real_platform_stops_only_this_checkouts_runner_and_guards_identity()
    {
        using var fixture = NightlyFixture.Create("runner-restart-os");
        Directory.CreateDirectory(fixture.PathOf("logs"));
        File.WriteAllText(fixture.PathOf("logs", "session-runner.supervisor.pid"), Environment.ProcessId + Environment.NewLine);
        var listed = new List<string>();
        var seams = new RunnerProcessSeams
        {
            IdsByName = name =>
            {
                listed.Add(name);
                return name == "Antiphon.SessionRunner" ? [Environment.ProcessId] : [];
            },
        };
        var trees = new QualificationTestHost();
        var platform = Platform(fixture, Host(fixture, trees), seams: seams);

        platform.Census().Supervisor!.Pid.ShouldBe(Environment.ProcessId);
        platform.Control(RunnerRestartOperations.StopService, null);
        listed.ShouldContain("Antiphon.SessionRunner", "stop-service reached the process listing");
        trees.Stops.ShouldBeEmpty("this test host is not the checkout's Debug runner");
        Should.Throw<InvalidOperationException>(() => platform.Control(RunnerRestartOperations.StopSupervisor,
            new RunnerProcessIdentity(Environment.ProcessId, "2000-01-01T00:00:00.0000000Z", "synthetic"))).Message.ShouldBe("Process identity changed before stop");
        trees.Stops.ShouldBeEmpty();
        var me = platform.Process(Environment.ProcessId)!;
        platform.ExpectedExecutable.ShouldBe(Path.GetFullPath(Path.Combine(fixture.Root, "src", "Antiphon.SessionRunner", "bin", "Debug", "net9.0", "Antiphon.SessionRunner.exe")));
        platform.Verify(me with { Path = platform.ExpectedExecutable }).ShouldBeTrue();
        platform.Verify(me).ShouldBeFalse("another executable path is not this checkout's runner");
        platform.Verify(me with { Path = platform.ExpectedExecutable, StartTimeUtc = "2000-01-01T00:00:00.0000000Z" }).ShouldBeFalse("a reused id is not the same process");
        platform.Verify(null!).ShouldBeFalse();
    }

    [Test]
    public void A_runner_at_this_checkouts_path_is_stopped_by_tree_and_a_failed_stop_of_a_live_one_refuses()
    {
        using var fixture = NightlyFixture.Create("runner-restart-os");
        var expected = Path.GetFullPath(Path.Combine(fixture.Root, "src", "Antiphon.SessionRunner", "bin", "Debug", "net9.0", "Antiphon.SessionRunner.exe"));
        var alive = true;
        var seams = new RunnerProcessSeams
        {
            IdsByName = name => name == "Antiphon.SessionRunner" ? [4100, 4200] : [],
            Identity = pid => pid switch
            {
                4100 => alive ? new RunnerProcessIdentity(4100, "2026-11-24T08:00:00.0000000Z", expected.ToUpperInvariant()) : null,
                4200 => new RunnerProcessIdentity(4200, "2026-11-24T08:00:00.0000000Z", @"C:\elsewhere\Antiphon.SessionRunner.exe"),
                _ => null,
            },
        };
        var trees = new QualificationTestHost();
        var platform = Platform(fixture, Host(fixture, trees), seams: seams);
        platform.Control(RunnerRestartOperations.StopService, null);
        trees.Stops.ShouldBe([4100], "the path compare ignores case, and the foreign runner is left alone");

        trees.OnStop = pid => new QualificationTreeStop(false, "taskkill-exit-128", QualificationTreeStop.CommandFor(pid));
        Should.Throw<InvalidOperationException>(() => platform.Control(RunnerRestartOperations.StopService, null)).Message.ShouldBe("taskkill failed (taskkill-exit-128)");
        trees.OnStop = pid =>
        {
            alive = false;
            return new QualificationTreeStop(false, "taskkill-exit-128", QualificationTreeStop.CommandFor(pid));
        };
        platform.Control(RunnerRestartOperations.StopService, null);
        trees.Stops.ShouldBe([4100, 4100, 4100], "a failed stop of a process that is gone is no failure");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void Hard_restart_refuses_unproven_ownership_before_any_change(bool stalePid)
    {
        using var fixture = NightlyFixture.Create("runner-restart-os");
        Directory.CreateDirectory(fixture.PathOf("logs"));
        var supervisor = fixture.PathOf("logs", "session-runner.supervisor.pid");
        if (stalePid) File.WriteAllText(supervisor, "40848");
        var service = fixture.PathOf("logs", "session-runner.service.pid");
        File.WriteAllText(service, "69828");
        var trees = new QualificationTestHost();
        var task = new RecordingLauncher();
        var seams = new RunnerProcessSeams
        {
            Identity = pid => new RunnerProcessIdentity(pid, "2026-12-19T01:00:00.0000000Z", "Antiphon.PtyHost.exe"),
            ListeningOwner = _ => 1234,
            TaskState = () => "State=Running",
            StopRunner = _ => throw new ShouldAssertException("unproved stop"),
            IdsByName = _ => [],
        };
        using var http = LoopbackHttpStub.Start(("/health", 200));
        var platform = Platform(fixture, Host(fixture, trees, task), http.Port, seams);
        var result = RunnerRestart.Restart(new RunnerRestartOptions { Hard = true, TimeoutSec = 1 }, platform, fixture.Out);

        trees.Stops.ShouldBeEmpty("a PID file is not proof of ownership");
        task.Launches.ShouldBeEmpty();
        File.Exists(fixture.PathOf("logs", "session-runner.state")).ShouldBeFalse();
        File.Exists(supervisor).ShouldBe(stalePid);
        File.ReadAllText(service).ShouldBe("69828");
        result.Outcome.ShouldBe("action-failed");
        result.Error.ShouldContain("install-autostart --no-apphost");
    }

    [Test]
    [Arguments("missing")]
    [Arguments("recorded")]
    [Arguments("ready-after-install")]
    [Arguments("apphost-recorded")]
    [Arguments("task-with-apphost-recorded")]
    [Arguments("apphost-missing")]
    [Arguments("foreign-cli")]
    [Arguments("wrong-command")]
    [Arguments("wrong-launcher")]
    [Arguments("stale-launcher-file")]
    [Arguments("stale-wrapper-file")]
    [Arguments("reused-parent")]
    [Arguments("unknown-task")]
    [Arguments("still-running")]
    [Arguments("unproved-replacement")]
    public void Hard_restart_checks_the_chain_and_stops_only_the_runner(string scenario)
    {
        using var fixture = NightlyFixture.Create("runner-restart-os");
        using var http = LoopbackHttpStub.Start(("/health", 200));
        var trees = new QualificationTestHost();
        var state = fixture.PathOf("logs", "session-runner.state");
        var pid = fixture.PathOf("logs", "session-runner.supervisor.pid");
        var wrapper = fixture.PathOf("logs", "session-runner.service.pid");
        Directory.CreateDirectory(fixture.PathOf("logs"));
        var appHostOwnsRunner = scenario is "apphost-recorded" or "apphost-missing";
        var appHostPid = appHostOwnsRunner ? 69828 : scenario == "task-with-apphost-recorded" ? 18 : 0;
        var ready = appHostOwnsRunner || scenario == "ready-after-install";
        var started = false;
        var stopped = new List<int>();
        var processes = new FakeProcessTable();
        var table = new Dictionary<int, RunnerProcessIdentity>();
        var task = new RecordingLauncher(_ =>
        {
            ready.ShouldBeTrue();
            processes.IsAlive(appHostPid).ShouldBeFalse("Ready can precede AppHost launcher exit");
            File.ReadAllText(state).Trim().ShouldBe("running");
            File.Exists(pid).ShouldBeFalse();
            started = true;
            File.WriteAllText(pid, "21");
            File.WriteAllText(wrapper, "25");
            return new NightlyLaunchResult { ExitCode = 0 };
        });
        var host = Host(fixture, trees, task, _ =>
        {
            if (appHostPid == 0 || started) return;
            stopped.ShouldBe([16]);
            File.ReadAllText(state).Trim().ShouldBe("stopped");
            table.Remove(appHostPid);
            processes.Exit(appHostPid);
        }, processes);
        var expected = fixture.PathOf("src", "Antiphon.SessionRunner", "bin", "Debug", "net9.0", "Antiphon.SessionRunner.exe");
        void Add(int id, string path, int parent, DateTime start)
        {
            table[id] = new RunnerProcessIdentity(id, start.ToString("o"), path);
            if (parent != 0) processes.SetParent(id, parent, DateTime.Parse(table[parent].StartTimeUtc).ToUniversalTime());
        }
        var now = NightlyFixture.DefaultNow.UtcDateTime;
        var old = now.AddDays(-12);
        Add(69828, "pwsh.exe", 0, old);
        Add(14, "dotnet.exe", 69828, scenario == "reused-parent" ? now : old.AddSeconds(1));
        Add(15, "cmd.exe", 14, old.AddSeconds(2));
        Add(16, expected, 15, old.AddSeconds(3));
        Add(17, "Antiphon.PtyHost.exe", 0, old);
        Add(21, "powershell.exe", 0, now);
        Add(22, "cmd.exe", 21, now.AddSeconds(1));
        Add(23, "dotnet.exe", 22, now.AddSeconds(2));
        Add(24, "dotnet.exe", 23, now.AddSeconds(3));
        Add(25, "cmd.exe", 24, now.AddSeconds(4));
        Add(26, expected, 25, now.AddSeconds(5));
        if (scenario == "ready-after-install")
        {
            // The installer ended the task. Only its orphaned wrapper and listener remain.
            table.Remove(14);
            table.Remove(69828);
            processes.Exit(14);
        }
        if (scenario is "recorded" or "apphost-recorded") File.WriteAllText(pid, "69828");
        if (scenario == "stale-launcher-file") File.WriteAllText(pid, "17");
        File.WriteAllText(wrapper, scenario == "stale-wrapper-file" ? "17" : "15");
        var dll = fixture.PathOf("bin-launcher", "antiphon-scripts", new string('a', 24), "Antiphon.Scripts.dll");
        var command = "dotnet exec \"" + dll + "\" autostart-session-runner --supervisor-pid ";
        trees.CommandLines[14] = scenario switch
        {
            "foreign-cli" => command.Replace(fixture.Root, fixture.Root + "-other") + "69828",
            "wrong-command" => command.Replace("autostart-session-runner", "some-other-command") + "69828",
            "wrong-launcher" => command + "17",
            _ => command + "69828",
        };
        var project = fixture.PathOf("src", "Antiphon.SessionRunner");
        var log = fixture.PathOf("logs", "session-runner.log");
        if (appHostOwnsRunner)
            trees.CommandLines[14] = QualificationDetach.CommandLine(["dotnet", "exec", dll, "run-daemon",
                "--name", "session-runner", "--work-dir", project, "--exe", expected,
                "--exe-args", " --urls http://localhost:17204", "--log-file", log,
                "--service-pid-file", wrapper, "--state-file", state, "--build-project-dir", project,
                "--log-max-mb", "20", "--log-retain-days", "5", "--log-retain-count", "10", "--supervisor-pid", "69828"]);
        if (scenario == "task-with-apphost-recorded")
        {
            Add(18, "pwsh.exe", 0, old.AddSeconds(6));
            File.WriteAllText(pid, "18");
            var script = fixture.PathOf("scripts", "run-daemon.ps1");
            trees.CommandLines[18] = $"pwsh.exe -NonInteractive -NoProfile -File \"{script}\" -Name \"session-runner\""
                + $" -WorkDir \"{project}\" -Exe \"{expected}\" -ExeArgs \" --urls http://localhost:17204\" -LogFile \"{log}\""
                + $" -ServicePidFile \"{wrapper}\" -StateFile \"{state}\" -BuildProjectDir \"{project}\"";
        }
        if (scenario != "unproved-replacement") trees.CommandLines[24] = command + "21";
        var seams = new RunnerProcessSeams
        {
            Identity = id => table.GetValueOrDefault(id),
            TaskState = () => scenario == "unknown-task" ? "Unknown" : ready && !started ? "State=Ready" : "State=Running",
            IdsByName = _ => throw new InvalidOperationException("no process sweep"),
            ListeningOwner = _ => started ? 26 : 16,
            Priority = id => id == 24 ? "Normal" : "BelowNormal",
            StopRunner = runner =>
            {
                stopped.Add(runner.Pid);
                File.ReadAllText(state).Trim().ShouldBe(scenario == "ready-after-install" ? "running" : "stopped");
                ready = scenario != "still-running";
            },
        };
        var platform = Platform(fixture, host, http.Port, seams);
        var result = RunnerRestart.Restart(new RunnerRestartOptions { Hard = true, TimeoutSec = 1 }, platform, fixture.Out);
        trees.Stops.ShouldBeEmpty("no taskkill tree can reach a session");
        if (appHostPid != 0 || scenario is "missing" or "recorded" or "ready-after-install" or "unproved-replacement")
        {
            stopped.ShouldBe([16], result.ToJsonText());
            task.Launches.Count.ShouldBe(1, result.ToJsonText());
            if (scenario == "unproved-replacement")
            {
                result.Outcome.ShouldBe("wait-failed");
                result.ExitCode.ShouldBe(1);
                result.Supervisor.ShouldBeNull();
                return;
            }
            result.ExitCode.ShouldBe(0, result.ToJsonText());
            var supervisor = result.ToJson()["supervisor"]!;
            supervisor["pid"]!.GetValue<int>().ShouldBe(24);
            supervisor["startTimeUtc"]!.GetValue<string>().ShouldBe(table[24].StartTimeUtc);
            supervisor["priority"]!.GetValue<string>().ShouldBe("Normal");
            result.SupervisorAlive.ShouldBe(true);
            fixture.Out.ToString().ShouldContain("Supervisor PID 24");
        }
        else
        {
            result.Outcome.ShouldBe("action-failed", result.ToJsonText());
            result.Error.ShouldContain("install-autostart --no-apphost");
            result.Error.ShouldContain("restart-session-runner --hard");
            task.Launches.ShouldBeEmpty();
            if (scenario == "still-running")
            {
                stopped.ShouldBe([16]);
                result.Error.ShouldContain("runner was stopped");
                File.ReadAllText(state).Trim().ShouldBe("running");
            }
            else
            {
                stopped.ShouldBeEmpty();
                if (scenario == "stale-launcher-file") result.Error.ShouldContain("logs\\session-runner.state");
                File.Exists(state).ShouldBeFalse();
            }
            File.Exists(wrapper).ShouldBeTrue();
        }
    }

    [Test]
    public void Controls_write_the_state_delete_the_pids_and_start_the_logon_task()
    {
        using var fixture = NightlyFixture.Create("runner-restart-os");
        var launcher = new RecordingLauncher(_ => new NightlyLaunchResult { ExitCode = 0 });
        var platform = Platform(fixture, Host(fixture, launcher: launcher));

        platform.Control(RunnerRestartOperations.WriteState, null);
        File.ReadAllText(fixture.PathOf("logs", "session-runner.state")).ShouldBe("running" + Environment.NewLine);
        File.ReadAllBytes(fixture.PathOf("logs", "session-runner.state"))[0].ShouldBe((byte)'r', "no byte order mark");

        File.WriteAllText(fixture.PathOf("logs", "session-runner.service.pid"), "1");
        File.WriteAllText(fixture.PathOf("logs", "session-runner.supervisor.pid"), "2");
        platform.Control(RunnerRestartOperations.DeletePids, null);
        File.Exists(fixture.PathOf("logs", "session-runner.service.pid")).ShouldBeFalse();
        File.Exists(fixture.PathOf("logs", "session-runner.supervisor.pid")).ShouldBeFalse();
        platform.Control(RunnerRestartOperations.DeletePids, null);

        platform.Control(RunnerRestartOperations.StartTask, null);
        var start = launcher.Launches.ShouldHaveSingleItem();
        (start.FileName, start.CaptureOutput, start.Custody).ShouldBe(("schtasks.exe", true, NightlyCustody.Watched));
        start.Arguments.ShouldBe(["/Run", "/TN", "Antiphon Session Runner"]);

        var missing = Platform(fixture, Host(fixture, launcher: new RecordingLauncher(_ => new NightlyLaunchResult
        {
            ExitCode = 1, LogText = "\nERROR: The system cannot find the file specified.\n",
        })));
        Should.Throw<InvalidOperationException>(() => missing.Control(RunnerRestartOperations.StartTask, null))
            .Message.ShouldBe("schtasks /Run /TN \"Antiphon Session Runner\" exited 1: ERROR: The system cannot find the file specified.");
        Should.Throw<InvalidOperationException>(() => platform.Control("restart-everything", null)).Message.ShouldBe("Unknown control operation restart-everything");
    }

    // CARD-2436 D-6: the local runner list (GET /sessions) and the server's stale-admission preview gate --kill-sessions.
    private static readonly RunnerProcessSeams PtyHosts = new()
    {
        IdsByName = name => name == "Antiphon.PtyHost" ? [5100, 5200] : [],
        Identity = pid => pid is 5100 or 5200 ? new RunnerProcessIdentity(pid, "2026-11-24T08:00:00.0000000Z", @"C:\any\Antiphon.PtyHost.exe") : null,
    };

    private readonly record struct ListedSessions(string Body, string[] Ids);

    private static ListedSessions LiveSessions(params TimeSpan[] ages)
    {
        var ids = ages.Select(_ => Guid.NewGuid().ToString("D")).ToArray();
        var nodes = ages.Select((age, index) => (JsonNode)new JsonObject
        {
            ["sessionId"] = ids[index],
            ["startedAt"] = (NightlyFixture.DefaultNow - age).UtcDateTime.ToString("O"),
            ["status"] = "Running",
        }).ToList();
        nodes.Add(new JsonObject
        {
            ["sessionId"] = Guid.NewGuid().ToString("D"),
            ["startedAt"] = NightlyFixture.DefaultNow.UtcDateTime.ToString("O"),
            ["status"] = "Exited",
        });
        return new ListedSessions(new JsonArray(nodes.ToArray()).ToJsonString(), ids);
    }

    private static string LiveList(params TimeSpan[] ages) => LiveSessions(ages).Body;

    private static RecordingOperatorHttp Server(bool admitted, params string[] refusals) =>
        Server(admitted, admittedIds: null, refusals);

    private static RecordingOperatorHttp Server(bool admitted, IReadOnlyList<string>? admittedIds, params string[] refusals) =>
        CensusServer(admitted, true, admittedIds?.Select(id => (Id: id, Refusal: (string?)null)).ToArray(), refusals);

    // inventoryAvailable null omits the property. A session refusal of null omits that property (a null refusal).
    private static RecordingOperatorHttp CensusServer(bool admitted, bool? inventoryAvailable,
        IReadOnlyList<(string Id, string? Refusal)>? sessions, params string[] refusals)
    {
        var sessionNodes = new JsonArray();
        if (sessions != null)
        {
            foreach (var session in sessions)
            {
                var node = new JsonObject { ["sessionId"] = session.Id };
                if (session.Refusal != null)
                    node["refusal"] = session.Refusal;
                sessionNodes.Add(node);
            }
        }
        var body = new JsonObject
        {
            ["operationId"] = "c2436" + new string('a', 32),
            ["admitted"] = admitted,
            ["refusals"] = new JsonArray(refusals.Select(text => (JsonNode)JsonValue.Create(text)!).ToArray()),
            ["sessions"] = sessionNodes,
        };
        if (inventoryAvailable is bool available)
            body["inventoryAvailable"] = available;
        return new(_ => new(200, body.ToJsonString()));
    }

    private static RunnerKillSessionsGate Gate(NightlyFixture fixture, RecordingOperatorHttp server, bool allowYounger = false)
    {
        var token = Path.Combine(fixture.Root, "operator-token");
        File.WriteAllText(token, "operator-secret\n");
        return new RunnerKillSessionsGate
        {
            ServerApi = "http://127.0.0.1:17202/", OperatorTokenFile = token, AllowYounger = allowYounger, ServerHttp = server.Transport,
        };
    }

    private static RunnerRestartOs KillPlatform(NightlyFixture fixture, NightlyHost host, int port, RunnerKillSessionsGate gate) =>
        new(fixture.Root, host, new FileSystem(), Stopwatch.StartNew(), port, PtyHosts, gate);

    [Test]
    public void Kill_sessions_posts_kill_all_then_stops_every_pty_host_and_says_when_the_endpoint_failed()
    {
        using var fixture = NightlyFixture.Create("runner-restart-os");
        var trees = new QualificationTestHost();
        var live = LiveSessions(TimeSpan.FromHours(30));
        var server = Server(admitted: true, admittedIds: live.Ids);
        using (var stub = LoopbackHttpStub.Start(("/sessions", live.Body), ("/sessions/kill-all", "{}")))
        {
            KillPlatform(fixture, Host(fixture, trees), stub.Port, Gate(fixture, server)).Control(RunnerRestartOperations.KillSessions, null);
            stub.Stop().ShouldBe(["GET /sessions HTTP/1.1", "POST /sessions/kill-all HTTP/1.1"]);
        }
        trees.Stops.ShouldBe([5100, 5200]);
        fixture.Out.ToString().ShouldNotContain("kill-all endpoint unavailable");
        var preview = server.Calls.ShouldHaveSingleItem();
        preview.Path.ShouldBe("/api/session-runners/local/retire");
        preview.Headers["X-Antiphon-Operator-Token"].ShouldBe("operator-secret");
        using (var body = System.Text.Json.JsonDocument.Parse(preview.Body!))
        {
            body.RootElement.GetProperty("dryRun").GetBoolean().ShouldBeTrue("the desktop only previews; it never applies or force-retires");
            body.RootElement.GetProperty("admission").GetString().ShouldBe("stale");
            body.RootElement.TryGetProperty("operationId", out _).ShouldBeFalse();
        }

        var again = LiveSessions(TimeSpan.FromHours(30));
        using (var refusing = LoopbackHttpStub.Start(("/sessions", again.Body), ("/sessions/kill-all", 500)))
        {
            KillPlatform(fixture, Host(fixture, trees), refusing.Port, Gate(fixture, Server(admitted: true, admittedIds: again.Ids))).Control(RunnerRestartOperations.KillSessions, null);
        }
        fixture.Out.ToString().ShouldContain("kill-all endpoint unavailable; checking detached pty-host stragglers.");
        trees.Stops.ShouldBe([5100, 5200, 5100, 5200]);
    }

    [Test]
    public void Kill_sessions_refuses_a_session_younger_than_one_day()
    {
        using var fixture = NightlyFixture.Create("runner-restart-os");
        var trees = new QualificationTestHost();
        using (var stub = LoopbackHttpStub.Start(("/sessions", LiveList(TimeSpan.FromHours(30), TimeSpan.FromHours(2))), ("/sessions/kill-all", "{}")))
        {
            // The server stub admits, so only the local age gate stands between a young session and kill-all.
            Should.Throw<InvalidOperationException>(() => KillPlatform(fixture, Host(fixture, trees), stub.Port, Gate(fixture, Server(admitted: true)))
                .Control(RunnerRestartOperations.KillSessions, null)).Message.ShouldContain("under 24 hours");
            stub.Stop().ShouldBe(["GET /sessions HTTP/1.1"], "a young session posts no kill-all");
        }
        trees.Stops.ShouldBeEmpty("a young session stops no pty host");

        using (var stub = LoopbackHttpStub.Start(("/sessions", LiveList(TimeSpan.FromHours(30))), ("/sessions/kill-all", "{}")))
        {
            Should.Throw<InvalidOperationException>(() => KillPlatform(fixture, Host(fixture, trees), stub.Port,
                    Gate(fixture, Server(admitted: false, "session x task y is Blocked"))).Control(RunnerRestartOperations.KillSessions, null))
                .Message.ShouldContain("is Blocked");
            stub.Stop().ShouldBe(["GET /sessions HTTP/1.1"], "a census the server does not admit posts no kill-all");
        }
        trees.Stops.ShouldBeEmpty();

        var admittedYoung = LiveSessions(TimeSpan.FromHours(2));
        using (var stub = LoopbackHttpStub.Start(("/sessions", admittedYoung.Body), ("/sessions/kill-all", "{}")))
        {
            var server = Server(admitted: true, admittedIds: admittedYoung.Ids);
            KillPlatform(fixture, Host(fixture, trees), stub.Port, Gate(fixture, server, allowYounger: true)).Control(RunnerRestartOperations.KillSessions, null);
            stub.Stop().ShouldBe(["GET /sessions HTTP/1.1", "POST /sessions/kill-all HTTP/1.1"]);
            using var body = System.Text.Json.JsonDocument.Parse(server.Calls.ShouldHaveSingleItem().Body!);
            body.RootElement.GetProperty("allowYounger").GetBoolean().ShouldBeTrue("--allow-younger is recorded on the preview");
        }
        trees.Stops.ShouldBe([5100, 5200]);
    }

    [Test]
    public void Kill_sessions_refuses_when_the_server_census_cannot_be_read()
    {
        using var fixture = NightlyFixture.Create("runner-restart-os");
        var trees = new QualificationTestHost();
        var down = new RecordingOperatorHttp(_ => throw new HttpRequestException("connection refused"));
        using (var stub = LoopbackHttpStub.Start(("/sessions", LiveList(TimeSpan.FromHours(30))), ("/sessions/kill-all", "{}")))
        {
            Should.Throw<InvalidOperationException>(() => KillPlatform(fixture, Host(fixture, trees), stub.Port, Gate(fixture, down))
                .Control(RunnerRestartOperations.KillSessions, null)).Message.ShouldContain("could not be read");
            stub.Stop().ShouldBe(["GET /sessions HTTP/1.1"], "an unreadable server census posts no kill-all");
        }
        trees.Stops.ShouldBeEmpty();

        using (var stub = LoopbackHttpStub.Start(("/sessions", LiveList(TimeSpan.FromHours(30), TimeSpan.FromHours(2))), ("/sessions/kill-all", "{}")))
        {
            Should.Throw<InvalidOperationException>(() => KillPlatform(fixture, Host(fixture, trees), stub.Port,
                Gate(fixture, new RecordingOperatorHttp(_ => new(503, "")), allowYounger: true)).Control(RunnerRestartOperations.KillSessions, null))
                .Message.ShouldContain("under 24 hours");
            stub.Stop().ShouldBe(["GET /sessions HTTP/1.1"], "the outage bypass still applies the local age gate");
        }
        trees.Stops.ShouldBeEmpty();
        fixture.Out.ToString().ShouldNotContain(RunnerKillSessionsGate.UncheckedLine);

        using (var stub = LoopbackHttpStub.Start(("/sessions", LiveList(TimeSpan.FromHours(30))), ("/sessions/kill-all", "{}")))
        {
            KillPlatform(fixture, Host(fixture, trees), stub.Port, Gate(fixture, down, allowYounger: true)).Control(RunnerRestartOperations.KillSessions, null);
            stub.Stop().ShouldBe(["GET /sessions HTTP/1.1", "POST /sessions/kill-all HTTP/1.1"]);
        }
        trees.Stops.ShouldBe([5100, 5200]);
        fixture.Out.ToString().ShouldContain(RunnerKillSessionsGate.UncheckedLine, Case.Sensitive,
            "the outage bypass says idle, blocked, unpublished and AlwaysOn were not checked");
    }

    [Test]
    public void Kill_sessions_refuses_an_unread_inventory_and_kills_only_previewed_sessions()
    {
        using var fixture = NightlyFixture.Create("runner-restart-os");
        var trees = new QualificationTestHost();
        var old = LiveSessions(TimeSpan.FromHours(30));
        using (var stub = LoopbackHttpStub.Start(("/sessions", old.Body), ("/sessions/kill-all", "{}")))
        {
            Should.Throw<InvalidOperationException>(() => KillPlatform(fixture, Host(fixture, trees), stub.Port,
                    Gate(fixture, CensusServer(admitted: true, inventoryAvailable: false, sessions: [(old.Ids[0], null)])))
                .Control(RunnerRestartOperations.KillSessions, null)).Message.ShouldContain("could not be read");
            stub.Stop().ShouldBe(["GET /sessions HTTP/1.1"], "inventoryAvailable false is an unread census and posts no kill-all");
        }
        trees.Stops.ShouldBeEmpty();

        using (var stub = LoopbackHttpStub.Start(("/sessions", old.Body), ("/sessions/kill-all", "{}")))
        {
            Should.Throw<InvalidOperationException>(() => KillPlatform(fixture, Host(fixture, trees), stub.Port,
                    Gate(fixture, CensusServer(admitted: true, inventoryAvailable: null, sessions: [(old.Ids[0], null)])))
                .Control(RunnerRestartOperations.KillSessions, null)).Message.ShouldContain("could not be read");
            stub.Stop().ShouldBe(["GET /sessions HTTP/1.1"], "a preview that omits inventoryAvailable is an unread census");
        }
        trees.Stops.ShouldBeEmpty();

        var pair = LiveSessions(TimeSpan.FromHours(30), TimeSpan.FromHours(40));
        using (var stub = LoopbackHttpStub.Start(("/sessions", pair.Body), ("/sessions/kill-all", "{}")))
        {
            Should.Throw<InvalidOperationException>(() => KillPlatform(fixture, Host(fixture, trees), stub.Port,
                    Gate(fixture, CensusServer(admitted: true, inventoryAvailable: true, sessions: [(pair.Ids[0], null)])))
                .Control(RunnerRestartOperations.KillSessions, null)).Message.ShouldContain(pair.Ids[1]);
            stub.Stop().ShouldBe(["GET /sessions HTTP/1.1"], "a local session the preview did not list is not killed");
        }
        trees.Stops.ShouldBeEmpty();

        using (var stub = LoopbackHttpStub.Start(("/sessions", old.Body), ("/sessions/kill-all", "{}")))
        {
            Should.Throw<InvalidOperationException>(() => KillPlatform(fixture, Host(fixture, trees), stub.Port,
                    Gate(fixture, CensusServer(admitted: true, inventoryAvailable: true, sessions: [(old.Ids[0], "session is blocked")])))
                .Control(RunnerRestartOperations.KillSessions, null)).Message.ShouldContain("null refusal");
            stub.Stop().ShouldBe(["GET /sessions HTTP/1.1"], "a listed session with a refusal is not killed");
        }
        trees.Stops.ShouldBeEmpty();
        fixture.Out.ToString().ShouldNotContain(RunnerKillSessionsGate.UncheckedLine);

        using (var stub = LoopbackHttpStub.Start(("/sessions", old.Body), ("/sessions/kill-all", "{}")))
        {
            KillPlatform(fixture, Host(fixture, trees), stub.Port,
                Gate(fixture, CensusServer(admitted: true, inventoryAvailable: false, sessions: [(old.Ids[0], null)]), allowYounger: true))
                .Control(RunnerRestartOperations.KillSessions, null);
            stub.Stop().ShouldBe(["GET /sessions HTTP/1.1", "POST /sessions/kill-all HTTP/1.1"]);
        }
        trees.Stops.ShouldBe([5100, 5200]);
        fixture.Out.ToString().ShouldContain(RunnerKillSessionsGate.UncheckedLine, Case.Sensitive,
            "an unread inventory reuses the unreadable-server bypass");
    }

    [Test]
    public void Probes_answer_the_health_status_and_the_build_document()
    {
        using var fixture = NightlyFixture.Create("runner-restart-os");
        using (var stub = LoopbackHttpStub.Start(("/health", 503), ("/capabilities", """{"build":{"commitSha":"abc"}}""")))
        {
            var platform = Platform(fixture, Host(fixture), stub.Port);
            platform.Probe(2000).ShouldBe(new RunnerProbeResult(503, "http-503"));
            platform.ProbeBuild()!["build"]!["commitSha"]!.GetValue<string>().ShouldBe("abc");
        }
        using (var stub = LoopbackHttpStub.Start(("/capabilities", 500)))
            Platform(fixture, Host(fixture), stub.Port).ProbeBuild().ShouldBeNull();
        using (var stub = LoopbackHttpStub.Start(("/capabilities", "not json")))
            Platform(fixture, Host(fixture), stub.Port).ProbeBuild().ShouldBeNull();
        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        Platform(fixture, Host(fixture), port).Probe(1000).ShouldBe(new RunnerProbeResult(0, "transport-error-or-timeout"));
    }

    [Test]
    public void Single_process_stop_requires_the_original_start_time()
    {
        var windows = OperatingSystem.IsWindows();
        using var child = Process.Start(new ProcessStartInfo
        {
            FileName = windows ? "cmd.exe" : "/bin/cat",
            Arguments = windows ? "/d /q" : "",
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
        }).ShouldNotBeNull();
        try
        {
            var identity = RunnerProcesses.Identity(child.Id).ShouldNotBeNull();
            RunnerProcesses.Priority(child.Id).ShouldBe(child.PriorityClass.ToString());
            Should.Throw<InvalidOperationException>(() => RunnerProcesses.StopRunner(identity with { StartTimeUtc = "2000-01-01T00:00:00.0000000Z" }));
            child.HasExited.ShouldBeFalse();
            RunnerProcesses.StopRunner(identity);
            child.HasExited.ShouldBeTrue();
        }
        finally
        {
            child.StandardInput.Close();
            if (!child.WaitForExit(2000)) child.Kill();
            child.WaitForExit();
        }
    }

    [Test]
    public void This_process_has_an_identity_and_its_loopback_listener_an_owner()
    {
        var me = RunnerProcesses.Identity(Environment.ProcessId).ShouldNotBeNull();
        using (var current = Process.GetCurrentProcess())
        {
            RunnerRestart.TryUtc(me.StartTimeUtc, out var started).ShouldBeTrue();
            started.ShouldBe(current.StartTime.ToUniversalTime());
        }
        me.StartTimeUtc.ShouldEndWith("Z");
        if (OperatingSystem.IsWindows()) me.Path.ShouldBe(Environment.ProcessPath, StringCompareShould.IgnoreCase);
        RunnerProcesses.Identity(0).ShouldBeNull();
        RunnerProcesses.Identity(-1).ShouldBeNull();
        // CARD-2732: the restart looks processes up by name on the Windows desktop only. On Linux the apphost test host is
        // not found by its own name from inside itself (an outside lookup finds it), so the check stays Windows-only.
        if (OperatingSystem.IsWindows())
            RunnerProcesses.IdsByName(Path.GetFileNameWithoutExtension(Environment.ProcessPath!)).ShouldContain(Environment.ProcessId);
        if (!OperatingSystem.IsWindows())
        {
            RunnerProcesses.ListeningOwner(17204).ShouldBe(0);
            return;
        }
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            RunnerProcesses.ListeningOwner(((IPEndPoint)listener.LocalEndpoint).Port).ShouldBe(Environment.ProcessId);
        }
        finally
        {
            listener.Stop();
        }
    }
}
