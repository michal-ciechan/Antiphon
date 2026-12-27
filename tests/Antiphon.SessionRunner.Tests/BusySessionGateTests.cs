using System.Text.Json;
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
    public async Task C2786_An_operation_waits_for_a_session_that_is_busy_for_a_moment(PhoneHomeOperation operation, string answer)
    {
        await using var world = await RuntimeWorld.CreateAsync(park: new RunnerWorkspaceParkService());
        var dispatcher = Dispatcher(world);
        var id = Session(operation, world);
        var gate = world.Runtime.LaunchGateForTest(id);
        await gate.WaitAsync(Wait);
        Task<PhoneHomeFrame> asked;
        try
        {
            asked = dispatcher.DispatchAsync(Frame(operation, Payload(operation, world, id)()), CancellationToken.None);
            await Task.Delay(300);
        }
        finally { gate.Release(); }

        Answer(await asked.WaitAsync(Wait)).ShouldBe(answer);
    }

    /// <summary>A launch reads all reservations, and one that is only half written looks like a damaged store.</summary>
    [Test]
    public async Task C2786_Custody_seals_break_no_launch_of_another_session()
    {
        await using var world = await RuntimeWorld.CreateAsync();
        world.ThrowAtEffect = true;
        var dispatcher = Dispatcher(world);
        var seals = Enumerable.Range(0, 60).Select(_ => Task.Run(() => dispatcher.DispatchAsync(Frame(PhoneHomeOperation.ReadCustody,
            new PhoneHomeReadCustodyRequest(Binding(world, Guid.NewGuid()), Seal: true)), CancellationToken.None))).ToArray();
        var launches = Enumerable.Range(0, 60).Select(_ => Task.Run(() => dispatcher.DispatchAsync(Frame(PhoneHomeOperation.Launch,
            world.Launch(Guid.NewGuid()) with { Exe = "/bin/sh" }), CancellationToken.None))).ToArray();

        (await Task.WhenAll(seals).WaitAsync(TimeSpan.FromSeconds(30))).ShouldAllBe(reply => reply.Kind == PhoneHomeFrameKind.Result);
        await Task.WhenAll(launches).WaitAsync(TimeSpan.FromSeconds(30));
        world.Effects.Count.ShouldBe(launches.Length, "every launch got as far as its provider");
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
        _ => () => JsonDocument.Parse(RunnerAbsenceEvidence.RequestBody(world.Request(id))).RootElement,
    };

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
        new("/r", "/r/.git", "/w", "/r/.git/worktrees/w", "b", Guid.NewGuid()), VerificationCustodyBackends.LinuxCgroup, world.StoreId);

    private static PhoneHomeCommandDispatcher Dispatcher(RuntimeWorld world) => new(
        new PhoneHomeRuntimeAdapter(world.Runtime, new RunnerBuildDto("test", null, DateTime.UtcNow, DateTime.UtcNow)),
        new PhoneHomeSettings
        {
            Enabled = true, AllowedCwd = world.Root, Capacity = 2, CapacityStatePath = Path.Combine(world.Root, "capacity.json"),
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
