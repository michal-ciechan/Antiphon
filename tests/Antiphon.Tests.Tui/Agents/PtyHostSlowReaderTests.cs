using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

/// <summary>
/// CARD-2780. An agent that does not read its terminal for a while blocks its healthy pty-host in the
/// write to the terminal, so the host takes no command either. The runner, the host process and the
/// terminal are real; the agent reads only when the test says so.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class PtyHostSlowReaderTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    // Longer than every write of a healthy host takes, so a limit on a write would show here.
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(2);

    // The first fills the terminal's buffer; the second exceeds what the pipe holds on any platform.
    private static readonly string First = new('a', 20 * 1024);
    private static readonly string Second = new('b', 1024 * 1024);

    [NativeLinuxOnly("The paused agent is a Unix shell script.")]
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(60_000)]
    public async Task C2780_An_agent_that_pauses_its_reading_gets_every_input_once(bool connectionDrops, CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartAsync(First.Length + Second.Length + 4, ct);
        using var connection = new CancellationTokenSource();
        var stuck = await agent.FillAsync(connection.Token);

        await Task.Delay(Pause);

        stuck.IsCompleted.ShouldBeFalse("the agent has not read yet");
        if (connectionDrops)
        {
            // The runner reconnects only when every request of the old connection has ended.
            connection.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(() => stuck.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        var next = agent.SendAsync("last", CancellationToken.None);
        agent.Read();

        (await next.WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        if (!connectionDrops)
            (await stuck.WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        await PhoneHomeLaunchRunner.UntilAsync(() => agent.Typed.Length == First.Length + Second.Length + 4, "everything was typed");
        (agent.Typed == First + Second + "last").ShouldBeTrue("each input once and in order");
        (await agent.Runner.GetAsync()).Status.ShouldBe("Running");
    }

    [NativeLinuxOnly("The paused agent is a Unix shell script.")]
    [Test]
    [Arguments("kill")]
    [Arguments("kill-generation")]
    [Arguments("release")]
    [Arguments("kill-all")]
    [Timeout(60_000)]
    public async Task C2780_A_stop_ends_an_agent_that_does_not_read(string stop, CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartAsync(1, ct);
        var stuck = await agent.FillAsync(CancellationToken.None);
        var behind = agent.SendAsync("behind", CancellationToken.None);
        var bound = TimeSpan.FromMilliseconds(500);
        var runtime = agent.Runner.Runtime;
        var id = agent.Runner.SessionId;

        var stopped = await (stop switch
        {
            "kill" => runtime.KillAsync(id, bound, CancellationToken.None),
            "kill-generation" => KillGenerationAsync(),
            "release" => runtime.ReleaseSlotAsync(id, "test", bound, CancellationToken.None),
            _ => KillAllAsync(),
        }).WaitAsync(TimeSpan.FromSeconds(10));

        stopped.Status.ShouldBe("Exited");
        stopped.ExitReason.ShouldBe("KilledByRequest");
        await agent.ShouldBeGoneAsync();
        Directory.Exists(agent.PwshCache).ShouldBeFalse("the host can no longer report the exit that deletes it");
        foreach (var input in new[] { stuck, behind })
            (await input.WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Error);

        async Task<RunnerSessionDto> KillGenerationAsync()
        {
            (await runtime.KillGenerationAsync(id, agent.Runner.Generation, bound, CancellationToken.None))
                .Outcome.ShouldBe(KillGenerationOutcomes.Killed);
            return await runtime.GetAsync(id, CancellationToken.None);
        }
        async Task<RunnerSessionDto> KillAllAsync() =>
            (await runtime.KillAllAsync(bound, CancellationToken.None)).ShouldHaveSingleItem();
    }

    /// <summary>A resize or a clear changes one session only, so its wait for the host holds up no other one.</summary>
    [NativeLinuxOnly("The paused agent is a Unix shell script.")]
    [Test]
    [Timeout(60_000)]
    public async Task C2780_A_command_that_waits_for_the_host_holds_up_neither_another_session_nor_a_stop(CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartAsync(1, ct);
        await agent.FillAsync(CancellationToken.None);
        // Called here, not on the pool, so each waits for the host when this returns.
        var waiting = new[]
        {
            agent.DispatchAsync(PhoneHomeOperation.Resize, new { sessionId = agent.Runner.SessionId, cols = 100, rows = 40 }),
            agent.DispatchAsync(PhoneHomeOperation.ClearBuffer, new { sessionId = agent.Runner.SessionId }),
        };
        var other = agent.Runner.Request with { SessionId = Guid.NewGuid(), Args = ["-c", "sleep 300"] };

        var launched = await agent.Runner.LaunchAsync(other, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15), ct);
        var killed = await agent.DispatchAsync(PhoneHomeOperation.KillGeneration,
            new { sessionId = other.SessionId, expectedAcceptedStartedAt = other.AcceptedStartedAt }).WaitAsync(TimeSpan.FromSeconds(15), ct);

        launched.Kind.ShouldBe(PhoneHomeFrameKind.Result, launched.ErrorDetail);
        killed.Kind.ShouldBe(PhoneHomeFrameKind.Result, killed.ErrorDetail);
        waiting.ShouldAllBe(command => !command.IsCompleted);

        var released = await agent.DispatchAsync(PhoneHomeOperation.ReleaseSlot,
            new { sessionId = agent.Runner.SessionId, reason = "test" }).WaitAsync(TimeSpan.FromSeconds(15), ct);

        released.Kind.ShouldBe(PhoneHomeFrameKind.Result, released.ErrorDetail);
        await agent.ShouldBeGoneAsync();
        (await Task.WhenAll(waiting).WaitAsync(Wait, ct)).ShouldAllBe(reply => reply.Kind == PhoneHomeFrameKind.Error);
    }

    /// <summary>An operation can hold the runner's lock while it waits for the session's gate, which the input holds.</summary>
    [NativeLinuxOnly("The paused agent is a Unix shell script.")]
    [Test]
    [Arguments("kill-generation")]
    [Arguments("release")]
    [Timeout(60_000)]
    public async Task C2780_A_stop_gets_past_an_operation_that_waits_for_the_stuck_session(string stop, CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartAsync(1, ct);
        await agent.FillAsync(CancellationToken.None);
        var id = agent.Runner.SessionId;
        var holder = agent.DispatchAsync(PhoneHomeOperation.StopCompactionContinuation,
            new CompactionStopFrame(id, Guid.NewGuid(), agent.Runner.Generation));
        holder.IsCompleted.ShouldBeFalse("it waits for the gate");

        var stopped = await (stop == "release"
            ? agent.DispatchAsync(PhoneHomeOperation.ReleaseSlot, new { sessionId = id, reason = "test" })
            : agent.DispatchAsync(PhoneHomeOperation.KillGeneration, new { sessionId = id, expectedAcceptedStartedAt = agent.Runner.Generation }))
            .WaitAsync(Wait, ct);

        stopped.Kind.ShouldBe(PhoneHomeFrameKind.Result, stopped.ErrorDetail);
        await agent.ShouldBeGoneAsync();
        await holder.WaitAsync(Wait, ct);
    }

    private sealed record CompactionStopFrame(Guid SessionId, Guid AttemptId, DateTime ExpectedAcceptedStartedAt,
        string NativeBoundaryIdentity = "b", string NativeContinuationIdentity = "c", int ThresholdMinutes = 10,
        string BindingIdentity = "t", long TranscriptRevision = 0, long OutputRevision = 0);

    [NativeLinuxOnly("The paused agent is a Unix shell script.")]
    [Test]
    [Timeout(60_000)]
    public async Task C2780_A_session_takes_input_again_after_a_stop_that_did_not_happen(CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartAsync(6, ct);
        agent.Read();
        var runtime = agent.Runner.Runtime;
        var gate = await agent.Runner.HoldAtTheSessionGateAsync();
        using var caller = new CancellationTokenSource();

        var stop = runtime.KillGenerationAsync(agent.Runner.SessionId, agent.Runner.Generation, TimeSpan.FromSeconds(5), caller.Token);
        var refused = await agent.DispatchAsync(PhoneHomeOperation.Resize,
            new { sessionId = agent.Runner.SessionId, cols = 100, rows = 40 }).WaitAsync(Wait, ct);
        caller.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => stop);
        gate.Release();

        refused.Kind.ShouldBe(PhoneHomeFrameKind.Error, "the stop was under way");
        (await agent.SendAsync("again!", CancellationToken.None).WaitAsync(Wait, ct)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        await PhoneHomeLaunchRunner.UntilAsync(() => agent.Typed == "again!", "the input was typed");
    }

    /// <summary>The runner knows that nothing was typed, so what it knows of the session's input stays true.</summary>
    [NativeLinuxOnly("The paused agent is a Unix shell script.")]
    [Test]
    [Timeout(60_000)]
    public async Task C2780_An_input_refused_by_a_stop_leaves_the_input_history_known(CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartAsync(6, ct);
        agent.Read();
        var session = agent.Runner.Runtime.SessionForTests(agent.Runner.SessionId);
        var before = await ObserveAsync();

        using (session.BeginStop())
        {
            (await agent.SendAsync("refused", CancellationToken.None).WaitAsync(Wait, ct)).Kind.ShouldBe(PhoneHomeFrameKind.Error);
            // The same for a stop that begins after the runtime's own check.
            await Should.ThrowAsync<IOException>(() => session.WriteAsync("refused", ct));
        }

        var after = await ObserveAsync();
        after.InputUncertain.ShouldBeFalse("no byte was written");
        after.InputRevision.ShouldBe(before.InputRevision);
        session.DeliveryEvidence.State.ShouldBe(TerminalSeatDeliveryState.Missing);
        (await agent.SendAsync("again!", CancellationToken.None).WaitAsync(Wait, ct)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        await PhoneHomeLaunchRunner.UntilAsync(() => agent.Typed == "again!", "only the second input was typed");

        async Task<ProviderDialogObservation> ObserveAsync() =>
            (await agent.Runner.Runtime.GetSnapshotAsync(agent.Runner.SessionId, ct)).Dialog.ShouldNotBeNull();
    }

    [NativeLinuxOnly("The paused agent is a Unix shell script.")]
    [Test]
    [Timeout(60_000)]
    public async Task C2780_A_stop_ends_an_agent_whose_host_lives_behind_a_closed_pipe(CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartAsync(1, ct);
        await agent.Runner.Runtime.SessionForTests(agent.Runner.SessionId).ClosePipeForTestAsync();

        var stopped = await agent.Runner.Runtime.KillAsync(agent.Runner.SessionId, TimeSpan.FromSeconds(5), CancellationToken.None)
            .WaitAsync(Wait, ct);

        stopped.Status.ShouldBe("Exited");
        stopped.ExitReason.ShouldBe("KilledByRequest");
        await agent.ShouldBeGoneAsync();
    }

    /// <summary>A runner that stops leaves its hosts to the next one, also with a command under way.</summary>
    [NativeLinuxOnly("The paused agent is a Unix shell script.")]
    [Test]
    [Timeout(60_000)]
    public async Task C2780_A_runner_that_stops_leaves_a_host_that_does_not_read_to_the_next_runner(CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartAsync(First.Length, ct);
        var stuck = await agent.FillAsync(CancellationToken.None);

        await agent.Runner.Runtime.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

        (await stuck.WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Error);
        agent.Read();
        await PhoneHomeLaunchRunner.UntilAsync(() => agent.Typed.Length == First.Length, "the first input was typed");
        await using var next = agent.NewRuntime();
        await next.AdoptOrphanedHostsAsync(new SystemProcessLivenessProbe(), CancellationToken.None);
        next.List().ShouldHaveSingleItem().Status.ShouldBe("Running");
        await next.ReleaseSlotAsync(agent.Runner.SessionId, "test", TimeSpan.FromSeconds(5), CancellationToken.None);
        await agent.ShouldBeGoneAsync();
    }

    private sealed class PausedAgent : IAsyncDisposable
    {
        private int _hostPid;
        private int _childPid;
        private CancellationTokenRegistration _timeout;

        private PausedAgent(int length) => Runner = new PhoneHomeLaunchRunner(["-c",
            $"stty raw -echo; : > ready; while [ ! -e go ]; do sleep 0.05; done; head -c {length} > typed; exec sleep 300"]);

        public PhoneHomeLaunchRunner Runner { get; }
        private string PathOf(string name) => Path.Combine(Runner.Request.Cwd!, name);
        public string Typed => File.Exists(PathOf("typed")) ? File.ReadAllText(PathOf("typed")) : "";

        public string PwshCache { get; private set; } = "";

        public static async Task<PausedAgent> StartAsync(int length, CancellationToken timeout)
        {
            var agent = new PausedAgent(length);
            var launched = await agent.Runner.LaunchAsync(CancellationToken.None).WaitAsync(Wait);
            launched.Kind.ShouldBe(PhoneHomeFrameKind.Result, launched.ErrorDetail);
            var session = await agent.Runner.GetAsync();
            agent._hostPid = session.HostPid.ShouldNotBeNull();
            agent._childPid = session.Pid.ShouldNotBeNull();
            agent.PwshCache = agent.Runner.Runtime.SessionForTests(session.SessionId).PwshCacheDirectory.ShouldNotBeNull();
            // Whatever still waits for the host ends with it, the cleanup of a failed test included.
            agent._timeout = timeout.Register(agent.KillHost);
            await PhoneHomeLaunchRunner.UntilAsync(() => File.Exists(agent.PathOf("ready")), "the agent runs");
            return agent;
        }

        /// <summary>Returns the input that the host does not take.</summary>
        public async Task<Task<PhoneHomeFrame>> FillAsync(CancellationToken connection)
        {
            (await SendAsync(First, CancellationToken.None).WaitAsync(Wait)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
            var stuck = SendAsync(Second, connection);
            stuck.IsCompleted.ShouldBeFalse("the host waits for the agent");
            return stuck;
        }

        // Called on the test's thread, so the write has begun when this returns.
        public Task<PhoneHomeFrame> SendAsync(string input, CancellationToken connection) =>
            DispatchAsync(PhoneHomeOperation.Input, new { sessionId = Runner.SessionId, input }, connection);

        public Task<PhoneHomeFrame> DispatchAsync(PhoneHomeOperation operation, object payload, CancellationToken connection = default) =>
            Runner.Dispatcher.DispatchAsync(PhoneHomeLaunchRunner.Frame(operation, payload), connection);

        public void Read() => File.WriteAllText(PathOf("go"), "");

        public SessionRunnerRuntime NewRuntime() => new(
            Options.Create(new SessionRunnerSettings
            {
                SessionLogPath = Path.GetDirectoryName(Runner.Request.Cwd)!, PtyHostLingerHours = 0.02, CpuWatchdogEnabled = false,
            }), NullLogger<SessionRunnerRuntime>.Instance);

        public async Task ShouldBeGoneAsync()
        {
            var probe = new SystemProcessLivenessProbe();
            foreach (var pid in new[] { _hostPid, _childPid })
                await PhoneHomeLaunchRunner.UntilAsync(() => probe.TryGetStartTimeUtc(pid) is null, $"process {pid} ended");
        }

        private void KillHost()
        {
            try
            {
                using var host = System.Diagnostics.Process.GetProcessById(_hostPid);
                host.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { /* It has ended. */ }
        }

        public async ValueTask DisposeAsync()
        {
            Read();
            await Runner.DisposeAsync();
            _timeout.Dispose();
        }
    }
}
