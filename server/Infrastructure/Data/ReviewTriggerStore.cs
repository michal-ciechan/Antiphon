using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed partial class ReviewTriggerStore(AppDbContext db,
    Microsoft.Extensions.Options.IOptions<ReviewKafkaEventSettings> kafka) : IReviewTriggerStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public async Task<IReadOnlyList<ReviewTriggerRepository>> RepositoriesAsync(CancellationToken ct) =>
        (await db.Set<RepositoryRow>().AsNoTracking().ToListAsync(ct)).Select(r => new ReviewTriggerRepository(
            r.Host, r.RepositoryId, r.FullName, r.Owner, r.Enrolled, r.EnrolledBy, r.EnrolledAt, r.LayerTeam,
            r.LastEventAt, r.PrEvents7d, "database", r.LayerTeam is null ? null : "explicit",
            r.Metadata is null ? null : JsonSerializer.Deserialize<ReviewRepositoryMetadata>(r.Metadata, Json),
            r.RepoFile is null ? null : JsonSerializer.Deserialize<ReviewRepoTriggerFile>(r.RepoFile, Json))).ToArray();

    public async Task<IReadOnlyList<ReviewTriggerRule>> RulesAsync(CancellationToken ct) =>
        (await db.Set<RuleRow>().AsNoTracking().Where(r => !r.Deleted).ToListAsync(ct))
        .Select(r =>
        {
            var rule = Materialize(r, r.Settings, r.Revision, r.UpdatedBy, r.UpdatedAt, r.Deleted);
            var locked = JsonSerializer.Deserialize<string[]>(r.LockedFields, Json);
            return rule with { Settings = rule.Settings with
            {
                LockedFields = locked is { Length: > 0 } ? locked : rule.Settings.LockedFields,
                Reason = r.Reason ?? rule.Settings.Reason,
            } };
        }).ToArray();

    public async Task<IReadOnlyList<ReviewTrackedPr>> TrackedAsync(DateTimeOffset floor, CancellationToken ct)
    {
        var rows = await db.ReviewRuns.AsNoTracking()
            .Where(r => !r.DryRun && r.GitHubRepositoryKey != null && r.GitHubPrNumber != null)
            .GroupBy(r => new { r.GitHubRepositoryKey, r.GitHubPrNumber })
            .Select(g => g.OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id)
                // GitHub #346: trigger rules match the author as the code host reports it, so a resolved run gives the opening account.
                .Select(r => new { r.Id, r.GitHubRepositoryKey, r.GitHubPrNumber, r.Status, r.UpdatedAt, r.Subject.Repo, r.Subject.BaseRef, r.Subject.HeadSha,
                    AuthorLogin = r.Subject.OpenedByLogin != "" ? r.Subject.OpenedByLogin : r.Subject.AuthorLogin }).First())
            .ToListAsync(ct);
        var closedIds = rows.Where(r => r.Status == ReviewRunStatus.Closed && r.UpdatedAt >= floor.UtcDateTime)
            .Select(r => r.Id).ToArray();
        var closedWithPr = (await db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => closedIds.Contains(n.RunId) && (n.NodeId == "review-run-close"
                || (n.Outcome == "closed" && (n.NodeId == "intake" || n.NodeId == "review-run-finish"))))
            .GroupBy(n => n.RunId)
            .Select(g => g.OrderByDescending(n => n.Sequence).Select(n => new { n.RunId, n.NodeId }).First())
            .ToListAsync(ct)).Where(n => n.NodeId != "review-run-close").Select(n => n.RunId).ToHashSet();
        return rows.Where(r => r.Status is not (ReviewRunStatus.Closed or ReviewRunStatus.Merged or ReviewRunStatus.SkippedBudget)
                || closedWithPr.Contains(r.Id))
            .Select(r => new ReviewTrackedPr(r.GitHubRepositoryKey!, r.GitHubPrNumber!.Value,
                r.Status == ReviewRunStatus.Closed ? ReviewTrackedState.ClosedWithPr : ReviewTrackedState.Open, r.Id, r.Repo, r.BaseRef, r.HeadSha, r.AuthorLogin)).ToArray();
    }

    public async Task<IReadOnlyList<ReviewTriggerRule>> RevisionsAsync(ReviewTriggerScope scope, string key, CancellationToken ct)
    {
        var rule = await db.Set<RuleRow>().AsNoTracking().SingleOrDefaultAsync(r => r.ScopeKind == scope && r.ScopeKey == key, ct);
        if (rule is null)
            return [];
        return (await db.Set<RevisionRow>().AsNoTracking().Where(r => r.RuleId == rule.Id)
            .OrderByDescending(r => r.Revision).ToListAsync(ct))
            .Select(r => Materialize(rule, r.Settings, r.Revision, r.UpdatedBy, r.UpdatedAt, r.Deleted)).ToArray();
    }

    public async Task<ReviewTriggerRule?> WriteRuleAsync(ReviewTriggerScope scope, string key, ReviewTriggerRuleSettings? settings,
        string actor, DateTimeOffset now, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({$"review-trigger-rule:{scope}:{key}"}, 0))", ct);
        var rule = await db.Set<RuleRow>().SingleOrDefaultAsync(r => r.ScopeKind == scope && r.ScopeKey == key, ct);
        if (settings is null && (rule is null || rule.Deleted))
            return null;
        if (rule is null)
        {
            rule = new RuleRow { Id = Guid.NewGuid(), ScopeKind = scope, ScopeKey = key };
            db.Add(rule);
        }
        rule.Settings = JsonSerializer.Serialize(settings ?? new ReviewTriggerRuleSettings(), Json);
        rule.LockedFields = JsonSerializer.Serialize(settings?.LockedFields ?? [], Json);
        rule.Reason = settings?.Reason;
        rule.Revision++;
        rule.Deleted = settings is null;
        rule.UpdatedBy = actor;
        rule.UpdatedAt = now;
        db.Add(new RevisionRow
        {
            RuleId = rule.Id, Revision = rule.Revision, Settings = rule.Settings, UpdatedBy = actor,
            UpdatedAt = now, Deleted = rule.Deleted,
        });
        var result = Materialize(rule, rule.Settings, rule.Revision, actor, now, rule.Deleted);
        Enqueue("review.settings.changed", JsonSerializer.SerializeToElement(result, Json), scope == ReviewTriggerScope.Repo ? "repo:" + key : "review:instance");
        if (scope == ReviewTriggerScope.User)
            await db.Set<OverrideRow>().Where(row => row.UserLogin == key && row.RemovedAt == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.RemovedAt, now)
                    .SetProperty(row => row.RemovedBy, actor), ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    public async Task SetEnrollmentAsync(ReviewTriggerRepository repository, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO review_repository (repository_id, host, full_name, owner, enrolled, enrolled_by, enrolled_at, pr_events_7d)
            VALUES ({repository.RepositoryId}, {repository.Host.ToString()}, {repository.FullName}, {repository.Owner},
                    {repository.Enrolled}, {repository.EnrolledBy}, {repository.EnrolledAt}, 0)
            ON CONFLICT (repository_id) DO UPDATE SET full_name = excluded.full_name, owner = excluded.owner,
                enrolled = excluded.enrolled, enrolled_by = excluded.enrolled_by, enrolled_at = excluded.enrolled_at
            """, ct);
        Enqueue("review.settings.changed", repository, "repo:" + repository.RepositoryId, repository.FullName);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private IQueryable<AuditDecisionRow> AuditDecisions(ReviewRunScope scope, string? repositoryId, int? pr)
    {
        var audit = db.Set<AuditDecisionRow>().AsNoTracking();
        if (scope.RepositoryKeys is { } grants)
            audit = audit.Where(d => grants.Contains(d.RepositoryId));
        if (repositoryId is not null)
            audit = audit.Where(d => d.RepositoryId == repositoryId);
        if (pr is not null)
            audit = audit.Where(d => d.Pr == pr);
        return audit;
    }

    private static async Task<IReadOnlyList<ReviewTriggerDecisionSummary>> ReadAuditAsync(IQueryable<AuditDecisionRow> audit,
        int limit, CancellationToken ct)
    {
        var rows = await audit.OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id)
            .Take(limit).Select(d => d.Decision).ToListAsync(ct);
        return rows.Select(row => JsonSerializer.Deserialize<ReviewTriggerDecisionSummary>(row, Json)!).ToArray();
    }

    public Task<IReadOnlyList<ReviewTriggerDecisionSummary>> ApprovalEventsAsync(ReviewRunScope scope, string repositoryId,
        int pr, CancellationToken ct)
    {
        var approval = JsonSerializer.Serialize(new { Event = nameof(ReviewTriggerEvent.Approval) }, Json);
        return ReadAuditAsync(AuditDecisions(scope, repositoryId, pr).Where(d => EF.Functions.JsonContains(d.Decision, approval)), 25, ct);
    }

    public async Task<IReadOnlyList<ReviewTriggerDecisionSummary>> DecisionsAsync(ReviewRunScope scope, string? repositoryId,
        int? pr, Guid? runId, int limit, CancellationToken ct)
    {
        var decisions = db.Set<DecisionRow>().AsNoTracking();
        var audit = AuditDecisions(scope, repositoryId, pr);
        if (scope.RepositoryKeys is { } grants)
            decisions = decisions.Where(d => grants.Contains(d.RepositoryId));
        if (repositoryId is not null)
            decisions = decisions.Where(d => d.RepositoryId == repositoryId);
        if (pr is not null)
            decisions = decisions.Where(d => d.Pr == pr);
        if (runId is { } id)
        {
            var run = await db.ReviewRuns.AsNoTracking().Where(r => r.Id == id && !r.DryRun)
                .Select(r => new
                {
                    r.GitHubRepositoryKey, r.GitHubPrNumber, r.StartedAt,
                    Trigger = r.Iterations.OrderBy(i => i.Iteration).Select(i => i.Trigger).FirstOrDefault(),
                    Head = r.Iterations.OrderBy(i => i.Iteration).Select(i => i.HeadSha).FirstOrDefault() ?? r.Subject.HeadSha,
                }).SingleOrDefaultAsync(ct);
            if (run?.GitHubRepositoryKey is not { } key || run.GitHubPrNumber is not { } number)
                return [];
            var started = new DateTimeOffset(run.StartedAt, TimeSpan.Zero);
            decisions = decisions.Where(d => d.CreatedAt >= started && d.RepositoryId == key && d.Pr == number && d.HeadSha == run.Head
                && d.Result == nameof(ReviewTriggerResult.StartRun) && run.Trigger != "manual");
            audit = audit.Where(d => d.CreatedAt >= started && d.RepositoryId == key && d.Pr == number);
        }
        var rows = await decisions.OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id).Take(limit).ToListAsync(ct);
        var auditRows = await ReadAuditAsync(audit, limit, ct);
        return rows.Select(d =>
            {
                using var details = JsonDocument.Parse(d.Details);
                var root = details.RootElement;
                return new ReviewTriggerDecisionSummary(d.Id, d.CreatedAt, d.RepositoryId, d.Repo, d.Pr, d.HeadSha,
                    d.Event, d.Result, d.Reason, d.DecidingScope, d.DecidingKey, d.DecidingSource, d.DecidingRevision,
                    DecidingFile: root.TryGetProperty("decidingFile", out var file) ? file.GetString() : null,
                    FilesCutShort: root.TryGetProperty("filesCutShort", out var truncated) && truncated.ValueKind == JsonValueKind.True);
            })
            .Concat(auditRows)
            .OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id).Take(limit).ToArray();
    }

    public async Task RecordAsync(ReviewTriggerDecision decision, CancellationToken ct)
    {
        await using var transaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        var origin = decision.Outcome.DecidingRule;
        var overrides = await RecordUserOverridesAsync(decision, ct);
        var details = decision.Outcome.DecidingFile is null && !decision.Outcome.FilesCutShort
            ? JsonSerializer.Serialize(decision.Outcome.Provenance, Json)
            : JsonSerializer.Serialize(new
            {
                decision.Outcome.Provenance, decision.Outcome.DecidingFile, decision.Outcome.FilesCutShort,
            }, Json);
        var auditKey = overrides.Count == 0 ? "" : string.Join(",", overrides.Select(item =>
            item.Id.ToString("N") + (item.RemovedAt is null ? "" : "-removed")).Order(StringComparer.Ordinal));
        // GitHub #334: an approval on the code host is its own row, never folded into the head's UpdateRun.
        if (decision.Event is ReviewTriggerEvent.Skip or ReviewTriggerEvent.Unskip or ReviewTriggerEvent.Pause or ReviewTriggerEvent.Resume
            or ReviewTriggerEvent.Approval)
            auditKey = decision.Id.ToString("N");
        if (decision.Outcome.BudgetReached)
            auditKey = $"daily-budget:{decision.CreatedAt.UtcDateTime:yyyy-MM-dd}";
        var result = decision.Outcome.Result.ToString();
        var inserted = auditKey.Length == 0
            ? await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO review_trigger_decision (id, created_at, host, repository_id, repo, pr, head_sha, event, result,
                reason, deciding_scope, deciding_key, deciding_source, deciding_revision, details)
            VALUES ({decision.Id}, {decision.CreatedAt}, {decision.Host.ToString()}, {decision.RepositoryId}, {decision.Repo},
                {decision.Pr}, {decision.HeadSha}, {decision.Event.ToString()}, {result}, {decision.Outcome.Reason},
                {origin?.Scope.ToString()}, {origin?.Key}, {origin?.Source}, {origin?.Revision}, CAST({details} AS jsonb))
            ON CONFLICT (repository_id, pr, head_sha, result) DO NOTHING
            """, ct)
            : await RecordAuditDecisionAsync(decision, origin, overrides, auditKey, ct);
        var active = overrides.Where(item => item.RemovedAt is null).ToArray();
        if (active.Length > 0 || decision.Event is ReviewTriggerEvent.Unskip or ReviewTriggerEvent.Resume)
            await SetRunPolicyReasonAsync(decision.RepositoryId, decision.Pr, active.Length == 0 ? null :
                string.Join("\n", active.Select(item => item.Pr is null
                    ? $"Trigger override by {item.Actor}: {item.Reason}"
                    : item.Fields.Contains("allowSkipLabel") ? $"Review skipped by {item.Actor}: {item.Reason}"
                    : $"Review updates paused by {item.Actor}" + (ReviewPause.ReasonOf(item) is { } why ? $": {why}" : ""))), ct);
        if (inserted != 0)
        {
            Enqueue("review.trigger.decided", new
            {
                decision.Id, decision.CreatedAt, host = decision.Host.ToString(), decision.RepositoryId, decision.Repo,
                decision.Pr, decision.HeadSha, @event = decision.Event.ToString(), result, decision.Outcome.Reason,
                decidingRule = origin is null ? (JsonElement?)null : JsonSerializer.SerializeToElement(origin, Json),
                details = JsonSerializer.SerializeToElement(decision.Outcome.Provenance, Json),
                overrides, locks = decision.Outcome.Locks, conflicts = decision.Outcome.Conflicts, blocked = decision.Outcome.Blocked,
                decision.Outcome.BudgetReached, decision.Outcome.DecidingFile, decision.Outcome.FilesCutShort,
                matchedSelectors = decision.Outcome.Contributions.Where(rule => rule.Settings.Selector is not null)
                    .Select(rule => rule.Origin),
            }, "repo:" + decision.RepositoryId, decision.Repo, decision.Pr);
            await db.SaveChangesAsync(ct);
            // GitHub #303: the first refusal of a scope's day opens its cap notice (review.cap.reached); later ones count on it.
            if (decision.Outcome is { BudgetReached: true, Budget: { } budget })
                await new ReviewCapNoticeStore(db, kafka).OpenAsync(await CapHitAsync(decision, budget, ct), ct);
        }
        if (transaction is not null)
            await transaction.CommitAsync(ct);
    }

    public async Task FlushSeenAsync(IReadOnlyList<ReviewSeenRepository> rows, DateTimeOffset floor, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(rows, Json);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Serialise counters across consumers so each rollup includes all committed buckets.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended('review-seen-repositories', 0))", ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO review_repository (repository_id, host, full_name, owner, enrolled, last_event_at, pr_events_7d)
            SELECT DISTINCT ON ("repositoryId") "repositoryId", 'GitHub', "fullName", owner, false, "lastEventAt", 0
            FROM jsonb_to_recordset(CAST({json} AS jsonb)) AS
                seen("repositoryId" text, "fullName" text, owner text, "lastEventAt" timestamptz)
            ORDER BY "repositoryId", "lastEventAt" DESC
            ON CONFLICT (repository_id) DO UPDATE SET last_event_at = excluded.last_event_at,
                full_name = CASE WHEN review_repository.enrolled THEN review_repository.full_name ELSE excluded.full_name END,
                owner = CASE WHEN review_repository.enrolled THEN review_repository.owner ELSE excluded.owner END
            WHERE review_repository.last_event_at IS NULL OR excluded.last_event_at >= review_repository.last_event_at
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO review_repository_event_bucket (repository_id, bucket, pr_events)
            SELECT "repositoryId", bucket, "prEvents"
            FROM jsonb_to_recordset(CAST({json} AS jsonb)) AS seen("repositoryId" text, bucket timestamptz, "prEvents" int)
            WHERE "prEvents" > 0
            ON CONFLICT (repository_id, bucket) DO UPDATE SET pr_events = review_repository_event_bucket.pr_events + excluded.pr_events
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM review_repository_event_bucket WHERE bucket + interval '1 minute' <= {floor};
            WITH totals AS (
                SELECT repository_id, sum(pr_events)::int AS count FROM review_repository_event_bucket GROUP BY repository_id
            ), counts AS (
                SELECT r.repository_id, coalesce(t.count, 0) AS count FROM review_repository r LEFT JOIN totals t USING (repository_id)
            )
            UPDATE review_repository r SET pr_events_7d = counts.count FROM counts
            WHERE r.repository_id = counts.repository_id AND r.pr_events_7d <> counts.count
            """, ct);
        await tx.CommitAsync(ct);
    }

    public async Task<int> PruneAsync(DateTimeOffset floor, CancellationToken ct)
    {
        var ordinary = db.Set<DecisionRow>();
        var audit = db.Set<AuditDecisionRow>();
        await db.Set<BudgetRow>().Where(row => row.Day < DateOnly.FromDateTime(floor.UtcDateTime)).ExecuteDeleteAsync(ct);
        await db.Set<RunBudgetScopeRow>().Where(row => row.CreatedAt < floor).ExecuteDeleteAsync(ct);
        return await ordinary.Where(r => ordinary.Where(d => d.CreatedAt < floor)
            .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).Take(1000).Select(d => d.Id).Contains(r.Id)).ExecuteDeleteAsync(ct)
            + await audit.Where(r => audit.Where(d => d.CreatedAt < floor)
                .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).Take(1000).Select(d => d.Id).Contains(r.Id)).ExecuteDeleteAsync(ct);
    }

    /// <summary>GitHub #303: the cap notice of a budget that refused <paramref name="decision"/>, with today's count or spend.</summary>
    private async Task<ReviewCapHit> CapHitAsync(ReviewTriggerDecision decision, ReviewTriggerBudget budget, CancellationToken ct)
    {
        var at = decision.CreatedAt.UtcDateTime;
        var day = DateOnly.FromDateTime(at);
        var start = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var kind = budget.CapKind;
        var (limit, used) = kind switch
        {
            "usd" => (budget.UsdLimit, budget.Spent ?? await SpentTodayAsync(budget.Scope, budget.Key, day, ct)),
            "rounds" => ((decimal?)budget.RoundLimit, (decimal)await RoundsTodayAsync(budget.Scope, budget.Key, day, ct)),
            _ => ((decimal?)budget.Limit, (decimal)await RunsTodayAsync(budget.Scope, budget.Key, day, ct)),
        };
        var label = budget.Origin.DisplayName ?? (budget.Scope == nameof(ReviewTriggerScope.Repo) ? decision.Repo : budget.Key);
        return new ReviewCapHit(kind, budget.Scope, budget.Key, label, ReviewCapNotice.Reached, "", day.ToString("yyyy-MM-dd"), start,
            start.AddDays(1), limit, used, at)
        {
            Repo = decision.Repo, Pr = decision.Pr, Blocked = true,
        };
    }

    public async Task RecordTriggerHealthAsync(string type, object data, CancellationToken ct)
    {
        if (!kafka.Value.Enabled)
            return;
        Enqueue(type, data, "triggers:health");
        await db.SaveChangesAsync(ct);
    }

    private void Enqueue(string type, object data, string key, string? repo = null, int? pr = null)
    {
        if (kafka.Value.Enabled)
            ReviewOutboxCapture.Enqueue(db, Guid.Empty, type, data, key, repo, pr);
    }

    private static ReviewTriggerRule Materialize(RuleRow row, string settings, int revision, string actor, DateTimeOffset when, bool deleted) =>
        new(row.Id, new ReviewRuleOrigin(row.ScopeKind, row.ScopeKey, "database", revision),
            JsonSerializer.Deserialize<ReviewTriggerRuleSettings>(settings, Json)!, actor, when, deleted);

    internal sealed class RepositoryRow
    {
        public ReviewHost Host { get; set; }
        public string RepositoryId { get; set; } = "";
        public string FullName { get; set; } = "";
        public string Owner { get; set; } = "";
        public bool Enrolled { get; set; }
        public string? EnrolledBy { get; set; }
        public DateTimeOffset? EnrolledAt { get; set; }
        public string? LayerTeam { get; set; }
        public DateTimeOffset? LastEventAt { get; set; }
        public int PrEvents7d { get; set; }
        public string? Metadata { get; set; }
        public string? RepoFile { get; set; }
    }

    internal sealed class RuleRow
    {
        public Guid Id { get; set; }
        public ReviewTriggerScope ScopeKind { get; set; }
        public string ScopeKey { get; set; } = "";
        public string Settings { get; set; } = "{}";
        public string LockedFields { get; set; } = "[]";
        public string? Reason { get; set; }
        public int Revision { get; set; }
        public string UpdatedBy { get; set; } = "";
        public DateTimeOffset UpdatedAt { get; set; }
        public bool Deleted { get; set; }
    }

    internal sealed class RevisionRow
    {
        public Guid RuleId { get; set; }
        public int Revision { get; set; }
        public string Settings { get; set; } = "{}";
        public string UpdatedBy { get; set; } = "";
        public DateTimeOffset UpdatedAt { get; set; }
        public bool Deleted { get; set; }
    }

    internal sealed class DecisionRow
    {
        public Guid Id { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public string Host { get; set; } = "";
        public string RepositoryId { get; set; } = "";
        public string Repo { get; set; } = "";
        public int Pr { get; set; }
        public string HeadSha { get; set; } = "";
        public string Event { get; set; } = "";
        public string Result { get; set; } = "";
        public string Reason { get; set; } = "";
        public string? DecidingScope { get; set; }
        public string? DecidingKey { get; set; }
        public string? DecidingSource { get; set; }
        public int? DecidingRevision { get; set; }
        public string Details { get; set; } = "{}";
    }
}
