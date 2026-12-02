using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>One raw part of an execution: <c>pack</c>, or a reviewer attempt's <c>input</c> (brief) or <c>output</c> (answer).</summary>
public sealed record ReviewExecutionArtifactDto(string Part, int? Attempt, Guid? TaskId, bool Available, string? Reason);

public sealed record ReviewExecutionArtifactsDto(Guid ExecutionId, ReviewNodeKind Kind, IReadOnlyList<ReviewExecutionArtifactDto> Items);

/// <summary>
/// GH-61 S-RAW: the raw input and output kept for one execution, by run and execution id. Only a reviewer
/// (Agent) run through delegation keeps them: its brief is its task's goal and its answer the task's result.
/// The task id is derived from the execution, never taken from the caller. Brief and answer are redacted
/// (best effort) before paging; the pack is served as the pack route serves it.
/// </summary>
public sealed class ReviewExecutionArtifactReadService(IReviewStore store, ReviewReadScope reads, ReviewViewer viewer)
{
    public const string Pack = "pack";
    public const string Input = "input";
    public const string Output = "output";
    public const string Expired = "expired";
    public const string Pending = "pending";

    private static readonly DiagnosticsRedactor Redactor = new(includePaths: true);

    public async Task<ReviewExecutionArtifactsDto> ListAsync(Guid runId, Guid executionId, CancellationToken ct)
    {
        var execution = await FindAsync(runId, executionId, ct);
        if (NoRawReason(execution) is { } none)
            return new(executionId, execution.Kind, [new(Input, null, null, false, none), new(Output, null, null, false, none)]);

        var hasPack = await store.ContextPackExistsAsync(runId, execution.Iteration, execution.ItemKey!, ct);
        var items = new List<ReviewExecutionArtifactDto>
        {
            new(Pack, null, null, hasPack, hasPack ? null : "No context pack was stored for this reviewer."),
        };
        var ids = Attempts(execution).Select(attempt => (Attempt: attempt, TaskId: TaskId(execution, attempt))).ToList();
        var taskIds = ids.Select(id => id.TaskId).ToList();
        var answered = await store.ReviewerTaskAnswersAsync(execution.RunId, execution.Id, taskIds, ct);
        foreach (var (attempt, taskId) in ids)
        {
            var kept = answered.TryGetValue(taskId, out var hasAnswer);
            items.Add(new(Input, attempt, taskId, kept, kept ? null : Expired));
            items.Add(new(Output, attempt, taskId, kept && hasAnswer, !kept ? Expired : hasAnswer ? null : Pending));
        }
        return new(executionId, execution.Kind, items);
    }

    public async Task<ReviewExecutionSummaryPageDto> ReadPageAsync(Guid runId, Guid executionId, string part, int? attempt,
        int offset, int? limit, CancellationToken ct)
    {
        var pageBytes = ReviewExecutionSummaryReadService.PageBytes(offset, limit);
        var execution = await FindAsync(runId, executionId, ct);
        var text = NoRawReason(execution) is null ? await ReadAsync(execution, part, attempt, ct) : null;
        return Page(text ?? throw reads.NotFound("Review execution artifact", $"{executionId}/{part}"), offset, pageBytes);
    }

    private async Task<string?> ReadAsync(ReviewExecutionRef execution, string part, int? attempt, CancellationToken ct)
    {
        if (part == Pack)
            return attempt is null ? await reads.GetContextPackAsync(viewer, execution.RunId, execution.Iteration, execution.ItemKey!, null, ct) : null;
        if (part is not (Input or Output))
            return null;

        var attempts = Attempts(execution);
        var selected = attempt ?? attempts[^1];
        if (!attempts.Contains(selected))
            return null;
        var taskId = TaskId(execution, selected);
        var task = await store.ReviewerTaskAsync(execution.RunId, execution.Id, taskId, ct);
        if (task is null)
            return null;
        var text = part == Input
            ? task.Goal
            : new ReviewTaskState(task.Id, task.Status, task.Result, task.ResultFilePath, FailureReason: null, Kind: default, Level: default,
                Model: null, InputTokens: 0, OutputTokens: 0, CostUsd: 0, CreatedAt: default, CompletedAt: null).ReportText();
        return text is null ? null : Redactor.Redact(text);
    }

    /// <summary>Pages in-memory text exactly as the summary read pages a stored summary.</summary>
    internal static ReviewExecutionSummaryPageDto Page(string text, int offset, int pageBytes)
    {
        // The summary read's window starts one Unicode scalar before a nonzero offset.
        var start = 0;
        for (var skipped = 0; skipped < offset - 1 && start < text.Length; skipped++)
            start += Rune.GetRuneAt(text, start).Utf16SequenceLength;
        return ReviewExecutionSummaryReadService.PageWindow(text[start..], offset, pageBytes);
    }

    private async Task<ReviewExecutionRef> FindAsync(Guid runId, Guid executionId, CancellationToken ct)
    {
        return await store.FindExecutionAsync(reads.ScopeFor(viewer), runId, executionId, ct)
            ?? throw reads.NotFound("Review execution", executionId);
    }

    private static string? NoRawReason(ReviewExecutionRef execution) => execution switch
    {
        { Kind: ReviewNodeKind.Agent, Transport: ReviewTransport.OneShot } =>
            "A one-shot CLI reviewer keeps no raw input or output.",
        { Kind: ReviewNodeKind.Agent, ItemKey: not null } => null,
        _ => $"A {execution.Kind} step keeps no raw input or output.",
    };

    private static IReadOnlyList<int> Attempts(ReviewExecutionRef execution)
    {
        var last = execution.OutputJson is null ? 1 : JsonSerializer.Deserialize<ReviewerOutput>(execution.OutputJson, ReviewWalk.Json)?.Attempts ?? 1;
        return Enumerable.Range(1, Math.Clamp(last, 1, ReviewReviewSteps.MaxReviewerAttempts)).ToList();
    }

    private static Guid TaskId(ReviewExecutionRef execution, int attempt) =>
        ReviewPackTaskIdentity.ForAttempt(execution.RunId, execution.Iteration, execution.ItemKey!, execution.Id, attempt);
}
