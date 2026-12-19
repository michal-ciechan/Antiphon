using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Antiphon.PtyHost.Client;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.PtyHost.Tests;

[Category("PtyHost")]
[Category("Integration")]
[NativeLinuxOnly("CARD-1619 requires real detached Linux PTY exit observation")]
[ParallelLimiter<ProcessSpawnLimit>]
[ClassDataSource<Card1619LinuxHostExitTests.HostPayload>(Shared = SharedType.PerClass)]
public class Card1619LinuxHostExitTests(Card1619LinuxHostExitTests.HostPayload payload)
{
    [Test]
    public Task Live_SIGKILL_matches_manifest() => VerifyAsync(9, false);
    [Test]
    public Task Live_SIGTERM_matches_manifest() => VerifyAsync(15, false);
    [Test]
    public Task Exited_attach_and_status_replay_identical_evidence() => VerifyAsync(9, true);
    [Test]
    public Task Normal_exit_code_survives_detached_host() => VerifyAsync(0, true);

    [Test]
    [Arguments(15, "SIGTERM")]
    [Arguments(1, "SIGHUP")]
    [Arguments(2, "SIGINT")]
    [Arguments(3, "SIGQUIT")]
    public async Task C2141_HostSignal(int signal, string name)
    {
        var host = await ObserveHostAsync(signal);
        var exits = host.After.Where(line => line.Contains("Host exiting:")).ToArray();
        if (signal is 2 or 3)
            exits.Single().ShouldContain("Host exiting: cancelled");
        else
            exits.ShouldBeEmpty("TERM and HUP must retain default termination");

        var receipts = host.After.Where(line => line.Contains("Host signal:")).ToArray();
        receipts.Length.ShouldBe(1, $"one host receipt for {name}");
        receipts[0][receipts[0].IndexOf("Host signal:", StringComparison.Ordinal)..]
            .ShouldBe($"Host signal: {name}, session {host.SessionId}, startup {host.StartupSnapshot()}");
        if (signal is 2 or 3)
            Array.IndexOf(host.After, receipts[0]).ShouldBeLessThan(Array.IndexOf(host.After, exits[0]));
    }

    [Test]
    public async Task C2141_HostLoss()
    {
        var host = await ObserveHostAsync(9);
        host.After.ShouldBe(host.Before, "SIGKILL cannot append a cause or orderly exit");
        host.After.ShouldNotContain(line => line.Contains("Host signal:") || line.Contains("SIGKILL"));
        host.StartupSnapshot();
    }

    [Test]
    public async Task C2141_HostReconnect()
    {
        var host = await ObserveHostAsync(null);
        var drops = host.After.Where(line => line.Contains("Runner disconnected")).ToArray();
        drops.Length.ShouldBe(2);
        var exit = host.After.Single(line => line.Contains("Host exiting:"));
        exit.ShouldContain("Host exiting: shutdown ack from runner");
        host.After.ShouldNotContain(line => line.Contains("Host signal:"));
        foreach (var line in drops.Append(exit))
            line.ShouldContain($"session {host.SessionId}, pid {host.Pid} ancestry={host.Node}");
    }

    private sealed record HostObservation(Guid SessionId, int Pid, string Node, string[] Before, string[] After)
    {
        public string StartupSnapshot()
        {
            var start = Before.Single(line => line.Contains($"pty-host starting: session {SessionId},"));
            // The intermediary can still be the parent here, even though it has gone by hello.
            var fields = Node.Split('/');
            start.ShouldMatch($@"pid {Pid} ancestry={Pid}/([1-9][0-9]*)/{Pid}/{Pid}/{fields[4]}>(\1/|unavailable$)");
            return start[start.IndexOf($"pid {Pid} ancestry=", StringComparison.Ordinal)..];
        }
    }

    public sealed class HostPayload : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"card2141-bin-{Guid.NewGuid():N}");
        public HostPayload() => Launcher = new(new ShadowCopyStore(_root), AppContext.BaseDirectory);
        public PtyHostLauncher Launcher { get; }

        public void Dispose()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    // Detached test drivers can inherit SIG_IGN for INT and QUIT. Reset only the
    // test child's dispositions. env execs the real --detach host in the same PID,
    // so we also get its wait status without changing the test runner's handlers.
    private static Process StartSignalHost(string shadow, Guid id, string dir, string log, string pipe)
    {
        var start = new ProcessStartInfo("/usr/bin/env")
        {
            UseShellExecute = false,
            ArgumentList =
            {
                "--default-signal=HUP,INT,QUIT,TERM", Path.Combine(shadow, PtyHostLauncher.HostExeName),
                PosixProcessSpawner.DetachFlag, "--session", id.ToString(), "--manifest-dir", dir,
                "--log", log, "--pipe", pipe
            }
        };
        return Process.Start(start) ?? throw new InvalidOperationException("Failed to start signal host.");
    }

    private async Task<HostObservation> ObserveHostAsync(int? signal)
    {
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ct = watchdog.Token;
        var id = Guid.NewGuid();
        var pipe = PtyHostProtocol.PipeNameFor(id);
        var root = Directory.CreateTempSubdirectory("card2141-").FullName;
        var dir = Path.Combine(root, "manifests");
        var log = Path.Combine(root, "host.log");
        Process? host = null;
        string? ticks = null;
        PtyHostClient? client = null;
        ExitedMessage? childExit = null;
        try
        {
            string shadow;
            using (TestTrace.Span("card2141.shadow"))
                shadow = payload.Launcher.CurrentShadowDir;
            using (TestTrace.Span("card2141.spawn"))
                host = signal is 1 or 2 or 3 or 15
                    ? StartSignalHost(shadow, id, dir, log, pipe)
                    : Process.GetProcessById(await payload.Launcher.LaunchDetachedAsync(id, dir, log, pipe, ct: ct));
            var pid = host.Id;
            pid.ShouldBeGreaterThan(1);
            pid.ShouldNotBe(Environment.ProcessId);
            ticks = StartTicks(pid);

            async Task<PtyHostClient> ConnectAsync(CancellationToken token)
            {
                using var span = TestTrace.Span("card2141.hello");
                var connected = await PtyHostClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5), token,
                    new PtyHostConnectPolicy { AcceptPeer = peer => peer?.Pid == pid });
                connected.OnExited += message => childExit = message;
                return connected;
            }

            client = await ConnectAsync(ct);
            client.Hello.SessionId.ShouldBe(id);
            client.Hello.Status.ShouldBe(PtyHostStatus.WaitingForLaunch);
            var instance = client.Hello.HostInstanceId;
            instance.GetValueOrDefault().ShouldNotBe(Guid.Empty);
            string[] before;
            string node;
            using (TestTrace.Span("card2141.read-before"))
            {
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                fields[2].ShouldBe(pid.ToString(), "detached PGID");
                fields[3].ShouldBe(pid.ToString(), "detached SID");
                fields[19].ShouldBe(ticks);
                node = $"{pid}/{fields[1]}/{fields[2]}/{fields[3]}/{ticks}";
                before = await File.ReadAllLinesAsync(log, ct);
                before.ShouldNotContain(line => line.Contains("Host signal:"));
            }
            if (signal is null)
            {
                await client.DisposeAsync().AsTask().WaitAsync(ct);
                client = null;
                client = await ConnectAsync(ct);
                client.Hello.SessionId.ShouldBe(id);
                client.Hello.HostInstanceId.ShouldBe(instance);
                client.Hello.Status.ShouldBe(PtyHostStatus.WaitingForLaunch);
            }

            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.OnDisconnected += _ => disconnected.TrySetResult();
            using (TestTrace.Span("card2141.stop"))
            {
                if (signal is int number)
                {
                    host.HasExited.ShouldBeFalse();
                    StartTicks(pid).ShouldBe(ticks, "owned host generation before signal");
                    Kill(pid, number).ShouldBe(0);
                }
                else
                    await client.ShutdownAsync(ct);
            }

            await Task.WhenAll(TestTrace.SpanAsync("card2141.pipe-drop", () => disconnected.Task.WaitAsync(ct)),
                TestTrace.SpanAsync("card2141.host-exit", () => host.WaitForExitAsync(ct)));
            if (signal is 1 or 15)
                host.ExitCode.ShouldBe(128 + signal.Value, "uncancelled Linux termination");
            if (signal is 2 or 3)
                host.ExitCode.ShouldBe(0, "console handler cancelled and returned normally");
            childExit.ShouldBeNull();
            File.Exists(PtyHostManifest.PathFor(dir, id)).ShouldBeFalse("no child was launched");
            using var read = TestTrace.Span("card2141.read-after");
            var after = await File.ReadAllLinesAsync(log, ct);
            after.ShouldNotContain(line => line.Contains("Child exited"));
            return new(id, pid, node, before, after);
        }
        finally
        {
            using var span = TestTrace.Span("card2141.teardown");
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using (host)
            {
                if (host is { HasExited: false })
                {
                    if (ticks is not null && StartTicks(host.Id) == ticks)
                        Kill(host.Id, 9);
                    await host.WaitForExitAsync(cleanup.Token);
                }
                if (client is not null) await client.DisposeAsync().AsTask().WaitAsync(cleanup.Token);
                File.Delete(pipe);
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Test]
    public void C2141_Ancestry()
    {
        static StatStream Stat(int pid, int parent, string comm = "private ) name") =>
            new(Encoding.ASCII.GetBytes(
                $"{pid} ({comm}) S {parent} 33 44 {string.Join(' ', Enumerable.Range(7, 15))} 4294967297 23"));
        const string first = "pid 10 ancestry=10/20/33/44/4294967297";
        var clock = new FakeTimeProvider();
        var startup = clock.GetUtcNow();
        Stream Family(int pid) => pid switch
        {
            10 => Stat(pid, clock.GetUtcNow() == startup ? 20 : 0),
            20 => Stat(pid, 1),
            1 => Stat(pid, 99), // PID 1 alone stops the walk, even if this field points onward.
            _ => throw new InvalidOperationException("walk passed root")
        };
        LinuxHostDiagnostics.Describe(10, Family).ShouldBe(first + ">20/1/33/44/4294967297>1/99/33/44/4294967297");
        clock.Advance(TimeSpan.FromSeconds(1));
        LinuxHostDiagnostics.Describe(10, Family).ShouldBe("pid 10 ancestry=10/0/33/44/4294967297");

        foreach (var failure in new Func<Stream>[]
        {
            () => throw new UnauthorizedAccessException("private denial"),
            () => throw new FileNotFoundException("private path"),
            () => new MemoryStream("20 (private) S bad"u8.ToArray()),
            () => Stat(21, 1),
        })
            LinuxHostDiagnostics.Describe(10, pid => pid == 10 ? Stat(10, 20) : failure())
                .ShouldBe(first + ">unavailable");

        LinuxHostDiagnostics.Describe(10, pid => Stat(pid, pid == 10 ? 20 : 10))
            .ShouldBe(first + ">20/10/33/44/4294967297>truncated");
        var visited = new List<int>();
        var deep = LinuxHostDiagnostics.Describe(10, pid =>
        {
            if (pid > 18) throw new InvalidOperationException("unbounded ancestry walk");
            visited.Add(pid);
            return Stat(pid, pid + 1);
        });
        visited.ShouldBe(Enumerable.Range(10, 8));
        deep.ShouldEndWith(">17/18/33/44/4294967297>truncated");
        var oversized = Stat(10, 0, new string('x', 2048));
        LinuxHostDiagnostics.Describe(10, _ => oversized).ShouldBe("pid 10 ancestry=unavailable");
        oversized.Consumed.ShouldBeInRange(1L, 2048L);
    }

    private sealed class StatStream(byte[] bytes) : MemoryStream(bytes)
    {
        public long Consumed { get; private set; }
        protected override void Dispose(bool disposing)
        {
            if (CanRead) Consumed = Position;
            base.Dispose(disposing);
        }
    }

    private static async Task VerifyAsync(int signal, bool detached)
    {
        if (!OperatingSystem.IsLinux()) throw new SkipTestException("Real Linux PTY witness");
        var root = Path.Combine(Path.GetTempPath(), "card1619-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Process? host = null;
        Process? child = null;
        PtyHostClient? client = null;
        try
        {
            var id = Guid.NewGuid();
            var pipe = PtyHostProtocol.PipeNameFor(id);
            var dir = Path.Combine(root, "manifests");
            var log = Path.Combine(root, "host.log");
            var launcher = new PtyHostLauncher(new ShadowCopyStore(Path.Combine(root, "bin")), AppContext.BaseDirectory);
            var pid = await launcher.LaunchDetachedAsync(id, dir, hostLogFile: log, pipeName: pipe,
                launchTimeout: TimeSpan.FromSeconds(15));
            host = Process.GetProcessById(pid);
            client = await PtyHostClient.ConnectAsync(pipe, TimeSpan.FromSeconds(10), default);
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var exit = new TaskCompletionSource<ExitedMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            client.OnOutput += (_, chunk) => { if (chunk.Contains("card1619-ready")) ready.TrySetResult(); };
            client.OnExited += value => exit.TrySetResult(value);
            var generation = SessionGeneration.Normalize(DateTime.UtcNow);
            var script = signal == 0
                ? "printf 'card1619-ready\\n'; while [ ! -f release ]; do sleep 0.02; done; exit 23"
                : "printf 'card1619-ready\\n'; read line; exit 23";
            var launched = await client.LaunchAsync(new LaunchMessage("/bin/sh",
                ["-c", script], new Dictionary<string, string>(),
                root, 80, 24, 0, false, Path.Combine(root, "session.ansi.log"), AcceptedStartedAt: generation), default);
            child = Process.GetProcessById(launched.ChildPid);
            var childIdentity = StartTicks(child.Id);
            PtyHostManifest.TryLoad(PtyHostManifest.PathFor(dir, id))!.ChildStartTimeUtc
                .ShouldBe(launched.ChildStartTimeUtc);
            await client.AttachAsync(0, default);
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (detached)
            {
                await client.DisposeAsync();
                client = null;
            }
            if (signal > 0)
            {
                child.HasExited.ShouldBeFalse();
                StartTicks(child.Id).ShouldBe(childIdentity, "owned PID/start ticks before external signal");
                Kill(child.Id, signal).ShouldBe(0);
            }
            else
            {
                // Release only after disconnect, without racing the old Unix listener's teardown.
                File.WriteAllText(Path.Combine(root, "release"), "release");
            }
            var path = PtyHostManifest.PathFor(dir, id);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            PtyHostManifest? manifest;
            do
            {
                manifest = PtyHostManifest.TryLoad(path);
                if (manifest?.ExitedAtUtc is not null) break;
                await Task.Delay(20);
            } while (DateTime.UtcNow < deadline);
            manifest.ShouldNotBeNull();
            manifest.ExitedAtUtc.ShouldNotBeNull();
            if (client is null)
            {
                client = await PtyHostClient.ConnectAsync(pipe, TimeSpan.FromSeconds(5), default);
                client.OnExited += value => exit.TrySetResult(value);
                await client.AttachAsync(0, default);
            }
            var live = await exit.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var status = await client.GetStatusAsync(default);
            live.ExitSignal.ShouldBe(signal);
            live.ExitCode.ShouldBe(signal > 0 ? 0 : 23);
            status.ExitSignal.ShouldBe(live.ExitSignal);
            status.ExitCode.ShouldBe(live.ExitCode);
            status.LastSeq.ShouldBe(live.LastSeq);
            manifest.ExitSignal.ShouldBe(live.ExitSignal);
            manifest.ExitCode.ShouldBe(live.ExitCode);
            manifest.AcceptedStartedAt.ShouldBe(generation);
            File.ReadAllText(log).ShouldContain($"signal {signal}");
            await client.ShutdownAsync(default);
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            if (client is not null) await client.DisposeAsync();
            foreach (var owned in new[] { child, host })
            {
                if (owned is null) continue;
                try { if (!owned.HasExited) owned.Kill(true); await owned.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                finally { owned.Dispose(); }
            }
            Directory.Delete(root, true);
        }
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);

    private static string StartTicks(int pid)
    {
        var stat = File.ReadAllText($"/proc/{pid}/stat");
        return stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[19];
    }
}
