using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the untracked transcript, incident and channel reads behind
/// <c>QueuedInputWatchdogService</c>, and the incident it stages. The attention projection shares the closure read.
/// </summary>
public interface IQueuedInputWatchdogStore
{
    /// <summary>Ids of the Starting, Running and Stopping sessions.</summary>
    Task<List<Guid>> ListLiveSessionIdsAsync(CancellationToken ct);

    /// <summary>Current post-boot Claude prompts, partitioned by whether their notice exists.</summary>
    Task<List<SilentPrompt>> ListSilentPromptsAsync(
        DateTime cutoff, bool notified, Guid? sessionId, CancellationToken ct);

    /// <summary>The highest <c>QueueEnqueue</c> sequence of each of the sessions that has one.</summary>
    Task<List<QueuedInputEnqueueHead>> ListLatestEnqueuesAsync(List<Guid> sessionIds, CancellationToken ct);

    /// <summary>Whether a UserPrompt, QueuedUserPrompt, QueueDequeue or QueueRemove follows the enqueue.</summary>
    Task<bool> IsEpisodeClosedAsync(Guid sessionId, long enqueueSequence, CancellationToken ct);

    /// <summary>The enqueue row's stamps and text; null when it is gone.</summary>
    Task<QueuedInputEnqueue?> ReadEnqueueAsync(Guid sessionId, long enqueueSequence, CancellationToken ct);

    /// <summary>The transcript working read, tagged with <paramref name="caller"/> as the static working read is.</summary>
    Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct);

    /// <summary>The newest QueuedInputNeverConverted severity for this episode key; null when none was raised.</summary>
    Task<AlertSeverity?> ReadLatestEpisodeSeverityAsync(Guid sessionId, string episodeKey, CancellationToken ct);

    /// <summary>Whether the agent whose persistent session this is has a chat channel.</summary>
    Task<bool> IsChannelBoundAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Stages a new incident for the unit of work's next save.</summary>
    void AddIncident(AgentIncident incident);
}

public sealed record QueuedInputEnqueueHead(Guid SessionId, long Sequence);

public sealed record QueuedInputEnqueue(DateTime? Timestamp, DateTime CreatedAt, string? Text);

public sealed record SilentPrompt(Guid Id, Guid SessionId, DateTime Generation, long Sequence,
    DateTime AcceptedAt, Guid? AgentId)
{
    public string Message(DateTime now) =>
        $"Claude prompt accepted {(int)(now - AcceptedAt).TotalMinutes} minutes ago, no answer.";
}
