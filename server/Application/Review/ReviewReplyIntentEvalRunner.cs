using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Cache;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #387: runs one queued <c>replyIntent</c> eval case: its replies go through the production classifier
/// (<see cref="ReviewReplyIntents.ClassifyAsync"/>: its rules, its question builder, ten replies per call) with the settings the eval started
/// with, the model-call cache and the eval's credential profile. It reads no pull request and no review run.
/// </summary>
public sealed class ReviewReplyIntentEvalRunner(
    IReviewReplyIntentEvalStore store,
    IReviewWorkflowExecutorStore spend,
    DecisionChain decisions,
    TimeProvider time,
    ILogger<ReviewReplyIntentEvalRunner> logger,
    ReviewCredentialResolver? credentials = null,
    ReviewModelCache? cache = null,
    IOptions<ReviewEvalBudgetSettings>? budget = null)
{
    /// <summary>A claim this old belongs to a server that went away.</summary>
    internal static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(30);

    /// <summary>Claims and runs the next case; false when none waits.</summary>
    public async Task<bool> RunNextAsync(CancellationToken ct)
    {
        var now = Now();
        if (await store.ClaimNextAsync(now, now - StaleAfter, ct) is not { } run)
            return false;
        try
        {
            if (ReviewEvalBudget.Admit(await spend.TerminalSpendAsync(run.EvalId, ct), budget?.Value.MaxSuiteUsd) == ReviewEvalBudget.Skip)
                run.Status = ReviewRunStatus.SkippedBudget;
            else
                await ClassifyAsync(run, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The server is stopping: the next one runs it.
            run.Status = ReviewRunStatus.Queued;
            await FinishAsync(run, CancellationToken.None);
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Reply-intent eval {EvalId} case {Case} threw", run.EvalId, run.Case);
            Fail(run, ex.Message);
        }

        await FinishAsync(run, ct);
        return true;
    }

    private async Task ClassifyAsync(ReviewEvalReplyRun run, CancellationToken ct)
    {
        var replies = ReviewReplyIntentEvals.Pending(ReviewEvals.Parse(run.CaseSnapshot).ReplyIntent
            ?? throw new InvalidOperationException("The case has no replyIntent block."));
        var settings = JsonSerializer.Deserialize<ReviewReplyIntentSettings>(run.SettingsJson, ReviewWalk.Json) ?? new ReviewReplyIntentSettings();
        // The resolver reads a run's profile and names it in the gateway metadata; this case has no run of its own.
        var step = credentials is null ? default
            : await credentials.ForStepAsync(spend.CredentialSpend, new ReviewRun { Id = run.Id, CredentialProfile = run.CredentialProfile, DryRun = true }, ct);
        var scope = step.Scope ?? new ReviewCredentialScope(ReviewCredentialScope.DefaultProfile);
        run.CredentialProfile = scope.AttributedProfile;
        if (scope.Refusal is { } refusal)
        {
            Fail(run, refusal);
            return;
        }

        var context = new ReviewModelCacheContext(run.Id, dryRun: true, run.ModelCache, nodeId: "reply-intent", itemKey: run.Case) { EvalRepeat = run.Repeat };
        var trace = new ReviewReplyIntentTrace();
        IReadOnlyDictionary<string, ReviewReplyClassification> read;
        using (ReviewModelCacheScope.Enter(context))
        using (ReviewCredentialScope.Enter(scope))
            read = await ReviewReplyIntents.ClassifyAsync(replies, settings, decisions, completions: null, ct, trace);
        if (cache is not null)
            await cache.CommitAsync(context, ct);

        var result = new ReviewReplyIntentCaseRun(
            replies.Select(r => ReviewReplyIntentEvals.Reading(read[r.Comment.CommentId], trace.Unanswered.Contains(r.Comment.CommentId))).ToList(),
            Calls(trace.Calls, context.Outcomes), trace.Failure);
        run.Status = trace.Failure is null ? ReviewRunStatus.Closed : ReviewRunStatus.Failed;
        run.ResultJson = JsonSerializer.Serialize(result, ReviewWalk.Json);
        run.CostUsd = result.Calls.Sum(c => c.CostUsd);
        run.SavedUsd = context.Outcomes.Sum(o => o.SavedUsd);
    }

    /// <summary>The calls with what the cache did: it records one outcome per answered call, in order.</summary>
    private static List<ReviewReplyIntentCall> Calls(IReadOnlyList<DecisionCall> calls, IReadOnlyList<ReviewModelCacheOutcome> outcomes)
    {
        var answered = 0;
        return calls.Select(call =>
        {
            var hit = call.Outcome == "ok" && outcomes.ElementAtOrDefault(answered++)?.Status == ReviewModelCacheOutcome.Hit;
            return new ReviewReplyIntentCall(call.Chain, call.Provider, call.ResolvedModel, call.Outcome, call.InputTokens, call.OutputTokens, call.CostUsd,
                hit ? null : Math.Round(call.Latency.TotalSeconds, 3), hit);
        }).ToList();
    }

    private static void Fail(ReviewEvalReplyRun run, string why)
    {
        run.Status = ReviewRunStatus.Failed;
        run.ResultJson = JsonSerializer.Serialize(new ReviewReplyIntentCaseRun([], [], why), ReviewWalk.Json);
    }

    private async Task FinishAsync(ReviewEvalReplyRun run, CancellationToken ct)
    {
        run.UpdatedAt = Now();
        if (!await store.FinishAsync(run, ct))
            logger.LogWarning("Reply-intent eval {EvalId} case {Case} was taken over before it finished", run.EvalId, run.Case);
    }

    // Postgres keeps microseconds, and the claim is compared by its time.
    private DateTime Now()
    {
        var now = time.GetUtcNow().UtcDateTime;
        return new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMicrosecond, DateTimeKind.Utc);
    }
}

/// <summary>GitHub #387: wakes <see cref="ReviewReplyIntentEvalWorker"/> when an eval queued reply-intent cases.</summary>
public sealed class ReviewReplyIntentEvalSignal
{
    private readonly ReviewExecutorSignal _signal = new();

    public void Wake() => _signal.Wake();

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}

/// <summary>
/// GitHub #387: runs the queued reply-intent eval cases, <c>Review:Evals:MaxConcurrent</c> at a time, while the review executor is on
/// (<c>Review:Executor:Enabled</c>).
/// </summary>
public sealed class ReviewReplyIntentEvalWorker(
    IServiceScopeFactory scopes,
    ReviewReplyIntentEvalSignal signal,
    IOptions<ReviewExecutorSettings> executor,
    IOptions<ReviewEvalBudgetSettings> budget,
    ILogger<ReviewReplyIntentEvalWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (executor.Value.Enabled)
                    await Task.WhenAll(Enumerable.Range(0, Math.Max(1, budget.Value.MaxConcurrent)).Select(_ => DrainAsync(stoppingToken)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "A reply-intent eval pass failed; the next one retries.");
            }

            await signal.WaitAsync(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }

    private async Task DrainAsync(CancellationToken ct)
    {
        var more = true;
        while (more)
        {
            await using var scope = scopes.CreateAsyncScope();
            more = await scope.ServiceProvider.GetRequiredService<ReviewReplyIntentEvalRunner>().RunNextAsync(ct);
        }
    }
}
