using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// A runner inventory the recovery tests can list without starting a process.
/// Kill, start, release and compaction-stop are counted separately. Release does not
/// fall through to <see cref="KillAsync"/>.
/// </summary>
internal sealed class ListedInventoryRunner : ISessionRunnerClient
{
    public List<SessionRunnerSessionDto> Sessions { get; } = [];
    public int Lists { get; private set; }
    public int Starts { get; private set; }
    public int Kills { get; private set; }
    public int GenerationStops { get; private set; }
    public int Releases { get; private set; }
    public int CompactionStops { get; private set; }
    public int Inputs { get; private set; }

    public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct)
    {
        Lists++;
        return Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>(Sessions.ToArray());
    }

    public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
    {
        Starts++;
        return Task.FromResult(Session(sessionId, "Running"));
    }

    /// <summary>When set, a session read waits for it first.</summary>
    public Func<Task>? BeforeGet { get; set; }

    public async Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct)
    {
        if (BeforeGet is { } before)
            await before();
        return Sessions.FirstOrDefault(s => s.SessionId == sessionId) ?? Session(sessionId, "Running");
    }

    public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(new SessionRunnerBufferDto(sessionId, "> ", 0));

    public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
        Task.FromResult(new SessionRunnerSnapshotDto(sessionId, "", "", 0, DateTime.UtcNow));

    /// <summary>Transcript pulls (the CARD-0055 catch-up), counted whether or not <see cref="TranscriptFault"/> fires.</summary>
    public int TranscriptPulls { get; private set; }

    /// <summary>When set, every transcript pull throws it (an unreachable or timed-out runner).</summary>
    public Exception? TranscriptFault { get; set; }

    /// <summary>
    /// CARD-1156: when set, what a transcript pull returns (so a real runtime catch-up can land a
    /// reply the tailer had not stored). Null returns an empty transcript.
    /// </summary>
    public Func<Guid, SessionRunnerTranscriptDto>? Transcript { get; set; }

    public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct)
    {
        TranscriptPulls++;
        return TranscriptFault is { } fault
            ? Task.FromException<SessionRunnerTranscriptDto>(fault)
            : Task.FromResult(Transcript?.Invoke(sessionId) ?? new SessionRunnerTranscriptDto(sessionId, [], 0));
    }

    public Exception? InputFailure { get; set; }
    public List<string> SentInputs { get; } = [];

    public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct)
    {
        Inputs++;
        if (InputFailure is { } failure)
            return Task.FromException(failure);
        SentInputs.Add(input);
        return Task.CompletedTask;
    }

    public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) => Task.CompletedTask;

    public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) => Task.CompletedTask;

    public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct)
    {
        Kills++;
        return Task.FromResult(Session(sessionId, "Exited"));
    }

    public Task<RunnerKillGenerationResult> KillGenerationAsync(
        Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct)
    {
        GenerationStops++;
        return Task.FromResult(new RunnerKillGenerationResult(
            sessionId, false, KillGenerationOutcomes.Missing, null));
    }

    public Task<SessionRunnerSessionDto> ReleaseSlotAsync(Guid sessionId, string reason, CancellationToken ct)
    {
        Releases++;
        return Task.FromResult(Session(sessionId, "Exited"));
    }

    public Task<CompactionContinuationStopResult> StopCompactionContinuationAsync(
        Guid sessionId, CompactionContinuationStopRequest request, CancellationToken ct)
    {
        CompactionStops++;
        return Task.FromResult(new CompactionContinuationStopResult(
            sessionId, request.AttemptId, false, CompactionStopOutcomes.Unsupported, null));
    }

    public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) => Empty();

    private static async IAsyncEnumerable<SessionRunnerEvent> Empty()
    {
        await Task.CompletedTask;
        yield break;
    }

    private static SessionRunnerSessionDto Session(Guid sessionId, string status) =>
        new(sessionId, Pid: 1, StartedAt: DateTime.UtcNow, Status: status, ExitCode: null,
            ExitReason: AgentExitReason.Unknown, LastSequence: 0);

    public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

    public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
        Task.FromResult<RunnerTranscriptRangePage?>(null);

    public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
        Task.FromResult(new HerdrPlacementCheckResult("create"));
}
