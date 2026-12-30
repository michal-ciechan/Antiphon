using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Reads task-owned native transcript ranges from the runner that owns the session.</summary>
public interface IRunnerTaskTranscriptReader
{
    /// <summary>
    /// Conversations saved for one task. No default: an empty list is a claim that the session has nothing to save.
    /// </summary>
    Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(
        Guid sessionId, Guid taskId, CancellationToken ct);

    /// <summary>One page of a task transcript. No default: null is a claim that the page is absent.</summary>
    Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(
        Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct);
}
