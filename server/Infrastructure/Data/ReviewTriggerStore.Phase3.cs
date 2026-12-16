using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed partial class ReviewTriggerStore
{
    public async Task ObserveRepositoryAsync(ReviewTriggerRepository repository, CancellationToken ct)
    {
        var metadata = JsonSerializer.Serialize(repository.Metadata, Json);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO review_repository (repository_id, host, full_name, owner, enrolled, pr_events_7d, metadata)
            VALUES ({repository.RepositoryId}, {repository.Host.ToString()}, {repository.FullName}, {repository.Owner},
                    false, 0, CAST({metadata} AS jsonb))
            ON CONFLICT (repository_id) DO UPDATE SET
                metadata = coalesce(review_repository.metadata, jsonb_build_object()) || excluded.metadata
            """, ct);
    }

    public async Task SetSelectorEnrollmentAsync(ReviewTriggerRepository repository, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE review_repository SET enrolled = {repository.Enrolled}, enrolled_by = {repository.EnrolledBy},
                enrolled_at = {repository.EnrolledAt}
            WHERE repository_id = {repository.RepositoryId} AND
                (enrolled_by LIKE 'selector:%' OR (NOT enrolled AND enrolled_at IS NULL AND enrolled_by IS NULL))
            """, ct);
    }

    public async Task SaveRepoFileAsync(ReviewTriggerRepository repository, ReviewRepoTriggerFile file, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(file, Json);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO review_repository (repository_id, host, full_name, owner, enrolled, pr_events_7d, repo_file)
            VALUES ({repository.RepositoryId}, {repository.Host.ToString()}, {repository.FullName}, {repository.Owner},
                    false, 0, CAST({json} AS jsonb))
            ON CONFLICT (repository_id) DO UPDATE SET repo_file = excluded.repo_file
            WHERE review_repository.repo_file IS NULL
                OR (review_repository.repo_file->>'checkedAt')::timestamptz <= {file.CheckedAt}
            """, ct);
    }

    public Task<int> RunsTodayAsync(string scope, string key, DateOnly day, CancellationToken ct) =>
        db.Set<BudgetRow>().Where(row => row.Scope == scope && row.Key == key && row.Day == day)
            .Select(row => row.Runs).SingleOrDefaultAsync(ct);

    public Task<ReviewTriggerBudget?> ReserveRunAsync(IReadOnlyList<ReviewTriggerBudget> scopes, DateOnly day, CancellationToken ct) =>
        ReserveAsync(scopes, day, null, ct);

    public Task<ReviewTriggerBudget?> ReserveRoundAsync(IReadOnlyList<ReviewTriggerBudget> scopes, DateOnly day, Guid runId, string roundKey,
        DateTimeOffset now, CancellationToken ct) =>
        ReserveAsync(scopes, day, (runId, roundKey, now), ct);

    internal const string RoundLedger = "Round";

    // A run's first round counts as a round too (GitHub #273), so maxRoundsPerDay caps every automatic round.
    private async Task<ReviewTriggerBudget?> ReserveAsync(IReadOnlyList<ReviewTriggerBudget> scopes, DateOnly day,
        (Guid RunId, string Key, DateTimeOffset Now)? round, CancellationToken ct)
    {
        var run = round is null;
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Review budgets must be reserved in the run transaction.");
        var ordered = scopes.OrderBy(scope => scope.Scope, StringComparer.Ordinal)
            .ThenBy(scope => scope.Key, StringComparer.Ordinal).ToArray();
        foreach (var scope in ordered)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({$"review-budget:{scope.Scope}:{scope.Key}"}, 0))", ct);
            if (await BudgetReachedAsync(scope, day, run, ct) is { } reached)
                return reached;
        }
        // Another event already counted this round (Kafka and polling both see a push): it is not counted twice.
        if (round is { } counted && await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO review_run_budget_scope (run_id, scope, key, created_at)
                VALUES ({counted.RunId}, {RoundLedger}, {counted.Key}, {counted.Now})
                ON CONFLICT (run_id, scope, key) DO NOTHING
                """, ct) == 0)
            return null;
        var runs = run ? 1 : 0;
        foreach (var scope in ordered)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO review_trigger_budget (scope, key, day, runs, rounds)
                VALUES ({scope.Scope}, {scope.Key}, {day}, {runs}, 1)
                ON CONFLICT (scope, key, day) DO UPDATE SET runs = review_trigger_budget.runs + {runs},
                    rounds = review_trigger_budget.rounds + 1
                """, ct);
        return null;
    }

    public async Task<ReviewTriggerBudget?> BudgetReachedAsync(ReviewTriggerBudget scope, DateOnly day, bool run, CancellationToken ct)
    {
        if (run && scope.Limit is int limit && await RunsTodayAsync(scope.Scope, scope.Key, day, ct) >= limit)
            return scope;
        if (scope.RoundLimit is int rounds && await RoundsTodayAsync(scope.Scope, scope.Key, day, ct) >= rounds)
            return scope with { ReachedBy = "rounds" };
        if (scope.UsdLimit is decimal usd && await SpentTodayAsync(scope.Scope, scope.Key, day, ct) is var spent && spent >= usd)
            return scope with { ReachedBy = "spend", Spent = spent };
        return null;
    }

    public Task<int> RoundsTodayAsync(string scope, string key, DateOnly day, CancellationToken ct) =>
        db.Set<BudgetRow>().Where(row => row.Scope == scope && row.Key == key && row.Day == day)
            .Select(row => row.Rounds).SingleOrDefaultAsync(ct);

    public async Task<decimal> SpentTodayAsync(string scope, string key, DateOnly day, CancellationToken ct)
    {
        var start = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var end = start.AddDays(1);
        var prefix = key.ToLowerInvariant() + "/";
        var runs = scope switch
        {
            "Repo" => db.ReviewRuns.Where(run => run.Subject.ProviderRepositoryKey == key).Select(run => run.Id),
            "Org" => db.ReviewRuns.Where(run => run.Subject.Repo.ToLower().StartsWith(prefix)).Select(run => run.Id),
            _ => db.Set<RunBudgetScopeRow>().Where(row => row.Scope == scope && row.Key == key).Select(row => row.RunId),
        };
        return await db.ReviewNodeExecutions.AsNoTracking()
            .Where(node => node.CostUsd != 0 && runs.Contains(node.RunId)
                && !(node.Iteration == 0 && node.NodeId == ReviewNodeExecution.ManualFixCheck)
                && (node.CompletedAt >= start && node.CompletedAt < end
                    || node.CompletedAt == null && node.StartedAt >= start && node.StartedAt < end))
            .SumAsync(node => node.CostUsd, ct);
    }

    public async Task LinkRunBudgetsAsync(Guid runId, IReadOnlyList<ReviewTriggerBudget> scopes, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var scope in scopes)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO review_run_budget_scope (run_id, scope, key, created_at)
                VALUES ({runId}, {scope.Scope}, {scope.Key}, {now})
                ON CONFLICT (run_id, scope, key) DO NOTHING
                """, ct);
    }

    internal sealed class BudgetRow
    {
        public string Scope { get; set; } = "";
        public string Key { get; set; } = "";
        public DateOnly Day { get; set; }
        public int Runs { get; set; }

        /// <summary>GitHub #273: automatic rounds started (a new run's first round included).</summary>
        public int Rounds { get; set; }
    }

    /// <summary>GitHub #273: a budget scope a run was started under; team spend sums the cost of these runs.</summary>
    internal sealed class RunBudgetScopeRow
    {
        public Guid RunId { get; set; }
        public string Scope { get; set; } = "";
        public string Key { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }
    }
}
