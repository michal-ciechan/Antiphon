using System.Text.Json;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-2786. An input to a host that does not read holds its session's gate for as long as the agent
/// does not read. An operation on that session must not wait for the gate while it holds the runner's
/// lock, because every launch and stop of the other sessions needs that lock.
/// </summary>
[Category("Integration")]
public class BusySessionGateTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    [Test]
    [Arguments(PhoneHomeOperation.StopCompactionContinuation, "busy", "missing")]
    [Arguments(PhoneHomeOperation.WorkspacePark, "park_session_busy", "park_generation_changed")]
    [Arguments(PhoneHomeOperation.ReleaseTerminalSeat, "PendingDelivery", "StaleObservation")]
    [Arguments(PhoneHomeOperation.PrepareAbsenceEvidence, RunnerAbsenceRefusalCodes.Unavailable, "Prepared")]
    [Arguments(PhoneHomeOperation.CertifyAbsence, RunnerAbsenceRefusalCodes.Unavailable, RunnerAbsenceRefusalCodes.NotPrepared)]
    [Arguments(PhoneHomeOperation.ReadCustody, "custody_session_busy", "custody_observer_unavailable")]
    public async Task C2786_An_operation_on_a_busy_session_is_refused_and_may_be_repeated(
        PhoneHomeOperation operation, string busy, string repeated)
    {
        await using var world = await RuntimeWorld.CreateAsync(park: new RunnerWorkspaceParkService());
        var dispatcher = Dispatcher(world);
        var id = Session(operation, world);
        var gate = world.Runtime.LaunchGateForTest(id);
        await gate.WaitAsync(Wait);
        var payload = Payload(operation, world, id);
        string answer;
        try
        {
            var asked = dispatcher.DispatchAsync(Frame(operation, payload()), CancellationToken.None);
            await OtherSessionsStopsPassAsync(dispatcher);
            answer = Answer(await asked.WaitAsync(Wait));
        }
        finally { gate.Release(); }

        answer.ShouldBe(busy);
        Answer(await dispatcher.DispatchAsync(Frame(operation, payload()), CancellationToken.None).WaitAsync(Wait))
            .ShouldBe(repeated, "the refusal left nothing behind");
    }

    /// <summary>Most commands hold the gate for a moment only. An older server takes the compaction refusal for a decision.</summary>
    [Test]
    [Arguments(PhoneHomeOperation.StopCompactionContinuation, "missing")]
    [Arguments(PhoneHomeOperation.WorkspacePark, "park_generation_changed")]
    [Arguments(PhoneHomeOperation.ReleaseTerminalSeat, "StaleObservation")]
    [Arguments(PhoneHomeOperation.PrepareAbsenceEvidence, "Prepared")]
    [Arguments(PhoneHomeOperation.CertifyAbsence, RunnerAbsenceRefusalCodes.NotPrepared)]
    [Arguments(PhoneHomeOperation.ReadCustody, "custody_observer_unavailable")]
    public async Task C2786_An_operation_waits_for_a_session_that_is_busy_for_a_moment(PhoneHomeOperation operation, string answer)
    {
        await using var world = await RuntimeWorld.CreateAsync(park: new RunnerWorkspaceParkService());
        var dispatcher = Dispatcher(world);
        var id = Session(operation, world);
        var gate = world.Runtime.LaunchGateForTest(id);
        gate.Wait(0).ShouldBeTrue();
        Task<PhoneHomeFrame> asked;
        try
        {
            // This dispatcher has no other work. Its first incomplete await is the held session gate.
            asked = dispatcher.DispatchAsync(Frame(operation, Payload(operation, world, id)()), CancellationToken.None);
            asked.IsCompleted.ShouldBeFalse("the operation must wait instead of refusing the busy session");
        }
        finally { gate.Release(); }

        // Only a deadlock guard. Once admitted, the operation can still be queued or flushing files.
        Answer(await asked.WaitAsync(TimeSpan.FromSeconds(12))).ShouldBe(answer);
    }

    /// <summary>A launch reads all reservations, and one that is only half written looks like a damaged store.</summary>
    [Test]
    public async Task C2786_Custody_seals_break_no_launch_of_another_session()
    {
        await using var world = await RuntimeWorld.CreateAsync();
        world.ThrowAtEffect = true;
        var dispatcher = Dispatcher(world);
        var seals = Enumerable.Range(0, 150).Select(_ => Task.Run(() => dispatcher.DispatchAsync(Frame(PhoneHomeOperation.ReadCustody,
            new PhoneHomeReadCustodyRequest(Binding(world, Guid.NewGuid()), Seal: true)), CancellationToken.None))).ToArray();
        // CARD-2791: the runner's own route seals and reads without the runner's lock.
        var routed = Enumerable.Range(0, 150).Select(_ => Task.Run(async () =>
        {
            var binding = Binding(world, Guid.NewGuid());
            await world.Runtime.ReadCustodyAsync(binding, seal: true, CancellationToken.None);
            world.Runtime.ResolveCustodyBinding(binding.Generation.SessionId, binding.ExecutionId, RuntimeWorld.Generation).ShouldBe(binding);
        })).ToArray();
        var launches = Enumerable.Range(0, 300).Select(_ => Task.Run(() => dispatcher.DispatchAsync(Frame(PhoneHomeOperation.Launch,
            world.Launch(Guid.NewGuid()) with { Exe = "/bin/sh" }), CancellationToken.None))).ToArray();

        await Task.WhenAll([.. seals, .. routed, .. launches]).WaitAsync(TimeSpan.FromSeconds(60));
        seals.ShouldAllBe(seal => seal.Result.Kind == PhoneHomeFrameKind.Result);
        launches.Select(launch => launch.Result.ErrorCode + launch.Result.ErrorDetail).ShouldAllBe(error => !error.Contains("custody"));
        world.Effects.Count.ShouldBe(launches.Length, "every launch got as far as its provider");
    }

    /// <summary>
    /// CARD-2791. The host of a tracked session does not answer, because its agent does not read or because
    /// its launch has not finished. The seal is recorded and the other sessions go on; a stop ends the wait.
    /// </summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2791_A_custody_read_that_waits_for_its_host_holds_up_no_other_session(bool launching)
    {
        await using var world = await RunnerCustodyReleaseTests.ReleaseWorld.Open(launchFinished: !launching);
        world.Recovery.Gone = false;
        var asked = HostThatDoesNotAnswer(world);
        world.Session!.BindAcceptedGeneration(world.Binding.Generation.AcceptedStartedAt);
        world.Session.BindChildForTest(new IdleChild());
        var dispatcher = Dispatcher(world.Runtime, world.Root);

        var read = dispatcher.DispatchAsync(Frame(PhoneHomeOperation.ReadCustody,
            new PhoneHomeReadCustodyRequest(world.Binding, Seal: true)), CancellationToken.None);
        if (!launching) await asked.WaitAsync(Wait);
        await OtherSessionsStopsPassAsync(dispatcher);
        read.IsCompleted.ShouldBeFalse("the host has not answered");
        File.Exists(world.Store.PathFor(world.Binding.ExecutionId, "runner-seal.json")).ShouldBeTrue("a later start is refused from now on");

        var stop = dispatcher.DispatchAsync(Frame(PhoneHomeOperation.KillGeneration, new
        {
            sessionId = world.Binding.Generation.SessionId,
            expectedAcceptedStartedAt = world.Binding.Generation.AcceptedStartedAt,
        }), CancellationToken.None);

        Answer(await read.WaitAsync(Wait)).ShouldBe("custody_host_still_present", "the server asks for the release again");
        (await stop.WaitAsync(TimeSpan.FromSeconds(30))).Kind.ShouldBe(PhoneHomeFrameKind.Result);
        world.Recovery.Kills.ShouldBeEmpty();
    }

    [Test]
    [Arguments(true, "custody_host_still_present")]
    [Arguments(false, "custody_observer_unavailable")]
    public async Task C2791_A_custody_read_does_not_wait_for_its_host_for_ever(bool seal, string answer)
    {
        await using var world = await RunnerCustodyReleaseTests.ReleaseWorld.Open();
        world.Recovery.Gone = false;
        var asked = HostThatDoesNotAnswer(world);

        var read = Dispatcher(world.Runtime, world.Root).DispatchAsync(Frame(PhoneHomeOperation.ReadCustody,
            new PhoneHomeReadCustodyRequest(world.Binding, seal)), CancellationToken.None);
        await asked.WaitAsync(Wait);
        world.Clock.Advance(TimeSpan.FromSeconds(40));

        Answer(await read.WaitAsync(Wait)).ShouldBe(answer);
        world.Recovery.Kills.ShouldBeEmpty("no answer is no proof that the host is gone");
        var gate = world.Runtime.LaunchGateForTest(world.Binding.Generation.SessionId);
        gate.Wait(0).ShouldBeTrue();
        gate.Release();
        world.Runtime.CustodyForTests.AcquireSession(world.Binding.Generation.SessionId).Dispose();
    }

    /// <summary>
    /// The host saved its receipt, but its answer comes in the moment the limit ends the wait, or never. The
    /// receipt proves how the execution ended, so nothing is released, whether the host still runs or not.
    /// </summary>
    [Test]
    [Arguments(true, false, false)]
    [Arguments(true, true, false)]
    [Arguments(false, true, false)]
    [Arguments(true, false, true)]
    [Arguments(true, true, true)]
    public async Task C2791_A_saved_receipt_counts_when_its_host_does_not_answer_in_time(bool seal, bool hostGone, bool answersAtTheLimit)
    {
        await using var world = await RunnerCustodyReleaseTests.ReleaseWorld.Open();
        world.Recovery.Gone = hostGone;
        byte[]? saved = null;
        world.Session!.CustodySealProbeForTests = async (_, ct) =>
        {
            saved = world.SaveExitedReceipt();
            // Expire the real deadline in the probe itself, without racing the disk write or a continuation.
            var limit = Task.Delay(Timeout.Infinite, ct);
            world.Clock.Advance(TimeSpan.FromSeconds(40));
            try { await limit; }
            catch (OperationCanceledException) when (answersAtTheLimit) { }
            return new VerificationCustodyStatus(world.Binding, VerificationCustodyState.Exited, null, world.Host, saved);
        };

        // One deadlock guard for the entire dispatch, including the host's durable writes.
        var reply = await Dispatcher(world.Runtime, world.Root).DispatchAsync(Frame(PhoneHomeOperation.ReadCustody,
            new PhoneHomeReadCustodyRequest(world.Binding, seal)), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));

        var status = reply.Payload!.Value.Deserialize<VerificationCustodyStatus>(PhoneHomeFraming.Json)!;
        status.State.ShouldBe(VerificationCustodyState.Exited, status.Reason);
        status.Receipt.ShouldBe(saved.ShouldNotBeNull());
        world.Recovery.Kills.ShouldBeEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2791_A_saved_receipt_survives_a_broken_host_pipe(bool hostGone)
    {
        await using var world = await RunnerCustodyReleaseTests.ReleaseWorld.Open();
        world.Recovery.Gone = hostGone;
        byte[]? saved = null;
        world.Session!.CustodySealProbeForTests = (_, _) =>
        {
            saved = world.SaveExitedReceipt();
            throw new IOException("Host pipe closed before the reply");
        };

        var status = await world.Runtime.ReadCustodyAsync(world.Binding, seal: true, CancellationToken.None);

        status.State.ShouldBe(VerificationCustodyState.Exited, status.Reason);
        status.Receipt.ShouldBe(saved.ShouldNotBeNull());
        world.Store.ReadReceipt(world.Binding, world.Host, accepted: true).ShouldBe(saved);
        world.Recovery.Kills.ShouldBeEmpty();
    }

    [Test]
    public async Task C2791_Recovery_counts_a_receipt_published_just_before_the_host_exits()
    {
        await using var world = await RunnerCustodyReleaseTests.ReleaseWorld.Open(adopt: false);
        world.Runtime.CustodyForTests.Seal(world.Binding);
        byte[]? saved = null;
        // The host finishes after the runner looked for a receipt but before it observes the exit.
        world.Recovery.BeforeHostCheck = () => saved = world.SaveExitedReceipt();

        var status = await world.Runtime.RecoverDeadCustodyAsync(world.Binding, CancellationToken.None);

        status.State.ShouldBe(VerificationCustodyState.Exited, status.Reason);
        status.Receipt.ShouldBe(saved.ShouldNotBeNull());
        world.Store.ReadReceipt(world.Binding, world.Host, accepted: true).ShouldBe(saved);
        world.Recovery.Kills.ShouldBeEmpty();
    }

    /// <summary>It ends what is left of the execution with a helper process, which can take long.</summary>
    [Test]
    public async Task C2791_A_release_of_a_dead_host_holds_up_no_other_session()
    {
        await using var world = await RunnerCustodyReleaseTests.ReleaseWorld.Open(adopt: false);
        world.Runtime.CustodyForTests.Seal(world.Binding);
        using var killing = new ManualResetEventSlim();
        using var killed = new ManualResetEventSlim();
        world.Recovery.BeforeKill = () =>
        {
            killing.Set();
            killed.Wait(TimeSpan.FromSeconds(30));
        };
        var dispatcher = Dispatcher(world.Runtime, world.Root);
        var release = Task.Run(() => dispatcher.DispatchAsync(Frame(PhoneHomeOperation.ReadCustody,
            new PhoneHomeReadCustodyRequest(world.Binding, Seal: false, DeadHostOnly: true)), CancellationToken.None));
        try
        {
            await Task.Run(() => killing.Wait(Wait)).ContinueWith(reached => reached.Result.ShouldBeTrue("the release began"));
            await OtherSessionsStopsPassAsync(dispatcher);
        }
        finally { killed.Set(); }

        Answer(await release.WaitAsync(Wait)).ShouldBe("released_unknown");
        world.Recovery.Kills.ShouldBe([world.ContainerId]);
    }

    [Test]
    public async Task C2791_A_refused_custody_read_leaves_its_session_free()
    {
        await using var world = await RuntimeWorld.CreateAsync();
        var dispatcher = Dispatcher(world);
        var binding = Binding(world, Guid.NewGuid());
        var refused = await dispatcher.DispatchAsync(Frame(PhoneHomeOperation.ReadCustody,
            new PhoneHomeReadCustodyRequest(binding, Seal: false)), CancellationToken.None);
        refused.Kind.ShouldBe(PhoneHomeFrameKind.Error, "nobody has reserved it");

        Answer(await dispatcher.DispatchAsync(Frame(PhoneHomeOperation.ReadCustody,
            new PhoneHomeReadCustodyRequest(binding, Seal: true)), CancellationToken.None)).ShouldBe("custody_observer_unavailable");
    }

    /// <summary>The connection that asked is gone, so nobody waits for the answer.</summary>
    [Test]
    public async Task C2791_A_custody_read_ends_with_its_connection()
    {
        await using var world = await RunnerCustodyReleaseTests.ReleaseWorld.Open();
        var asked = HostThatDoesNotAnswer(world);
        using var connection = new CancellationTokenSource();
        var read = Dispatcher(world.Runtime, world.Root).DispatchAsync(Frame(PhoneHomeOperation.ReadCustody,
            new PhoneHomeReadCustodyRequest(world.Binding, Seal: true)), connection.Token);
        await asked.WaitAsync(Wait);
        connection.Cancel();

        Answer(await read.WaitAsync(Wait)).ShouldBe("observation_canceled");
        world.Recovery.Kills.ShouldBeEmpty();
    }

    /// <summary>The runner ended between the reservation and the seal, or while it wrote the reservation.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2791_A_runner_that_ended_in_a_seal_blocks_no_later_launch(bool reserved)
    {
        await using var first = await RuntimeWorld.CreateAsync();
        var binding = Binding(first, Guid.NewGuid());
        var store = new VerificationCustodyStore(first.Runtime.CustodyForTests.Store.Root, first.StoreId,
            new VerificationCustodyFiles(new EndsBefore(reserved ? "runner-seal.json" : "binding.json")));
        Should.Throw<IOException>(() =>
        {
            store.Reserve(binding);
            store.WriteRecord(binding, "runner-seal.json", new CustodyStamp(3, DateTime.UtcNow));
        });

        await using var next = await first.RestartAsync();
        next.ThrowAtEffect = true;
        var dispatcher = Dispatcher(next);
        await dispatcher.DispatchAsync(Frame(PhoneHomeOperation.Launch, next.Launch(Guid.NewGuid()) with { Exe = "/bin/sh" }), CancellationToken.None);
        next.Effects.Count.ShouldBe(1, "the launch got as far as its provider");
        Answer(await dispatcher.DispatchAsync(Frame(PhoneHomeOperation.ReadCustody,
            new PhoneHomeReadCustodyRequest(binding, Seal: true)), CancellationToken.None)).ShouldBe("custody_observer_unavailable");
    }

    private static Task HostThatDoesNotAnswer(RunnerCustodyReleaseTests.ReleaseWorld world)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        world.Session!.CustodySealProbeForTests = async (_, ct) =>
        {
            asked.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return world.Draining();
        };
        return asked.Task;
    }

    private sealed class EndsBefore(string file) : IVerificationCustodyWriteOperations
    {
        private readonly VerificationCustodyWriteOperations _actual = new();
        public FileStream CreateTemporary(string path) => _actual.CreateTemporary(path);
        public void Publish(string temporary, string final)
        {
            if (Path.GetFileName(final) == file) throw new IOException("Injected end of the runner");
            _actual.Publish(temporary, final);
        }
    }

    // It takes the runner's lock, as every launch does.
    private static async Task OtherSessionsStopsPassAsync(PhoneHomeCommandDispatcher dispatcher)
    {
        var reply = await dispatcher.DispatchAsync(Frame(PhoneHomeOperation.KillGeneration,
            new { sessionId = Guid.NewGuid(), expectedAcceptedStartedAt = RuntimeWorld.Generation }), CancellationToken.None).WaitAsync(Wait);
        Answer(reply).ShouldBe(KillGenerationOutcomes.Missing);
    }

    // A seat release is about a session that is here; the others answer without one.
    private static Guid Session(PhoneHomeOperation operation, RuntimeWorld world)
    {
        var id = Guid.NewGuid();
        if (operation != PhoneHomeOperation.ReleaseTerminalSeat)
            return id;
        var session = new SessionRunnerRuntime.RunnerSession(id, world.Settings, new SessionRunnerEventHub(), NullLogger.Instance);
        session.BindChildForTest(new IdleChild(), null!, RuntimeWorld.Generation);
        world.Runtime.Track(session);
        return id;
    }

    private static Func<object> Payload(PhoneHomeOperation operation, RuntimeWorld world, Guid id) => operation switch
    {
        PhoneHomeOperation.StopCompactionContinuation => () => new
        {
            sessionId = id, attemptId = Guid.NewGuid(), expectedAcceptedStartedAt = RuntimeWorld.Generation,
            nativeBoundaryIdentity = "b", nativeContinuationIdentity = "c", thresholdMinutes = 10,
            bindingIdentity = "t", transcriptRevision = 0L, outputRevision = 0L,
        },
        PhoneHomeOperation.WorkspacePark => () => new WorkspaceParkCommand(id, new WorkspaceParkRequest(world.Root,
            new WorkspaceParkBinding(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), Guid.NewGuid(), "runner",
                world.StoreId, id, RuntimeWorld.Generation, Guid.NewGuid(), "digest", "repository", "endpoint", "refs/heads/x", new string('a', 40)))),
        PhoneHomeOperation.ReleaseTerminalSeat => () => new PhoneHomeTerminalSeatReleaseRequest(id, new TerminalSeatReleaseRequest(
            Guid.NewGuid(), new TerminalSeatObservationRequest(world.StoreId, RuntimeWorld.Generation, "", -1), "token")),
        PhoneHomeOperation.ReadCustody => CustodyPayload(world, id),
        _ => () => JsonDocument.Parse(RunnerAbsenceEvidence.RequestBody(world.Request(id))).RootElement,
    };

    private static Func<object> CustodyPayload(RuntimeWorld world, Guid id)
    {
        var binding = Binding(world, id);
        return () => new PhoneHomeReadCustodyRequest(binding, Seal: true);
    }

    private static string Answer(PhoneHomeFrame reply)
    {
        if (reply.Kind == PhoneHomeFrameKind.Error)
            return reply.ErrorCode!;
        var payload = reply.Payload!.Value;
        return reply.Operation switch
        {
            PhoneHomeOperation.StopCompactionContinuation =>
                payload.Deserialize<CompactionContinuationStopResult>(PhoneHomeFraming.Json)!.Outcome,
            PhoneHomeOperation.WorkspacePark => payload.Deserialize<WorkspaceParkResult>(PhoneHomeFraming.Json)!.Reason,
            PhoneHomeOperation.ReleaseTerminalSeat => SeatAnswer(payload.Deserialize<TerminalSeatReleaseResult>(PhoneHomeFraming.Json)!),
            PhoneHomeOperation.ReadCustody => payload.Deserialize<VerificationCustodyStatus>(PhoneHomeFraming.Json)!.Reason!,
            PhoneHomeOperation.KillGeneration => payload.Deserialize<RunnerKillGenerationResult>(PhoneHomeFraming.Json)!.Outcome,
            _ => payload.Deserialize<RunnerAbsencePrepared>(PhoneHomeFraming.Json)!.State,
        };
    }

    private static string SeatAnswer(TerminalSeatReleaseResult result)
    {
        result.AcceptedStartedAt.ShouldBe(RuntimeWorld.Generation, "the server takes no answer without the generation");
        return result.Outcome.ToString();
    }

    private static VerificationExecutionBinding Binding(RuntimeWorld world, Guid id) => new(Guid.NewGuid(),
        new(Guid.NewGuid(), Guid.NewGuid(), new string('a', 40)), new(id, RuntimeWorld.Generation),
        // Below the test's own folder: "/r" is no full path on Windows, and the store refuses such a binding.
        new(Path.Combine(world.Root, "r"), Path.Combine(world.Root, "r", ".git"), Path.Combine(world.Root, "w"),
            Path.Combine(world.Root, "r", ".git", "worktrees", "w"), "b", Guid.NewGuid()),
        VerificationCustodyBackends.LinuxCgroup, world.StoreId);

    private static PhoneHomeCommandDispatcher Dispatcher(RuntimeWorld world) => Dispatcher(world.Runtime, world.Root);

    private static PhoneHomeCommandDispatcher Dispatcher(SessionRunnerRuntime runtime, string root) => new(
        new PhoneHomeRuntimeAdapter(runtime, new RunnerBuildDto("test", null, DateTime.UtcNow, DateTime.UtcNow)),
        new PhoneHomeSettings
        {
            Enabled = true, AllowedCwd = root, Capacity = 2, CapacityStatePath = Path.Combine(root, "capacity.json"),
        });

    private static PhoneHomeFrame Frame(PhoneHomeOperation operation, object payload) =>
        new(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), operation, JsonSerializer.SerializeToElement(payload, PhoneHomeFraming.Json));

    private sealed class IdleChild : ISessionChild
    {
        public event Action<ChildExit>? Exited { add { } remove { } }
        public Task<ChildStarted> LaunchAsync(RunnerLaunchRequest request, CancellationToken ct) => throw new NotSupportedException();
        public Task WriteAsync(string input, CancellationToken ct) => Task.CompletedTask;
        public Task ResizeAsync(int cols, int rows, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> KillAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<ChildScreen?> ReadScreenAsync(CancellationToken ct) => Task.FromResult<ChildScreen?>(null);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
