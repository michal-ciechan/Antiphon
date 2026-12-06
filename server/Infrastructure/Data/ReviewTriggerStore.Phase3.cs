using System.Text.Json;
using Antiphon.Server.Application.Core;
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

    public async Task<ReviewTriggerBudget?> ReserveRunAsync(IReadOnlyList<ReviewTriggerBudget> scopes, DateOnly day, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Review budgets must be reserved in the run transaction.");
        var ordered = scopes.OrderBy(scope => scope.Scope, StringComparer.Ordinal)
            .ThenBy(scope => scope.Key, StringComparer.Ordinal).ToArray();
        foreach (var scope in ordered)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({$"review-budget:{scope.Scope}:{scope.Key}"}, 0))", ct);
            if (scope.Limit is int limit && await RunsTodayAsync(scope.Scope, scope.Key, day, ct) >= limit)
                return scope;
        }
        foreach (var scope in ordered)
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO review_trigger_budget (scope, key, day, runs)
                VALUES ({scope.Scope}, {scope.Key}, {day}, 1)
                ON CONFLICT (scope, key, day) DO UPDATE SET runs = review_trigger_budget.runs + 1
                """, ct);
        return null;
    }

    internal sealed class BudgetRow
    {
        public string Scope { get; set; } = "";
        public string Key { get; set; } = "";
        public DateOnly Day { get; set; }
        public int Runs { get; set; }
    }
}
