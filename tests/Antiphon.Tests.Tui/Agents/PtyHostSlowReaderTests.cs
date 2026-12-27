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

    [NativeLinuxOnly("The paused agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [Timeout(60_000)]
    public async Task C2780_An_agent_that_pauses_its_reading_gets_every_input_once(bool connectionDrops, CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartPausedAsync(First.Length + Second.Length + 4, ct);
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

    [NativeLinuxOnly("The paused agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Arguments("kill")]
    [Arguments("kill-generation")]
    [Arguments("release")]
    [Arguments("kill-all")]
    [Timeout(60_000)]
    public async Task C2780_A_stop_ends_an_agent_that_does_not_read(string stop, CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartPausedAsync(1, ct);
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
    [NativeLinuxOnly("The paused agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Timeout(60_000)]
    public async Task C2780_A_command_that_waits_for_the_host_holds_up_neither_another_session_nor_a_stop(CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartPausedAsync(1, ct);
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

    /// <summary>Another operation can hold the runner's lock for minutes; what waits for the stuck host ends at once.</summary>
    [NativeLinuxOnly("The paused agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Arguments("kill-generation")]
    [Arguments("release")]
    [Timeout(60_000)]
    public async Task C2780_A_stop_ends_what_waits_for_the_stuck_host_before_it_has_the_runners_lock(string stop, CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartPausedAsync(1, ct);
        var stuck = await agent.FillAsync(CancellationToken.None);
        var id = agent.Runner.SessionId;
        var holder = agent.Runner.HoldBeforeProcess();
        var launch = agent.Runner.LaunchAsync(agent.Runner.Request with { SessionId = Guid.NewGuid(), Args = ["-c", "sleep 300"] }, CancellationToken.None);
        await holder.Entered.WaitAsync(Wait, ct);

        var stopping = stop == "release"
            ? agent.DispatchAsync(PhoneHomeOperation.ReleaseSlot, new { sessionId = id, reason = "test" })
            : agent.DispatchAsync(PhoneHomeOperation.KillGeneration, new { sessionId = id, expectedAcceptedStartedAt = agent.Runner.Generation });

        (await stuck.WaitAsync(TimeSpan.FromSeconds(5), ct)).Kind.ShouldBe(PhoneHomeFrameKind.Error);
        stopping.IsCompleted.ShouldBeFalse("the launch has the lock");
        holder.Release();
        var stopped = await stopping.WaitAsync(Wait, ct);
        stopped.Kind.ShouldBe(PhoneHomeFrameKind.Result, stopped.ErrorDetail);
        await agent.ShouldBeGoneAsync();
        (await launch.WaitAsync(Wait, ct)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
    }

    /// <summary>The operations of the test above, with real sessions and an input that a real host does not take.</summary>
    [NativeLinuxOnly("The paused agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Arguments(PhoneHomeOperation.StopCompactionContinuation)]
    [Arguments(PhoneHomeOperation.ReleaseTerminalSeat)]
    [Arguments(PhoneHomeOperation.KillGeneration)]
    [Timeout(60_000)]
    public async Task C2786_An_operation_on_a_stuck_session_holds_up_no_other_session(PhoneHomeOperation operation, CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartPausedAsync(1, ct);
        var runner = agent.Runner;
        var first = await LaunchOtherAsync();
        var stuck = await agent.FillAsync(CancellationToken.None);

        var asked = agent.DispatchAsync(operation, operation switch
        {
            // Of another generation, so it does not stop the session and does not end the input.
            PhoneHomeOperation.KillGeneration => (object)new { sessionId = runner.SessionId, expectedAcceptedStartedAt = runner.Generation.AddMinutes(-1) },
            PhoneHomeOperation.StopCompactionContinuation => new CompactionStopFrame(runner.SessionId, Guid.NewGuid(), runner.Generation),
            _ => new PhoneHomeTerminalSeatReleaseRequest(runner.SessionId, new TerminalSeatReleaseRequest(
                Guid.NewGuid(), new TerminalSeatObservationRequest(runner.Runtime.RunnerStoreId, runner.Generation, "", -1, true), "token")),
        });

        await PassesAsync(agent.DispatchAsync(PhoneHomeOperation.Input, new { sessionId = first.SessionId, input = "x" }));
        await PassesAsync(agent.DispatchAsync(PhoneHomeOperation.KillGeneration,
            new { sessionId = first.SessionId, expectedAcceptedStartedAt = first.AcceptedStartedAt }));
        await LaunchOtherAsync();
        stuck.IsCompleted.ShouldBeFalse("none of this touched the stuck session");
        (await runner.GetAsync()).Status.ShouldBe("Running");

        await PassesAsync(agent.DispatchAsync(PhoneHomeOperation.ReleaseSlot, new { sessionId = runner.SessionId, reason = "test" }));
        await agent.ShouldBeGoneAsync();
        await asked.WaitAsync(Wait, ct);

        async Task<RunnerLaunchRequest> LaunchOtherAsync()
        {
            var other = runner.Request with { SessionId = Guid.NewGuid(), Args = ["-c", "sleep 300"] };
            await PassesAsync(runner.LaunchAsync(other, CancellationToken.None));
            return other;
        }
        async Task PassesAsync(Task<PhoneHomeFrame> command)
        {
            var reply = await command.WaitAsync(TimeSpan.FromSeconds(15), ct);
            reply.Kind.ShouldBe(PhoneHomeFrameKind.Result, reply.ErrorDetail);
        }
    }

    /// <summary>
    /// The runner refuses launches and inputs of every session when too many requests are under way. The
    /// server gives up on a resize that waits for a host and sends the next one, so only the last may stay.
    /// </summary>
    [NativeLinuxOnly("The paused agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Timeout(60_000)]
    public async Task C2786_Resizes_of_a_stuck_session_do_not_use_up_the_runners_requests(CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartPausedAsync(First.Length + Second.Length, ct);
        await using var host = await PhoneHomeTestHost.StartAsync();
        using var service = agent.Runner.ConnectTo(host, maxInFlightRequests: 4);
        await service.StartAsync(ct);
        try
        {
            host.Directory.MarkRecovered(await host.WaitLiveAsync());
            var client = host.Directory.Resolve(host.AllowedRunnerId);
            var stuck = await agent.FillAsync(CancellationToken.None);

            var waiting = client.ResizeAsync(agent.Runner.SessionId, 100, 40, ct);
            for (var cols = 101; cols < 112; cols++)
            {
                var newer = client.ResizeAsync(agent.Runner.SessionId, cols, 40, ct);
                await waiting.WaitAsync(TimeSpan.FromSeconds(10), ct);
                waiting = newer;
            }

            waiting.IsCompleted.ShouldBeFalse("the last size is the one that counts");

            var other = agent.Runner.Spec with { Args = ["-c", "sleep 300"] };
            (await client.StartAsync(Guid.NewGuid(), other, ct)).Status.ShouldBe("Running");
            agent.Read();
            await waiting.WaitAsync(Wait, ct);
            (await stuck.WaitAsync(Wait, ct)).Kind.ShouldBe(PhoneHomeFrameKind.Result);
            await PhoneHomeLaunchRunner.UntilAsync(() => agent.Typed.Length == First.Length + Second.Length, "everything was typed");
            (agent.Typed == First + Second).ShouldBeTrue("a replaced resize cuts no input");
            await PhoneHomeLaunchRunner.UntilAsync(() => agent.Size == "40 111", "the terminal has the last size");
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    [NativeLinuxOnly("The paused agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Timeout(60_000)]
    public async Task C2786_A_stop_is_never_refused_for_the_number_of_requests(CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartPausedAsync(1, ct);
        await using var host = await PhoneHomeTestHost.StartAsync();
        using var service = agent.Runner.ConnectTo(host, maxInFlightRequests: 2);
        await service.StartAsync(ct);
        try
        {
            host.Directory.MarkRecovered(await host.WaitLiveAsync());
            var client = host.Directory.Resolve(host.AllowedRunnerId);
            await agent.FillAsync(CancellationToken.None);
            var waiting = new[] { "a", "b" }.Select(text => client.SendInputAsync(agent.Runner.SessionId, text, ct)).ToArray();
            // Refused, so the runner has both and is at its limit.
            await UntilRefusedAsync();

            var killed = await client.KillGenerationAsync(agent.Runner.SessionId, agent.Runner.Generation, ct).WaitAsync(Wait, ct);

            killed.Outcome.ShouldBe(KillGenerationOutcomes.Killed);
            await agent.ShouldBeGoneAsync();
            foreach (var input in waiting)
                await Should.ThrowAsync<Exception>(() => input.WaitAsync(Wait, ct));

            async Task UntilRefusedAsync()
            {
                while (true)
                {
                    try { await client.ResizeAsync(agent.Runner.SessionId, 100, 40, ct).WaitAsync(TimeSpan.FromMilliseconds(200), ct); }
                    catch (System.TimeoutException) { continue; }
                    catch (Antiphon.Server.Application.Exceptions.ConflictException refused) when (refused.Code == PhoneHomeProblemTypes.RequestLimit) { return; }
                }
            }
        }
        finally { await service.StopAsync(CancellationToken.None); }
    }

    private sealed record CompactionStopFrame(Guid SessionId, Guid AttemptId, DateTime ExpectedAcceptedStartedAt,
        string NativeBoundaryIdentity = "b", string NativeContinuationIdentity = "c", int ThresholdMinutes = 10,
        string BindingIdentity = "t", long TranscriptRevision = 0, long OutputRevision = 0);

    [NativeLinuxOnly("The paused agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Timeout(60_000)]
    public async Task C2780_A_session_takes_input_again_after_a_stop_that_did_not_happen(CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartPausedAsync(6, ct);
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
    [NativeLinuxOnly("The paused agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Timeout(60_000)]
    public async Task C2780_An_input_refused_by_a_stop_leaves_the_input_history_known(CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartPausedAsync(6, ct);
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

    [NativeLinuxOnly("The paused agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Timeout(60_000)]
    public async Task C2780_A_stop_ends_an_agent_whose_host_lives_behind_a_closed_pipe(CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartPausedAsync(1, ct);
        await agent.Runner.Runtime.SessionForTests(agent.Runner.SessionId).ClosePipeForTestAsync();

        var stopped = await agent.Runner.Runtime.KillAsync(agent.Runner.SessionId, TimeSpan.FromSeconds(5), CancellationToken.None)
            .WaitAsync(Wait, ct);

        stopped.Status.ShouldBe("Exited");
        stopped.ExitReason.ShouldBe("KilledByRequest");
        await agent.ShouldBeGoneAsync();
    }

    /// <summary>A runner that stops leaves its hosts to the next one, also with a command under way.</summary>
    [NativeLinuxOnly("The paused agent is a Unix shell script.", RunsOnMacOs = true)]
    [Test]
    [Timeout(60_000)]
    public async Task C2780_A_runner_that_stops_leaves_a_host_that_does_not_read_to_the_next_runner(CancellationToken ct)
    {
        await using var agent = await PausedAgent.StartPausedAsync(First.Length, ct);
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
            $"stty raw -echo; : > ready; while [ ! -e go ]; do sleep 0.05; done; head -c {length} > typed; " +
            "i=0; while [ $i -lt 300 ]; do stty size > size; sleep 1; i=$((i+1)); done"]);

        public PhoneHomeLaunchRunner Runner { get; }
        private string PathOf(string name) => Path.Combine(Runner.Request.Cwd!, name);
        public string Typed => File.Exists(PathOf("typed")) ? File.ReadAllText(PathOf("typed")) : "";

        /// <summary>What the agent's terminal reports as its rows and columns, once the agent has read everything.</summary>
        public string Size => File.Exists(PathOf("size")) ? File.ReadAllText(PathOf("size")).Trim() : "";

        public string PwshCache { get; private set; } = "";

        public static async Task<PausedAgent> StartPausedAsync(int length, CancellationToken timeout)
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
