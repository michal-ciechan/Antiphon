using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

[NotInParallel("SessionLiveness")]
[ParallelLimiter<ProcessSpawnLimit>]
public class RemoteControlConditionalInputTests
{
    // CARD-1652: cmd.exe on Windows, /bin/sh elsewhere; a hard-coded cmd.exe never runs on Linux.
    private static string Cmd => TestShell.ShellPath;

    [Test]
    public async Task C514_Input_uses_microsecond_accepted_generation()
    {
        var logRoot = TestSessionLogRoot.Create("c514-gen");
        await using var runtime = Runtime(logRoot);
        var sessionId = Guid.NewGuid();
        var generation = SessionGeneration.Normalize(DateTime.UtcNow);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await WithHostsAsync(runtime, sessionId, cts.Token, async hosts =>
        {
            await hosts.StartAsync(Launch(sessionId, generation));
            await Task.Delay(300, cts.Token);
            var snapshot = await runtime.GetSnapshotAsync(sessionId, CancellationToken.None);

            var written = await runtime.SendConditionalInputAsync(
                sessionId,
                new RunnerConditionalInputRequest(generation, snapshot.LastSequence, "echo ok\r"),
                cts.Token);
            written.Outcome.ShouldBe(ConditionalInputOutcomes.Written);
            runtime.SnapshotBackendWrites().ShouldContain(w => w.SessionId == sessionId && w.Input.Contains("echo ok", StringComparison.Ordinal));

            var mismatch = SessionGeneration.Normalize(generation.AddTicks(SessionGeneration.MicrosecondTicks));
            var refused = await runtime.SendConditionalInputAsync(
                sessionId,
                new RunnerConditionalInputRequest(mismatch, snapshot.LastSequence, "echo no\r"),
                cts.Token);
            refused.Outcome.ShouldBe(ConditionalInputOutcomes.GenerationMismatch);
            runtime.SnapshotBackendWrites().Count(w => w.Input.Contains("echo no", StringComparison.Ordinal)).ShouldBe(0);
        });
    }

    [Test]
    public async Task C514_Stale_sequence_refuses_with_zero_backend_bytes()
    {
        var logRoot = TestSessionLogRoot.Create("c514-seq");
        await using var runtime = Runtime(logRoot);
        var sessionId = Guid.NewGuid();
        var generation = SessionGeneration.Normalize(DateTime.UtcNow);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await WithHostsAsync(runtime, sessionId, cts.Token, async hosts =>
        {
            await hosts.StartAsync(Launch(sessionId, generation));
            var snapshot = await runtime.GetSnapshotAsync(sessionId, CancellationToken.None);
            var refused = await runtime.SendConditionalInputAsync(
                sessionId,
                new RunnerConditionalInputRequest(generation, snapshot.LastSequence + 50, "stale\r"),
                cts.Token);
            refused.Outcome.ShouldBe(ConditionalInputOutcomes.StaleObservation);
            runtime.SnapshotBackendWrites().ShouldBeEmpty();
        });
    }

    [Test]
    public async Task C514_Replacement_cannot_enter_between_validation_and_write()
    {
        var logRoot = TestSessionLogRoot.Create("c514-gate");
        await using var runtime = Runtime(logRoot);
        var sessionId = Guid.NewGuid();
        var generationA = SessionGeneration.Normalize(DateTime.UtcNow);
        var generationB = SessionGeneration.Next(generationA, DateTime.UtcNow.AddMinutes(1));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await WithHostsAsync(runtime, sessionId, cts.Token, async hosts =>
        {
            await hosts.StartAsync(Launch(sessionId, generationA));
            await Task.Delay(300, cts.Token);
            var snapshot = await runtime.GetSnapshotAsync(sessionId, CancellationToken.None);
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            runtime.ConditionalInputBeforeWrite = async (_, _) =>
            {
                held.TrySetResult();
                await proceed.Task.WaitAsync(cts.Token);
            };

            var write = runtime.SendConditionalInputAsync(
                sessionId,
                new RunnerConditionalInputRequest(generationA, snapshot.LastSequence, "hold\r"),
                cts.Token);
            await held.Task.WaitAsync(cts.Token);
            // Live StartAsync refuses the id; replacement is kill-generation then relaunch, both under the launch gate.
            var replace = ReplaceGenerationAsync();
            await Task.Delay(200, cts.Token);
            replace.IsCompleted.ShouldBeFalse();
            proceed.TrySetResult();
            var result = await write;
            // CARD-2780: the replacement's kill has begun, so the held input is refused before its first byte.
            result.Outcome.ShouldBe(SessionRunnerRuntime.ReleaseInProgressInputOutcome);
            await replace;
            runtime.Get(sessionId).AcceptedStartedAt.ShouldBe(generationB);
            runtime.SnapshotBackendWrites()
                .ShouldNotContain(w => w.Input.Contains("hold", StringComparison.Ordinal));

            async Task ReplaceGenerationAsync()
            {
                var killed = await runtime.KillGenerationAsync(
                    sessionId, generationA, TimeSpan.FromSeconds(5), cts.Token);
                killed.Killed.ShouldBeTrue();
                await hosts.StartAsync(Launch(sessionId, generationB));
            }
        });
    }

    [Test]
    public async Task C514_Nonwritable_destinations_have_distinct_refusals()
    {
        var logRoot = TestSessionLogRoot.Create("c514-dest");
        await using var runtime = Runtime(logRoot);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var missing = await runtime.SendConditionalInputAsync(
            Guid.NewGuid(),
            new RunnerConditionalInputRequest(DateTime.UtcNow, 0, "x"),
            cts.Token);
        missing.Outcome.ShouldBe(ConditionalInputOutcomes.Missing);

        var sessionId = Guid.NewGuid();
        var generation = SessionGeneration.Normalize(DateTime.UtcNow);
        await WithHostsAsync(runtime, sessionId, cts.Token, async hosts =>
        {
            await hosts.StartAsync(Launch(sessionId, generation));
            await runtime.KillAsync(sessionId, TimeSpan.FromSeconds(5), cts.Token);
            var snapshot = await runtime.GetSnapshotAsync(sessionId, CancellationToken.None);
            var exited = await runtime.SendConditionalInputAsync(
                sessionId,
                new RunnerConditionalInputRequest(generation, snapshot.LastSequence, "x"),
                cts.Token);
            exited.Outcome.ShouldBe(ConditionalInputOutcomes.Exited);
            runtime.SnapshotBackendWrites().ShouldBeEmpty();
        });
    }

    [Test]
    public async Task C0531_Failed_assertion_leaves_no_host_behind()
    {
        // CARD-0531: a c514 case that fails an assertion must still kill its pty-host and shell.
        var logRoot = TestSessionLogRoot.Create("c514-gen");
        await using var runtime = Runtime(logRoot);
        var sessionId = Guid.NewGuid();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        (int Pid, DateTime StartedAtUtc)? host = null;

        // Should.ThrowAsync rethrows a ShouldAssertException, so the expected failure is caught by hand.
        var failed = false;
        try
        {
            await WithHostsAsync(runtime, sessionId, cts.Token, async hosts =>
            {
                host = await hosts.StartAsync(Launch(sessionId, SessionGeneration.Normalize(DateTime.UtcNow)));
                host.ShouldNotBeNull("the session reported a live pty-host");
                "assertion".ShouldBe("a failure before teardown");
            });
        }
        catch (ShouldAssertException) { failed = true; }

        failed.ShouldBeTrue("the case body failed its assertion");

        await TestSessionTeardown.AssertHostGoneAsync(host, TimeSpan.FromSeconds(2));
    }

    private sealed class Hosts(SessionRunnerRuntime runtime, CancellationToken ct)
    {
        public List<(int Pid, DateTime StartedAtUtc)?> Started { get; } = [];

        public async Task<(int Pid, DateTime StartedAtUtc)?> StartAsync(RunnerLaunchRequest launch)
        {
            var host = TestSessionTeardown.CaptureHost(await runtime.StartAsync(launch, ct));
            lock (Started) Started.Add(host);
            return host;
        }
    }

    /// <summary>CARD-0531: runs a case on real pty-hosts. A bare tail KillAsync was skipped when an
    /// assertion failed, and dispose detaches, so the host and its shell kept running and held the
    /// test cwd. Every host started here is killed and awaited in a finally, then checked gone.</summary>
    private static async Task WithHostsAsync(
        SessionRunnerRuntime runtime, Guid sessionId, CancellationToken ct, Func<Hosts, Task> body)
    {
        var hosts = new Hosts(runtime, ct);
        (int Pid, DateTime StartedAtUtc)?[] started;
        try
        {
            await body(hosts);
        }
        finally
        {
            lock (hosts.Started) started = [.. hosts.Started];
            var current = started.LastOrDefault();
            await TestSessionTeardown.KillAndAwaitHostExitAsync(runtime, sessionId, current?.Pid, current?.StartedAtUtc);
            foreach (var host in started)
                TestSessionTeardown.KillHost(host);
        }
        foreach (var host in started)
            await TestSessionTeardown.AssertHostGoneAsync(host, TimeSpan.FromSeconds(5));
    }

    private static SessionRunnerRuntime Runtime(string logRoot) =>
        new(Options.Create(new SessionRunnerSettings
        {
            SessionLogPath = logRoot,
            PtyHostLingerHours = 0.02,
            CpuWatchdogEnabled = false,
        }), NullLogger<SessionRunnerRuntime>.Instance);

    private static RunnerLaunchRequest Launch(Guid sessionId, DateTime generation) =>
        new(sessionId, Cmd, TestShell.InteractiveArgs,
            new Dictionary<string, string>(), Path.GetTempPath(), 80, 24,
            AcceptedStartedAt: generation);
}
