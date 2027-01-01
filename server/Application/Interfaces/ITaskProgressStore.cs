namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>TaskProgressPolicy</c>. Every read is untracked and runs on the
/// caller's unit of work.
/// </summary>
public interface ITaskProgressStore
{
    /// <summary>
    /// The session's shared Working read, tagged <c>session-state.fallback.taskprogresspolicy.evaluateasync</c> as the
    /// static read from <c>TaskProgressPolicy.EvaluateAsync</c> was.
    /// </summary>
    Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// The session's transcript rows since a time, by their clock (timestamp, else created). Tool input comes with tool
    /// calls and text with tool results and assistant text: the columns their fingerprints use.
    /// </summary>
    Task<List<TaskProgressTranscriptRow>> LoadTranscriptAsync(Guid sessionId, DateTime since, CancellationToken ct);

    /// <summary>The prompt sequences that confirmed a supervision notice delivered to this session.</summary>
    Task<List<long>> ListSupervisionPromptSequencesAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's pending delegation messages.</summary>
    Task<int> CountPendingDelegationsAsync(Guid sessionId, CancellationToken ct);
}

public sealed record TaskProgressTranscriptRow(
    long Sequence, string Kind, string? ToolName, string? ToolInput, string? Text, DateTime At);
