using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-2626: a session-stop slot release must ack the exited pty-host before it forgets the
/// session. Live, about 45% of releases disposed the client before the exit handler's async ack
/// ran, and the host lingered 24 h with no manifest. The exit handler's ack is held through the
/// <c>ExitAckForTest</c> seam, so the release alone decides whether the host is told to go.
/// </summary>
[NotInParallel("SessionLiveness")]
[ParallelLimiter<ProcessSpawnLimit>]
public class C2626ReleaseAcksExitedHostTests
{
    private const string AckLine = "Host exiting: shutdown ack from runner";
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    [Test]
    [Timeout(40_000)]
    public async Task C2626_session_stop_release_acks_the_host_when_the_exit_handler_ack_is_late(CancellationToken ct)
    {
        await RunAsync("c2626-release", killFirst: false, ct);
    }

    [Test]
    [Timeout(40_000)]
    public async Task C2626_release_after_a_separate_kill_acks_the_exited_host(CancellationToken ct)
    {
        await RunAsync("c2626-release", killFirst: true, ct);
    }

    private static async Task RunAsync(string prefix, bool killFirst, CancellationToken ct)
    {
        var settings = new SessionRunnerSettings
        {
            SessionLogPath = TestSessionLogRoot.Create(prefix),
            // The linger TTL must not end the host inside the test: only an ack or a kill may.
            PtyHostLingerHours = 1,
            CpuWatchdogEnabled = false,
        };
        await using var runtime = new SessionRunnerRuntime(Options.Create(settings), NullLogger<SessionRunnerRuntime>.Instance);
        var sessionId = Guid.NewGuid();
        var host = TestSessionTeardown.CaptureHost(await runtime.StartAsync(new RunnerLaunchRequest(
            sessionId, TestShell.ShellPath, TestShell.InteractiveArgs, new Dictionary<string, string>(),
            Path.GetTempPath(), 80, 24), ct));
        var exitAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            host.ShouldNotBeNull("the session reported a live pty-host");
            runtime.SessionForTests(sessionId).ExitAckForTest = () => exitAck.Task;

            if (killFirst)
            {
                await runtime.KillAsync(sessionId, Bound, ct);
                runtime.Get(sessionId).Status.ShouldBe("Exited");
            }

            await runtime.ReleaseSlotAsync(sessionId, "session-stop", Bound, ct);

            // Decisive: the release itself acked the host (the exit handler's ack is still held).
            await TestSessionTeardown.AssertHostGoneAsync(host, Bound);
            var log = await File.ReadAllTextAsync(Path.Combine(settings.PtyHostLogDir, $"{sessionId:N}.log"), ct);
            log.ShouldContain(AckLine, customMessage: "the host went by the runner ack, not by the kill escalation");
        }
        finally
        {
            exitAck.TrySetResult();
            TestSessionTeardown.KillHost(host);
        }
    }

    /// <summary>
    /// CARD-2626 Review D-1: after a runner restart a dead host's manifest is registered as
    /// adopted-exited, and its pid can be reused by another session's live pty-host. The
    /// session-stop release of the dead record must not wait on or kill that stranger: an adopted
    /// dead record knows no host start time, so it proves nothing about the pid and kills nothing.
    /// </summary>
    [Test]
    [Timeout(40_000)]
    public async Task C2626_release_of_an_adopted_dead_record_spares_a_live_host_that_reused_its_pid(CancellationToken ct)
    {
        var victimSettings = new SessionRunnerSettings
        {
            SessionLogPath = TestSessionLogRoot.Create("c2626-release"),
            PtyHostLingerHours = 1,
            CpuWatchdogEnabled = false,
        };
        await using var victimRuntime = new SessionRunnerRuntime(Options.Create(victimSettings), NullLogger<SessionRunnerRuntime>.Instance);
        var victimId = Guid.NewGuid();
        var victim = TestSessionTeardown.CaptureHost(await victimRuntime.StartAsync(new RunnerLaunchRequest(
            victimId, TestShell.ShellPath, TestShell.InteractiveArgs, new Dictionary<string, string>(),
            Path.GetTempPath(), 80, 24), ct));
        try
        {
            victim.ShouldNotBeNull("the victim session reported a live pty-host");
            var settings = new SessionRunnerSettings
            {
                SessionLogPath = TestSessionLogRoot.Create("c2626-release"),
                PtyHostLingerHours = 1,
                CpuWatchdogEnabled = false,
            };
            var deadId = Guid.NewGuid();
            Directory.CreateDirectory(settings.PtyHostManifestDir);
            new PtyHostManifest
            {
                SessionId = deadId,
                PipeName = "dead-host",
                // The dead host's pid, now reused by the victim's live host; its own start time.
                HostPid = victim.Value.Pid,
                HostStartTimeUtc = victim.Value.StartedAtUtc.AddHours(-1),
                ExitReason = "ProcessVanished",
                ExitedAtUtc = DateTime.UtcNow.AddMinutes(-5),
                CreatedAtUtc = DateTime.UtcNow.AddHours(-2),
            }.SaveAtomic(PtyHostManifest.PathFor(settings.PtyHostManifestDir, deadId));
            await using var runtime = new SessionRunnerRuntime(Options.Create(settings), NullLogger<SessionRunnerRuntime>.Instance);
            await runtime.AdoptOrphanedHostsAsync(new DeadHostProbe(), ct);
            runtime.Get(deadId).Status.ShouldBe("Exited");

            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            await runtime.ReleaseSlotAsync(deadId, "session-stop", Bound, ct);
            elapsed.Stop();

            await Task.Delay(500, ct);
            IsLiveAt(victim.Value.Pid, victim.Value.StartedAtUtc).ShouldBeTrue(
                "c2626-d1-victim-killed: the release killed another session's live host");
            victimRuntime.Get(victimId).Status.ShouldNotBe("Exited", "c2626-d1-victim-session-exited");
            elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(2),
                "c2626-d1-release-waited: an unproven pid must not be waited on until the kill window");
        }
        finally
        {
            await TestSessionTeardown.KillAndAwaitHostExitAsync(victimRuntime, victimId, victim?.Pid, victim?.StartedAtUtc);
        }
    }

    private static bool IsLiveAt(int pid, DateTime startedAtUtc)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited
                && (process.StartTime.ToUniversalTime() - startedAtUtc).Duration() <= TimeSpan.FromSeconds(1);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private sealed class DeadHostProbe : IProcessLivenessProbe
    {
        public bool IsAlive(int pid, DateTime startedAt) => false;
        public string? TryGetProcessName(int pid) => null;
        public DateTime? TryGetStartTimeUtc(int pid) => null;
    }
}
