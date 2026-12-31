using System.Diagnostics;
using System.Text.Json;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;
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
                File.WriteAllText(signal, "");
                if (host == "first") WaitFor(second);
                return AntiphonAppFixture.GetRandomAvailablePort();
            }

            await using var runner = new IsolatedSessionRunner(SelectPort, root);
            await runner.StartAsync();
            using var marker = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(runner.RunDirectory, "runner.json")));
            marker.RootElement.GetProperty("Pid").GetInt32().ShouldBeGreaterThan(0);
            marker.RootElement.GetProperty("ProcessStartTimeUtc").GetDateTime().Kind.ShouldBe(DateTimeKind.Utc);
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
            await WriteRunnerMarkerAsync(concurrent, 101, now);
            WriteManifest(concurrent, 301, now);
            await WriteRunnerMarkerAsync(crashed, 201, now);
            WriteManifest(crashed, 302, now);

            await IsolatedSessionRunner.SweepCrashedRunsAsync(root, processes);

            Directory.Exists(concurrent).ShouldBeTrue();
            Directory.Exists(crashed).ShouldBeFalse();
            processes.KilledPids.ShouldBe([302]);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task Sweep_leaves_incomplete_starts_and_their_hosts_until_they_are_stale()
    {
        var root = Directory.CreateTempSubdirectory("antiphon-e2e-sweep-").FullName;
        var starting = Path.Combine(root, "run-starting");
        var writing = Path.Combine(root, "run-writing");
        var now = DateTime.UtcNow;
        var processes = new FakeProcessInspector
        {
            [301] = new ProcessIdentity("Antiphon.PtyHost", now),
            [302] = new ProcessIdentity("Antiphon.PtyHost", now)
        };
        try
        {
            WriteManifest(starting, 301, now);
            WriteManifest(writing, 302, now);
            File.WriteAllText(Path.Combine(writing, "runner.json"), "{");
            await IsolatedSessionRunner.SweepCrashedRunsAsync(root, processes);

            processes.KilledPids.ShouldBeEmpty();
            Directory.Exists(starting).ShouldBeTrue();
            Directory.Exists(writing).ShouldBeTrue();

            Directory.SetLastWriteTimeUtc(starting, now.AddHours(-1));
            Directory.SetLastWriteTimeUtc(writing, now.AddHours(-1));
            await IsolatedSessionRunner.SweepCrashedRunsAsync(root, processes);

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

            await IsolatedSessionRunner.SweepCrashedRunsAsync(root, new FakeProcessInspector(),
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
                Directory.Delete(root, recursive: true);
        }
    }

    private static RunnerSessionDto Session(Guid sessionId, int? hostPid) =>
        new(sessionId, null, DateTime.UtcNow, "Running", null, "", 0, hostPid);

    private static async Task WriteRunnerMarkerAsync(string runDirectory, int pid, DateTime startedAt)
    {
        Directory.CreateDirectory(runDirectory);
        await File.WriteAllTextAsync(
            Path.Combine(runDirectory, "runner.json"),
            JsonSerializer.Serialize(new { Pid = pid, ProcessStartTimeUtc = startedAt }));
    }

    private static void WriteManifest(string runDirectory, int hostPid, DateTime startedAt)
    {
        var manifestPath = Path.Combine(
            runDirectory,
            "logs",
            "pty-hosts",
            "manifests",
            $"{Guid.NewGuid():N}.json");
        new PtyHostManifest
        {
            SessionId = Guid.NewGuid(),
            PipeName = "test-pipe",
            HostPid = hostPid,
            HostStartTimeUtc = startedAt,
            Cols = 80,
            Rows = 24,
            CreatedAtUtc = startedAt
        }.SaveAtomic(manifestPath);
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

    private sealed class FakeProcessInspector : IProcessInspector
    {
        private readonly Dictionary<int, ProcessIdentity> _processes = [];

        public List<int> KilledPids { get; } = [];

        public ProcessIdentity this[int pid]
        {
            set => _processes[pid] = value;
        }

        public bool TryGet(int pid, out ProcessIdentity process) => _processes.TryGetValue(pid, out process);

        public void KillTree(int pid) => KilledPids.Add(pid);
    }
}
