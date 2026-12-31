using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.SessionRunner.Tests;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.E2E.Fixtures;

[Category("OptIn")]
[ParallelLimiter<ProcessSpawnLimit>]
public class IsolatedSessionRunnerTeardownTests
{
    private const string HostVariable = "ANTIPHON_C2903_HOST";

    [Test]
    public async Task Two_test_hosts_starting_together_keep_both_runner_directories()
    {
        // Each process must run its own once-per-process sweep. Start only the runner part
        // of the E2E fixture, with a private TestOutput shared by these two hosts.
        if (Environment.GetEnvironmentVariable(HostVariable) is { } signal)
        {
            var host = Path.GetFileName(signal);
            host.ShouldBeOneOf("first", "second");
            var root = Path.GetDirectoryName(signal)!;
            Path.GetFileName(root).ShouldStartWith("antiphon-c2903-");
            var first = Path.Combine(root, "first");
            var second = Path.Combine(root, "second");
            if (host == "second") WaitFor(first);

            // Port selection is after directory creation and before runner.json. Hold the
            // first start here until the second host has swept and reached the same point.
            int SelectPort()
            {
                if (host == "first" && !File.Exists(signal))
                {
                    var directory = Directory.GetDirectories(root, "run-*", SearchOption.AllDirectories).Single();
                    using var owner = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "owner.json")));
                    using var current = Process.GetCurrentProcess();
                    owner.RootElement.GetProperty("Pid").GetInt32().ShouldBe(current.Id);
                    owner.RootElement.GetProperty("ProcessStartTimeUtc").GetDateTime().ShouldBe(current.StartTime.ToUniversalTime());
                    Directory.SetLastWriteTimeUtc(directory, DateTime.UtcNow.AddDays(-1));
                }
                File.WriteAllText(signal, "");
                if (host == "first") WaitFor(second);
                return AntiphonAppFixture.GetRandomAvailablePort();
            }

            await using var runner = new IsolatedSessionRunner(SelectPort, root);
            await runner.StartAsync();
            await AssertListenerAsync(runner);
            return;
        }

        var workspace = Directory.CreateTempSubdirectory("antiphon-c2903-").FullName;
        try
        {
            using var span = TestTrace.ChunkSpan("two E2E hosts starting isolated runners");
            await Task.WhenAll(RunHostAsync(workspace, "first"), RunHostAsync(workspace, "second"));
            Directory.GetFiles(workspace, "runner.json", SearchOption.AllDirectories).Length.ShouldBe(2);
        }
        finally
        {
            ReadOnlyDirectory.Delete(workspace);
        }

        static void WaitFor(string signal) =>
            SpinWait.SpinUntil(() => File.Exists(signal), TimeSpan.FromSeconds(30))
                .ShouldBeTrue($"The other test host never reached {signal}");
    }

    private static async Task<int> AssertListenerAsync(IsolatedSessionRunner runner)
    {
        using var marker = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(runner.RunDirectory, "runner.json")));
        var pid = marker.RootElement.GetProperty("Pid").GetInt32();
        pid.ShouldBeGreaterThan(0);
        marker.RootElement.GetProperty("ProcessStartTimeUtc").GetDateTime().Kind.ShouldBe(DateTimeKind.Utc);
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        using var response = await client.GetAsync(runner.BaseUrl + "/health");
        response.EnsureSuccessStatusCode();
        response.Headers.GetValues("X-Antiphon-Runner-Pid").Single().ShouldBe(pid.ToString());
        return pid;
    }

    [Test]
    public async Task Occupied_port_retries_without_claiming_the_other_runner()
    {
        var root = Directory.CreateTempSubdirectory("antiphon-c2903-").FullName;
        try
        {
            // Two actual listeners are the subject here. Keep the first alive through the second's teardown.
            using var span = TestTrace.ChunkSpan("E2E isolated runner bind collision and teardown");
            await using var winner = new IsolatedSessionRunner(AntiphonAppFixture.GetRandomAvailablePort, root);
            await winner.StartAsync();
            var attempts = 0;
            string? firstOwner = null;
            int SelectPort()
            {
                var run = Directory.GetDirectories(root, "run-*", SearchOption.AllDirectories)
                    .Single(path => path != winner.RunDirectory);
                var path = Path.Combine(run, "owner.json");
                if (++attempts == 1)
                {
                    firstOwner = File.Exists(path) ? File.ReadAllText(path) : null;
                    return new Uri(winner.BaseUrl).Port;
                }
                File.ReadAllText(path).ShouldBe(firstOwner);
                File.Exists(Path.Combine(run, "runner.json")).ShouldBeFalse();
                return AntiphonAppFixture.GetRandomAvailablePort();
            }

            var winnerPid = await AssertListenerAsync(winner);
            try
            {
                // The winner would still answer /health after a misdirected kill-all.
                // Keep one real shell alive as the observable witness.
                var session = Guid.NewGuid();
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
                var windows = OperatingSystem.IsWindows();
                var executable = windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
                using var response = await http.PostAsJsonAsync(winner.BaseUrl + "/sessions",
                    new RunnerLaunchRequest(session, executable, windows ? ["/d", "/q", "/k"] : ["-i"],
                        new Dictionary<string, string>(), root, 80, 24));
                response.IsSuccessStatusCode.ShouldBeTrue(await response.Content.ReadAsStringAsync());
                var manifest = PtyHostManifest.TryLoad(PtyHostManifest.PathFor(
                    Path.Combine(winner.RunDirectory, "pty-hosts", "manifests"), session)).ShouldNotBeNull();
                using var shell = Process.GetProcessById(manifest.ChildPid.ShouldNotBeNull());
                shell.HasExited.ShouldBeFalse();

                await using var retry = new IsolatedSessionRunner(SelectPort, root);
                await retry.StartAsync();
                attempts.ShouldBe(2);
                firstOwner.ShouldNotBeNull();
                retry.BaseUrl.ShouldNotBe(winner.BaseUrl);
                (await AssertListenerAsync(retry)).ShouldNotBe(winnerPid);
                await retry.KillAllSessionsAsync(CancellationToken.None);
                await retry.StopAsync();
                (await AssertListenerAsync(winner)).ShouldBe(winnerPid);
                shell.HasExited.ShouldBeFalse();
            }
            finally
            {
                await winner.KillAllSessionsAsync(CancellationToken.None);
            }
        }
        finally
        {
            ReadOnlyDirectory.Delete(root);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Dead_owner_sweep_stops_real_runner_before_or_after_publication(bool published)
    {
        var root = Directory.CreateTempSubdirectory("antiphon-c2903-").FullName;
        try
        {
            // Cut the launch at a real child, retaining the test's handle for cleanup even on red.
            using var span = TestTrace.ChunkSpan("E2E orphan runner recovery");
            Process? child = null;
            await using var runner = new IsolatedSessionRunner(AntiphonAppFixture.GetRandomAvailablePort, root)
            {
                BeforeReadiness = process =>
                {
                    child = process;
                    if (!published) throw new OperationCanceledException("simulate owner crash");
                }
            };
            if (published) await runner.StartAsync();
            else await Should.ThrowAsync<OperationCanceledException>(() => runner.StartAsync());
            child.ShouldNotBeNull();
            child.HasExited.ShouldBeFalse();
            File.Exists(Path.Combine(runner.RunDirectory, "runner.json")).ShouldBe(published);
            var manifest = published && OperatingSystem.IsLinux()
                ? await LaunchHangupIgnoringChildAsync(runner) : null;
            using var host = manifest is null ? null : Process.GetProcessById(manifest.HostPid);
            using var terminal = manifest is null ? null : Process.GetProcessById(manifest.ChildPid.ShouldNotBeNull());
            // Keep independent, generation-bound cleanup for the red path.
            using var stopHost = host is null ? null : LinuxProcessSignal.Bind(host.Id);
            using var stopChild = terminal is null ? null : LinuxProcessSignal.Bind(terminal.Id);
            try
            {
                if (terminal is not null)
                {
                    // exec has completed, so the ignored SIGHUP disposition is in effect.
                    SpinWait.SpinUntil(() =>
                    {
                        terminal.Refresh();
                        return terminal.ProcessName == "sleep";
                    }, TimeSpan.FromSeconds(2)).ShouldBeTrue();
                    host!.HasExited.ShouldBeFalse();
                    terminal.HasExited.ShouldBeFalse();
                }
                await WriteMarkerAsync(runner.RunDirectory, "owner.json", int.MaxValue, DateTime.UtcNow);
                await IsolatedSessionRunner.SweepCrashedRunsAsync(
                    Path.GetDirectoryName(runner.RunDirectory)!, SystemRunProcess.Open, delete: path =>
                    {
                        host?.HasExited.ShouldBeTrue("the detached host must exit before deletion");
                        terminal?.HasExited.ShouldBeTrue("the hangup-ignoring child must exit before deletion");
                        ReadOnlyDirectory.Delete(path);
                    });
            }
            finally
            {
                if (terminal is { HasExited: false }) stopChild!.Send();
                if (host is { HasExited: false }) stopHost!.Send();
                terminal?.WaitForExit(2000).ShouldBeTrue();
                host?.WaitForExit(2000).ShouldBeTrue();
            }
            child.HasExited.ShouldBeTrue();
            Directory.Exists(runner.RunDirectory).ShouldBeFalse();
        }
        finally
        {
            ReadOnlyDirectory.Delete(root);
        }
    }

    private static async Task<PtyHostManifest> LaunchHangupIgnoringChildAsync(IsolatedSessionRunner runner)
    {
        using var span = TestTrace.ChunkSpan("E2E crash recovery terminal launch");
        var id = Guid.NewGuid();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        using var response = await http.PostAsJsonAsync(runner.BaseUrl + "/sessions",
            new RunnerLaunchRequest(id, "/bin/sh", ["-c", "trap '' HUP; stty raw -echo && exec sleep 120"],
                new Dictionary<string, string>(), runner.RunDirectory, 80, 24));
        response.IsSuccessStatusCode.ShouldBeTrue(await response.Content.ReadAsStringAsync());
        return PtyHostManifest.TryLoad(PtyHostManifest.PathFor(
            Path.Combine(runner.RunDirectory, "pty-hosts", "manifests"), id)).ShouldNotBeNull();
    }

    private static async Task RunHostAsync(string workspace, string host)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workspace,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList =
            {
                typeof(IsolatedSessionRunnerTeardownTests).Assembly.Location,
                "--treenode-filter", $"/*/*/{nameof(IsolatedSessionRunnerTeardownTests)}/{nameof(Two_test_hosts_starting_together_keep_both_runner_directories)}",
                "--results-directory", Path.Combine(workspace, host + "-results")
            }
        };
        // Only the parent owns the test result and its phase journal.
        TestTiming.RemovePhaseVariables(start);
        start.Environment[HostVariable] = Path.Combine(workspace, host);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
            process.ExitCode.ShouldBe(0, $"{host} E2E host: {await output}{await error}");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }

    [Test]
    public async Task Snapshot_then_kill_all_then_census_preserves_every_listed_host()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var order = new List<string>();
        var runner = new FakeRunner(
        [
            Session(first, hostPid: 701),
            Session(second, hostPid: null)
        ], order);
        IReadOnlyList<SessionHostSnapshot>? censused = null;

        await IsolatedSessionRunnerTeardown.SnapshotKillAllThenCensusAsync(
            runner,
            _ =>
            {
                order.Add("snapshot");
                return Task.CompletedTask;
            },
            hosts =>
            {
                order.Add("census");
                censused = hosts;
                return Task.CompletedTask;
            },
            _ => throw new InvalidOperationException("kill-all should succeed"),
            CancellationToken.None);

        order.ShouldBe(["list", "snapshot", "kill-all", "census"]);
        censused.ShouldBe([new SessionHostSnapshot(first, 701)]);
    }

    [Test]
    public async Task Crashed_run_sweep_skips_concurrent_runner_and_reaps_only_dead_run_hosts()
    {
        var root = Path.Combine(Path.GetTempPath(), $"antiphon-e2e-sweep-{Guid.NewGuid():N}");
        var concurrent = Path.Combine(root, "run-concurrent");
        var crashed = Path.Combine(root, "run-crashed");
        var now = DateTime.UtcNow;
        var processes = new FakeProcessInspector
        {
            [101] = new ProcessIdentity("Antiphon.SessionRunner", now),
            [201] = new ProcessIdentity("not-the-runner", now),
            [301] = new ProcessIdentity("Antiphon.PtyHost", now),
            [302] = new ProcessIdentity("Antiphon.PtyHost", now)
        };

        try
        {
            await WriteMarkerAsync(concurrent, "owner.json", 100, now);
            processes[100] = new ProcessIdentity("test-host", now);
            await WriteMarkerAsync(concurrent, "runner.json", 101, now);
            WriteManifest(concurrent, 301, now);
            await WriteMarkerAsync(crashed, "owner.json", 200, now);
            await WriteMarkerAsync(crashed, "runner.json", 201, now);
            WriteManifest(crashed, 302, now);

            await IsolatedSessionRunner.SweepCrashedRunsAsync(root, processes.Open, delete: path =>
            {
                processes.KilledPids.ShouldBe([302]);
                ReadOnlyDirectory.Delete(path);
            });

            Directory.Exists(concurrent).ShouldBeTrue();
            Directory.Exists(crashed).ShouldBeFalse();
            processes.KilledPids.ShouldBe([302]);
        }
        finally
        {
            if (Directory.Exists(root))
                ReadOnlyDirectory.Delete(root);
        }
    }

    [Test]
    public async Task Sweep_preserves_an_aged_start_while_its_test_host_lives()
    {
        var root = Directory.CreateTempSubdirectory("antiphon-e2e-sweep-").FullName;
        var starting = Path.Combine(root, "run-starting");
        var writing = Path.Combine(root, "run-writing");
        var now = DateTime.UtcNow;
        var processes = new FakeProcessInspector
        {
            [100] = new ProcessIdentity("test-host", now),
            [301] = new ProcessIdentity("Antiphon.PtyHost", now),
            [302] = new ProcessIdentity("Antiphon.PtyHost", now)
        };
        try
        {
            await WriteMarkerAsync(starting, "owner.json", 100, now);
            await WriteMarkerAsync(writing, "owner.json", 100, now);
            WriteManifest(starting, 301, now);
            WriteManifest(writing, 302, now);
            File.WriteAllText(Path.Combine(writing, "starting.json.tmp"), "{");
            Directory.SetLastWriteTimeUtc(starting, now.AddDays(-1));
            Directory.SetLastWriteTimeUtc(writing, now.AddDays(-1));
            await IsolatedSessionRunner.SweepCrashedRunsAsync(root, processes.Open);

            processes.KilledPids.ShouldBeEmpty();
            Directory.Exists(starting).ShouldBeTrue();
            Directory.Exists(writing).ShouldBeTrue();

            processes[100] = new ProcessIdentity("test-host", now.AddSeconds(1));
            await IsolatedSessionRunner.SweepCrashedRunsAsync(root, processes.Open);

            processes.KilledPids.Order().ShouldBe([301, 302]);
            Directory.Exists(starting).ShouldBeFalse();
            Directory.Exists(writing).ShouldBeFalse();
        }
        finally
        {
            ReadOnlyDirectory.Delete(root);
        }
    }

    [Test]
    public async Task Sweep_refuses_a_same_name_pid_reused_one_second_later()
    {
        var root = Directory.CreateTempSubdirectory("antiphon-e2e-sweep-").FullName;
        var run = Path.Combine(root, "run-reused");
        var now = DateTime.UtcNow;
        var processes = new FakeProcessInspector
        {
            [302] = new ProcessIdentity("Antiphon.PtyHost", now.AddSeconds(1))
        };
        try
        {
            await WriteMarkerAsync(run, "owner.json", 100, now);
            WriteManifest(run, 302, now);
            // Include the old default location so the old tolerant sweep sees the same stale PID.
            WriteManifest(Path.Combine(run, "logs"), 302, now);
            Directory.SetLastWriteTimeUtc(run, now.AddDays(-1));
            // A reused host PID proves the original host is gone, but cannot
            // authorize killing a surviving child or discarding its record.
            var unresolved = Path.Combine(root, "run-unresolved");
            await WriteMarkerAsync(unresolved, "owner.json", 100, now);
            processes[303] = new ProcessIdentity("sleep", now);
            var path = WriteManifest(unresolved, 302, now, childPid: 303);
            var log = new StringWriter();
            await IsolatedSessionRunner.SweepCrashedRunsAsync(root, processes.Open, log: log);
            processes.KilledPids.ShouldBeEmpty();
            Directory.Exists(run).ShouldBeFalse();
            File.Exists(path).ShouldBeTrue();
            log.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
                .Single().ShouldContain(unresolved);
        }
        finally
        {
            ReadOnlyDirectory.Delete(root);
        }
    }

    [Test]
    public async Task Old_run_that_cannot_be_deleted_does_not_stop_the_sweep()
    {
        var root = Path.Combine(Path.GetTempPath(), $"antiphon-e2e-sweep-{Guid.NewGuid():N}");
        var stuck = Path.Combine(root, "run-stuck");
        var gone = Path.Combine(root, "run-gone");
        var log = new StringWriter();
        try
        {
            Directory.CreateDirectory(stuck);
            File.WriteAllText(Path.Combine(stuck, "marker"), "keep");
            Directory.CreateDirectory(gone);
            Directory.SetLastWriteTimeUtc(stuck, DateTime.UtcNow.AddHours(-1));
            Directory.SetLastWriteTimeUtc(gone, DateTime.UtcNow.AddHours(-1));

            await IsolatedSessionRunner.SweepCrashedRunsAsync(root, new FakeProcessInspector().Open,
                delete: path =>
                {
                    if (path == stuck) throw new IOException("access denied");
                    ReadOnlyDirectory.Delete(path);
                },
                log: log);

            Directory.Exists(stuck).ShouldBeTrue();
            File.ReadAllText(Path.Combine(stuck, "marker")).ShouldBe("keep");
            Directory.Exists(gone).ShouldBeFalse();
            log.ToString().ShouldContain(stuck);
            log.ToString().ShouldContain("access denied");
        }
        finally
        {
            if (Directory.Exists(root))
                ReadOnlyDirectory.Delete(root);
        }
    }

    private static RunnerSessionDto Session(Guid sessionId, int? hostPid) =>
        new(sessionId, null, DateTime.UtcNow, "Running", null, "", 0, hostPid);

    private static async Task WriteMarkerAsync(string runDirectory, string file, int pid, DateTime startedAt)
    {
        Directory.CreateDirectory(runDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(runDirectory, file),
            JsonSerializer.Serialize(new { Pid = pid, ProcessStartTimeUtc = startedAt }));
    }

    private static string WriteManifest(string runDirectory, int hostPid, DateTime startedAt, int childPid = 401)
    {
        var directories = RunnerChildDirectories.Create(runDirectory, "logs", "pty-hosts");
        var settings = new SessionRunnerSettings { PtyHostDir = directories.PtyHostDir };
        var session = Guid.NewGuid();
        var path = PtyHostManifest.PathFor(settings.PtyHostManifestDir, session);
        new PtyHostManifest
        {
            SessionId = session,
            PipeName = "test-pipe",
            HostPid = hostPid,
            HostStartTimeUtc = startedAt,
            ChildPid = childPid,
            Cols = 80,
            Rows = 24,
            CreatedAtUtc = startedAt
        }.SaveAtomic(path);
        return path;
    }

    private sealed class FakeRunner(IReadOnlyList<RunnerSessionDto> sessions, List<string> order) : IIsolatedSessionRunnerClient
    {
        private readonly IReadOnlyList<RunnerSessionDto> _sessions = sessions;
        private readonly List<string> _order = order;

        public Task<IReadOnlyList<RunnerSessionDto>> ListSessionsAsync(CancellationToken cancellationToken)
        {
            _order.Add("list");
            return Task.FromResult(_sessions);
        }

        public Task KillAllSessionsAsync(CancellationToken cancellationToken)
        {
            _order.Add("kill-all");
            return Task.CompletedTask;
        }
    }

    private sealed class FakeProcessInspector
    {
        private readonly Dictionary<int, ProcessIdentity> _processes = [];

        public List<int> KilledPids { get; } = [];

        public ProcessIdentity this[int pid]
        {
            set => _processes[pid] = value;
        }

        public IRunProcess? Open(int pid) => _processes.TryGetValue(pid, out var process)
            ? new Handle(pid, process, KilledPids) : null;

        private sealed class Handle(int pid, ProcessIdentity identity, List<int> killed) : IRunProcess
        {
            public bool HasExited => killed.Contains(pid);
            public bool TryStopHost(PtyHostManifest manifest)
            {
                if (identity.Name != "Antiphon.PtyHost" || identity.StartTimeUtc != manifest.HostStartTimeUtc)
                    return false;
                killed.Add(pid);
                return true;
            }

            public ProcessIdentity? Identify() => identity;
            public Task StopAsync(CancellationToken cancellationToken)
            {
                killed.Add(pid);
                return Task.CompletedTask;
            }
            public void Dispose() { }
        }
    }
}
