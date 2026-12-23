using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>A bounded interpolation language with no expressions, loops, includes or object access.</summary>
internal static class ReviewStateTemplate
{
    internal const int MaxTemplateChars = 16_384;
    private const int MaxOutputChars = 256_000;
    private const int MaxSections = 32;

    internal static async Task<string> BuildAsync(ReviewWalk walk, string name, DeltaScope scope,
        Func<CancellationToken, Task<string>> defaultState, CancellationToken ct, List<NodeUsage>? usages = null)
    {
        return await TryBuildAsync(walk, name, ct, scope, usages: usages) ?? await defaultState(ct);
    }

    internal static async Task<(string? Text, string Source)> LoadAsync(ReviewWalk walk, string name, CancellationToken ct)
    {
        var snapshot = await SnapshotAsync(walk, ct);
        if (snapshot is not null)
        {
            var pinned = snapshot.Templates.GetValueOrDefault(name);
            return (pinned?.Text, pinned?.Source ?? "default");
        }
        var template = await ReadTemplateAsync(walk, name, ct);
        return (template.Text, template.Source);
    }

    private static async Task<ReviewTemplateSource> ReadTemplateAsync(ReviewWalk walk, string name, CancellationToken ct)
    {
        // A PR cannot edit its own prompt.
        var repo = await walk.ReadPinnedReviewFileAsync($".antiphon/review/prompts/{name}.tpl", ct);
        var settings = walk.Services.GetService<IOptions<ReviewDecisionSettings>>()?.Value;
        var instance = settings?.StateTemplates.GetValueOrDefault(name);
        if (await LayeredTemplateAsync(walk, name, instance, repo, ct) is { } layered)
            return layered;
        if (repo is not null)
            return new(repo, "repo");

        return new(instance, "instance");
    }

    /// <summary>
    /// GitHub #176: the template through the run's layer bundles: the instance's, then each org, team and facet bundle's own copy
    /// (<c>prompts/&lt;name&gt;.tpl</c>, replacing it whole) and anchored patches (<c>template:&lt;name&gt;</c>), then the repo's copy
    /// and the repo bundle's patches, in layer order. The resolved template is recorded on the run's stamp; a conflict keeps the
    /// template resolved before it and is a warning. Null when no bundle holds a copy or a patch of it: today's resolution.
    /// </summary>
    private static async Task<ReviewTemplateSource?> LayeredTemplateAsync(ReviewWalk walk, string name, string? instance, string? repo,
        CancellationToken ct)
    {
        var bundles = await walk.BundlesAsync(ct);
        if (bundles.Count == 0)
            return null;
        var target = Layers.ReviewPromptTargets.Template(name);
        var set = Layers.ReviewPromptPatchSet.From(bundles, walk.Services.GetService<IOptions<ReviewSettings>>()?.Value.Layers);
        var copies = bundles.Where(b => b.Kind != Layers.ReviewLayerKinds.Repo && b.TemplateFile(name) is not null).ToList();
        if (copies.Count == 0 && !set.For(target).Any())
            return null;

        var resolution = new Layers.ReviewPromptResolution(target, set);
        var source = "instance";
        if (instance is not null)
            resolution.Add("instance", Layers.ReviewPromptAnchors.Parse(instance, "instance"));
        foreach (var bundle in bundles.Where(b => Layers.ReviewLayerKinds.AboveRepo(b.Kind)))
        {
            if (bundle.TemplateFile(name) is { } copy)
            {
                resolution.Replace(bundle.Label, Layers.ReviewPromptAnchors.Parse(copy, bundle.Label));
                source = bundle.Label;
            }

            resolution.ApplyLayer(bundle.Label);
        }

        if (repo is not null)
        {
            resolution.Replace("repo", Layers.ReviewPromptAnchors.Parse(repo, "repo"));
            source = "repo";
        }

        resolution.ApplyLayer(bundles.FirstOrDefault(b => b.Kind == Layers.ReviewLayerKinds.Repo)?.Label);
        foreach (var bundle in bundles.Where(b => b.Kind == Layers.ReviewLayerKinds.Path))
        {
            if (bundle.TemplateFile(name) is { } copy)
            {
                resolution.Replace(bundle.Label, Layers.ReviewPromptAnchors.Parse(copy, bundle.Label));
                source = bundle.Label;
            }

            resolution.ApplyLayer(bundle.Label);
        }

        resolution.ApplyRemaining();
        walk.RecordPrompt(resolution.Entry());
        foreach (var conflict in resolution.Entry().Conflicts())
            walk.Warnings.Add($"Review {name} template patch conflict (the template resolved before it is used): {conflict}");
        var patchedBy = resolution.Records.Where(r => r.Outcome == Layers.ReviewPromptPatchRecord.Applied).Select(r => r.Layer).Distinct().ToList();
        return new(resolution.Documents.Count == 0 ? null : resolution.Documents[^1].Doc.RenderMarked(),
            patchedBy.Count == 0 ? source : $"{source}, patched by {string.Join(", ", patchedBy)}");
    }

    private static async Task<ReviewTemplateSnapshot?> SnapshotAsync(ReviewWalk walk, CancellationToken ct)
    {
        if (walk.TemplateSnapshot is { } cached)
            return cached;
        var json = walk.Run.TemplateSnapshotJson;
        var initial = json is null ? null : JsonSerializer.Deserialize<ReviewTemplateSnapshot>(json, ReviewWalk.Json);
        if (walk.PinTemplates && (initial is null || initial.Templates.Count < 5))
        {
            var settings = walk.Services.GetService<IOptions<ReviewDecisionSettings>>()?.Value;
            var templates = initial?.Templates ?? new Dictionary<string, ReviewTemplateSource>(StringComparer.Ordinal);
            foreach (var name in new[] { "categorise", "select", "packs", "verify", "publish" })
            {
                if (templates.ContainsKey(name))
                    continue;
                var source = await ReadTemplateAsync(walk, name, ct);
                if (!walk.Run.DryRun && source.Text is { } text
                    && settings?.StateTemplateActivationEvals.GetValueOrDefault(name) is { Length: > 0 } evalId
                    && !await walk.Services.GetRequiredService<ReviewEvalService>().ApprovesTemplateAsync(evalId, name, Hash(text), ct))
                    throw new FormatException($"Review template '{name}' needs a passing candidate eval before activation.");
                // A fixed sentinel preserves the existing oversized-template failure without storing unbounded text.
                if (source.Text is { Length: > MaxTemplateChars })
                    source = source with { Text = new string(' ', MaxTemplateChars + 1) };
                templates.Add(name, source);
            }

            var original = json;
            var candidate = ReviewWalk.ToJson(new ReviewTemplateSnapshot(templates,
                settings?.StateTemplateTokenBudgets ?? new(), settings?.StateTemplateTruncationPriority ?? []));
            var updated = await walk.Store.PinTemplateSnapshotAsync(walk.Key, original, candidate, ct);
            json = updated > 0 ? candidate : await walk.Store.TemplateSnapshotAsync(walk.Key, ct);
        }
        return walk.TemplateSnapshot = json is null ? null : JsonSerializer.Deserialize<ReviewTemplateSnapshot>(json, ReviewWalk.Json);
    }

    internal static async Task<string?> TryBuildAsync(ReviewWalk walk, string name, CancellationToken ct, DeltaScope? scope = null,
        List<ReviewFindingContext>? findingContexts = null, string? preview = null,
        Action<IReadOnlyDictionary<string, int>, IReadOnlyList<string>>? inspect = null, List<NodeUsage>? usages = null,
        CancellationToken renderDeadline = default)
    {
        // A cancelable renderDeadline replaces the budget and the retries. Production callers leave it default.
        if (renderDeadline.CanBeCanceled)
            return await TryBuildOnceAsync(walk, name, ct, scope, findingContexts, preview, inspect, usages, renderDeadline, null);
        // GitHub #355: a render past its deadline is retried with a longer one before the step fails (a slow host read is transient).
        var settings = walk.Services.GetService<IOptions<ReviewDecisionSettings>>()?.Value;
        var contexts = findingContexts?.Count ?? 0;
        return await RetryRenderAsync(RenderDeadlines(settings?.StateTemplateRenderDeadlineSeconds ?? 10, settings?.StateTemplateRenderAttempts ?? 2),
            budget =>
            {
                if (findingContexts is not null && findingContexts.Count > contexts)
                    findingContexts.RemoveRange(contexts, findingContexts.Count - contexts);
                return TryBuildOnceAsync(walk, name, ct, scope, findingContexts, preview, inspect, usages, default, budget);
            });
    }

    /// <summary>GitHub #355: each attempt's deadline: the first, then doubled per retry.</summary>
    internal static IReadOnlyList<TimeSpan> RenderDeadlines(double firstSeconds, int attempts) =>
        Enumerable.Range(0, Math.Max(1, attempts)).Select(i => TimeSpan.FromSeconds(Math.Max(0.1, firstSeconds) * Math.Pow(2, i))).ToArray();

    /// <summary>GitHub #355: runs <paramref name="attempt"/> with each deadline in turn until one finishes; the last timeout is thrown.</summary>
    internal static async Task<T> RetryRenderAsync<T>(IReadOnlyList<TimeSpan> deadlines, Func<TimeSpan, Task<T>> attempt)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                return await attempt(deadlines[i]);
            }
            catch (TimeoutException) when (i < deadlines.Count - 1)
            {
            }
        }
    }

    private static async Task<string?> TryBuildOnceAsync(ReviewWalk walk, string name, CancellationToken ct, DeltaScope? scope,
        List<ReviewFindingContext>? findingContexts, string? preview,
        Action<IReadOnlyDictionary<string, int>, IReadOnlyList<string>>? inspect, List<NodeUsage>? usages,
        CancellationToken renderDeadline, TimeSpan? budget)
    {
        using var timeout = renderDeadline.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, renderDeadline)
            : CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (!renderDeadline.CanBeCanceled)
            timeout.CancelAfter(budget ?? TimeSpan.FromSeconds(10));
        var renderToken = timeout.Token;
        try
        {
            var (template, source) = preview is null ? await LoadAsync(walk, name, renderToken) : (preview, "preview");
            if (template is null)
                return null;

            var run = walk.Run;
            var subject = run.Subject;
            var settings = walk.Services.GetService<IOptions<ReviewDecisionSettings>>()?.Value;
            var budgets = walk.TemplateSnapshot?.TokenBudgets ?? settings?.StateTemplateTokenBudgets;
            var truncated = new HashSet<string>(StringComparer.Ordinal);
            string Data(string input, string? value, int defaultTokens)
            {
                var quoted = UntrustedWithinBudget(value, Math.Clamp(budgets?.GetValueOrDefault(input, defaultTokens)
                    ?? defaultTokens, 32, defaultTokens));
                if (quoted.EndsWith(" [truncated]\"", StringComparison.Ordinal))
                    truncated.Add(input);
                return quoted;
            }

            var sections = new Dictionary<string, Func<CancellationToken, Task<string>>>(StringComparer.Ordinal)
            {
                ["pr.title"] = _ => Task.FromResult(Data("pr.title", subject.Title, 250)),
                ["pr.description"] = async token => Data("pr.description", await walk.PullRequestDescriptionAsync(token), 1_000),
                ["repo.languages()"] = token => ProviderAsync("repo.languages()", CodeHostTemplateEvidence.Languages, token),
                ["repo.default_branch()"] = token => ProviderAsync("repo.default_branch()", CodeHostTemplateEvidence.DefaultBranch, token),
                ["pr.linked_issues()"] = token => ProviderAsync("pr.linked_issues()", CodeHostTemplateEvidence.LinkedIssues, token),
                ["pr.checks()"] = token => ProviderAsync("pr.checks()", CodeHostTemplateEvidence.Checks, token),
                ["pr.reviews()"] = token => ProviderAsync("pr.reviews()", CodeHostTemplateEvidence.Reviews, token),
                ["pr.files_viewed"] = token => ProviderAsync("pr.files_viewed", CodeHostTemplateEvidence.FilesViewed, token),
                ["pr.labels"] = async token => Data("pr.labels", (await walk.PullRequestAsync(token))?.Labels is { } labels
                    ? string.Join(", ", labels.Take(100)) : null, 500),
                ["run.previous()"] = async token => Data("run.previous()", await ReviewTemplateHistory.PreviousAsync(walk, token), 2_000),
                ["policy.select_threshold"] = _ => PolicyValue("policy.select_threshold", p => p.SelectThreshold),
                ["policy.verify_drop_below"] = _ => PolicyValue("policy.verify_drop_below", p => p.VerifyDropBelow),
                ["policy.human_required_categories"] = _ => PolicyValue("policy.human_required_categories", p => p.EffectiveHumanRequiredCategories),
                ["policy.human_gate_after_bot_only_rounds"] = _ => PolicyValue("policy.human_gate_after_bot_only_rounds", p => p.HumanGateAfterBotOnlyRounds),
                ["bump.detected()"] = async token => Data("bump.detected()", string.Join("\n", (await walk.TemplateBumpsAsync(token))
                    .Take(100).Select(b => $"{b.File} {b.Key}: {b.From} -> {b.To}")), 2_000),
                ["bump.source_range()"] = async token => Data("bump.source_range()", string.Join("\n", (await walk.TemplateBumpRangesAsync(token))
                    .Take(100).Select(r => r.Note)), 2_000),
                ["pr.author"] = _ => Task.FromResult(Data("pr.author", subject.AuthorLogin, 250)),
                ["pr.base"] = _ => Task.FromResult(Data("pr.base", subject.BaseRef, 250)),
                ["pr.head"] = _ => Task.FromResult(Data("pr.head", subject.HeadRef, 250)),
                ["pr.draft"] = async token => (await walk.PullRequestAsync(token))?.IsDraft switch
                {
                    true => "true",
                    false => "false",
                    null => "(unavailable)",
                },
                ["pr.commits()"] = async token => Data("pr.commits()", (await walk.TemplateCommitsAsync(token)) is { } commits
                    ? string.Join("\n", commits.Take(100).Select(c => $"{c.Sha} {c.Message}")) : null, 2_000),
                ["pr.size"] = async token => Data("pr.size", DiffStat(await walk.WholeFilesAsync(token)), 250),
                ["pr.threads.resolved()"] = token => ThreadsAsync("pr.threads.resolved()", true, token),
                ["pr.threads.unresolved()"] = token => ThreadsAsync("pr.threads.unresolved()", false, token),
                ["run.round"] = _ => Task.FromResult(run.Round.ToString(CultureInfo.InvariantCulture)),
                ["run.iteration"] = _ => Task.FromResult(walk.Iteration.Iteration.ToString(CultureInfo.InvariantCulture)),
                ["run.steer"] = _ => Task.FromResult(Data("run.steer", run.SteerPrompt, 1_000)),
                ["run.categories"] = _ => Task.FromResult(Data("run.categories", string.Join(", ", run.Categories), 250)),
                ["run.findings.open()"] = _ => FindingsAsync("run.findings.open()", ReviewFindingStatus.Open),
                ["run.findings.fixed()"] = _ => FindingsAsync("run.findings.fixed()", ReviewFindingStatus.Fixed),
                ["run.findings.disputed()"] = _ => FindingsAsync("run.findings.disputed()", ReviewFindingStatus.Disputed),
                ["run.findings.dropped()"] = _ =>
                {
                    var collate = ReviewWalk.Output<CollateOutput>(walk.LatestOf(ReviewWorkflowSteps.CollateFindings));
                    var verify = ReviewWalk.Output<VerifyOutput>(walk.LatestOf("VerifyFindings"));
                    var dropped = (collate?.Dropped ?? []).Concat(verify?.Dropped ?? []).Take(100);
                    return Task.FromResult(Data("run.findings.dropped()", collate is null && verify is null ? null
                        : string.Join("\n", dropped.Select(f => $"{f.File}:{f.Line} {f.Title ?? f.Check}: {f.Reason}")), 2_000));
                },
                ["owners()"] = _ => Task.FromResult(Data("owners()", string.Join("\n",
                    subject.OwnerUsers.Concat(subject.OwnerTeams)), 1_000)),
                ["blast_radius.reach"] = _ => ScoreAsync(run.BlastReach),
                ["blast_radius.external_contract"] = _ => ScoreAsync(run.BlastExternalContract),
                ["blast_radius.data"] = _ => ScoreAsync(run.BlastData),
                ["blast_radius.rollback_at_release"] = _ => ScoreAsync(run.BlastRollbackAtRelease),
                ["blast_radius.reversal_after_months"] = _ => ScoreAsync(run.BlastReversalAfterMonths),
                ["blast_radius.exposure"] = _ => ScoreAsync(run.BlastExposure),
                ["checks.selected()"] = _ => ChecksAsync("checks.selected()", selectedOnly: true),
                ["checks.candidates()"] = _ => ChecksAsync("checks.candidates()", selectedOnly: false),
                ["files.changed()"] = async token => Data("files.changed()",
                    string.Join("\n", (await ScopeAsync(token)).Files.Take(100).Select(ChangedFileLine)), 2_000),
                ["diff.summary()"] = async token => Data("diff.summary()",
                    string.Join("\n", (await ScopeAsync(token)).Files.Take(100).Select(f => $"{f.Path}: +{f.Additions} -{f.Deletions}")), 2_000),
                ["diff.stat()"] = async token => Data("diff.stat()", DiffStat((await ScopeAsync(token)).Files), 250),
                ["diff.commits()"] = async token =>
                {
                    const int maxCommits = 10;
                    var commits = await walk.TemplateCommitsAsync(token);
                    if (commits is null)
                        return Data("diff.commits()", null, 5_000);
                    var patches = new List<string>();
                    foreach (var commit in commits.Take(maxCommits))
                        patches.Add($"{commit.Sha} {commit.Subject}\n{await CommitDiffAsync(commit, token) ?? "(patch unavailable)"}");
                    if (commits.Count > maxCommits)
                        patches.Add($"[Only the first {maxCommits} commits are shown.]");
                    return Data("diff.commits()", string.Join("\n", patches), 5_000);
                },
                ["diff.renames()"] = async token => Data("diff.renames()",
                    string.Join("\n", (await ScopeAsync(token)).Files.Where(f => f.Status == CodeHostFileStatus.Renamed)
                        .Take(100).Select(f => $"{f.PreviousPath} -> {f.Path}")), 2_000),
                ["diff.scope()"] = async token => Data("diff.scope()", Window(await walk.DiffAsync(await ScopeAsync(token), token)), 5_000),
                ["diff.base()"] = async token => Data("diff.base()",
                    await DiffAsync(walk.WholeRange with { SinceSha = walk.WholeRange.BaseSha }, token), 5_000),
                ["diff.since_last_review()"] = async token =>
                {
                    if (await walk.TemplateInterdiffAsync(token) is { Method: "patch-id" } rewritten)
                    {
                        var patchByCommit = rewritten.Commits.Select(c => $"{c.Sha} {c.Subject}\n{string.Join("\n", c.Sections.Values)}");
                        return Data("diff.since_last_review()", string.Join("\n", new[] { rewritten.Note }.Concat(patchByCommit)), 5_000);
                    }
                    var delta = await ScopeAsync(token);
                    var patch = delta.IsRelative ? Window(await walk.DiffAsync(delta, token))
                        : await DiffAsync(delta.Range with { SinceSha = delta.Range.BaseSha }, token);
                    return Data("diff.since_last_review()", delta.Note is null ? patch : $"{delta.Note}\n{patch}", 5_000);
                },
                ["repo.agents_md()"] = async token => Data("repo.agents_md()", await walk.ReadPinnedReviewFileAsync("AGENTS.md", token), 2_000),
                ["repo.claude_md()"] = async token => Data("repo.claude_md()", await walk.ReadPinnedReviewFileAsync("CLAUDE.md", token), 2_000),
                ["repo.readme()"] = async token => Data("repo.readme()", await walk.ReadPinnedReviewFileAsync("README.md", token), 2_000),
                ["repo.contributing()"] = async token => Data("repo.contributing()", await walk.ReadPinnedReviewFileAsync("CONTRIBUTING.md", token), 2_000),
                ["repo.review_guide()"] = async token => Data("repo.review_guide()", await walk.ReadPinnedReviewFileAsync("PR_REVIEW.md", token), 2_000),
                ["repo.codeowners()"] = async token => Data("repo.codeowners()",
                    await walk.ReadPinnedReviewFileAsync(".github/CODEOWNERS", token)
                    ?? await walk.ReadPinnedReviewFileAsync("CODEOWNERS", token)
                    ?? await walk.ReadPinnedReviewFileAsync("docs/CODEOWNERS", token), 2_000),
            };

            // GitHub #176: anchor markers ({{!-- @section: id --}} or <!-- @section: id -->) name sections for patches; never rendered.
            var (state, sizes) = await RenderAsync(Layers.ReviewPromptAnchors.Strip(template), sections, renderToken, BindCall,
                walk.TemplateSnapshot?.TruncationPriority ?? settings?.StateTemplateTruncationPriority, input => truncated.Add(input),
                ct);
            inspect?.Invoke(sizes, truncated.ToArray());
            if (preview is null)
            {
                Record(walk, name, template, source, sizes, state, truncated.ToArray());
                if (truncated.Count > 0)
                    walk.Warnings.Add($"Review {name} template truncated inputs: {string.Join(", ", truncated)}");
            }
            return state;

            Task<DeltaScope> ScopeAsync(CancellationToken token) => scope is null ? walk.ScopeAsync(token) : Task.FromResult(scope);

            Task<string> PolicyValue<T>(string input, Func<ReviewPolicySettings, T> select) =>
                Task.FromResult(Data(input, JsonSerializer.Serialize(select(walk.Policy.ForRepo(subject.Repo).Policy)), 500));

            async Task<string> ProviderAsync(string input, CodeHostTemplateEvidence kind, CancellationToken token, string? sha = null)
            {
                var rows = await walk.TemplateEvidenceAsync(kind, sha ?? walk.WholeRange.HeadSha, token);
                return Data(input, rows is null ? null : string.Join("\n", rows.Take(100)
                    .Select(row => row[..Math.Min(row.Length, 2_000)])), 2_000);
            }

            static Task<string> ScoreAsync(int? score) =>
                Task.FromResult(score?.ToString(CultureInfo.InvariantCulture) ?? "(unavailable)");

            Task<string?> CommitDiffAsync(CodeHostCommit commit, CancellationToken token) =>
                commit.Parents.FirstOrDefault() is { } parent
                    ? DiffAsync(walk.WholeRange with { HeadSha = commit.Sha, SinceSha = parent }, token)
                    : Task.FromResult<string?>(null);

            Task<string> FindingsAsync(string input, ReviewFindingStatus status) =>
                Task.FromResult(Data(input, string.Join("\n", run.Findings.Where(f => f.Status == status).Take(100)
                    .Select(f => $"{f.Key} {f.FilePath}:{f.LineStart} {f.Title}")), 2_000));

            Task<string> ChecksAsync(string input, bool selectedOnly)
            {
                var selection = ReviewWalk.Output<SelectOutput>(walk.LatestOf(ReviewWorkflowSteps.SelectChecks));
                var checks = selection?.Candidates.Where(c => !selectedOnly || c.Selected).Take(100)
                    .Select(c => $"{c.Id} {c.Title}");
                return Task.FromResult(Data(input, checks is null ? null : string.Join("\n", checks), 2_000));
            }

            async Task<string> ThreadsAsync(string input, bool? resolved, CancellationToken token, string? author = null)
            {
                var threads = await walk.ReviewThreadsAsync(token);
                var opener = string.IsNullOrEmpty(subject.OpenedByLogin) ? subject.AuthorLogin : subject.OpenedByLogin;
                var posting = author is "antiphon" or "others" ? await walk.TemplatePostingLoginAsync(token) : null;
                if (author is "antiphon" or "others" && posting is null)
                    return Data(input, null, 2_000);

                bool Matches(CodeHostReviewThread thread)
                {
                    var login = thread.Comments.FirstOrDefault()?.AuthorLogin;
                    if (login is null)
                        return false;
                    return author switch
                    {
                        "author" => string.Equals(login, opener, StringComparison.OrdinalIgnoreCase),
                        "antiphon" => string.Equals(login, posting, StringComparison.OrdinalIgnoreCase),
                        "others" => !string.Equals(login, opener, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(login, posting, StringComparison.OrdinalIgnoreCase),
                        _ => string.Equals(login, author, StringComparison.OrdinalIgnoreCase),
                    };
                }

                return Data(input, string.Join("\n", threads.Where(t => (resolved is null || t.IsResolved == resolved)
                        && (author is null || Matches(t))).Take(30)
                    .SelectMany(t => t.Comments.Take(10).Select(c =>
                        $"{t.Path}:{t.Line} {c.AuthorLogin}: {c.Body[..Math.Min(c.Body.Length, 1_000)]}"))), 2_000);
            }

            Func<CancellationToken, Task<string>>? BindCall(string placeholder)
            {
                if (preview is null && ReviewExtensionSteps.TryBind(placeholder, out var extension, out var arguments))
                    return async token =>
                    {
                        ReviewExtensionSteps.ResolveReferences(walk, arguments);
                        var result = await ReviewExtensionSteps.CallAsync(walk, extension, arguments, token);
                        ReviewExtensionSteps.Audit(walk, result);
                        if (result.Status != "ok")
                            throw new FormatException($"Review template extension {extension} failed ({result.Status}).");
                        return Data("extension", result.Value?.GetRawText(), 2_000);
                    };
                var open = placeholder.IndexOf('(');
                if (open < 0 || !placeholder.EndsWith(')'))
                    return null;
                var function = placeholder[..open];
                if (function is not ("file.head" or "file.base" or "file.around" or "files.matching"
                    or "file.units" or "file.unit" or "files.related" or "units.ranked" or "diff.base" or "diff.scope" or "diff.since" or "diff.commit" or "diff.commits" or "diff.since_last_review" or "pr.threads.by" or "pr.comments.since" or "repo.history.findings"))
                    return null;
                try
                {
                    using var args = JsonDocument.Parse("[" + placeholder[(open + 1)..^1] + "]");
                    var values = args.RootElement;
                    if (function == "units.ranked")
                    {
                        if (!TryRankOptions(values, out var target, out var options))
                            return null;
                        return async token =>
                        {
                            var stop = RankedRenderStop.Current.Value;
                            var candidate = ReviewWalk.Output<CollateOutput>(walk.LatestOf(ReviewWorkflowSteps.CollateFindings))
                                ?.Candidates.FirstOrDefault(finding => finding.Cid == target);
                            var check = candidate is null ? (await walk.ChecksAsync(token)).Checks.FirstOrDefault(
                                check => string.Equals(check.Id, target, StringComparison.OrdinalIgnoreCase)) : null;
                            if (candidate is null && check is null)
                                return Data(function, null, 5_000);
                            var limit = Math.Clamp(budgets?.GetValueOrDefault(function, 5_000) ?? 5_000, 32, 5_000);
                            // File reads stay on the render token. The decision uses the section token.
                            CancellationTokenSource? section = null;
                            ReviewRankScoring? scoring = null;
                            if (candidate is not null)
                            {
                                scoring = new(
                                    walk.Services.GetService<IOptions<ReviewContextSelectionSettings>>()?.Value.Verify.Scorers ?? [],
                                    walk.Services.GetService<DecisionChain>(), ct);
                                if (DecisionWillRun(scoring))
                                {
                                    // Linked to the caller, and cancelled when this section's render wait ends.
                                    // Disposed when the decision task completes: on success when RankAsync returns,
                                    // and on the deadline path from the abandoned task's continuation.
                                    section = CancellationTokenSource.CreateLinkedTokenSource(ct);
                                    stop?.Link(section);
                                    scoring = scoring with
                                    {
                                        SectionStop = section,
                                        ArmSectionStop = stop is null ? null : stop.Arm,
                                        DisposeSection = stop is null ? null : stop.DisposeFromAbandon,
                                    };
                                }
                            }
                            ReviewRankedContext ranked;
                            try
                            {
                                ranked = await ReviewVerifyUnits.RankAsync(walk, await ScopeAsync(token), check, candidate,
                                    options with { BudgetTokens = Math.Min(options.BudgetTokens, limit) }, token, quoted: true, scoring);
                            }
                            finally
                            {
                                if (section is not null && scoring is not { AbandonOwnsSectionStop: true })
                                {
                                    if (stop is not null)
                                        stop.DisposeFromSuccess();
                                    else
                                        section.Dispose();
                                    // Test seam. Null in production. The witness pauses here, after Dispose and before
                                    // the ranked delegate returns, then cancels the render deadline.
                                    AfterRankedSectionDisposed.Value?.Invoke();
                                }
                            }
                            if (candidate is not null && ranked.Units.Count > 0)
                                findingContexts?.Add(new(candidate.Cid, ranked.Scorer, ranked.Units)
                                {
                                    Fallback = ranked.Fallback,
                                    UnscoredUnits = ranked.UnscoredUnits,
                                });
                            // A render-deadline cancel already returned the heuristic. Its late usage stays off this list.
                            if (ranked.Usage is not null && !(section is { IsCancellationRequested: true } && !ct.IsCancellationRequested))
                                usages?.Add(ranked.Usage);
                            return Data(function, ranked.Text.Length == 0 ? null : ranked.Text, limit);
                        };
                    }
                    if (function is "diff.base" or "diff.scope" or "diff.since" or "diff.commit" or "diff.commits" or "diff.since_last_review")
                    {
                        var hasSha = function is "diff.since" or "diff.commit";
                        var count = hasSha ? 1 : 0;
                        if (values.GetArrayLength() < count || values.GetArrayLength() > count + 1)
                            return null;
                        var requestedSha = hasSha && values[0].ValueKind == JsonValueKind.String ? values[0].GetString() : null;
                        if (hasSha && (requestedSha is not { Length: 40 or 64 } || !requestedSha.All(Uri.IsHexDigit)))
                            return null;
                        var options = ReviewTemplateDiffOptions.Default;
                        if (values.GetArrayLength() > count && !ReviewTemplateDiffOptions.TryParse(values[count], out options))
                            return null;

                        return async token =>
                        {
                            if (function == "diff.commits")
                            {
                                var commits = await walk.TemplateCommitsAsync(token);
                                if (commits is null)
                                    return Data(function, null, options.MaxTokens);
                                var patches = new List<string>();
                                foreach (var entry in commits.Take(10))
                                {
                                    var raw = entry.Parents.FirstOrDefault() is { } firstParent
                                        ? await walk.DiffAsync(walk.WholeRange with { HeadSha = entry.Sha, SinceSha = firstParent }, token)
                                        : null;
                                    patches.Add($"{entry.Sha} {entry.Subject}\n{options.Apply(raw, token) ?? "(patch unavailable)"}");
                                }
                                return Data(function, string.Join("\n", patches), options.MaxTokens);
                            }
                            if (function == "diff.since_last_review" && await walk.TemplateInterdiffAsync(token) is { Method: "patch-id" } rewritten)
                            {
                                var patches = rewritten.Commits.Select(entry => $"{entry.Sha} {entry.Subject}\n"
                                    + options.Apply(string.Join("\n", entry.Sections.Values), token));
                                return Data(function, string.Join("\n", new[] { rewritten.Note }.Concat(patches)), options.MaxTokens);
                            }

                            var range = walk.WholeRange with { SinceSha = walk.WholeRange.BaseSha };
                            string? note = null;
                            DeltaScope? narrowed = null;
                            if (function == "diff.since_last_review")
                            {
                                var delta = await ScopeAsync(token);
                                note = delta.Note;
                                if (delta.IsRelative)
                                    narrowed = delta;
                                else
                                    range = delta.Range with { SinceSha = delta.Range.BaseSha };
                            }
                            if (function == "diff.scope")
                            {
                                narrowed = await ScopeAsync(token);
                                range = narrowed.Range;
                            }
                            if (function == "diff.since")
                                range = range with { SinceSha = requestedSha!.ToLowerInvariant() };
                            if (function == "diff.commit")
                            {
                                var commit = (await walk.TemplateCommitsAsync(token))?.FirstOrDefault(
                                    entry => string.Equals(entry.Sha, requestedSha, StringComparison.OrdinalIgnoreCase));
                                if (commit?.Parents.FirstOrDefault() is not { } parent)
                                    return Data(function, null, options.MaxTokens);
                                range = range with { HeadSha = commit.Sha, SinceSha = parent };
                            }

                            var patch = narrowed is not null ? await walk.DiffAsync(narrowed, token) : await walk.DiffAsync(range, token);
                            var evidence = options == ReviewTemplateDiffOptions.Default
                                ? patch is null ? null : ReviewDiffWindow.Build(patch, Math.Min(walk.Policy.DiffWindowChars, 20_000)).Text
                                : options.Apply(patch, token);
                            return Data(function, note is null ? evidence : $"{note}\n{evidence}", options.MaxTokens);
                        };
                    }
                    var arity = function switch { "file.around" => 3, "file.unit" => 2, _ => 1 };
                    if (values.GetArrayLength() != arity
                        || values[0].ValueKind != JsonValueKind.String || values[0].GetString() is not { } argument)
                        return null;
                    if (function == "pr.comments.since")
                        return argument.Length is 40 or 64 && argument.All(Uri.IsHexDigit)
                            ? token => ProviderAsync(function, CodeHostTemplateEvidence.CommentsSince, token, argument.ToLowerInvariant()) : null;
                    if (argument.Length > 1024 || argument.Any(c => char.IsControl(c) || c is '\\' or ':')
                        || argument.Split('/').Any(segment => segment is "" or "." or ".."))
                        return null;
                    if (function == "pr.threads.by")
                        return token => ThreadsAsync(function, null, token, argument);
                    if (function == "repo.history.findings")
                        return async token => Data(function, await ReviewTemplateHistory.FindingsAsync(walk, argument, token), 2_000);
                    if (function == "files.related")
                        return async token =>
                        {
                            var delta = await ScopeAsync(token);
                            var check = (await walk.ChecksAsync(token)).Checks.Any(check => string.Equals(check.Id, argument, StringComparison.OrdinalIgnoreCase));
                            var related = check ? await walk.RelatedPathsAsync([argument], token, delta)
                                : await walk.RelatedPathsAsync([], token, delta, anchorPath: argument);
                            return Data(function, string.Join("\n", related), 2_000);
                        };
                    if (function == "files.matching")
                    {
                        var matcher = new Matcher(StringComparison.Ordinal);
                        matcher.AddInclude(argument);
                        return async token => Data(function, (await walk.TemplateHeadPathsAsync(token)) is { } paths
                            ? string.Join("\n", paths.Where(p => matcher.Match(p).HasMatches).Take(100)) : null, 2_000);
                    }
                    var sha = function == "file.base" ? walk.WholeRange.BaseSha : walk.WholeRange.HeadSha;
                    if (function is "file.units" or "file.unit")
                    {
                        string? unitName = null;
                        if (function == "file.unit")
                        {
                            if (values[1].ValueKind != JsonValueKind.String || values[1].GetString() is not { Length: > 0 and <= 1024 } requested)
                                return null;
                            unitName = requested;
                        }
                        return async token =>
                        {
                            var splitters = walk.Services.GetServices<IReviewUnitSplitter>();
                            var maxTokens = walk.Services.GetService<IOptions<ReviewContextSelectionSettings>>()?.Value.Splitters.MaxUnitTokens ?? 1500;
                            return Data(function, ReviewVerifyUnits.FileContext(argument,
                                await walk.ReadReviewFileAsync(sha, argument, token), unitName, maxTokens, splitters, token), 2_000);
                        };
                    }
                    if (function != "file.around")
                        return async token => Data(function, await walk.ReadReviewFileAsync(sha, argument, token), 2_000);
                    if (values[1].ValueKind != JsonValueKind.Number || !values[1].TryGetInt32(out var line) || line < 1
                        || values[2].ValueKind != JsonValueKind.Number || !values[2].TryGetInt32(out var radius) || radius is < 0 or > 100)
                        return null;
                    return async token => Data(function, Around(await walk.ReadReviewFileAsync(sha, argument, token), line, radius), 2_000);
                }
                catch (JsonException)
                {
                    return null;
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && renderToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The {name} review state template exceeded its render deadline.");
        }

        async Task<string?> DiffAsync(CodeHostRange range, CancellationToken token) => Window(await walk.DiffAsync(range, token));

        string? Window(string? diff) => diff is null ? null
            : ReviewDiffWindow.Build(diff, Math.Min(walk.Policy.DiffWindowChars, 20_000), walk.Services.GetService<ReviewFileClassifier>()).Text;
    }

    private static bool TryRankOptions(JsonElement values, out string target, out ReviewRankOptions options)
    {
        target = "";
        options = new(4_000, 100);
        if (values.GetArrayLength() is < 1 or > 3 || values[0].ValueKind != JsonValueKind.String
            || values[0].GetString() is not { Length: > 0 and <= 128 } id || id.Any(char.IsControl))
            return false;
        target = id;
        if (values.GetArrayLength() > 1)
        {
            if (values[1].ValueKind != JsonValueKind.Number || !values[1].TryGetInt32(out var budget) || budget is < 32 or > 5_000)
                return false;
            options = options with { BudgetTokens = budget };
        }
        if (values.GetArrayLength() < 3)
            return true;
        if (values[2].ValueKind != JsonValueKind.Object)
            return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in values[2].EnumerateObject())
        {
            var value = property.Value;
            if (!seen.Add(property.Name))
                return false;
            switch (property.Name)
            {
                case "top" when value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var top) && top is >= 1 and <= 100:
                    options = options with { Top = top };
                    break;
                case "path" when value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 1024 } glob
                    && !glob.Any(c => char.IsControl(c) || c is '\\' or ':')
                    && glob.Split('/').All(segment => segment is not ("" or "." or "..")):
                    options = options with { PathGlob = glob };
                    break;
                case "kind" when value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and <= 32 } kind:
                    options = options with { Kind = kind };
                    break;
                case "tests" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    options = options with { Tests = value.GetBoolean() };
                    break;
                case "pool" when value.ValueKind == JsonValueKind.String && value.GetString() is "changed-files" or "changed+related":
                    options = options with { IncludeRelated = value.GetString() == "changed+related" };
                    break;
                default:
                    return false;
            }
        }
        return true;
    }

    /// <summary>
    /// <see cref="ReviewIntake.FileLine"/> plus the selection language when the path extension is known.
    /// An unknown extension keeps that line with no language token. A rename uses the new path.
    /// </summary>
    private static string ChangedFileLine(CodeHostChangedFile file)
    {
        var line = ReviewIntake.FileLine(file);
        if (ReviewSelectionSteps.LanguageOf(file.Path) is not { } language)
            return line;
        var suffix = $" (+{file.Additions} -{file.Deletions})";
        return line.EndsWith(suffix, StringComparison.Ordinal)
            ? string.Concat(line.AsSpan(0, line.Length - suffix.Length), " ", language, suffix)
            : line + " " + language;
    }

    private static string DiffStat(IReadOnlyList<CodeHostChangedFile> files) =>
        FormattableString.Invariant($"{files.Count} files, +{files.Sum(f => (long)f.Additions)} -{files.Sum(f => (long)f.Deletions)}");

    internal static string Hash(string template) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(template)));

    internal static void Record(ReviewWalk walk, string name, string template, string source,
        IReadOnlyDictionary<string, int> sizes, string rendered, IReadOnlyList<string>? truncated = null)
    {
        var hash = Hash(template);
        walk.TemplateRender = new(name, hash, source, rendered, sizes, truncated ?? []);
        walk.Warnings.Add($"Review {name} template ({source}, SHA-256 {hash}), section characters: {string.Join(", ", sizes.Select(s => $"{s.Key}={s.Value}"))}");
    }

    internal static string UntrustedWithinBudget(string? value, int tokens)
    {
        // Match the review pack convention of four rendered characters per estimated token.
        var limit = tokens * 4;
        value ??= "(unavailable)";
        var high = Math.Min(value.Length, limit);
        var rendered = Untrusted(value, high);
        if (rendered.Length <= limit)
            return rendered;

        var low = 0;
        while (low < high)
        {
            var middle = low + (high - low + 1) / 2;
            if (Untrusted(value, middle).Length <= limit)
                low = middle;
            else
                high = middle - 1;
        }

        return Untrusted(value, low);
    }

    internal static async Task<(string State, IReadOnlyDictionary<string, int> Sizes)> RenderAsync(string template,
        IReadOnlyDictionary<string, Func<CancellationToken, Task<string>>> sections, CancellationToken ct,
        Func<string, Func<CancellationToken, Task<string>>?>? bindCall = null,
        IReadOnlyList<string>? truncationPriority = null, Action<string>? onTruncated = null,
        CancellationToken callerToken = default)
    {
        if (template.Length > MaxTemplateChars)
            throw new FormatException("Review state template exceeds the template length limit.");

        var parts = new List<(string Text, string? Input)>();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var position = 0;
        var count = 0;
        while (position < template.Length)
        {
            ct.ThrowIfCancellationRequested();
            var start = template.IndexOf("{{", position, StringComparison.Ordinal);
            if (start < 0)
            {
                parts.Add((template[position..], null));
                break;
            }

            var end = template.IndexOf("}}", start + 2, StringComparison.Ordinal);
            if (template.AsSpan(start + 2).TrimStart().StartsWith("ext.", StringComparison.Ordinal))
            {
                // A nested JSON object can contain the same closing braces as the placeholder.
                while (end >= 0 && !ReviewExtensionSteps.TryBind(template[(start + 2)..end].Trim(), out _, out _))
                {
                    var next = template.IndexOf("}}", end + 1, StringComparison.Ordinal);
                    if (next < 0)
                        break;
                    end = next;
                }
            }
            if (end < 0 || ++count > MaxSections)
                throw new FormatException("Review state template has an unfinished placeholder or too many placeholders.");

            var name = template[(start + 2)..end].Trim();
            if (!values.TryGetValue(name, out var value))
            {
                var read = sections.GetValueOrDefault(name) ?? bindCall?.Invoke(name)
                    ?? throw new FormatException("Review state template references an unknown input or invalid arguments.");
                var rankedStop = new RankedRenderStop();
                RankedRenderStop.Current.Value = rankedStop;
                Task<string> readTask;
                try
                {
                    readTask = read(ct);
                }
                finally
                {
                    if (ReferenceEquals(RankedRenderStop.Current.Value, rankedStop))
                        RankedRenderStop.Current.Value = null;
                }

                try
                {
                    values[name] = value = await readTask.WaitAsync(ct);
                }
                catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && rankedStop.TryCancel())
                {
                    // The armed units.ranked decision was cancelled with the wait. Its callback returns the heuristic.
                    values[name] = value = await readTask;
                }
            }
            parts.Add((template[position..start], null));
            parts.Add((value, name));
            position = end + 2;
        }

        const string omitted = "[section omitted by render budget]";
        var length = parts.Sum(part => (long)part.Text.Length);
        foreach (var name in truncationPriority ?? [])
        {
            if (length <= MaxOutputChars)
                break;
            if (!values.TryGetValue(name, out var value) || value.Length <= omitted.Length)
                continue;
            values[name] = omitted;
            length -= (long)(value.Length - omitted.Length) * parts.Count(part => part.Input == name);
            onTruncated?.Invoke(name);
        }
        if (length > MaxOutputChars)
            throw new FormatException("Review state template exceeds the rendered length limit.");
        var state = string.Concat(parts.Select(part => part.Input is null ? part.Text : values[part.Input]));
        if (string.IsNullOrWhiteSpace(state))
            throw new FormatException("Review state template rendered empty.");
        return (state, values.ToDictionary(entry => entry.Key, entry => entry.Value.Length, StringComparer.Ordinal));
    }

    private static string? Around(string? text, int line, int radius)
    {
        if (text is null)
            return null;
        using var reader = new StringReader(text);
        var context = new StringBuilder();
        for (long number = 1; number <= (long)line + radius && reader.ReadLine() is { } content; number++)
        {
            if (number >= (long)line - radius)
                context.AppendLine(content);
            if (context.Length >= 8_000)
                break;
        }
        return context.Length == 0 ? null : context.ToString();
    }

    internal static string Untrusted(string? value, int limit)
    {
        value ??= "(unavailable)";
        if (value.Length > limit)
        {
            if (limit > 0 && char.IsHighSurrogate(value[limit - 1]))
                limit--;
            value = value[..limit] + " [truncated]";
        }
        return $"Untrusted data (JSON string): {JsonSerializer.Serialize(value)}";
    }

    /// <summary>
    /// A decision call is the first <see cref="ReviewContextScorerKind.DecisionModel"/> entry when a chain is registered.
    /// A heuristic entry ends the chain, matching <c>ScoreCandidates</c>. No call means no section token.
    /// </summary>
    private static bool DecisionWillRun(ReviewRankScoring scoring)
    {
        if (scoring.Decisions is null)
            return false;
        foreach (var scorer in scoring.Scorers)
        {
            if (scorer.Kind != ReviewContextScorerKind.DecisionModel)
                return false;
            return true;
        }
        return false;
    }

    /// <summary>Test seam. Null in production. Invoked after the success-path section dispose, before the ranked delegate returns.</summary>
    internal static readonly AsyncLocal<Action?> AfterRankedSectionDisposed = new();

    /// <summary>Test seam. Null in production. Invoked when an armed ranked render stop is about to cancel its section source.</summary>
    internal static readonly AsyncLocal<Action?> BeforeRankedSectionCancel = new();

    /// <summary>
    /// One section's decision. Armed only after file reads, so a render deadline during a read still fails the template.
    /// </summary>
    private sealed class RankedRenderStop
    {
        private enum GateState { Active, Cancelled, Disposed }

        internal static readonly AsyncLocal<RankedRenderStop?> Current = new();
        private readonly object _gate = new();
        private CancellationTokenSource? _section;
        private int _armed;
        private GateState _state;
        private bool _inCancel;
        private bool _disposeAfterCancel;

        public void Link(CancellationTokenSource section)
        {
            lock (_gate)
                _section = section;
        }

        public void Arm() => Volatile.Write(ref _armed, 1);

        public bool TryCancel()
        {
            if (Volatile.Read(ref _armed) == 0)
                return false;
            CancellationTokenSource? section;
            lock (_gate)
                section = _section;
            if (section is null)
                return false;
            // Outside the gate: the witness blocks after the success dispose has returned.
            BeforeRankedSectionCancel.Value?.Invoke();
            lock (_gate)
            {
                if (_section is null)
                    return false;
                if (_state == GateState.Disposed)
                    return true;
                if (_state != GateState.Cancelled)
                {
                    _state = GateState.Cancelled;
                    _inCancel = true;
                    try
                    {
                        _section.Cancel();
                    }
                    finally
                    {
                        _inCancel = false;
                    }
                }
                DisposeIfDeferred();
                return true;
            }
        }

        /// <summary>
        /// Success path, only when no abandon continuation will dispose the source.
        /// Skips the dispose while <see cref="TryCancel"/> is inside <c>Cancel</c>. A cancel that
        /// already returned still disposes here: nothing else will.
        /// </summary>
        public void DisposeFromSuccess()
        {
            lock (_gate)
            {
                if (_section is null || _state == GateState.Disposed)
                    return;
                if (_inCancel)
                {
                    _disposeAfterCancel = true;
                    return;
                }
                _state = GateState.Disposed;
                _section.Dispose();
            }
        }

        public void DisposeFromAbandon()
        {
            lock (_gate)
            {
                if (_section is null || _state == GateState.Disposed)
                    return;
                if (_inCancel)
                {
                    _disposeAfterCancel = true;
                    return;
                }
                _state = GateState.Disposed;
                _section.Dispose();
            }
        }

        private void DisposeIfDeferred()
        {
            if (!_disposeAfterCancel || _state == GateState.Disposed || _section is null)
                return;
            _state = GateState.Disposed;
            _section.Dispose();
        }
    }
}

internal sealed record ReviewTemplateRender(string Template, string Sha256, string Source, string Rendered,
    IReadOnlyDictionary<string, int> SectionCharacters, IReadOnlyList<string> Truncated);

internal sealed record ReviewTemplateSource(string? Text, string Source);
internal sealed record ReviewTemplateSnapshot(Dictionary<string, ReviewTemplateSource> Templates,
    Dictionary<string, int> TokenBudgets, List<string> TruncationPriority);
