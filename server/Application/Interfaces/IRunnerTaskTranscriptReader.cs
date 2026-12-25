using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Reads task-owned native transcript ranges from the runner that owns the session.</summary>
public interface IRunnerTaskTranscriptReader
{
    Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(
        Guid sessionId, Guid taskId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

    Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(
        Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
        Task.FromResult<RunnerTranscriptRangePage?>(null);
}
