using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

/// <summary>A delegate task as the review engine reads it back: its status, its final report and what it cost.</summary>
public sealed record ReviewTaskState(
    Guid Id,
    AgentTaskStatus Status,
    string? Result,
    string? ResultFilePath,
    string? FailureReason,
    AgentKind Kind,
    AgentModelLevel Level,
    string? Model,
    long InputTokens,
    long OutputTokens,
    decimal CostUsd,
    DateTime CreatedAt,
    DateTime? CompletedAt,
    DateTime? DispatchedAt = null,
    int PromptChars = 0)
{
    public bool IsFinished => Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled;

    /// <summary>The final report: <see cref="Result"/>, or the spilled full report when the stored one has no ABF document.</summary>
    public string? ReportText()
    {
        if (Result is { Length: > 0 } text && text.Contains("@abf", StringComparison.OrdinalIgnoreCase))
            return text;
        if (ResultFilePath is { Length: > 0 } path)
        {
            try
            {
                if (File.Exists(path))
                    return File.ReadAllText(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return Result;
    }
}

/// <summary>Coordinates of a reviewer task, derived by the server from a persisted execution.</summary>
public sealed record ReviewPackTaskBinding(Guid RunId, int Iteration, string Group, Guid NodeId, int Attempt);

/// <summary>
/// The review engine's door into delegation: make a commit reachable for a worktree, create a task as
/// a server-originated caller with no parent and no reply routing, read it back, cancel it. One seam so
/// the reviewer runner and the delegation completion model can be tested without launching agents.
/// </summary>
public interface IReviewTaskGateway
{
    /// <summary>
    /// Makes <paramref name="headSha"/> resolvable in <paramref name="repoPath"/>: a GitHub PR head is
    /// fetched from origin's <c>refs/pull/&lt;n&gt;/head</c>; a local subject is already there. Throws
    /// <see cref="ReviewAgentRunnerException"/> when it cannot.
    /// </summary>
    Task EnsureHeadAsync(string repoPath, ReviewHost host, int? prNumber, string headSha, CancellationToken ct);

    /// <summary>Creates the task. <paramref name="callerDirectory"/> is the caller's own tree, which the workspace rules allow.</summary>
    Task<Guid> CreateAsync(CreateAgentTaskRequest request, Guid? projectId, string callerDirectory, CancellationToken ct);

    Task<Guid> CreatePackReviewerAsync(CreateAgentTaskRequest request, Guid? projectId, string callerDirectory,
        Guid taskId, ReviewPackTaskBinding binding, CancellationToken ct) => CreateAsync(request, projectId, callerDirectory, ct);

    /// <summary>The task, or null when it no longer exists.</summary>
    Task<ReviewTaskState?> ReadAsync(Guid taskId, CancellationToken ct);

    Task<Guid> CreateModelCallAsync(CreateAgentTaskRequest request, string callerDirectory,
        ReviewArtifactLocation location, int attempt, CancellationToken ct) => CreateAsync(request, null, callerDirectory, ct);

    /// <summary>Returns only after cancellation. A refusal throws <see cref="ReviewAgentRunnerException"/>.</summary>
    Task CancelAsync(Guid taskId, string reason, CancellationToken ct);

    Task ReconcileSupersededAsync(Guid? runId, CancellationToken ct) => Task.CompletedTask;
}
