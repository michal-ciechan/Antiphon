using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using Antiphon.PtyHost.Client;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-1653 S1 (G2): a fresh launch sends <see cref="LaunchMessage"/>, whose environment carries
/// the session's secrets, only to a peer whose hello names this session, carries a host instance
/// and is still waiting for launch. A fake host source (a <c>/bin/sh</c> intermediary that starts a
/// copied <c>sleep</c> named like a host) satisfies the launcher; a test pipe server bound first at
/// the session's pipe name answers the hello as each case says and records every later frame.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(10_000)]
[NativeLinuxOnly("CARD-1653 fake pty-host is a /bin/sh script and a copied sleep; requires Linux")]
public class Card1653FreshLaunchIdentityTests
{
    private const string MismatchToken = "pty_host_identity_mismatch";

    [Test]
    public Task Pid_publication_write_failure_releases_the_child() =>
        RunPublicationAsync(PidDestination.MissingParent, (marker, result) =>
        {
            result.ChildExited.ShouldBeTrue(
                $"PID publication failed with its parent absent but the owned child survived ({result})");
            result.ExitCode.ShouldNotBe(0);
            result.Stdout.ShouldBeEmpty();
            File.Exists(marker).ShouldBeFalse();
        });

    [Test]
    public Task Pid_publication_fails_for_an_empty_directory() =>
        RunPublicationAsync(PidDestination.EmptyDirectory, (marker, result) =>
        {
            (result.ExitCode != 0 && result.Stdout.Length == 0 && result.ChildExited).ShouldBeTrue(
                $"an empty PID directory requires nonzero exit, no PID on stdout, and owned child exit ({result})");
            Directory.Exists(marker).ShouldBeTrue();
            Directory.EnumerateFileSystemEntries(marker).ShouldBeEmpty();
        });

    [Test]
    public Task Pid_publication_reports_the_live_child_at_the_exact_path() =>
        RunPublicationAsync(PidDestination.Available, async (marker, result) =>
        {
            result.ExitCode.ShouldBe(0, result.ToString());
            var pidLine = result.Identity.Pid.ToString(CultureInfo.InvariantCulture) + "\n";
            result.Stdout.ShouldBe(pidLine);
            (await LiveFixtureText.ReadWithRetryAsync(marker)).ShouldBe(pidLine);
            Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(marker)!).ShouldBe([marker]);
            result.ChildExited.ShouldBeFalse("successful publication leaves the admitted child running");
        });

    private enum PidDestination { MissingParent, EmptyDirectory, Available }

    private sealed record Publication(int ExitCode, string Stdout, string Stderr,
        FixtureProcessIdentity Identity, bool ChildExited)
    {
        public override string ToString() =>
            $"exit={ExitCode}, stdout={Stdout.Trim()}, childAlive={!ChildExited}, stderr={Stderr.Trim()}";
    }

    [SupportedOSPlatform("linux")]
    private static Task RunPublicationAsync(PidDestination destination, Action<string, Publication> assert) =>
        RunPublicationAsync(destination, (marker, result) =>
        {
            assert(marker, result);
            return Task.CompletedTask;
        });

    [SupportedOSPlatform("linux")]
    private static async Task RunPublicationAsync(PidDestination destination, Func<string, Publication, Task> assert)
    {
        var root = ShortSocketRoot.Create("c1653p");
        try
        {
            var markerRoot = Path.Combine(root, "publication");
            var source = PtyHostFakeHost.WriteFakeHostSource(markerRoot);
            // Keep the real intermediary runnable even when its embedded destination loses its parent.
            var runnableSource = Path.Combine(root, "source");
            Directory.Move(source, runnableSource);
            var marker = Path.Combine(markerRoot, "fake-host.pid");
            if (destination == PidDestination.MissingParent) Directory.Delete(markerRoot);
            if (destination == PidDestination.EmptyDirectory) Directory.CreateDirectory(marker);

            await using var owner = new FixtureHolderConnection();
            // Replace the sleep asset for observation. The predecessor's intermediary and PID write run verbatim.
            var leaf = Path.Combine(runnableSource, "fakePtyHost.exe");
            var permissions = File.GetUnixFileMode(leaf);
            File.WriteAllText(leaf, """
                #!/bin/sh
                exec "$C1653_DOTNET" "$C1653_HOLDER" owned-fixture-holder "$C1653_PIPE" "$C1653_NONCE"
                """ + "\n");
            File.SetUnixFileMode(leaf, permissions);
            var holderDll = Path.Combine(AppContext.BaseDirectory, "custody-child", "Antiphon.CustodyTestChild.dll");
            File.Exists(holderDll).ShouldBeTrue("the build staged the cooperating child");
            var start = new ProcessStartInfo(Path.Combine(runnableSource, PtyHostLauncher.HostExeName))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.Environment["C1653_DOTNET"] = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
            start.Environment["C1653_HOLDER"] = holderDll;
            start.Environment["C1653_PIPE"] = owner.PipeName;
            start.Environment["C1653_NONCE"] = owner.Nonce;
            using var launcher = Process.Start(start) ?? throw new IOException("The fake host intermediary did not start.");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var stdout = launcher.StandardOutput.ReadToEndAsync(deadline.Token);
            var stderr = launcher.StandardError.ReadToEndAsync(deadline.Token);
            var child = await owner.AcceptAsync(deadline.Token);
            await launcher.WaitForExitAsync(deadline.Token);
            await assert(marker, new Publication(launcher.ExitCode, await stdout, await stderr,
                child.Identity, child.HasExited));
        }
        finally
        {
            ShortSocketRoot.Delete(root);
        }
    }

    [Test]
    [Arguments("other-session")]
    [Arguments("missing-instance")]
    [Arguments("running-status")]
    public async Task Fresh_launch_refuses_an_unproven_hello_before_Launch(string shape)
    {
        var root = TestSessionLogRoot.Create("c1653-launch");
        var sessionId = Guid.NewGuid();
        var stranger = Guid.NewGuid();
        var canary = Guid.NewGuid().ToString("N");
        var (ackSession, ackInstance, ackStatus) = shape switch
        {
            "other-session" => (stranger, (Guid?)Guid.NewGuid(), PtyHostStatus.WaitingForLaunch),
            "missing-instance" => (sessionId, (Guid?)null, PtyHostStatus.WaitingForLaunch),
            "running-status" => (sessionId, (Guid?)Guid.NewGuid(), PtyHostStatus.Running),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
        var settings = new SessionRunnerSettings
        {
            SessionLogPath = root,
            PtyHostSourceDir = PtyHostFakeHost.WriteFakeHostSource(root),
            PtyHostConnectTimeoutSec = 5,
            PtyHostLingerHours = 0.02,
        };
        var logger = new PtyHostStrangerWorld.RecordingLogger();
        await using var peer = await PtyHostFakeHost.FakePeer.StartAsync(sessionId,
            new HelloAckMessage(PtyHostProtocol.Version, "c1653-fake", ackSession, ackStatus, [], ackInstance));
        var runtime = new SessionRunnerRuntime(Options.Create(settings), logger);
        var pidFile = Path.Combine(root, "fake-host.pid");
        try
        {
            var ex = await Should.ThrowAsync<Exception>(() => runtime.StartAsync(new RunnerLaunchRequest(sessionId,
                "/bin/sh", ["-c", "read line"], new Dictionary<string, string> { ["C1653_CANARY"] = canary },
                root, 80, 24, AcceptedStartedAt: SessionGeneration.Normalize(DateTime.UtcNow)), CancellationToken.None));

            try { await peer.PeerClosedAsync(TimeSpan.FromSeconds(5)); }
            catch (TimeoutException) { throw new TimeoutException($"the peer never saw the runner close its connection; StartAsync threw {ex}"); }
            peer.Frames.Select(f => f.Type).ShouldBeEmpty("nothing past hello, above all no Launch, reaches an unproven peer");
            peer.Frames.ShouldNotContain(f => f.Json.Contains(canary), "the launch environment never reaches an unproven peer");

            var surfaced = ex.ToString();
            surfaced.ShouldContain(MismatchToken);
            logger.Text.ShouldContain($"{MismatchToken}: launch refused for session {sessionId}");
            foreach (var format in new[] { "D", "N" })
            {
                surfaced.ShouldNotContain(stranger.ToString(format), Case.Insensitive);
                logger.Text.ShouldNotContain(stranger.ToString(format), Case.Insensitive,
                    "the refusal names the session only, never the identity the peer claimed");
            }

            File.Exists(pidFile).ShouldBeTrue("the fake host source ran");
            var hostPid = int.Parse((await LiveFixtureText.ReadWithRetryAsync(pidFile)).Trim());
            var probe = new SystemProcessLivenessProbe();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (probe.IsAlive(hostPid, DateTime.UtcNow) && DateTime.UtcNow < deadline)
                await Task.Delay(50);
            probe.IsAlive(hostPid, DateTime.UtcNow).ShouldBeFalse("a refused fresh launch tears down the host it spawned");
        }
        finally
        {
            if (File.Exists(pidFile)
                && int.TryParse((await LiveFixtureText.ReadWithRetryAsync(pidFile)).Trim(), out var pid))
                try { using var host = System.Diagnostics.Process.GetProcessById(pid); host.Kill(); } catch { }
            await runtime.DisposeAsync();
        }
    }
}
