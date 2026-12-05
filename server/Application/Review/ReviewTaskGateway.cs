using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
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
    DateTime? CompletedAt)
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
public sealed record ReviewPackTaskBinding(Guid RunId, int Iteration, string Group, Guid NodeId, int Attempt)
{
    internal ReviewIterationClaim? Claim { get; init; }
}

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

    /// <summary>Cancels the task; a task already finished or gone is left alone.</summary>
    Task CancelAsync(Guid taskId, string reason, CancellationToken ct);

    Task ReconcileSupersededAsync(Guid? runId, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// <see cref="IReviewTaskGateway"/> over <see cref="AgentTaskService"/>. Each call runs in its own DI
/// scope, so task creation never shares the executor walk's <see cref="AppDbContext"/> and its tracked rows.
/// </summary>
public sealed class AgentTaskReviewGateway(IServiceScopeFactory scopes, StartRefAvailability startRefs, TimeProvider time,
    ILogger<AgentTaskReviewGateway> logger)
    : IReviewTaskGateway
{
    private const int RetirementBatchSize = 20;
    private readonly SemaphoreSlim _sweepGate = new(1, 1);
    private DateTime? _sweepThrough;
    private RetirementPosition? _sweepAfter;

    private sealed record RetirementPosition(DateTime CreatedAt, Guid Id);

    public async Task EnsureHeadAsync(string repoPath, ReviewHost host, int? prNumber, string headSha, CancellationToken ct)
    {
        if (host != ReviewHost.GitHub || prNumber is not { } number)
            return;
        var problem = await startRefs.TryFetchPullRequestHeadAsync(repoPath, number, headSha, ct);
        if (problem is not null)
            throw new ReviewAgentRunnerException($"The PR head {headSha} is not reachable in {repoPath}: {problem}.");
    }

    public async Task<Guid> CreateAsync(CreateAgentTaskRequest request, Guid? projectId, string callerDirectory, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var tasks = scope.ServiceProvider.GetRequiredService<AgentTaskService>();
        var created = await tasks.CreateAsync(request, new AgentTaskService.Caller(null, null, callerDirectory, ProjectId: projectId), ct);
        if (created.Warning is { Length: > 0 } warning)
            logger.LogInformation("Review delegate task {TaskId} created with a warning: {Warning}", created.Id, warning);
        return created.Id;
    }

    public async Task<Guid> CreatePackReviewerAsync(CreateAgentTaskRequest request, Guid? projectId, string callerDirectory,
        Guid taskId, ReviewPackTaskBinding binding, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var tasks = scope.ServiceProvider.GetRequiredService<AgentTaskService>();
        var caller = new AgentTaskService.Caller(null, null, callerDirectory, ProjectId: projectId);
        try
        {
            var workflows = scope.ServiceProvider.GetRequiredService<ReviewWorkflowService>();
            var created = await tasks.CreateReviewPackTaskAsync(request, caller, taskId, binding, workflows,
                WorkspaceAdmissionWaitPolicy.Immediate, ct);
            return created.Id;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or ReviewClaimLostException or WorkspaceAdmissionBusyException))
        {
            // A concurrent insert or a lost reply may follow a committed task. Read the durable row
            // in a fresh scope before deciding whether there is any work left to create.
            await using var read = scopes.CreateAsyncScope();
            var durable = read.ServiceProvider.GetRequiredService<AppDbContext>();
            if (await durable.AgentTasks.AsNoTracking().AnyAsync(task => task.Id == taskId
                    && task.ReviewerRunId == binding.RunId && task.ReviewerNodeId == binding.NodeId
                    && task.ReviewerAttempt == binding.Attempt, ct))
                return taskId;
            throw;
        }
    }

    public async Task<Guid> CreateModelCallAsync(CreateAgentTaskRequest request, string callerDirectory,
        ReviewArtifactLocation location, int attempt, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var tasks = scope.ServiceProvider.GetRequiredService<AgentTaskService>();
        var created = await tasks.CreateReviewModelCallTaskAsync(request,
            new AgentTaskService.Caller(null, null, callerDirectory), location, attempt, ct);
        return created.Id;
    }

    public async Task<ReviewTaskState?> ReadAsync(Guid taskId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.AgentTasks.AsNoTracking().Where(t => t.Id == taskId)
            .Select(t => new ReviewTaskState(t.Id, t.Status, t.Result, t.ResultFilePath, t.FailureReason, t.AgentKind, t.ModelLevel,
                t.RequestedModelAlias, t.TokensIn + t.CacheReadTokens + t.CacheCreationTokens, t.TokensOut, t.CostUsd, t.CreatedAt, t.CompletedAt))
            .SingleOrDefaultAsync(ct);
    }

    public async Task CancelAsync(Guid taskId, string reason, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(taskId, ct, reason);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Review delegate task {TaskId} could not be cancelled ({Reason})", taskId, reason);
        }
    }

    public async Task ReconcileSupersededAsync(Guid? runId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var candidates = db.AgentTasks.AsNoTracking()
            .Where(task => task.ReviewerRunId != null && (runId == null || task.ReviewerRunId == runId)
                && (task.Status == AgentTaskStatus.Queued || task.Status == AgentTaskStatus.Dispatched
                    || task.Status == AgentTaskStatus.Working || task.Status == AgentTaskStatus.Blocked)
                && db.ReviewNodeExecutions.Any(node => node.Id == task.ReviewerNodeId
                    && node.RunId == task.ReviewerRunId
                    && (node.Status == ReviewNodeStatus.Superseded
                        || node.Status == ReviewNodeStatus.Skipped && node.Outcome == ReviewNodeExecution.SupersededOutcome)));
        var batch = runId is null
            ? await AdvanceRetirementSweepAsync(candidates, ct)
            : await ReadRetirementBatchAsync(candidates, ct);
        foreach (var position in batch)
        {
            var taskId = position.Id;
            try
            {
                await using var retire = scopes.CreateAsyncScope();
                await retire.ServiceProvider.GetRequiredService<AgentTaskService>().RetireSupersededReviewTaskAsync(taskId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Superseded reviewer {TaskId} remains pending release", taskId);
            }
        }
    }

    private async Task<List<RetirementPosition>> AdvanceRetirementSweepAsync(IQueryable<AgentTask> candidates, CancellationToken ct)
    {
        await _sweepGate.WaitAsync(ct);
        try
        {
            // New arrivals belong to the next sweep so a growing queue cannot prevent wrapping.
            var through = _sweepThrough ??= time.GetUtcNow().UtcDateTime;
            candidates = candidates.Where(task => task.CreatedAt <= through);
            if (_sweepAfter is { } after)
                candidates = candidates.Where(task => task.CreatedAt > after.CreatedAt
                    || task.CreatedAt == after.CreatedAt && task.Id.CompareTo(after.Id) > 0);
            var batch = await ReadRetirementBatchAsync(candidates, ct);
            if (batch.Count == RetirementBatchSize)
                _sweepAfter = batch[^1];
            else
                (_sweepAfter, _sweepThrough) = (null, null);
            return batch;
        }
        finally
        {
            _sweepGate.Release();
        }
    }

    private static Task<List<RetirementPosition>> ReadRetirementBatchAsync(IQueryable<AgentTask> candidates, CancellationToken ct) =>
        candidates.OrderBy(task => task.CreatedAt).ThenBy(task => task.Id).Take(RetirementBatchSize)
            .Select(task => new RetirementPosition(task.CreatedAt, task.Id)).ToListAsync(ct);
}
