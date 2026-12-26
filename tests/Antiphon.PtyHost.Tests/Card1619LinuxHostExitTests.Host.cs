using System.Diagnostics;
using System.Runtime.InteropServices;
using Antiphon.PtyHost.Client;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.PtyHost.Tests;

public partial class Card1619LinuxHostExitTests
{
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
        receipts.Length.ShouldBe(1, "one host receipt for " + name);
        receipts[0][receipts[0].IndexOf("Host signal:", StringComparison.Ordinal)..]
            .ShouldBe("Host signal: " + name + ", session " + host.SessionId + ", startup " + host.StartupSnapshot());
        if (signal is 2 or 3)
            Array.IndexOf(host.After, receipts[0]).ShouldBeLessThan(Array.IndexOf(host.After, exits[0]));

        if (signal == 15)
            await VerifySignalFallbacksAsync();

        // Exercise both default termination and console cancellation with a stuck writer.
        if (signal is 15 or 2)
            await ObserveHostAsync(signal, stallLog: true);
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
            line.ShouldContain("session " + host.SessionId + ", pid " + host.Pid + " ancestry=" + host.Node);
    }

    private static async Task VerifySignalFallbacksAsync()
    {
        using var span = TestTrace.Span("card2141.signal-fallbacks");
        var root = Directory.CreateTempSubdirectory("card2141-signal-");
        try
        {
            var path = Path.Combine(root.FullName, "signal.log");
            var log = new HostLog(path);
            var bound = TimeSpan.FromSeconds(30);
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            var holder = Task.Run(() =>
            {
                lock (log.Gate)
                {
                    held.SetResult();
                    return release.Wait(bound);
                }
            });
            try
            {
                await held.Task.WaitAsync(bound);
                log.TryWriteSignal("busy");
                File.Exists(path).ShouldBeFalse("a signal must skip a busy log");
            }
            finally
            {
                release.Set();
                (await holder.WaitAsync(bound)).ShouldBeTrue("the signal append must return before release");
            }

            log.TryWriteSignal("available");
            File.ReadAllLines(path).Single().ShouldEndWith("available");
            Should.NotThrow(() => new HostLog(null).TryWriteSignal("absent"));
            Should.NotThrow(() => new HostLog(root.FullName).TryWriteSignal("directory"));

            // Registration only. SIGKILL cannot be caught.
            using var registration = Should.NotThrow(() =>
                LinuxHostDiagnostics.TryRegister((PosixSignal)9, _ => { }));
            registration.ShouldBeNull();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    public sealed class HostPayload : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "card2141-bin-" + Guid.NewGuid().ToString("N"));
        public HostPayload() => Launcher = new(new ShadowCopyStore(_root), AppContext.BaseDirectory);
        private PtyHostLauncher Launcher { get; }

        internal async Task<Process> StartAsync(Guid id, string dir, string log, string pipe, int? signal, CancellationToken ct)
        {
            string shadow;
            using (TestTrace.Span("card2141.shadow"))
                shadow = Launcher.CurrentShadowDir;
            using (TestTrace.Span("card2141.spawn"))
                return signal is 1 or 2 or 3 or 15
                    ? StartSignalHost(shadow, id, dir, log, pipe)
                    : Process.GetProcessById(await Launcher.LaunchDetachedAsync(id, dir, log, pipe, ct: ct));
        }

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
}
