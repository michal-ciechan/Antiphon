using System.Text.Json;
using Antiphon.Server.Application.Core;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed partial class ReviewTriggerStore
{
    public async Task SetLayerTeamAsync(ReviewTriggerRepository repository, string? team, string actor, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO review_repository (repository_id, host, full_name, owner, enrolled, pr_events_7d, layer_team)
            VALUES ({repository.RepositoryId}, {repository.Host.ToString()}, {repository.FullName}, {repository.Owner}, false, 0, {team})
            ON CONFLICT (repository_id) DO UPDATE SET layer_team = excluded.layer_team
            """, ct);
        Enqueue("review.settings.changed", new { repository.RepositoryId, LayerTeam = team, Actor = actor },
            "repo:" + repository.RepositoryId, repository.FullName);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<ReviewTriggerOverride>> OverridesAsync(ReviewTriggerScope scope, string key, CancellationToken ct) =>
        (await db.Set<OverrideRow>().AsNoTracking().Where(row => row.RuleScope == scope && row.RuleKey == key)
            .OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id).ToListAsync(ct))
        .Select(ToOverride).ToArray();

    public async Task<IReadOnlyList<ReviewTriggerOverride>> ActiveOverridesAsync(string repositoryId, int pr, CancellationToken ct) =>
        (await db.Set<OverrideRow>().AsNoTracking().Where(row =>
            row.RepositoryId == repositoryId && row.Pr == pr && row.RemovedAt == null)
            .OrderBy(row => row.CreatedAt).ThenBy(row => row.Id).ToListAsync(ct)).Select(ToOverride).ToArray();

    public async Task<IReadOnlyList<ExpiredReviewPause>> ExpiredPausesAsync(DateTimeOffset now, int max, CancellationToken ct)
    {
        var rows = await db.Set<OverrideRow>().AsNoTracking()
            .Where(row => row.Pr != null && row.RemovedAt == null && row.ExpiresAt != null && row.ExpiresAt <= now
                && row.Fields.Contains(ReviewPause.Field))
            .OrderBy(row => row.ExpiresAt).ThenBy(row => row.Id).Take(max).ToListAsync(ct);
        var result = new List<ExpiredReviewPause>(rows.Count);
        foreach (var row in rows)
        {
            var run = await db.ReviewRuns.AsNoTracking()
                .Where(candidate => !candidate.DryRun && candidate.GitHubRepositoryKey == row.RepositoryId && candidate.GitHubPrNumber == row.Pr)
                .OrderByDescending(candidate => candidate.StartedAt).ThenByDescending(candidate => candidate.Id)
                .Select(candidate => (Guid?)candidate.Id).FirstOrDefaultAsync(ct);
            result.Add(new(ToOverride(row), run));
        }
        return result;
    }

    public async Task<IReadOnlyList<ReviewTriggerOverride>> ChangePrOverrideAsync(string repositoryId, int pr, string field,
        ReviewTriggerOverride? replacement, string actor, DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({$"review-trigger-pr:{repositoryId}:{pr}"}, 0))", ct);
        var rows = await db.Set<OverrideRow>().Where(row => row.RepositoryId == repositoryId && row.Pr == pr
            && row.RemovedAt == null && row.Fields.Contains(field)).ToListAsync(ct);
        foreach (var row in rows)
        {
            row.RemovedAt = now;
            row.RemovedBy = actor;
        }
        if (replacement is not null)
            db.Add(ToRow(replacement));
        await db.SaveChangesAsync(ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
        return rows.Select(ToOverride).ToArray();
    }

    private async Task SetRunPolicyReasonAsync(string repositoryId, int pr, string? reason, CancellationToken ct)
    {
        var runs = db.ReviewRuns.Where(run => !run.DryRun && run.GitHubRepositoryKey == repositoryId && run.GitHubPrNumber == pr);
        await runs.Where(run => run.Id == runs.OrderByDescending(candidate => candidate.StartedAt)
            .ThenByDescending(candidate => candidate.Id).Select(candidate => candidate.Id).FirstOrDefault())
            .ExecuteUpdateAsync(setters => setters.SetProperty(run => run.TriggerPolicyReason, reason), ct);
    }

    private async Task<IReadOnlyList<ReviewTriggerOverride>> RecordUserOverridesAsync(ReviewTriggerDecision decision, CancellationToken ct)
    {
        var result = decision.Outcome.Overrides?.ToList() ?? [];
        if (decision.Outcome.Locks is not { Count: > 0 } locks)
            return result;
        foreach (var user in decision.Outcome.Contributions
            .Where(rule => rule.Origin.Scope == ReviewTriggerScope.User && !string.IsNullOrWhiteSpace(rule.Settings.Reason))
            .OrderBy(rule => rule.Origin.Key, StringComparer.Ordinal))
        {
            var groups = locks.Where(pair => decision.Outcome.Provenance.GetValueOrDefault(pair.Key) == user.Origin)
                .GroupBy(pair => pair.Value).ToArray();
            if (groups.Length == 0)
                continue;
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({$"review-trigger-rule:{ReviewTriggerScope.User}:{user.Origin.Key}"}, 0))", ct);
            var current = await db.Set<RuleRow>().AsNoTracking().Where(row => row.Id == user.Id && !row.Deleted)
                .Select(row => (int?)row.Revision).SingleOrDefaultAsync(ct);
            if (current is null || current != user.Origin.Revision)
                continue;
            var existing = await db.Set<OverrideRow>().AsNoTracking().Where(row =>
                row.RepositoryId == decision.RepositoryId && row.UserLogin == user.Origin.Key && row.RemovedAt == null
                && row.UserRuleRevision == current).ToListAsync(ct);
            foreach (var group in groups)
            {
                var origin = group.Key;
                var fields = group.Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
                var row = existing.Find(item => item.RuleScope == origin.Scope && item.RuleKey == origin.Key
                    && item.RuleRevision == origin.Revision && item.Fields.SequenceEqual(fields));
                if (row is null)
                {
                    row = ToRow(new(Guid.NewGuid(), decision.RepositoryId, decision.Repo, null, user.Origin.Key, origin,
                        fields, user.Settings.Reason.Trim(), user.UpdatedBy ?? user.Origin.Key, decision.CreatedAt));
                    row.UserRuleRevision = current;
                    db.Add(row);
                }
                result.Add(ToOverride(row));
            }
        }
        return result;
    }

    private static OverrideRow ToRow(ReviewTriggerOverride item) => new()
    {
        Id = item.Id, RepositoryId = item.RepositoryId, Repo = item.Repo, Pr = item.Pr, UserLogin = item.UserLogin,
        RuleScope = item.Rule.Scope, RuleKey = item.Rule.Key, RuleSource = item.Rule.Source, RuleRevision = item.Rule.Revision,
        Fields = item.Fields.ToArray(), Reason = item.Reason, Actor = item.Actor, CreatedAt = item.CreatedAt,
        RemovedAt = item.RemovedAt, RemovedBy = item.RemovedBy, ExpiresAt = item.ExpiresAt,
    };

    internal static ReviewTriggerOverride ToOverride(OverrideRow row) => new(row.Id, row.RepositoryId, row.Repo, row.Pr, row.UserLogin,
        new(row.RuleScope, row.RuleKey, row.RuleSource, row.RuleRevision), row.Fields, row.Reason, row.Actor, row.CreatedAt,
        row.RemovedAt, row.RemovedBy, row.ExpiresAt);

    private Task<int> RecordAuditDecisionAsync(ReviewTriggerDecision decision, ReviewRuleOrigin? origin,
        IReadOnlyList<ReviewTriggerOverride> overrides, string auditKey, CancellationToken ct)
    {
        var result = decision.Outcome.Result.ToString();
        var summary = new ReviewTriggerDecisionSummary(decision.Id, decision.CreatedAt, decision.RepositoryId,
            decision.Repo, decision.Pr, decision.HeadSha, decision.Event.ToString(), result, decision.Outcome.Reason,
            origin?.Scope.ToString(), origin?.Key, origin?.Source, origin?.Revision, overrides,
            decision.Outcome.DecidingFile, decision.Outcome.FilesCutShort);
        var json = JsonSerializer.Serialize(summary, Json);
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO review_trigger_override_decision (id, created_at, repository_id, pr, head_sha, result, audit_key, decision)
            VALUES ({decision.Id}, {decision.CreatedAt}, {decision.RepositoryId}, {decision.Pr},
                {decision.HeadSha}, {result}, {auditKey}, CAST({json} AS jsonb))
            ON CONFLICT (repository_id, pr, head_sha, result, audit_key) DO NOTHING
            """, ct);
    }

    internal sealed class AuditDecisionRow
    {
        public Guid Id { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public string RepositoryId { get; set; } = "";
        public int Pr { get; set; }
        public string HeadSha { get; set; } = "";
        public string Result { get; set; } = "";
        public string AuditKey { get; set; } = "";
        public string Decision { get; set; } = "{}";
    }

    internal sealed class OverrideRow
    {
        public Guid Id { get; set; }
        public string RepositoryId { get; set; } = "";
        public string Repo { get; set; } = "";
        public int? Pr { get; set; }
        public string? UserLogin { get; set; }
        public int? UserRuleRevision { get; set; }
        public ReviewTriggerScope RuleScope { get; set; }
        public string RuleKey { get; set; } = "";
        public string RuleSource { get; set; } = "";
        public int? RuleRevision { get; set; }
        public string[] Fields { get; set; } = [];
        public string Reason { get; set; } = "";
        public string Actor { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset? RemovedAt { get; set; }
        public string? RemovedBy { get; set; }

        /// <summary>GitHub #297: when a pause resumes by itself (the run page's auto-resume time); null for one that stays.</summary>
        public DateTimeOffset? ExpiresAt { get; set; }
    }
}
