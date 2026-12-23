using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>TaskDeadlinePolicy</c>. Every read is untracked and runs on the
/// caller's unit of work.
/// </summary>
public interface ITaskDeadlineStore
{
    /// <summary>Current dispatch block boundaries and the prefix of each possible answer.</summary>
    Task<List<TaskDeadlineEvent>> ListBlockIntervalsAsync(Guid[] ids, DateTime now, CancellationToken ct);

    /// <summary>Whether the session's Grok rules turn is still Pending or Failed.</summary>
    Task<bool> GrokRulesUnsettledAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's resume stamp and accepted generation, or null when the row is missing.</summary>
    Task<TaskDeadlineLaunch?> LoadLaunchAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's newest stored Codex token-count time, or null (no row or no heartbeat).</summary>
    Task<DateTime?> LoadCodexTokenCountAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The session's last transcript entry by sequence, overridden by a strictly later timestamp.</summary>
    Task<TaskDeadlineTranscriptEntry?> LoadLastEntryAsync(Guid sessionId, CancellationToken ct);

    /// <summary>
    /// The session's shared Working read, tagged <c>session-state.fallback.taskdeadlinepolicy.evaluateasync</c> as the
    /// static read from <c>TaskDeadlinePolicy.EvaluateAsync</c> was.
    /// </summary>
    Task<bool> IsWorkingAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The boot-reply reads on the same unit of work.</summary>
    IBootReplyStore BootReplies { get; }
}

public sealed record TaskDeadlineEvent(Guid TaskId, Guid Id, AgentTaskEventType Type, DateTime At, string? Reply);

public sealed record TaskDeadlineLaunch(DateTime? LaunchResumedAt, DateTime? StartedAt);

public sealed record TaskDeadlineTranscriptEntry(long Sequence, string Kind, DateTime At);
