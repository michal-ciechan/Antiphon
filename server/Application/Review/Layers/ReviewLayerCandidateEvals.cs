using System.Globalization;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Learn;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>
/// GitHub #165 follow-up: <c>POST /api/review-evals/layer-candidates</c>: a layer bundle at a ref (an eval variant kind: the org, a team or a
/// facet layer read from a branch or commit of its bundle repo, or another repo or folder) compared with the current pin on a suite.
/// <see cref="Suite"/> defaults to <c>Review:Layers:EvidenceSuite</c> (the golden set); <see cref="Variant"/> to a name made from the layer
/// and the ref; <see cref="ModelCache"/> to <c>use</c>, so case runs whose inputs the candidate leaves unchanged are served from the cache.
/// </summary>
public sealed record ReviewLayerCandidateEvalRequest(string? Layer, string? Name = null, string? Repo = null, string? Path = null, string? Ref = null,
    string? Sha = null, string? Suite = null, string? Variant = null, string? ModelCache = null, int? Repeats = null, string? Description = null)
{
    public ReviewBundleOverride Candidate() => new()
    {
        Layer = Blank(Layer), Name = Blank(Name), Repo = Blank(Repo), Path = Path?.Trim(), Ref = Blank(Ref), Sha = Blank(Sha),
    };

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// GitHub #165 follow-up: the started comparison: the stored variant that points the layer at the candidate, the suite, the baseline eval (the
/// current pin) and the candidate eval, and where to read the comparison (<see cref="Compare"/>, the N-way table) and the verdict
/// (<see cref="Result"/>).
/// </summary>
public sealed record ReviewLayerCandidateEvalStarted(string Variant, string Suite, ReviewBundleOverride Candidate, string BaselineEvalId,
    string CandidateEvalId, string Compare, string Result);

/// <summary>
/// GitHub #165 follow-up: a layer candidate against the current pin on one suite: <see cref="Pending"/> case runs not yet scored (no decision
/// while any is), the decision (<c>no-regression</c>, <c>regressed</c>) and its reasons (a guarded expectation, must-find or must-not-post,
/// that held at the current pin and fails with the candidate; a case not scored with the current pin or candidate), a row per side, a row per
/// case with the expectations that regressed or improved, and the table as Markdown (what the agent re-merge posts on its pull request).
/// </summary>
public sealed record ReviewLayerCandidateEvalResult(
    string Suite,
    string BaselineEvalId,
    string CandidateEvalId,
    int Pending,
    string? Decision,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<ReviewLearnEvalVariantRow> Variants,
    IReadOnlyList<ReviewLearnEvalCaseRow> Cases,
    string? Summary,
    string? Markdown)
{
    public bool Regressed => Decision == ReviewLayerCandidateEvals.Regressed;
}

/// <summary>
/// GitHub #165 follow-up: the parts of a layer candidate comparison that read no database and call no model: the variant's name, the decision
/// over the two scored evals (the current pin and the candidate), and the table.
/// </summary>
public static class ReviewLayerCandidateEvals
{
    public const string NoRegression = "no-regression";
    public const string Regressed = "regressed";

    /// <summary>The variant name a candidate gets when none is given: <c>layer-team-acme-payments-feature-x</c>, at most 64 characters.</summary>
    public static string VariantName(ReviewBundleOverride candidate)
    {
        var at = !string.IsNullOrWhiteSpace(candidate.Sha) ? ReviewBundle.Short(candidate.Sha.Trim())
            : !string.IsNullOrWhiteSpace(candidate.Ref) ? candidate.Ref.Trim()
            : !string.IsNullOrWhiteSpace(candidate.Repo) ? candidate.Repo.Trim()
            : candidate.Path ?? "candidate";
        var parts = new[] { "layer", candidate.Kind, candidate.Name, at }.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => ReviewLayerWatch.Slug(p!));
        var name = string.Join('-', parts).Trim('-', '.');
        while (name.Contains("--", StringComparison.Ordinal))
            name = name.Replace("--", "-", StringComparison.Ordinal);
        if (name.Length <= 64)
            return name;
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..8].ToLowerInvariant();
        return name[..55].TrimEnd('-', '.') + "-" + hash;
    }

    /// <summary>The candidate in one line: <c>team acme/payments at feature/x (abc123def456)</c>.</summary>
    public static string Describe(ReviewBundleOverride candidate)
    {
        var text = new StringBuilder(candidate.Kind);
        if (!string.IsNullOrWhiteSpace(candidate.Name))
            text.Append(' ').Append(candidate.Name.Trim());
        if (!string.IsNullOrWhiteSpace(candidate.Repo))
            text.Append(" in ").Append(candidate.Repo.Trim());
        if (!string.IsNullOrWhiteSpace(candidate.Path))
            text.Append(" folder ").Append(candidate.Path.Trim());
        if (!string.IsNullOrWhiteSpace(candidate.Ref))
            text.Append(" at ").Append(candidate.Ref.Trim());
        if (!string.IsNullOrWhiteSpace(candidate.Sha))
            text.Append(string.IsNullOrWhiteSpace(candidate.Ref) ? " at " : " (").Append(ReviewBundle.Short(candidate.Sha.Trim()))
                .Append(string.IsNullOrWhiteSpace(candidate.Ref) ? "" : ")");
        return text.ToString();
    }

    /// <summary>
    /// The decision over the baseline (the current pin) and the candidate eval of one suite: no decision while a case run is pending; else
    /// <see cref="Regressed"/> when a must-find or must-not-post expectation held at the current pin and fails with the candidate, or a case was
    /// not scored with the current pin or candidate, or either side has no cases. Otherwise <see cref="NoRegression"/>.
    /// </summary>
    public static ReviewLayerCandidateEvalResult Result(ReviewEvalScore baseline, ReviewEvalScore candidate, string candidateLabel, string title)
    {
        var rows = new List<ReviewLearnEvalCaseRow>();
        var reasons = new List<string>();
        if (baseline.Cases.Count == 0)
            reasons.Add("The current pin has no cases to score.");
        if (candidate.Cases.Count == 0)
            reasons.Add("The candidate has no cases to score.");

        foreach (var name in baseline.Cases.Select(c => c.Case).Union(candidate.Cases.Select(c => c.Case)).Distinct(StringComparer.Ordinal))
        {
            var before = baseline.Cases.FirstOrDefault(c => c.Case == name);
            var after = candidate.Cases.FirstOrDefault(c => c.Case == name);
            var was = before?.Checks.GroupBy(c => c.Expectation).ToDictionary(g => g.Key, g => g.First().Passed) ?? [];
            var regressions = (after?.Checks ?? []).Where(c => !c.Passed && was.GetValueOrDefault(c.Expectation, false)).Select(c => c.Expectation).Distinct().ToList();
            var improvements = (after?.Checks ?? []).Where(c => c.Passed && was.TryGetValue(c.Expectation, out var p) && !p).Select(c => c.Expectation).Distinct().ToList();
            var failing = (after?.Checks ?? []).Where(c => !c.Passed).Select(c => $"{c.Expectation} ({c.Detail})").ToList();
            rows.Add(new ReviewLearnEvalCaseRow(name, false, before?.State ?? "missing", before?.Passed == true, after?.State ?? "missing", after?.Passed == true,
                regressions, improvements, failing));
            if (after is not { State: "scored" })
                reasons.Add($"The case {name} was not scored with the candidate ({after?.State ?? "missing"}).");
            else
                reasons.AddRange(regressions.Where(r => ReviewLearnEvals.Guarded.Any(g => r.StartsWith(g, StringComparison.Ordinal)))
                    .Select(r => $"The case {name} regresses: {r} held at the current pin and fails with the candidate."));
            if (before is not { State: "scored" })
                reasons.Add($"The case {name} was not scored with the current pin ({before?.State ?? "missing"}).");
        }

        var variants = new[] { ReviewLearnEvals.Row("current pin", baseline), ReviewLearnEvals.Row($"candidate ({candidateLabel})", candidate) };
        var pending = baseline.Pending + candidate.Pending;
        if (pending > 0)
            return new ReviewLayerCandidateEvalResult(candidate.Suite, baseline.EvalId, candidate.EvalId, pending, null, [], variants, rows, null, null);
        var decision = reasons.Count == 0 ? NoRegression : Regressed;
        var (b, c) = (variants[0], variants[1]);
        var figures = $"cases passed {b.Passed}/{b.Cases} -> {c.Passed}/{c.Cases}, recall {Num(b.Recall)} -> {Num(c.Recall)}, must-not-post failures "
            + $"{b.MustNotPostFailures} -> {c.MustNotPostFailures}, noise {b.Noise} -> {c.Noise}, cost ${(b.CostUsd + c.CostUsd).ToString("0.####", CultureInfo.InvariantCulture)}";
        var summary = decision == NoRegression
            ? $"No regression on suite {candidate.Suite}: no must-find or must-not-post that held at the current pin fails with the candidate; {figures}."
            : $"Regressed on suite {candidate.Suite}: {reasons[0]}{(reasons.Count > 1 ? $" (+{reasons.Count - 1} more)" : "")} {figures}.";
        var result = new ReviewLayerCandidateEvalResult(candidate.Suite, baseline.EvalId, candidate.EvalId, 0, decision, reasons, variants, rows, summary, null);
        return result with { Markdown = Table(result, title, candidateLabel) };
    }

    /// <summary>The comparison as Markdown: the decision and why, a row per side, a row per case.</summary>
    public static string Table(ReviewLayerCandidateEvalResult result, string title, string candidateLabel)
    {
        var text = new StringBuilder().AppendLine($"### {title}").AppendLine();
        text.AppendLine(result.Regressed
            ? $"**The candidate regresses the suite `{result.Suite}` against the current pin:**"
            : $"**No regression on the suite `{result.Suite}`:** no must-find or must-not-post that held at the current pin fails with the candidate.");
        foreach (var reason in result.Reasons)
            text.AppendLine($"- {Cell(reason)}");
        text.AppendLine().AppendLine("| Side | Eval | Cases passed | Must-find recall | Must-not-post failures | Noise | Placement | Cost |")
            .AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var v in result.Variants)
            text.AppendLine($"| {Cell(v.Label)} | `{v.EvalId}` | {v.Passed}/{v.Cases} | {Num(v.Recall)} | {v.MustNotPostFailures}/{v.MustNotPostTotal} | {v.Noise} | "
                + $"{Num(v.PlacementAccuracy)} | ${v.CostUsd.ToString("0.####", CultureInfo.InvariantCulture)}"
                + (v.SavedUsd > 0 ? $" (cache saved ${v.SavedUsd.ToString("0.####", CultureInfo.InvariantCulture)})" : "") + " |");
        text.AppendLine().AppendLine("| Case | Current pin | Candidate | Changed |").AppendLine("|---|---|---|---|");
        foreach (var r in result.Cases)
        {
            var changed = r.Regressions.Select(e => $"regressed: {e}").Concat(r.Improvements.Select(e => $"improved: {e}")).ToList();
            text.AppendLine($"| `{r.Case}` | {State(r.BaselineState, r.BaselinePassed)} | {State(r.CandidateState, r.CandidatePassed)} | "
                + $"{(changed.Count == 0 ? "-" : string.Join("<br>", changed.Select(Cell)))} |");
        }

        text.AppendLine().AppendLine($"Candidate: {Cell(candidateLabel)}. Compare in full: `GET /api/review-evals/compare?evals={result.BaselineEvalId},{result.CandidateEvalId}`.");
        return text.ToString().ReplaceLineEndings("\n");
    }

    private static string State(string state, bool passed) => state == "scored" ? passed ? "passes" : "fails" : state;

    private static string Cell(string text) => text.Replace("|", "\\|", StringComparison.Ordinal).ReplaceLineEndings(" ");

    private static string Num(double? value) => value is { } v ? v.ToString("0.00", CultureInfo.InvariantCulture) : "-";
}

/// <summary>
/// GitHub #165 follow-up: the default <see cref="IReviewLayerEvidenceEvals"/>: the comparison runs in its own scope as
/// <see cref="ReviewLayerReMerge.Actor"/> (instance-wide, as scheduled runs do) through <see cref="ReviewEvalService"/>.
/// </summary>
public sealed class ReviewLayerEvidenceEvals(IServiceScopeFactory scopes) : IReviewLayerEvidenceEvals
{
    public async Task<ReviewLayerEvidenceStarted> StartAsync(ReviewLayerEvidenceRequest request, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var started = await Evals(scope.ServiceProvider).StartLayerCandidateAsync(new ReviewLayerCandidateEvalRequest(request.Layer, request.Name,
            Repo: request.Repo, Path: request.Path, Ref: request.Ref, Sha: request.Sha, Suite: request.Suite, Description: request.Description), ct);
        return new ReviewLayerEvidenceStarted(started.Variant, started.Suite, started.BaselineEvalId, started.CandidateEvalId);
    }

    public async Task<ReviewLayerEvidenceResult> ResultAsync(string baselineEvalId, string candidateEvalId, string title,
        ReviewLayerEvidenceRequest expected, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var result = await Evals(services).LayerCandidateAsync(candidateEvalId, baselineEvalId, title, ct);
        if (result.Pending == 0)
        {
            var runs = await services.GetRequiredService<IReviewStore>().ListRunsAsync(ReviewRunScope.Instance,
                new ReviewRunFilter { Eval = new ReviewRunEvalFilter(EvalId: candidateEvalId) }, ct);
            var candidateBundles = runs.SelectMany(run => ReviewConfigBundleStamp.Read(run.ConfigBundles)?.Bundles ?? [])
                .Where(bundle => bundle.Candidate == true && bundle.Kind == expected.Layer).ToList();
            if (result.Suite != expected.Suite || candidateBundles.Count == 0 || candidateBundles.Any(bundle =>
                    !string.Equals(bundle.Sha, expected.Sha, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(bundle.Repo, expected.Repo, StringComparison.OrdinalIgnoreCase) || bundle.Path != expected.Path
                    || (expected.Name is not null && !string.Equals(bundle.Name, expected.Name, StringComparison.OrdinalIgnoreCase))))
                return new ReviewLayerEvidenceResult(0, null, [], null, null);
        }
        return new ReviewLayerEvidenceResult(result.Pending, result.Decision, result.Reasons, result.Summary, result.Markdown);
    }

    private static ReviewEvalService Evals(IServiceProvider services)
    {
        var viewer = new ReviewViewer(ReviewLayerReMerge.Actor, null, []);
        var reviews = ActivatorUtilities.CreateInstance<ReviewService>(services, viewer);
        return ActivatorUtilities.CreateInstance<ReviewEvalService>(services, reviews, viewer);
    }
}
