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
        await using var runtime = new SessionRunnerRuntime(Options.Create(settings), logger);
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
            var hostPid = (await PtyHostFakeHost.ReadIdentityAsync(pidFile)).Pid;
            var probe = new SystemProcessLivenessProbe();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (probe.IsAlive(hostPid, DateTime.UtcNow) && DateTime.UtcNow < deadline)
                await Task.Delay(50);
            probe.IsAlive(hostPid, DateTime.UtcNow).ShouldBeFalse("a refused fresh launch tears down the host it spawned");
        }
        finally
        {
            await PtyHostFakeHost.StopPublishedAsync(pidFile);
        }
    }

    /// <summary>CARD-2295: the published fake host is stopped even when the kernel has no pidfd.</summary>
    [Test]
    public async Task Stop_published_ends_a_live_host(CancellationToken cancellationToken)
    {
        var root = TestSessionLogRoot.Create("c1653-launch");
        var source = PtyHostFakeHost.WriteFakeHostSource(root);
        var pidFile = Path.Combine(root, "fake-host.pid");
        var identity = default(FixtureProcessIdentity);
        var started = false;
        try
        {
            using var launcher = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                Path.Combine(source, PtyHostLauncher.HostExeName))
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            await launcher.WaitForExitAsync(cancellationToken);
            var stderr = await launcher.StandardError.ReadToEndAsync(cancellationToken);
            launcher.ExitCode.ShouldBe(0, stderr);
            identity = await PtyHostFakeHost.ReadIdentityAsync(pidFile);
            started = true;
            SameGeneration(identity.Pid, identity.StartTime).ShouldBeTrue("the published host is still the process the launcher started");

            await PtyHostFakeHost.StopPublishedAsync(pidFile);

            SameGeneration(identity.Pid, identity.StartTime).ShouldBeFalse("a live published host is stopped");
        }
        finally
        {
            if (started) KillSameGeneration(identity.Pid, identity.StartTime);
        }
    }

    /// <summary>CARD-2295: a live process whose start time is not the published one is not signalled.</summary>
    [Test]
    public async Task Stop_published_does_not_signal_a_different_start_time(CancellationToken cancellationToken)
    {
        var sleepPath = File.Exists("/usr/bin/sleep") ? "/usr/bin/sleep" : "/bin/sleep";
        using var sleep = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(sleepPath, "60")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var root = TestSessionLogRoot.Create("c1653-launch");
        var pidFile = Path.Combine(root, "fake-host.pid");
        try
        {
            var stat = await File.ReadAllTextAsync($"/proc/{sleep.Id}/stat", cancellationToken);
            LinuxProcessIdentity.TryParseStartTicks(stat, out var start).ShouldBeTrue();
            var other = start > 0 ? start - 1 : start + 1;
            var forged = Retimed(stat, other);
            LinuxProcessIdentity.TryParseStartTicks(forged, out var publishedStart).ShouldBeTrue();
            publishedStart.ShouldBe(other);
            await File.WriteAllTextAsync(pidFile, forged, cancellationToken);

            await PtyHostFakeHost.StopPublishedAsync(pidFile);

            sleep.HasExited.ShouldBeFalse("a process with another start time is not signalled");
            SameGeneration(sleep.Id, start).ShouldBeTrue("the original process is still the occupant of that pid");
        }
        finally
        {
            try
            {
                if (!sleep.HasExited) sleep.Kill();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }
    }

    private static bool SameGeneration(int pid, long startTicks)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            if (!LinuxProcessIdentity.TryParseStartTicks(stat, out var ticks) || ticks != startTicks)
                return false;
            var state = stat[stat.LastIndexOf(')') + 2];
            return state is not ('Z' or 'X');
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException)
        {
            return false;
        }
    }

    private static void KillSameGeneration(int pid, long startTicks)
    {
        if (!SameGeneration(pid, startTicks)) return;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            process.Kill();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
        }
    }

    private static string Retimed(string stat, long startTicks)
    {
        var endName = stat.LastIndexOf(')');
        var fields = stat[(endName + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        fields[19] = startTicks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return string.Concat(stat.AsSpan(0, endName + 2), string.Join(' ', fields));
    }
}
