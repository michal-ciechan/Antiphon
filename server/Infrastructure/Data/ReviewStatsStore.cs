using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #298: the review stats' reads beyond the #276 cost report: findings, gates and run times.</summary>
public sealed class ReviewStatsStore(AppDbContext db) : IReviewStatsStore, IReviewReplyReadingStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<ReviewReplyReadingRow>> RepliesAsync(ReviewRunScope scope, string? repo, DateTime since, DateTime until, int max,
        CancellationToken ct)
    {
        // A backfill gives an old reply its signal today, so a reply counts when it was written: its finding event's time.
        var signals = db.ReviewLearnSignals.AsNoTracking().Where(s => s.Kind == ReplyIntentKind)
            .Join(db.ReviewFindingEvents.AsNoTracking().Where(e => e.CreatedAt >= since && e.CreatedAt < until), s => s.FindingEventId, e => (Guid?)e.Id,
                (s, e) => new { s, e.CreatedAt })
            .Join(db.ReviewRuns.AsNoTracking().Where(run => !run.DryRun && run.EvalId == null), x => x.s.RunId, run => run.Id, (x, run) => new { x.s, x.CreatedAt, run });
        if (scope.RepositoryKeys is { } grants)
        {
            var keys = grants.ToArray();
            signals = signals.Where(x => x.run.Subject.Host == ReviewHost.GitHub && x.run.Subject.ProviderRepositoryKey != null
                                         && keys.Contains(x.run.Subject.ProviderRepositoryKey));
        }

        if (repo is not null)
            signals = signals.Where(x => x.run.Subject.Repo.ToLower() == repo.ToLower());
        var rows = await signals.OrderByDescending(x => x.CreatedAt).ThenBy(x => x.s.Id).Take(max)
            .Select(x => new { x.s.RunId, x.s.Classifier, x.s.OptionSet, x.s.Provider, x.s.Model, x.s.JudgementJson, x.run.Subject.OwnerTeams })
            .ToListAsync(ct);
        var layers = await LayerTeamsAsync(rows.Select(r => r.RunId), ct);
        return rows.Select(r => new ReviewReplyReadingRow(r.Classifier, r.OptionSet, r.Provider, r.Model, r.JudgementJson, r.OwnerTeams,
            layers.GetValueOrDefault(r.RunId))).ToList();
    }

    /// <summary>ReviewReplyIntents.SignalKind.</summary>
    private const string ReplyIntentKind = "reply-intent";

    /// <summary>ReviewThreadSync.ExternalFlag: a finding imported from a thread on the code host.</summary>
    private const string ExternalFlag = "external";

    public async Task<ReviewStatsData> LoadAsync(ReviewRunScope scope, IReadOnlyCollection<Guid> runIds, DateTime since, DateTime until,
        CancellationToken ct)
    {
        var ids = runIds.ToArray();
        var findings = ids.Length == 0 ? []
            : await db.ReviewFindings.AsNoTracking().Where(f => ids.Contains(f.RunId))
                .Select(f => new { f.RunId, f.Severity, f.Status, f.CheckId, f.Flags, f.ReactionsJson })
                .ToListAsync(ct);

        // The first round's end (CARD-2539 Review f93836fc D-1): the latest completion among the steps of each run's first real iteration
        // (numbered 1 or more; iteration 0 holds the close and finish-report steps) that started before the iteration's first gate or
        // wait. A gate or wait, and the steps after it (branch update, merge), finish when a person decides or an event arrives; a
        // reviewer retired by a push or a close is Superseded or Skipped at the retirement time. Steps are ordered by Sequence, which the
        // engine assigns one at a time per run; it has no unique index, so a step tied with a gate would not be excluded.
        // The first real iteration is the lowest one that ran to the end of its round (Review c8c58084 D-3): it reached a gate or wait,
        // or it is the run's newest iteration and the run is no longer queued or running it. An iteration a push or recheck retired
        // before that point (intake only, or its reviewers Skipped) is skipped: its intake, delta and packs times are not a review.
        var firstReview = ids.Length == 0 ? []
            : await db.ReviewNodeExecutions.AsNoTracking()
                .Where(n => ids.Contains(n.RunId) && n.CompletedAt != null && n.Iteration >= 1
                            && n.Kind != ReviewNodeKind.Gate && n.Kind != ReviewNodeKind.Wait
                            && (n.Status == ReviewNodeStatus.Succeeded || n.Status == ReviewNodeStatus.Failed
                                || n.Status == ReviewNodeStatus.FailedContinued)
                            && n.Iteration == db.ReviewNodeExecutions
                                .Where(m => m.RunId == n.RunId && m.Iteration >= 1
                                            && (db.ReviewNodeExecutions.Any(e => e.RunId == m.RunId && e.Iteration == m.Iteration
                                                                                 && (e.Kind == ReviewNodeKind.Gate || e.Kind == ReviewNodeKind.Wait))
                                                || (!db.ReviewNodeExecutions.Any(e => e.RunId == m.RunId && e.Iteration > m.Iteration)
                                                    && db.ReviewRuns.Any(r => r.Id == m.RunId && r.Status != ReviewRunStatus.Queued
                                                                              && r.Status != ReviewRunStatus.Running))))
                                .Min(m => (int?)m.Iteration)
                            && !db.ReviewNodeExecutions.Any(m => m.RunId == n.RunId && m.Iteration == n.Iteration && m.Sequence < n.Sequence
                                                                 && (m.Kind == ReviewNodeKind.Gate || m.Kind == ReviewNodeKind.Wait)))
                .GroupBy(n => n.RunId)
                .Select(g => new { RunId = g.Key, At = g.Max(n => n.CompletedAt) })
                .ToListAsync(ct);

        // ApprovalRecord is also written by human gates. Only a successful code step that posted or confirmed
        // the bot's host approval counts. Older records distinguished the three outcomes only in their summary.
        var botApproved = ids.Length == 0 ? []
            : await db.ReviewNodeExecutions.AsNoTracking()
                .Where(n => ids.Contains(n.RunId) && n.Kind == ReviewNodeKind.Code && n.Status == ReviewNodeStatus.Succeeded
                            && n.CompletedAt != null && n.OutputJson != null && EF.Functions.JsonExists(n.OutputJson, "approvedSha")
                            && (EF.Functions.JsonContains(n.OutputJson, """{"botApproval":"posted"}""")
                                || EF.Functions.JsonContains(n.OutputJson, """{"botApproval":"existing"}""")
                                || !EF.Functions.JsonExists(n.OutputJson, "botApproval") && n.Summary != null
                                   && EF.Functions.JsonContains(n.OutputJson, """{"by":"antiphon[bot]"}""")
                                   && (n.Summary.StartsWith("Approved: already approved at ")
                                       || n.Summary.StartsWith("Approved ") && !n.Summary.Contains("(the code host takes no approvals)"))))
                .GroupBy(n => n.RunId)
                .Select(g => new { RunId = g.Key, At = g.Min(n => n.CompletedAt) })
                .ToListAsync(ct);

        // The verifier's outputs ({ kept, dropped, verified }, canonical camel-case JSON): the latest of each node and iteration counts.
        var verifies = ids.Length == 0 ? []
            : await db.ReviewNodeExecutions.AsNoTracking()
                .Where(n => ids.Contains(n.RunId) && n.Status == ReviewNodeStatus.Succeeded && n.OutputJson != null
                            && EF.Functions.JsonExists(n.OutputJson, "verified") && EF.Functions.JsonExists(n.OutputJson, "dropped"))
                .Select(n => new { n.RunId, n.NodeId, n.Iteration, n.Sequence, n.OutputJson })
                .ToListAsync(ct);
        var drops = verifies.GroupBy(n => (n.RunId, n.NodeId, n.Iteration)).Select(g => g.MaxBy(n => n.Sequence)!)
            .GroupBy(n => n.RunId).ToDictionary(g => g.Key, g => g.Sum(n => Dropped(n.OutputJson)));

        var gates = db.ReviewGates.AsNoTracking()
            .Join(db.ReviewRuns.AsNoTracking().Where(run => !run.DryRun && run.EvalId == null), g => g.RunId, run => run.Id, (g, run) => new { g, run });
        if (scope.RepositoryKeys is { } grants)
        {
            var keys = grants.ToArray();
            gates = gates.Where(x => x.run.Subject.Host == ReviewHost.GitHub && x.run.Subject.ProviderRepositoryKey != null
                                     && keys.Contains(x.run.Subject.ProviderRepositoryKey));
        }

        var gateRows = await gates
            .Where(x => ids.Contains(x.g.RunId) || x.g.OpenedAt < until && (x.g.DecidedAt == null || x.g.DecidedAt >= since))
            .Select(x => new ReviewStatsGateRow(x.g.Id, x.g.RunId, x.run.Subject.Repo, x.run.Subject.PrNumber, x.run.Subject.Title,
                x.run.Subject.AuthorLogin, x.run.Subject.OwnerTeams, x.g.Kind, x.g.TeamKey, x.g.AssigneeLogin, x.g.OpenedAt, x.g.DecidedAt,
                x.g.Decision, x.g.DecidedBy, x.run.Subject.Url, null))
            .ToListAsync(ct);

        var first = firstReview.ToDictionary(r => r.RunId, r => r.At);
        var bot = botApproved.ToDictionary(r => r.RunId, r => r.At);
        var layers = await LayerTeamsAsync(ids.Concat(gateRows.Select(g => g.RunId)), ct);
        return new ReviewStatsData(
            ids.Select(id => new ReviewStatsRunRow(id, first.GetValueOrDefault(id), bot.GetValueOrDefault(id), drops.GetValueOrDefault(id),
                layers.GetValueOrDefault(id))).ToList(),
            findings.Select(f => new ReviewStatsFindingRow(f.RunId, f.Severity, f.Status, f.CheckId,
                f.Flags.Contains(ExternalFlag, StringComparer.OrdinalIgnoreCase), f.ReactionsJson)).ToList(),
            gateRows.OrderBy(g => g.OpenedAt).ThenBy(g => g.GateId).Select(g => g with { LayerTeam = layers.GetValueOrDefault(g.RunId) }).ToList());
    }

    public async Task<ReviewStatsParticipants> ParticipantsAsync(DateTime since, DateTime until, CancellationToken ct)
    {
        var live = db.ReviewRuns.AsNoTracking().Where(run => !run.DryRun && run.EvalId == null);
        var runs = await live.Where(run => run.StartedAt >= since && run.StartedAt < until)
            .Select(run => new { run.Id, run.Subject.AuthorLogin, run.Subject.OwnerTeams })
            .ToListAsync(ct);
        var gates = await db.ReviewGates.AsNoTracking()
            .Where(g => g.Kind != ReviewGateKind.LearnProposal && g.OpenedAt < until && (g.DecidedAt == null || g.DecidedAt >= since))
            .Join(live, g => g.RunId, r => r.Id, (g, r) => new
            {
                g.RunId, g.TeamKey, g.DecidedBy, g.DecidedAt, g.Decision, r.Subject.OwnerTeams,
            }).ToListAsync(ct);
        var layers = await LayerTeamsAsync(runs.Select(r => r.Id).Concat(gates.Select(g => g.RunId)), ct);
        return new ReviewStatsParticipants(
            runs.Select(r => new ReviewStatsTeamRow(r.OwnerTeams, layers.GetValueOrDefault(r.Id)))
                .Concat(gates.Select(g => new ReviewStatsTeamRow(g.OwnerTeams, layers.GetValueOrDefault(g.RunId), g.TeamKey))).ToList(),
            runs.Select(r => r.AuthorLogin).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            gates.Where(g => g.Decision != null && g.DecidedAt < until).Select(g => g.DecidedBy).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    private sealed record LayerRow(Guid RunId, string? Team);

    // Project only the team from the intake stamps, once for all visible runs and gates. A bundle's selected
    // team precedes the stored policy layer. An unstamped repository can still have an explicit team.
    private async Task<Dictionary<Guid, string?>> LayerTeamsAsync(IEnumerable<Guid> runIds, CancellationToken ct)
    {
        var ids = runIds.Distinct().ToArray();
        if (ids.Length == 0)
            return [];
        return await db.Database.SqlQuery<LayerRow>($"""
            SELECT r."Id" AS "RunId",
                   COALESCE(r."ConfigBundles" ->> 'team',
                            jsonb_path_query_first(r."EffectivePolicy", '$.layers[*] ? (@.layer == "team" && @.applied == true)') ->> 'key',
                            repo.layer_team) AS "Team"
            FROM "ReviewRuns" r
            JOIN "ReviewSubjects" s ON s."Id" = r."SubjectId"
            LEFT JOIN review_repository repo ON repo.repository_id = s."ProviderRepositoryKey" AND repo.host = s."Host"
            WHERE r."Id" = ANY({ids})
            """).ToDictionaryAsync(r => r.RunId, r => r.Team, ct);
    }

    /// <summary>The number of entries in a verify output's <c>dropped</c> list (0 when it does not parse).</summary>
    private static int Dropped(string? json)
    {
        if (string.IsNullOrEmpty(json))
            return 0;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return 0;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "dropped", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.Array)
                    return property.Value.GetArrayLength();
            }

            return 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }
}
