namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>TaskReportTurnSelector</c>. Every read is untracked. The session
/// kind, the rules-header ids and the prompt span come from <see cref="PromptSpans"/>, the same queries the prompt
/// span already runs; <see cref="UnitOfWork"/> is the span's unit of work on the same context.
/// </summary>
public interface ITaskReportTurnStore
{
    ITranscriptPromptSpanStore PromptSpans { get; }

    IUnitOfWork UnitOfWork { get; }

    /// <summary>The session's turn ends at or below <paramref name="ceiling"/> (all when null), newest first.</summary>
    Task<List<TaskReportBoundary>> ListTurnEndsAsync(Guid sessionId, long? ceiling, CancellationToken ct);

    /// <summary>
    /// The non-null assistant texts after <paramref name="after"/> and below <paramref name="before"/> (no cap when
    /// null), restricted to <paramref name="apiCallId"/> when it is set, in sequence order.
    /// </summary>
    Task<List<string>> ListResponseTextsAsync(Guid sessionId, long after, long? before, string? apiCallId,
        CancellationToken ct);

    /// <summary>The non-null assistant texts after <paramref name="after"/> and below <paramref name="before"/>, unordered.</summary>
    Task<List<string>> ListAssistantTextsAsync(Guid sessionId, long after, long? before, CancellationToken ct);

    /// <summary>The stored tool calls with an API call id after <paramref name="floor"/>, unordered.</summary>
    Task<List<TaskReportToolCall>> ListToolCallsAsync(Guid sessionId, long floor, CancellationToken ct);
}

public sealed record TaskReportBoundary(long Sequence, string? Kind, string? StopReason, string? ApiCallId);

public sealed record TaskReportToolCall(long Sequence, string ApiCallId);
