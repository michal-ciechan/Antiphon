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
}
