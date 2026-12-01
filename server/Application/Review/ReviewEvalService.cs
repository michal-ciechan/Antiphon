using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

public sealed record ReviewEvalStartRequest(string Suite);

public sealed record ReviewEvalStartedCase(string Case, Guid RunId);

public sealed record ReviewEvalStarted(string EvalId, string Suite, IReadOnlyList<ReviewEvalStartedCase> Cases);

public sealed record ReviewEvalSuiteDto(string Suite, IReadOnlyList<string> Cases);

/// <summary>
/// GitHub #94: regression evals. Start replays every case of a suite as a dry run (#88), tagged by its first iteration's
/// trigger (<c>eval:&lt;id&gt;:&lt;suite&gt;/&lt;case&gt;</c>), so an eval needs no table of its own; scoring reads those runs
/// back against the suite's expectations, and diffs against a baseline eval. Instance-wide access only.
/// </summary>
public sealed class ReviewEvalService(
    AppDbContext db,
    ReviewService reviews,
    ReviewViewer viewer,
    ReviewReadScope reads,
    IOptions<ReviewSettings> settings)
{
    private string Root
    {
        get
        {
            var root = settings.Value.EvalSuitesPath;
            if (string.IsNullOrWhiteSpace(root))
                throw new NotFoundException("Review eval suites", "EvalSuitesPath", "Review:EvalSuitesPath is not set.");
            return root;
        }
    }

    private void RequireInstanceScope()
    {
        if (!reads.HasInstanceScope(viewer))
            throw new ForbiddenException("Review evals need instance-wide review access.", "review_instance_scope_required");
    }

    public IReadOnlyList<ReviewEvalSuiteDto> ListSuites()
    {
        RequireInstanceScope();
        return ReviewEvals.Suites(Root).Select(s => new ReviewEvalSuiteDto(s, LoadSuite(s).Select(c => c.Name).ToList())).ToList();
    }

    public async Task<ReviewEvalStarted> StartAsync(ReviewEvalStartRequest request, CancellationToken ct)
    {
        RequireInstanceScope();
        var suite = (request.Suite ?? "").Trim();
        var cases = LoadSuite(suite);
        if (cases.Count == 0)
            throw new ValidationException("suite", $"Suite '{suite}' has no cases.");

        var evalId = Guid.NewGuid().ToString("N")[..12];
        var started = new List<ReviewEvalStartedCase>();
        foreach (var c in cases)
        {
            var run = await reviews.CreateRunAsync(
                new CreateReviewRunRequest(c.Host, c.Repo, c.PrNumber, c.BaseSha, c.HeadSha, DryRun: true),
                ReviewEvals.Trigger(evalId, suite, c.Name), null, ct);
            started.Add(new(c.Name, run.Id));
        }

        return new(evalId, suite, started);
    }

    public async Task<ReviewEvalScore> ScoreAsync(string evalId, string? baselineEvalId, CancellationToken ct)
    {
        RequireInstanceScope();
        var score = await ScoreOneAsync(evalId, ct);
        if (string.IsNullOrWhiteSpace(baselineEvalId))
            return score;
        var baseline = await ScoreOneAsync(baselineEvalId.Trim(), ct);
        return score with { BaselineEvalId = baseline.EvalId, Diff = ReviewEvals.Diff(score, baseline) };
    }

    private async Task<ReviewEvalScore> ScoreOneAsync(string evalId, CancellationToken ct)
    {
        var prefix = ReviewEvals.TriggerPrefix + evalId + ":";
        var iterations = await db.ReviewIterations.AsNoTracking()
            .Where(i => i.Iteration == 1 && i.Trigger.StartsWith(prefix))
            .Select(i => new { i.RunId, i.Trigger })
            .ToListAsync(ct);
        if (iterations.Count == 0)
            throw new NotFoundException("Review eval", evalId, $"No runs belong to eval {evalId}.");

        var tagged = iterations.Select(i => (i.RunId, Tag: ReviewEvals.ParseTrigger(i.Trigger))).Where(i => i.Tag is not null).ToList();
        var suite = tagged[0].Tag!.Value.Suite;
        var runIds = tagged.Select(t => t.RunId).ToList();
        var runs = await db.ReviewRuns.AsNoTracking().Where(r => runIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        var findings = (await db.ReviewFindings.AsNoTracking().Where(f => runIds.Contains(f.RunId)).ToListAsync(ct)).ToLookup(f => f.RunId);
        var selects = (await db.ReviewNodeExecutions.AsNoTracking()
                .Where(n => runIds.Contains(n.RunId) && n.Kind == ReviewNodeKind.Decision && n.OutputJson != null && n.Status == ReviewNodeStatus.Succeeded)
                .ToListAsync(ct))
            .Where(n => n.NodeId == "select")
            .GroupBy(n => n.RunId)
            .ToDictionary(g => g.Key, g => ReviewWalk.Output<SelectOutput>(g.OrderByDescending(n => n.Iteration).First())?.Selected ?? []);

        var cases = LoadSuite(suite);
        var scores = new List<ReviewEvalCaseScore>();
        foreach (var c in cases)
        {
            var runId = tagged.FirstOrDefault(t => t.Tag!.Value.Case == c.Name).RunId;
            ReviewEvalRunState? state = null;
            if (runId != Guid.Empty && runs.TryGetValue(runId, out var run))
            {
                state = new ReviewEvalRunState(run.Id, run.Status, run.Categories, selects.GetValueOrDefault(run.Id) ?? [],
                    findings[run.Id].Select(f => new ReviewEvalFinding(f.Key, f.FilePath, f.LineStart ?? 0, f.Severity, f.Title, f.Body ?? "", f.Posted)).ToList(),
                    run.CostUsd);
            }

            scores.Add(ReviewEvals.Score(c, state));
        }

        return ReviewEvals.Summarise(evalId, suite, scores);
    }

    private IReadOnlyList<ReviewEvalCase> LoadSuite(string suite)
    {
        try
        {
            return ReviewEvals.Load(Root, suite);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new NotFoundException("Review eval suite", suite, ex.Message);
        }
        catch (ArgumentException ex)
        {
            throw new ValidationException("suite", ex.Message);
        }
    }
}
