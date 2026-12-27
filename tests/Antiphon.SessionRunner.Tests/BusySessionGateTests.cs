using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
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
    [Arguments(PhoneHomeOperation.ReleaseTerminalSeat, "PendingDelivery", "AlreadyAbsent")]
    [Arguments(PhoneHomeOperation.PrepareAbsenceEvidence, RunnerAbsenceRefusalCodes.Unavailable, "Prepared")]
    [Arguments(PhoneHomeOperation.CertifyAbsence, RunnerAbsenceRefusalCodes.Unavailable, RunnerAbsenceRefusalCodes.NotPrepared)]
    public async Task C2786_An_operation_on_a_busy_session_is_refused_and_may_be_repeated(
        PhoneHomeOperation operation, string busy, string repeated)
    {
        await using var world = await RuntimeWorld.CreateAsync(park: new RunnerWorkspaceParkService());
        var dispatcher = Dispatcher(world);
        var id = Guid.NewGuid();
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

    /// <summary>A custody read can wait for a host's answer too, so it does not hold the runner's lock at all.</summary>
    [Test]
    public async Task C2786_A_custody_read_waits_for_its_session_outside_the_runners_lock()
    {
        await using var world = await RuntimeWorld.CreateAsync();
        world.Runtime.CustodyReadLimit = TimeSpan.FromSeconds(1);
        var dispatcher = Dispatcher(world);
        var id = Guid.NewGuid();
        var gate = world.Runtime.LaunchGateForTest(id);
        await gate.WaitAsync(Wait);
        try
        {
            var asked = dispatcher.DispatchAsync(Frame(PhoneHomeOperation.ReadCustody,
                new PhoneHomeReadCustodyRequest(Binding(world, id), Seal: true)), CancellationToken.None);
            await OtherSessionsStopsPassAsync(dispatcher);

            var reply = await asked.WaitAsync(Wait);
            reply.Kind.ShouldBe(PhoneHomeFrameKind.Result, reply.ErrorDetail);
            var status = reply.Payload!.Value.Deserialize<VerificationCustodyStatus>(PhoneHomeFraming.Json).ShouldNotBeNull();
            status.State.ShouldBe(VerificationCustodyState.Unknown);
            status.Reason.ShouldBe("custody_session_busy");
            status.Receipt.ShouldBeNull();
        }
        finally { gate.Release(); }
    }

    // It takes the runner's lock, as every launch does.
    private static async Task OtherSessionsStopsPassAsync(PhoneHomeCommandDispatcher dispatcher)
    {
        var reply = await dispatcher.DispatchAsync(Frame(PhoneHomeOperation.KillGeneration,
            new { sessionId = Guid.NewGuid(), expectedAcceptedStartedAt = RuntimeWorld.Generation }), CancellationToken.None).WaitAsync(Wait);
        Answer(reply).ShouldBe(KillGenerationOutcomes.Missing);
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
            Guid.NewGuid(), new TerminalSeatObservationRequest(world.StoreId, RuntimeWorld.Generation, "", -1, true), "token")),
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
            PhoneHomeOperation.ReleaseTerminalSeat =>
                payload.Deserialize<TerminalSeatReleaseResult>(PhoneHomeFraming.Json)!.Outcome.ToString(),
            PhoneHomeOperation.KillGeneration => payload.Deserialize<RunnerKillGenerationResult>(PhoneHomeFraming.Json)!.Outcome,
            _ => payload.Deserialize<RunnerAbsencePrepared>(PhoneHomeFraming.Json)!.State,
        };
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
}
