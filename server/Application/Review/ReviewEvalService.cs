using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary><see cref="ModelCache"/> (GitHub #118): every case run's cache directive, <c>use</c> (default), <c>refresh</c> or <c>bypass</c>.</summary>
/// <param name="CredentialProfile">GitHub #157: the credential profile every case's run uses (<c>Review:Credentials:Profiles</c>);
/// null leaves each case to its repo or instance policy.</param>
/// <param name="PolicyOverrides">GitHub #160: a policy layer every case's run gets as its run overrides (an A/B policy profile);
/// checked against every case's repo before any run is created.</param>
public sealed record ReviewEvalStartRequest(string Suite, string? ModelCache = null, string? Template = null, string? TemplateText = null,
    string? CredentialProfile = null, System.Text.Json.Nodes.JsonObject? PolicyOverrides = null);

public sealed record ReviewEvalStartedCase(string Case, Guid RunId);

public sealed record ReviewEvalStarted(string EvalId, string Suite, IReadOnlyList<ReviewEvalStartedCase> Cases);

public sealed record ReviewEvalSuiteDto(string Suite, IReadOnlyList<string> Cases);

/// <summary>GitHub #94: a case to import from a past run.</summary>
public sealed record ReviewEvalImportRequest(Guid RunId, string Case, bool Overwrite = false);

public sealed record ReviewEvalImported(string Suite, string Case, int MustFind, int MustNotPost);

/// <summary>
/// GitHub #94: regression evals. Start replays every case of a suite as a dry run (#88), tagged by its first iteration's
/// trigger (<c>eval:&lt;id&gt;:&lt;suite&gt;/&lt;case&gt;</c>), so an eval needs no table of its own; scoring reads those runs
/// back against the suite's expectations, and diffs against a baseline eval. Instance-wide access only.
/// </summary>
public sealed class ReviewEvalService(
    AppDbContext db,
    ReviewService reviews,
    ReviewWorkflowService workflows,
    ReviewViewer viewer,
    ReviewReadScope reads,
    IReviewStore store,
    IOptions<ReviewSettings> settings,
    IReviewArtifactStore? artifacts = null,
    IOptions<ReviewArtifactSettings>? artifactSettings = null,
    IOptionsMonitor<ReviewCredentialSettings>? credentials = null,
    IOptions<ReviewPolicySettings>? policy = null)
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

        // GitHub #120: refuse a bad CLI profile before any case's run is created.
        foreach (var c in cases)
        {
            if (ReviewCliProfiles.Problem($"Case '{c.Name}' cliProfile", c.CliProfile) is { } problem)
                throw new ValidationException("cliProfile", problem);
            // GitHub #157: the suite's credential profile must be allowed for every case's repo before any run is created.
            if (!string.IsNullOrWhiteSpace(request.CredentialProfile)
                && (credentials?.CurrentValue ?? new ReviewCredentialSettings()).Problem(request.CredentialProfile, c.Repo) is { } credentialProblem)
                throw new ValidationException("credentialProfile", $"Case '{c.Name}': {credentialProblem}");
            // GitHub #160: the policy overrides must hold for every case's repo (schema, instance guards, gates) before any run is created.
            if (request.PolicyOverrides is { Count: > 0 } overrides)
                ReviewPolicyLayering.Resolve(policy?.Value ?? new ReviewPolicySettings(), c.Repo,
                    [new ReviewPolicyLayerInput(ReviewPolicyLayering.RunLayer, "overrides", overrides, Strict: true,
                        MayLowerGates: ReviewPolicyService.IsPolicyAdmin(reads, viewer), Detail: $"Case '{c.Name}' run overrides")]);
            // GitHub #159: a stored credential must be active, allowed for every case's repo and usable by whoever starts the eval.
            if (ReviewCredentialSettings.IsStored(request.CredentialProfile))
            {
                try
                {
                    await reviews.CheckStoredCredentialAsync(request.CredentialProfile, c.Repo, viewer.Login, chosenByRun: true, ct);
                }
                catch (ValidationException ex) when (ex.Errors.TryGetValue("credentialProfile", out var errors))
                {
                    throw new ValidationException("credentialProfile", $"Case '{c.Name}': {string.Join(" ", errors)}");
                }
            }
        }

        // GitHub #118: refuse an unknown cache directive before any case's run is created.
        string? modelCache;
        try
        {
            modelCache = ReviewModelCacheDirectives.Normalize(request.ModelCache);
        }
        catch (ArgumentException ex)
        {
            throw new ValidationException("modelCache", ex.Message);
        }

        ReviewTemplateSnapshot? candidate = null;
        if (request.Template is not null || request.TemplateText is not null)
        {
            if (request.Template is not ("categorise" or "select" or "packs" or "verify" or "publish")
                || string.IsNullOrWhiteSpace(request.TemplateText) || request.TemplateText.Length > ReviewStateTemplate.MaxTemplateChars)
                throw new ValidationException("template", "An eval candidate needs a known template and bounded template text.");
            candidate = new(new() { [request.Template] = new(request.TemplateText, "eval") }, new(), []);
        }

        var evalId = Guid.NewGuid().ToString("N")[..12];
        var started = new List<ReviewEvalStartedCase>();
        foreach (var c in cases)
        {
            var run = await reviews.CreateRunAsync(
                new CreateReviewRunRequest(c.Host, c.Repo, c.PrNumber, c.BaseSha, c.HeadSha, DryRun: true, WorkflowRevisionId: c.WorkflowRevisionId,
                    CliProfile: c.CliProfile, ModelCache: modelCache, CredentialProfile: request.CredentialProfile,
                    PolicyOverrides: request.PolicyOverrides?.DeepClone().AsObject()),
                ReviewEvals.Trigger(evalId, suite, c.Name), null, repositoryKey: null, ct, candidate);
            started.Add(new(c.Name, run.Id));
        }

        return new(evalId, suite, started);
    }

    /// <summary>
    /// GitHub #94 item 5: writes a case file from a past run's labelled outcomes (<see cref="ReviewEvals.FromRun"/>) into the
    /// suite folder, creating the folder. An existing case is replaced only with <paramref name="overwrite"/>.
    /// </summary>
    public async Task<ReviewEvalImported> ImportRunAsync(string suite, ReviewEvalImportRequest request, CancellationToken ct)
    {
        RequireInstanceScope();
        suite = (suite ?? "").Trim();
        var name = (request.Case ?? "").Trim();
        if (!ReviewEvals.IsSlug(suite) || !ReviewEvals.IsSlug(name) || suite.Length + 1 + name.Length > ReviewEvals.MaxSuiteCaseLength)
            throw new ValidationException("case", $"Suite and case need short slug names (suite/case at most {ReviewEvals.MaxSuiteCaseLength} characters).");
        var run = await db.ReviewRuns.AsNoTracking().Include(r => r.Subject).SingleOrDefaultAsync(r => r.Id == request.RunId, ct)
            ?? throw new NotFoundException("Review run", request.RunId);
        var findings = await db.ReviewFindings.AsNoTracking().Where(f => f.RunId == run.Id)
            .Select(f => new { f.FilePath, f.LineStart, f.Severity, f.Status, f.Flags })
            .ToListAsync(ct);
        var c = ReviewEvals.FromRun(run.Subject.Host, run.Subject.Repo, run.Subject.PrNumber, run.Subject.BaseSha, run.Subject.HeadSha,
            findings.Select(f => (f.FilePath, f.LineStart, f.Severity, f.Status, f.Flags.Contains(ReviewThreadSync.ExternalFlag))).ToList());
        if (c.Expect.MustFind.Count + c.Expect.MustNotPost.Count == 0)
            throw new ValidationException("runId", "The run has no fixed, accepted, dismissed or other-reviewer findings to learn from.");

        var folder = Path.Combine(Root, suite);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name + ".yaml");
        if (File.Exists(path) && !request.Overwrite)
            throw new ConflictException($"Case {suite}/{name} exists; pass overwrite to replace it.", "review_eval_case_exists");
        await File.WriteAllTextAsync(path, ReviewEvals.Write(c), ct);
        return new ReviewEvalImported(suite, name, c.Expect.MustFind.Count, c.Expect.MustNotPost.Count);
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

    public async Task<ReviewEvalArtifactBundle> ExportArtifactsAsync(string evalId, CancellationToken ct)
    {
        RequireInstanceScope();
        if (artifacts is not { Enabled: true })
            throw new NotFoundException("Review eval artifacts", evalId);

        var prefix = ReviewEvals.TriggerPrefix + evalId + ":";
        var iterations = await db.ReviewIterations.AsNoTracking()
            .Where(i => i.Iteration == 1 && i.Trigger.StartsWith(prefix)).ToListAsync(ct);
        var cases = iterations.Select(i => (i.RunId, Tag: ReviewEvals.ParseTrigger(i.Trigger)))
            .Where(i => i.Tag is not null && i.Tag.Value.EvalId == evalId).ToList();
        if (cases.Count == 0)
            throw new NotFoundException("Review eval", evalId);

        var suite = cases[0].Tag!.Value.Suite;
        var exclude = artifactSettings?.Value.ExcludePullRequestText == true;
        var entries = new List<ReviewEvalArtifactCase>();
        var ids = cases.Select(i => i.RunId).ToList();
        var runs = await db.ReviewRuns.AsNoTracking().Include(r => r.Subject).Include(r => r.Nodes)
            .AsSplitQuery().Where(r => ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        foreach (var entry in cases.OrderBy(i => i.Tag!.Value.Case, StringComparer.Ordinal))
        {
            if (runs.GetValueOrDefault(entry.RunId) is { } run && ReviewEvalArtifactReplay.Location(run) is { } location
                && await ReviewEvalArtifactReplay.LoadAsync(artifacts, location, exclude, ct) is { } state)
                entries.Add(new(entry.Tag!.Value.Case, state));
        }
        if (entries.Count == 0)
            throw new NotFoundException("Review eval artifacts", evalId);
        return new(1, evalId, suite, entries);
    }

    public ReviewEvalScore Replay(ReviewEvalArtifactBundle bundle)
    {
        RequireInstanceScope();
        return ReviewEvalArtifactReplay.Grade(bundle, LoadSuite(bundle.Suite));
    }

    public ReviewEvalPackComparison ComparePacks(ReviewEvalPackComparisonRequest request)
    {
        RequireInstanceScope();
        if (request.Shared is null || request.UnitsPerCheck is null || request.Shared.Suite != request.UnitsPerCheck.Suite)
            throw new ValidationException("artifacts", "Supply shared and unitsPerCheck bundles for the same suite.");
        return ReviewEvalPackComparison.Build(request.Shared, request.UnitsPerCheck, LoadSuite(request.Shared.Suite));
    }

    /// <summary>
    /// GitHub #130: each case's run against the baseline eval's run for the same case, aligned by (iteration, node id,
    /// item key) through <see cref="ReviewTraceDiffMapper"/>. Instance-wide access is checked before anything is read, and
    /// each run is then loaded through the viewer's read scope, as the trace export (#112) loads it.
    /// </summary>
    public async Task<ReviewEvalTraceDiff> TraceDiffAsync(string evalId, string? baselineEvalId, CancellationToken ct)
    {
        RequireInstanceScope();
        if (string.IsNullOrWhiteSpace(baselineEvalId))
            throw new ValidationException("baseline", "baseline (the eval id to compare with) is required.");
        evalId = (evalId ?? "").Trim();
        baselineEvalId = baselineEvalId.Trim();

        var (suite, tagged) = await EvalRunsAsync(evalId, ct);
        var (_, baselineTagged) = await EvalRunsAsync(baselineEvalId, ct);
        var runs = CaseRuns(tagged);
        var baselineRuns = CaseRuns(baselineTagged);

        var scope = reads.ScopeFor(viewer);
        var cases = new List<ReviewEvalTraceDiffCase>();
        foreach (var name in runs.Keys.Union(baselineRuns.Keys).Order(StringComparer.Ordinal))
        {
            Guid? runId = runs.TryGetValue(name, out var r) ? r : null;
            Guid? baselineRunId = baselineRuns.TryGetValue(name, out var b) ? b : null;
            var run = runId is { } id ? await store.FindRunAsync(scope, id, ReviewRunGraph.Detail, tracked: false, ct) : null;
            var baseline = baselineRunId is { } bid ? await store.FindRunAsync(scope, bid, ReviewRunGraph.Detail, tracked: false, ct) : null;
            cases.Add(run is null
                ? new ReviewEvalTraceDiffCase(name, runId, baselineRunId, ReviewTraceDiffMapper.RunMissing, null)
                : baseline is null
                    ? new ReviewEvalTraceDiffCase(name, runId, baselineRunId, ReviewTraceDiffMapper.BaselineMissing, null)
                    : new ReviewEvalTraceDiffCase(name, runId, baselineRunId, ReviewTraceDiffMapper.Compared, ReviewTraceDiffMapper.Diff(run, baseline)));
        }

        // GitHub #136: each side's cache misses by reason, read from what each miss kept when its step ran.
        return new ReviewEvalTraceDiff(evalId, baselineEvalId, suite, cases)
        {
            CacheMisses = await Cache.ReviewModelCacheExplainer.MissesAsync(db, tagged.Select(t => t.RunId).ToList(), ct),
            BaselineCacheMisses = await Cache.ReviewModelCacheExplainer.MissesAsync(db, baselineTagged.Select(t => t.RunId).ToList(), ct),
        };
    }

    private static Dictionary<string, Guid> CaseRuns(IReadOnlyList<(Guid RunId, string Case)> tagged)
    {
        var map = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var (runId, name) in tagged)
            map.TryAdd(name, runId);
        return map;
    }

    /// <summary>The eval's suite and its case runs, read from the runs' first-iteration triggers; 404 when no run belongs to it.</summary>
    private async Task<(string Suite, IReadOnlyList<(Guid RunId, string Case)> Runs)> EvalRunsAsync(string evalId, CancellationToken ct)
    {
        var prefix = ReviewEvals.TriggerPrefix + evalId + ":";
        var iterations = await db.ReviewIterations.AsNoTracking()
            .Where(i => i.Iteration == 1 && i.Trigger.StartsWith(prefix))
            .Select(i => new { i.RunId, i.Trigger })
            .ToListAsync(ct);
        if (iterations.Count == 0)
            throw new NotFoundException("Review eval", evalId, $"No runs belong to eval {evalId}.");

        var tagged = iterations.Select(i => (i.RunId, Tag: ReviewEvals.ParseTrigger(i.Trigger))).Where(i => i.Tag is not null).ToList();
        return (tagged[0].Tag!.Value.Suite, tagged.Select(t => (t.RunId, t.Tag!.Value.Case)).ToList());
    }

    internal async Task<bool> ApprovesTemplateAsync(string evalId, string name, string hash, CancellationToken ct)
    {
        var score = await ScoreOneAsync(evalId, ct);
        if (score.Cases.Count == 0 || score.Cases.Any(item => !item.Passed || item.RunId is null))
            return false;
        var runIds = score.Cases.Select(item => item.RunId!.Value).ToArray();
        var runs = await db.ReviewRuns.AsNoTracking().Where(run => run.DryRun && runIds.Contains(run.Id))
            .Select(run => new { run.Id, run.TemplateSnapshotJson }).ToListAsync(ct);
        if (runs.Count != runIds.Length || runs.Any(run => run.TemplateSnapshotJson is not { } json
            || System.Text.Json.JsonSerializer.Deserialize<ReviewTemplateSnapshot>(json, ReviewWalk.Json)
                ?.Templates.GetValueOrDefault(name) is not { Source: "eval", Text: { } text }
            || ReviewStateTemplate.Hash(text) != hash))
            return false;

        var marker = $"Review {name} template (eval, SHA-256 {hash}),";
        var nodes = await db.ReviewNodeExecutions.AsNoTracking()
            .Where(node => runIds.Contains(node.RunId) && node.Status == ReviewNodeStatus.Succeeded && node.Warnings != null)
            .Select(node => new { node.RunId, node.Warnings }).ToListAsync(ct);
        return nodes.Any(node => node.Warnings!.Any(warning => warning.StartsWith(marker, StringComparison.Ordinal)));
    }

    private async Task<ReviewEvalScore> ScoreOneAsync(string evalId, CancellationToken ct)
    {
        var (suite, tagged) = await EvalRunsAsync(evalId, ct);
        var runIds = tagged.Select(t => t.RunId).ToList();
        var runs = await db.ReviewRuns.AsNoTracking().Where(r => runIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        var findings = (await db.ReviewFindings.AsNoTracking().Where(f => runIds.Contains(f.RunId)).ToListAsync(ct)).ToLookup(f => f.RunId);
        var decisions = await db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => runIds.Contains(n.RunId) && n.Kind == ReviewNodeKind.Decision && n.OutputJson != null && n.Status == ReviewNodeStatus.Succeeded)
            .ToListAsync(ct);
        var selects = decisions
            .Where(n => n.NodeId == "select")
            .GroupBy(n => n.RunId)
            .ToDictionary(g => g.Key, g => ReviewWalk.Output<SelectOutput>(g.OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence).First())?.Selected ?? []);

        // GitHub #156: the sampled answers whose samples disagreed, from every decision execution's answer traces.
        var flips = decisions
            .GroupBy(n => n.RunId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.OrderBy(n => n.Iteration).ThenBy(n => n.Sequence)
                .SelectMany(n => ReviewCategoriseSampling.Flips(n.NodeId, NodeDecisionFields.Read(n)?.Answers)).ToList());

        // GitHub #118: what each run's cache hits saved (the spent cost is the run's own CostUsd).
        var saved = await db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => runIds.Contains(n.RunId) && n.CacheSavedUsd != 0)
            .GroupBy(n => n.RunId)
            .Select(g => new { RunId = g.Key, Saved = g.Sum(n => n.CacheSavedUsd) })
            .ToDictionaryAsync(g => g.RunId, g => g.Saved, ct);

        // GitHub #153: each run's reviewer groups as its latest fan-out recorded them.
        var fanOuts = (await db.ReviewNodeExecutions.AsNoTracking()
                .Where(n => runIds.Contains(n.RunId) && n.Kind == ReviewNodeKind.FanOut && n.ItemKey == null && n.OutputJson != null)
                .ToListAsync(ct))
            .GroupBy(n => n.RunId)
            .ToDictionary(g => g.Key, g => ReviewWalk.Output<FanOutOutput>(g.OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence).First())?.Groups);

        // GitHub #164: each run's reviewer calls stopped at a per-call cap.
        var capped = (await db.ReviewNodeExecutions.AsNoTracking()
                .Where(n => runIds.Contains(n.RunId) && n.Outcome == Domain.Entities.ReviewNodeExecution.CappedOutcome)
                .ToListAsync(ct))
            .GroupBy(n => n.RunId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.OrderBy(n => n.Iteration).ThenBy(n => n.Sequence)
                .Select(n => $"{n.ItemKey ?? n.NodeId}: {ReviewService.CapOf(n)?.Describe() ?? "capped"}").ToList());

        var cases = LoadSuite(suite);
        var scores = new List<ReviewEvalCaseScore>();
        foreach (var c in cases)
        {
            var runId = tagged.FirstOrDefault(t => t.Case == c.Name).RunId;
            ReviewEvalRunState? state = null;
            if (runId != Guid.Empty && runs.TryGetValue(runId, out var run))
            {
                state = ReviewEvalArtifactReplay.Project(run, findings[run.Id], selects.GetValueOrDefault(run.Id) ?? [],
                    [], saved.GetValueOrDefault(run.Id));
                var workflow = await workflows.LoadPinnedAsync(db, run.WorkflowRevisionId, ct);
                var packIds = workflow.Nodes.Where(n => n.Run == ReviewWorkflowSteps.BuildPacks).Select(n => n.Id).ToList();
                var verifyIds = workflow.Nodes.Where(n => c.Expect.Verify.Count > 0 && n.Run == "VerifyFindings").Select(n => n.Id).ToList();
                var evidenceIds = packIds.Concat(verifyIds).Distinct().ToList();
                var rows = await db.ReviewNodeExecutions.AsNoTracking()
                    .Where(n => n.RunId == runId && evidenceIds.Contains(n.NodeId) && n.ItemKey == null
                        && n.Status == ReviewNodeStatus.Succeeded && n.OutputJson != null)
                    .ToListAsync(ct);
                state = state with
                {
                    VerifyDecisions = ReviewEvalArtifactReplay.Decisions(rows.Where(n => verifyIds.Contains(n.NodeId))),
                    PackMode = ReviewEvalArtifactReplay.PackMode(rows.Where(n => packIds.Contains(n.NodeId)))?.ToString(),
                    ScoreFlips = flips.GetValueOrDefault(runId) ?? [],
                };
            }

            scores.Add(ReviewEvals.Score(c, state) with
            {
                Groups = runId != Guid.Empty ? fanOuts.GetValueOrDefault(runId) : null,
                Capped = runId != Guid.Empty ? capped.GetValueOrDefault(runId) : null,
            });
        }

        // GitHub #136: the eval's cache misses by reason (what each miss kept when its step ran).
        var grouped = scores.Where(s => s.Groups is not null).ToList();
        return ReviewEvals.Summarise(evalId, suite, scores) with
        {
            CacheMisses = await Cache.ReviewModelCacheExplainer.MissesAsync(db, runIds, ct),
            ReviewersPerCase = grouped.Count == 0 ? null : grouped.Average(s => s.Groups!.Count),
        };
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
            // CARD-2214: a refused case field (for example a misspelt minSeverity) is named as the field.
            throw ex.ParamName is { Length: > 0 } field and not "suite"
                ? new ValidationException(field, ex.Message.Replace($" (Parameter '{field}')", "", StringComparison.Ordinal))
                : new ValidationException("suite", ex.Message);
        }
    }
}
