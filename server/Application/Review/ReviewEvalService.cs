using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary><see cref="ModelCache"/> (GitHub #118): every case run's cache directive, <c>use</c> (default), <c>refresh</c> or <c>bypass</c>.</summary>
/// <param name="CredentialProfile">GitHub #157: the credential profile every case's run uses (<c>Review:Credentials:Profiles</c>);
/// null leaves each case to its repo or instance policy.</param>
/// <param name="PolicyOverrides">GitHub #160: a policy layer every case's run gets as its run overrides (an A/B policy profile);
/// checked against every case's repo before any run is created.</param>
/// <param name="Variant">GitHub #165: a stored variant (name or id) applied to every case run alone; its fields give way to this
/// request's explicit <paramref name="ModelCache"/>, <paramref name="CredentialProfile"/> and <paramref name="PolicyOverrides"/>.</param>
/// <param name="Repeats">GitHub #165: how many times each case runs (1 to <see cref="ReviewEvalService.MaxRepeats"/>, default 1).</param>
/// <param name="Cases">GitHub #207: the suite's cases to run (by name); null or empty runs the whole suite.</param>
/// <param name="CaseRepeats">GitHub #207: repeats for named cases among those run, in place of <paramref name="Repeats"/>.</param>
/// <param name="ModelCacheRefresh">GitHub #294: workflow node ids (such as <c>reviewer</c>) whose model calls run with <c>refresh</c>
/// in every case run, so only they are sampled again; every other node keeps <paramref name="ModelCache"/>.</param>
public sealed record ReviewEvalStartRequest(string Suite, string? ModelCache = null, string? Template = null, string? TemplateText = null,
    string? CredentialProfile = null, System.Text.Json.Nodes.JsonObject? PolicyOverrides = null, string? Variant = null, int? Repeats = null,
    IReadOnlyList<string>? Cases = null, IReadOnlyDictionary<string, int>? CaseRepeats = null, IReadOnlyList<string>? ModelCacheRefresh = null);

/// <param name="RunId">The case's review run; GitHub #387: null for a <c>replyIntent</c> case, which has none.</param>
public sealed record ReviewEvalStartedCase(string Case, Guid? RunId, int Repeat = 1);

/// <param name="Cache">GitHub #294: what the start expected of the model-call cache, as a preview would have said.</param>
public sealed record ReviewEvalStarted(string EvalId, string Suite, IReadOnlyList<ReviewEvalStartedCase> Cases, string? Variant = null,
    ReviewEvalCachePreview? Cache = null);

/// <summary>GitHub #294: one case run an eval start would make.</summary>
public sealed record ReviewEvalPreviewRun(string Case, int Repeat);

/// <summary>GitHub #294: an eval start checked but not made (<c>?preview=true</c>): the runs it would make and its cache preview.</summary>
public sealed record ReviewEvalPreview(string Suite, string? Variant, IReadOnlyList<ReviewEvalPreviewRun> Runs, ReviewEvalCachePreview Cache);

public sealed record ReviewEvalSuiteDto(string Suite, IReadOnlyList<string> Cases);

/// <summary>GitHub #94: a case to import from a past run.</summary>
public sealed record ReviewEvalImportRequest(Guid RunId, string Case, bool Overwrite = false);

public sealed record ReviewEvalImported(string Suite, string Case, int MustFind, int MustNotPost);

/// <summary>
/// GitHub #94: regression evals. Start replays every case of a suite as a dry run (#88), tagged by its first iteration's
/// trigger (<c>eval:&lt;id&gt;:&lt;suite&gt;/&lt;case&gt;</c>), so an eval needs no table of its own; scoring reads those runs
/// back against the suite's expectations, and diffs against a baseline eval. Instance-wide access only.
/// GitHub #165: each case run also carries its eval labels (eval id, suite, case, variant, repeat) as columns; a start may name
/// a stored variant applied to each case run alone, and repeat each case; evals are listed, compared N ways (also their traces),
/// and runs made elsewhere are imported into evals of their own.
/// </summary>
public sealed class ReviewEvalService(
    IReviewEvalScoreStore scoring,
    ReviewService reviews,
    ReviewWorkflowService workflows,
    ReviewViewer viewer,
    ReviewReadScope reads,
    IReviewStore store,
    IOptions<ReviewSettings> settings,
    IReviewArtifactStore? artifacts = null,
    IOptions<ReviewArtifactSettings>? artifactSettings = null,
    IOptionsMonitor<ReviewCredentialSettings>? credentials = null,
    IOptions<ReviewPolicySettings>? policy = null,
    IReviewEvalStore? evalStore = null,
    IOptions<ReviewDecisionSettings>? decisionSettings = null,
    IOptions<ReviewCompletionSettings>? completionSettings = null,
    IOptions<ReviewAgentSettings>? agentSettings = null,
    TimeProvider? time = null,
    IOptions<ReviewCodeHostSettings>? codeHosts = null,
    IOptions<ReviewModelCacheSettings>? cacheSettings = null,
    IReviewReplyIntentEvalStore? replyStore = null,
    ReviewReplyIntentEvalSignal? replySignal = null,
    ReviewPolicyResolver? policyResolver = null,
    ReviewActivationEvalContext? activationInputs = null,
    IOptions<ReviewEvalBudgetSettings>? evalSettings = null)
{
    /// <summary>GitHub #294: the most nodes one eval start puts on <c>refresh</c>.</summary>
    public const int MaxRefreshNodes = 20;

    /// <summary>GitHub #165: the most repeats of each case one eval start makes.</summary>
    public const int MaxRepeats = 10;

    /// <summary>GitHub #165: the most evals one comparison takes.</summary>
    public const int MaxCompared = 12;

    private IReviewEvalStore Evals => evalStore
        ?? throw new NotFoundException("Review eval store", "evals", "Named variants, the eval list and imports need the database.");

    private DateTime Now() => (time ?? TimeProvider.System).GetUtcNow().UtcDateTime;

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

    /// <summary>
    /// GitHub #207: checks a suite without running it: every case file's parse error, field errors (what a start would refuse, including a
    /// CLI profile it would not run) and warnings (fields a run ignores, a case with no expectations). 404 for a suite with no folder.
    /// </summary>
    public ReviewEvalSuiteValidation ValidateSuite(string suite)
    {
        RequireInstanceScope();
        suite = (suite ?? "").Trim();
        try
        {
            return ReviewEvals.Validate(Root, suite, c => ReviewCliProfiles.Problem($"Case '{c.Name}' cliProfile", c.CliProfile) is { } problem
                ? new[] { new ReviewEvalProblem($"{c.Name}.cliProfile", problem) }
                : Array.Empty<ReviewEvalProblem>());
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new NotFoundException("Review eval suite", suite, ex.Message);
        }
        catch (ArgumentException ex)
        {
            throw new ValidationException("suite", ex.Message.Replace(" (Parameter 'suite')", "", StringComparison.Ordinal));
        }
    }

    public async Task<ReviewEvalStarted> StartAsync(ReviewEvalStartRequest request, CancellationToken ct) =>
        (await StartCoreAsync(request, null, preview: false, ct)).Started!;

    /// <summary>
    /// GitHub #294: checks <paramref name="request"/> as a start would and makes no run: the runs it would make, and how many of their
    /// model steps the cache would serve and what the rest would cost, from each case's latest earlier run.
    /// </summary>
    public async Task<ReviewEvalPreview> PreviewAsync(ReviewEvalStartRequest request, CancellationToken ct) =>
        (await StartCoreAsync(request, null, preview: true, ct)).Preview;

    private sealed record ActivationInput(string EvalId, Guid? WorkflowRevisionId, ReviewActivationSourcePin? Pin, bool Candidate);

    internal async Task<ReviewEvalStarted> StartActivationAsync(string suite, string evalId, Guid? workflowRevision,
        ReviewActivationSourcePin? pin, bool candidate, CancellationToken ct) =>
        (await StartCoreAsync(new ReviewEvalStartRequest(suite), new(evalId, workflowRevision, pin, candidate), preview: false, ct)).Started!;

    private async Task<(ReviewEvalStarted? Started, ReviewEvalPreview Preview)> StartCoreAsync(ReviewEvalStartRequest request,
        ActivationInput? activation, bool preview, CancellationToken ct)
    {
        RequireInstanceScope();
        var suite = (request.Suite ?? "").Trim();
        var cases = LoadSuite(suite);
        if (cases.Count == 0)
            throw new ValidationException("suite", $"Suite '{suite}' has no cases.");
        var repeats = request.Repeats ?? 1;
        if (repeats is < 1 or > MaxRepeats)
            throw new ValidationException("repeats", $"repeats is 1 to {MaxRepeats}.");
        // GitHub #207: the selected cases (default the whole suite) and each one's repeats, refused before any run is created.
        IReadOnlyList<(ReviewEvalCase Case, int Repeats)> plan;
        try
        {
            plan = ReviewEvals.Plan(cases, request.Cases, repeats, request.CaseRepeats, MaxRepeats);
        }
        catch (ArgumentException ex)
        {
            throw new ValidationException(ex.ParamName ?? "cases", ex.Message.Replace($" (Parameter '{ex.ParamName}')", "", StringComparison.Ordinal));
        }

        cases = plan.Select(p => p.Case).ToList();

        // GitHub #165: a named variant, applied to each case run alone; the request's explicit fields win over it.
        var variant = string.IsNullOrWhiteSpace(request.Variant) ? null
            : await Evals.FindVariantAsync(request.Variant.Trim(), ct) ?? throw new NotFoundException("Review eval variant", request.Variant.Trim());
        var definition = variant is null ? null : ReviewEvalVariantDefinition.Read(variant.DefinitionJson);
        var credentialProfile = !string.IsNullOrWhiteSpace(request.CredentialProfile) ? request.CredentialProfile : definition?.CredentialProfile;
        var policyOverrides = request.PolicyOverrides is { Count: > 0 } ? request.PolicyOverrides : definition?.PolicyOverrides;
        var runOverrides = activation is null ? definition?.RunOverrides()
            : new ReviewRunOverrides { ActivationEval = true, ActivationSourcePin = activation.Pin };
        // GitHub #294: the nodes re-sampled with refresh while the rest keep the eval's directive, stored on each case run.
        var refreshNodes = RefreshNodes(request.ModelCacheRefresh);
        if (refreshNodes.Count > 0)
            runOverrides = (runOverrides ?? new ReviewRunOverrides()) with { ModelCacheRefresh = refreshNodes };
        if (runOverrides is not null)
            ValidateRunOverrides(runOverrides);
        string? CliProfileOf(ReviewEvalCase c) => definition?.CliProfile ?? c.CliProfile;

        // GitHub #120: refuse a bad CLI profile before any case's run is created.
        foreach (var c in cases)
        {
            if (ReviewCliProfiles.Problem($"Case '{c.Name}' cliProfile", CliProfileOf(c)) is { } problem)
                throw new ValidationException("cliProfile", problem);
            // GitHub #157: the suite's credential profile must be allowed for every case's repo before any run is created.
            if (!string.IsNullOrWhiteSpace(credentialProfile)
                && (credentials?.CurrentValue ?? new ReviewCredentialSettings()).Problem(credentialProfile, c.Repo) is { } credentialProblem)
                throw new ValidationException("credentialProfile", $"Case '{c.Name}': {credentialProblem}");
            // GitHub #160: the policy overrides must hold for every case's repo (schema, instance guards, gates) before any run is created.
            if (policyOverrides is { Count: > 0 } overrides)
                ReviewPolicyLayering.Resolve(policy?.Value ?? new ReviewPolicySettings(), string.IsNullOrWhiteSpace(c.Repo) ? null : c.Repo,
                    [new ReviewPolicyLayerInput(ReviewPolicyLayering.RunLayer, "overrides", overrides, Strict: true,
                        MayLowerGates: ReviewPolicyService.IsPolicyAdmin(reads, viewer), Detail: $"Case '{c.Name}' run overrides")]);
            // GitHub #159: a stored credential must be active, allowed for every case's repo and usable by whoever starts the eval.
            if (ReviewCredentialSettings.IsStored(credentialProfile))
            {
                try
                {
                    await reviews.CheckStoredCredentialAsync(credentialProfile, c.Repo, viewer.Login, chosenByRun: true, ct);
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
            modelCache = ReviewModelCacheDirectives.Normalize(request.ModelCache ?? definition?.ModelCache);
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

        // GitHub #387: the classifier each reply-intent case runs with, refused before any case starts when its chain is not configured.
        var classifiers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var c in cases.Where(c => c.ReplyIntent is not null))
            classifiers[c.Name] = System.Text.Json.JsonSerializer.Serialize(
                await ReplyIntentOfAsync(c, policyOverrides, activation is null ? definition?.DecisionChain : null, ct), ReviewWalk.Json);

        var evalId = activation?.EvalId ?? NewEvalId();
        var variantLabel = activation is { Candidate: true } ? "activation-" + evalId : variant?.Name;
        // GitHub #294: the runs to make and what the cache is expected to serve of them, read before any of them exists.
        var planned = plan.SelectMany(p => Enumerable.Range(1, p.Repeats).Select(r => (p.Case.Name, r))).ToList();
        var cacheOptions = cacheSettings?.Value ?? new ReviewModelCacheSettings();
        var history = await Evals.LatestCaseRunsAsync(suite, cases.Select(c => c.Name).ToList(), variantLabel, cacheOptions.NormalizedEpoch,
            Cache.ReviewModelCacheKey.SchemaVersion, Now(), ct);
        // GitHub #390: the start's own layer files and bundles against each earlier run's, and the suite's spend ceiling.
        var cachePreview = ReviewEvalCachePreviews.Estimate(planned, history, cacheOptions.NormalizedMode != ReviewModelCacheModes.Off,
            modelCache ?? ReviewModelCacheDirectives.Use, refreshNodes, Cache.ReviewEngineVersion.Current, runOverrides, evalSettings?.Value.MaxSuiteUsd);
        var previewed = new ReviewEvalPreview(suite, variantLabel, planned.Select(p => new ReviewEvalPreviewRun(p.Name, p.r)).ToList(), cachePreview);
        if (preview)
            return (null, previewed);

        var started = new List<ReviewEvalStartedCase>();
        var asked = new List<Domain.Entities.ReviewEvalReplyRun>();
        foreach (var (c, caseRepeats) in plan)
        {
            if (c.ReplyIntent is not null)
            {
                var now = Now();
                for (var repeat = 1; repeat <= caseRepeats; repeat++)
                {
                    asked.Add(new Domain.Entities.ReviewEvalReplyRun
                    {
                        Id = Guid.NewGuid(), EvalId = evalId, Suite = suite, Case = c.Name, Variant = variantLabel, Repeat = repeat,
                        Status = Domain.Enums.ReviewRunStatus.Queued, CaseSnapshot = c.SourceText!, CaseHash = c.SourceHash!, SettingsJson = classifiers[c.Name],
                        ModelCache = modelCache, CredentialProfile = credentialProfile, RequestedBy = viewer.Login, CreatedAt = now, UpdatedAt = now,
                    });
                    started.Add(new(c.Name, null, repeat));
                }

                continue;
            }

            for (var repeat = 1; repeat <= caseRepeats; repeat++)
            {
                // GitHub #165: each case run carries its eval labels, and the variant's check set, chains and reviewer routing.
                var run = await reviews.CreateRunAsync(
                    new CreateReviewRunRequest(c.Host, c.Repo, c.PrNumber, c.BaseSha, c.HeadSha, DryRun: true,
                        WorkflowRevisionId: activation?.WorkflowRevisionId ?? definition?.WorkflowRevisionId ?? c.WorkflowRevisionId,
                        CliProfile: CliProfileOf(c), ModelCache: modelCache, CredentialProfile: credentialProfile,
                        PolicyOverrides: policyOverrides?.DeepClone().AsObject()),
                    ReviewEvals.Trigger(evalId, suite, c.Name), null, repositoryKey: null, ct, candidate,
                    // GitHub #206: the case as it is now, so the eval is scored against what was asked, not a later edit.
                    evalLabel: new ReviewRunEvalLabel(evalId, suite, c.Name, variantLabel, repeat, runOverrides, c.SourceText, c.SourceHash));
                started.Add(new(c.Name, run.Id, repeat));
            }
        }

        if (asked.Count > 0)
        {
            await ReplyStore.AddAsync(asked, ct);
            replySignal?.Wake();
        }

        return (new(evalId, suite, started, variantLabel, cachePreview), previewed);
    }

    private IReviewReplyIntentEvalStore ReplyStore => replyStore
        ?? throw new NotFoundException("Review eval store", "evals", "Reply-intent cases need the database.");

    /// <summary>
    /// GitHub #387: <c>Review:Policy:ReplyIntent</c> as a reply-intent case runs with it: the instance's policy, the case's repo entry and stored
    /// org layer, an activation's held policy change, and the start's or variant's overrides; <paramref name="chain"/> (the variant's decision
    /// chain) wins over all. The repository's own policy file and its team lookup are left out: they are read from the code host.
    /// </summary>
    private async Task<ReviewReplyIntentSettings> ReplyIntentOfAsync(ReviewEvalCase c, System.Text.Json.Nodes.JsonObject? overrides, string? chain, CancellationToken ct)
    {
        // A held org or team change is what the activation tests, so every case reads that layer whatever repository it names.
        var held = activationInputs?.Policy;
        var repo = held?.Scope == ReviewPolicyLayering.OrgLayer ? $"{held.Key}/{c.Repo[(c.Repo.LastIndexOf('/') + 1)..]}" : c.Repo;
        var team = held?.Scope == ReviewPolicyLayering.TeamLayer ? held.Key : "";
        var graph = held?.Scope == ReviewPolicyLayering.GraphLayer ? held.Key : null;
        var settings = policyResolver is null
            ? (policy?.Value ?? new ReviewPolicySettings()).ForRepo(repo).Policy
            : ReviewPolicyLayering.ToSettings((await policyResolver.ResolveAsync(new ReviewPolicyResolver.Context(c.Host, repo, WorkflowName: graph,
                RunOverrides: overrides, MayLowerGates: ReviewPolicyService.IsPolicyAdmin(reads, viewer), Team: team), ct)).Policy).ForRepo(repo).Policy;
        var classifier = settings.ReplyIntent ?? new ReviewReplyIntentSettings();
        if (chain is not null)
            classifier.Chain = chain;
        if (classifier.Enabled && decisionSettings?.Value.Chains is { } chains && !(chains.TryGetValue(classifier.Chain, out var entries) && entries.Count > 0))
            throw new ValidationException("chain", $"Case '{c.Name}': decision chain '{classifier.Chain}' (Review:Policy:ReplyIntent:Chain) is not configured (Review:Decisions:Chains).");
        if (ReviewReplyJudge.Applies(classifier) && decisionSettings?.Value.Chains is { } judges && !(judges.TryGetValue(classifier.Judge!.Chain, out var judging) && judging.Count > 0))
            throw new ValidationException("chain", $"Case '{c.Name}': decision chain '{classifier.Judge.Chain}' (Review:Policy:ReplyIntent:Judge:Chain) is not configured (Review:Decisions:Chains).");
        return classifier;
    }

    /// <summary>GitHub #387: the suite's cases that review; an artifact bundle holds review runs, so it is graded on these.</summary>
    private IReadOnlyList<ReviewEvalCase> LoadReviewCases(string suite) => LoadSuite(suite).Where(c => c.ReplyIntent is null).ToList();

    /// <summary>GitHub #294: the eval's refresh nodes, trimmed and distinct: workflow node ids, at most <see cref="MaxRefreshNodes"/>.</summary>
    private static IReadOnlyList<string> RefreshNodes(IReadOnlyList<string>? nodes)
    {
        if (nodes is not { Count: > 0 })
            return [];
        var ids = nodes.Select(n => (n ?? "").Trim()).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count > MaxRefreshNodes || ids.Any(id => !System.Text.RegularExpressions.Regex.IsMatch(id, "^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$")))
            throw new ValidationException("modelCacheRefresh",
                $"modelCacheRefresh lists at most {MaxRefreshNodes} workflow node ids (letters, digits, '-' and '_'), such as reviewer or verify.");
        return ids;
    }

    private static string NewEvalId() => Guid.NewGuid().ToString("N")[..12];

    /// <summary>
    /// GitHub #165: a variant's run overrides must name things that exist: an instance checks folder on this server, configured
    /// decision and completion chains, and reviewer routes that pass the <c>Review:Reviewers</c> checks (one model each, a known
    /// tier, a safe CLI profile, a configured chain).
    /// </summary>
    private void ValidateRunOverrides(ReviewRunOverrides overrides)
    {
        if (overrides.ChecksFolder is { } folder && (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder)))
            throw new ValidationException("checksFolder", $"Checks folder '{folder}' is not an existing absolute folder on this server.");
        if (overrides.CheckIds is { } ids && (ids.Count > 500 || ids.Any(id => string.IsNullOrWhiteSpace(id) || id.Length > 200)))
            throw new ValidationException("checkIds", "checkIds lists at most 500 non-blank check ids.");
        // GitHub #174: candidate layer bundles name a known layer and something to read differently, one candidate per layer
        // (per facet for facets).
        if (overrides.Bundles is { Count: > 0 } bundles)
        {
            if (bundles.Count > 20)
                throw new ValidationException("bundles", "bundles lists at most 20 layer candidates.");
            if (bundles.Select(b => b.Problem()).OfType<string>().FirstOrDefault() is { } bundleProblem)
                throw new ValidationException("bundles", bundleProblem);
            if (bundles.GroupBy(b => (b.Kind, b.Kind == Layers.ReviewLayerKinds.Facet ? b.Name?.Trim() : null)).FirstOrDefault(g => g.Count() > 1) is { } twice)
                throw new ValidationException("bundles", $"bundles names the {twice.Key.Kind} layer{(twice.Key.Item2 is { } facet ? $" {facet}" : "")} more than once.");
        }

        // GitHub #192: candidate files name a repo, team or org layer and a bundle file, each at most once.
        if (overrides.Files is { Count: > 0 } files)
        {
            if (files.Count > 20)
                throw new ValidationException("files", "files lists at most 20 candidate layer files.");
            if (files.Select(f => f.Problem()).OfType<string>().FirstOrDefault() is { } fileProblem)
                throw new ValidationException("files", fileProblem);
            if (files.GroupBy(f => (f.Kind, f.Path!.Trim())).FirstOrDefault(g => g.Count() > 1) is { } twice)
                throw new ValidationException("files", $"files names {twice.Key.Kind}:{twice.Key.Item2} more than once.");
        }

        // GitHub #175: the variant's team is org/team, its facets are facet names, and none is both forced and excluded.
        if (overrides.LayerSelection?.Problem() is { } selectionProblem)
            throw new ValidationException("layerSelection", selectionProblem);

        // GitHub #172: the context plan's mode for the case runs.
        if (overrides.ContextPlanMode is { } planMode && !ReviewContextPlanSettings.TryParseMode(planMode, out _))
            throw new ValidationException("contextPlanMode", $"Context plan mode '{planMode}' is not off, rules or model.");
        // GitHub #275: the per-group prefetch arms of the A/B.
        if (overrides.ContextPrefetchMode is { } prefetchMode && !ReviewContextPrefetchSettings.TryParseMode(prefetchMode, out _))
            throw new ValidationException("contextPrefetchMode", $"Context prefetch mode '{prefetchMode}' is not off, rules or model.");
        if (overrides.ContextPrefetchPlacement is { } placement && !ReviewContextPrefetchSettings.TryParsePlacement(placement, out _))
            throw new ValidationException("contextPrefetchPlacement", $"Context prefetch placement '{placement}' is not auto, group or shared.");
        if (overrides.ContextPrefetchGroupTokens is < 1_000 or > 200_000)
            throw new ValidationException("contextPrefetchGroupTokens", "contextPrefetchGroupTokens must be between 1000 and 200000.");
        if (overrides.ContextPrefetchMinPullRequests is < 1 or > 100)
            throw new ValidationException("contextPrefetchMinPullRequests", "contextPrefetchMinPullRequests must be between 1 and 100.");
        // GitHub #275 follow-up: the A/B's next arms: gate the rule on use, and fewer files per group.
        if (overrides.ContextPrefetchEvidence is { } evidence && !ReviewContextPrefetchSettings.TryParseEvidence(evidence, out _))
            throw new ValidationException("contextPrefetchEvidence", $"Context prefetch evidence '{evidence}' is not opened or used.");
        if (overrides.ContextPrefetchMaxItemsPerGroup is < 1 or > 50)
            throw new ValidationException("contextPrefetchMaxItemsPerGroup", "contextPrefetchMaxItemsPerGroup must be between 1 and 50.");
        if (overrides.ContextPlanSharedTokens is < 1_000 or > 500_000)
            throw new ValidationException("contextPlanSharedTokens", "contextPlanSharedTokens must be between 1000 and 500000.");
        // GitHub #173: the A/B reviewer transport is a known one, and an api arm has an endpoint it can call.
        if (overrides.ReviewerTransport is { } transport)
        {
            if (ReviewAgentTransports.Normalize(transport) is not { } known)
                throw new ValidationException("reviewerTransport", $"Reviewer transport '{transport}' is not cli, api or delegation.");
            var agents = agentSettings?.Value ?? new ReviewAgentSettings();
            if (known == ReviewAgentTransports.Api && agents.Api.Problems($"{ReviewAgentSettings.SectionName}:Api") is { Count: > 0 } apiProblems)
                throw new ValidationException("reviewerTransport", $"The api reviewer transport cannot call: {string.Join(" ", apiProblems)}");
        }
        // GitHub #173 follow-up: the api reviewers' tool-loop arm of the A/B is a known mode.
        if (overrides.ReviewerToolLoop is { } toolLoop && ReviewApiToolLoops.Normalize(toolLoop) is null)
            throw new ValidationException("reviewerToolLoop",
                $"Reviewer tool loop '{toolLoop}' is not {ReviewApiToolLoops.Off}, {ReviewApiToolLoops.Plan} or {ReviewApiToolLoops.On}.");
        // GitHub #270, #342: the reviewer session arm of the A/B is per-group, shared or fork.
        if (overrides.ReviewerSession is { } session && ReviewReviewerSettings.ParseSession(session) is null)
            throw new ValidationException("reviewerSession", $"Reviewer session '{session}' is not {ReviewReviewerSettings.SessionPerGroup}, "
                + $"{ReviewReviewerSettings.SessionShared} or {ReviewReviewerSettings.SessionFork}.");
        if (overrides.DecisionChain is { } decision && decisionSettings?.Value.Chains is { } decisions
            && !(decisions.TryGetValue(decision, out var entries) && entries.Count > 0))
            throw new ValidationException("decisionChain", $"Decision chain '{decision}' is not configured (Review:Decisions:Chains).");
        bool CompletionConfigured(string chain) => completionSettings?.Value.Chains is not { } chains
            || (chains.TryGetValue(chain, out var entries) && entries.Count > 0);
        if (overrides.CompletionChain is { } completion && !CompletionConfigured(completion))
            throw new ValidationException("completionChain", $"Completion chain '{completion}' is not configured (Review:Completions:Chains).");
        if (overrides.Reviewers is { IsEmpty: false } routes)
        {
            var problems = ReviewReviewerSettingsValidator.Problems(new ReviewReviewerSettings
            {
                Categories = new(routes.Categories, StringComparer.OrdinalIgnoreCase), Paths = new(routes.Paths, StringComparer.Ordinal),
                ChainFallback = routes.ChainFallback,
            }, agentSettings?.Value ?? new ReviewAgentSettings()).ToList();
            problems.AddRange(routes.Categories.Concat(routes.Paths)
                .Where(r => r.Value.Chain is { Length: > 0 } chain && !CompletionConfigured(chain))
                .Select(r => $"reviewers '{r.Key}': completion chain '{r.Value.Chain}' is not configured (Review:Completions:Chains)."));
            if (problems.Count > 0)
                throw new ValidationException("reviewers", string.Join(" ", problems));
            // GitHub #179: a variant's category route may not go below the instance's minimum tier for that category (the runs would
            // raise it anyway; a write that tries is refused with the guard and the layer that set it).
            var tiers = (agentSettings?.Value ?? new ReviewAgentSettings()).EffectiveTiers;
            var guards = Layers.ReviewGuardSet.From(settings.Value.Layers, []);
            var below = guards.Rules.Where(r => r.Rule == Layers.ReviewGuardRules.MinModelTier && r.Scope == "categories")
                .SelectMany(r => routes.Categories.Where(c => string.Equals(c.Key, r.Target, StringComparison.OrdinalIgnoreCase))
                    .Select(c => (Rule: r, Route: c.Value)))
                .Where(x => Layers.ReviewModelTiers.Rank(x.Route.Tier is { Length: > 0 } ? Checks.ReviewModelChoice.TierKind
                        : x.Route.Chain is { Length: > 0 } ? Checks.ReviewModelChoice.ChainKind : Checks.ReviewModelChoice.ProfileKind,
                    x.Route.Tier ?? x.Route.Chain ?? x.Route.Profile, tiers) < Layers.ReviewModelTiers.Rank(x.Rule.Tier, tiers))
                .Select(x => $"reviewers '{x.Rule.Target}' routes below the minimum tier {x.Rule.Tier} set by {x.Rule.Layer} ({x.Rule.Describe()}).")
                .ToList();
            if (below.Count > 0)
                throw new ValidationException("reviewers", string.Join(" ", below));
        }
    }

    // ---- GitHub #165: named variants ----

    public async Task<IReadOnlyList<ReviewEvalVariantDto>> ListVariantsAsync(CancellationToken ct)
    {
        RequireInstanceScope();
        return (await Evals.ListVariantsAsync(ct)).Select(ReviewEvalVariantDto.From).ToList();
    }

    public async Task<ReviewEvalVariantDto> GetVariantAsync(string name, CancellationToken ct)
    {
        RequireInstanceScope();
        return ReviewEvalVariantDto.From(await Evals.FindVariantAsync((name ?? "").Trim(), ct)
            ?? throw new NotFoundException("Review eval variant", name ?? ""));
    }

    /// <summary>
    /// Creates a variant or writes its next revision (<paramref name="routeName"/> from <c>PUT .../variants/{name}</c>, else the
    /// body's name). Every field is checked now: the cache directive, the CLI profile, the checks folder, the chains, the reviewer
    /// routes and the policy overrides' schema; repo-bound checks (credential profile, policy guards per repo, the workflow revision)
    /// run again for each case when an eval starts.
    /// </summary>
    public async Task<ReviewEvalVariantDto> SaveVariantAsync(string? routeName, ReviewEvalVariantRequest request, CancellationToken ct)
    {
        RequireInstanceScope();
        var name = (routeName ?? request.Name ?? "").Trim();
        if (routeName is not null && !string.IsNullOrWhiteSpace(request.Name) && request.Name.Trim() != name)
            throw new ValidationException("name", "The body's name differs from the route's.");
        if (!ReviewEvals.IsSlug(name) || name.Length > 64)
            throw new ValidationException("name", "A variant needs a short slug name (letters, digits, '.', '_' or '-'; at most 64 characters).");
        if (request.Description is { Length: > 1000 })
            throw new ValidationException("description", "The description is at most 1000 characters.");

        var definition = request.ToDefinition();
        try
        {
            ReviewModelCacheDirectives.Normalize(definition.ModelCache);
        }
        catch (ArgumentException ex)
        {
            throw new ValidationException("modelCache", ex.Message);
        }
        if (ReviewCliProfiles.Problem($"Variant '{name}' cliProfile", definition.CliProfile) is { } cliProblem)
            throw new ValidationException("cliProfile", cliProblem);
        if (definition.RunOverrides() is { } runOverrides)
            ValidateRunOverrides(runOverrides);
        if (definition.PolicyOverrides is { Count: > 0 } overrides)
            ReviewPolicyLayering.Resolve(policy?.Value ?? new ReviewPolicySettings(), null,
                [new ReviewPolicyLayerInput(ReviewPolicyLayering.RunLayer, "overrides", overrides, Strict: true,
                    MayLowerGates: ReviewPolicyService.IsPolicyAdmin(reads, viewer), Detail: $"Variant '{name}' policy overrides")]);

        try
        {
            return ReviewEvalVariantDto.From(await Evals.SaveVariantAsync(name, string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
                definition.ToJson(), viewer.Login, Now(), request.ExpectedRevision, ct));
        }
        catch (InvalidOperationException ex)
        {
            throw new ConflictException(ex.Message, "review_eval_variant_changed");
        }
    }

    public async Task DeleteVariantAsync(string name, CancellationToken ct)
    {
        RequireInstanceScope();
        if (!await Evals.DeleteVariantAsync((name ?? "").Trim(), ct))
            throw new NotFoundException("Review eval variant", name ?? "");
    }

    // ---- GitHub #165 follow-up: a layer bundle at a ref against the current pin ----

    /// <summary>
    /// Stores a variant pointing one layer (org, a team or a facet) at a branch or commit of its bundle repo (another repo or folder), and
    /// starts the suite (default <c>Review:Layers:EvidenceSuite</c>, the golden set) twice: once as configured (the current pin) and once with
    /// that variant. The variant, the suite and the repeats are checked before anything is stored or started.
    /// </summary>
    public async Task<Layers.ReviewLayerCandidateEvalStarted> StartLayerCandidateAsync(Layers.ReviewLayerCandidateEvalRequest request, CancellationToken ct)
    {
        RequireInstanceScope();
        var candidate = request.Candidate();
        if (candidate.Problem() is { } problem)
            throw new ValidationException("layer", problem);
        var suite = string.IsNullOrWhiteSpace(request.Suite) ? settings.Value.Layers.EffectiveEvidenceSuite : request.Suite.Trim();
        if (LoadSuite(suite).Count == 0)
            throw new ValidationException("suite", $"Suite '{suite}' has no cases.");
        if (request.Repeats is < 1 or > MaxRepeats)
            throw new ValidationException("repeats", $"repeats is 1 to {MaxRepeats}.");
        var name = string.IsNullOrWhiteSpace(request.Variant) ? Layers.ReviewLayerCandidateEvals.VariantName(candidate) : request.Variant.Trim();
        var description = string.IsNullOrWhiteSpace(request.Description)
            ? $"Layer candidate (GitHub #165): {Layers.ReviewLayerCandidateEvals.Describe(candidate)}, against the current pin."
            : request.Description.Trim();
        var modelCache = request.ModelCache ?? ReviewModelCacheDirectives.Use;
        await SaveVariantAsync(name, new ReviewEvalVariantRequest
        {
            Description = description.Length <= 1000 ? description : description[..1000], ModelCache = modelCache, Bundles = [candidate],
        }, ct);
        var baseline = await StartAsync(new ReviewEvalStartRequest(suite, ModelCache: modelCache, Repeats: request.Repeats), ct);
        var started = await StartAsync(new ReviewEvalStartRequest(suite, ModelCache: modelCache, Variant: name, Repeats: request.Repeats), ct);
        return new Layers.ReviewLayerCandidateEvalStarted(name, suite, candidate, baseline.EvalId, started.EvalId,
            $"/api/review-evals/compare?evals={baseline.EvalId},{started.EvalId}",
            $"/api/review-evals/layer-candidates/{started.EvalId}?baseline={baseline.EvalId}");
    }

    /// <summary>
    /// A layer candidate's eval against the current pin's (<paramref name="baselineEvalId"/>): pending while a case run is, then the decision
    /// (a must-find or must-not-post that held at the pin and fails with the candidate regresses it), the rows and the table.
    /// </summary>
    public async Task<Layers.ReviewLayerCandidateEvalResult> LayerCandidateAsync(string candidateEvalId, string? baselineEvalId, string? title,
        CancellationToken ct)
    {
        RequireInstanceScope();
        if (string.IsNullOrWhiteSpace(baselineEvalId))
            throw new ValidationException("baseline", "Name the current pin's eval: baseline=<evalId>.");
        var baseline = await ScoreAsync(baselineEvalId.Trim(), null, ct);
        var candidate = await ScoreAsync((candidateEvalId ?? "").Trim(), null, ct);
        if (!string.Equals(baseline.Suite, candidate.Suite, StringComparison.Ordinal))
            throw new ValidationException("baseline", $"Eval {baseline.EvalId} is of suite '{baseline.Suite}', not '{candidate.Suite}'.");
        var variant = evalStore is null ? null
            : (await evalStore.EvalRunsAsync(candidate.EvalId, ct)).Select(r => r.Variant).FirstOrDefault(v => v is not null);
        var label = variant is null ? $"eval {candidate.EvalId}" : $"variant {variant}";
        return Layers.ReviewLayerCandidateEvals.Result(baseline, candidate, label,
            string.IsNullOrWhiteSpace(title) ? $"Layer candidate on suite {candidate.Suite} against the current pin (GitHub #165)" : title.Trim());
    }

    // ---- GitHub #165: the eval list, N-way comparison and imports ----

    /// <summary>
    /// The most recently started evals (local and imported), newest first, optionally of one suite or variant: id, suite, variant,
    /// when it started, its status, how many case runs are done, its cost and its headline score (passed cases and recall).
    /// </summary>
    public async Task<IReadOnlyList<ReviewEvalSummaryDto>> ListAsync(string? suite, string? variant, int? limit, CancellationToken ct)
    {
        RequireInstanceScope();
        var take = Math.Clamp(limit ?? 25, 1, 100);
        suite = string.IsNullOrWhiteSpace(suite) ? null : suite.Trim();
        variant = string.IsNullOrWhiteSpace(variant) ? null : variant.Trim();
        var rows = await Evals.RecentEvalRunsAsync(suite, variant, take, ct);
        var imports = await Evals.RecentImportsAsync(suite, variant, take, ct);
        var list = new List<ReviewEvalSummaryDto>();
        foreach (var eval in rows.GroupBy(r => r.EvalId))
        {
            var runs = eval.ToList();
            // GitHub #206: scored against the cases as the eval started, saying how many have changed since.
            var score = await TryScoreAsync(() => ScoreRowsAsync(eval.Key, runs[0].Suite, runs, ct));
            var done = runs.Count(r => r.Status is not (ReviewRunStatus.Queued or ReviewRunStatus.Running));
            list.Add(new ReviewEvalSummaryDto(eval.Key, runs[0].Suite, runs[0].Variant, false, null, runs.Min(r => r.StartedAt),
                done == runs.Count ? "done" : "running", runs.Count, done, runs.Max(r => r.Repeat), runs.Sum(r => r.CostUsd),
                score?.Passed, score?.Failed, score?.Recall, score?.Noise) { CasesChanged = score?.CasesChanged });
        }

        foreach (var import in imports)
        {
            var score = await TryScoreAsync(() => Task.FromResult(GradeImport(import, useCurrent: false)));
            list.Add(new ReviewEvalSummaryDto(import.EvalId, import.Suite, import.Variant, true, import.Source, import.ImportedAt, "imported",
                import.Cases, import.Cases, 1, import.CostUsd, score?.Passed, score?.Failed, score?.Recall, score?.Noise) { CasesChanged = score?.CasesChanged });
        }

        return list.OrderByDescending(e => e.StartedAt).Take(take).ToList();
    }

    private static async Task<ReviewEvalScore?> TryScoreAsync(Func<Task<ReviewEvalScore>> score)
    {
        try
        {
            return await score();
        }
        catch (Exception ex) when (ex is NotFoundException or ValidationException)
        {
            // The suite folder is gone or no longer reads: the eval is listed without a headline.
            return null;
        }
    }

    /// <summary>
    /// GitHub #165: N evals of one suite (2 to <see cref="MaxCompared"/>, local or imported), variants by case: recall, must-not-post
    /// failures, noise and cost per cell as mean and range over repeats, and every expectation's outcome in each run with the
    /// finding it matched, for a drill-down to the finding and its transcript.
    /// </summary>
    public async Task<ReviewEvalComparison> CompareAsync(string? evals, CancellationToken ct)
    {
        RequireInstanceScope();
        var ids = ComparedIds(evals);
        string? suite = null;
        // GitHub #206: each eval is scored against its own cases as it started; the rows are every case any of them scored.
        var caseNames = new SortedSet<string>(StringComparer.Ordinal);
        var inputs = new List<ReviewEvalComparisonInput>();
        foreach (var id in ids)
        {
            if (evalStore is not null && await evalStore.FindImportAsync(id, ct) is { } import)
            {
                SameSuite(ref suite, import.Suite, id);
                var bundle = ReadBundle(import);
                var states = bundle.Cases.ToDictionary(c => c.Case, c => c.State, StringComparer.Ordinal);
                var importCases = ImportCases(import, bundle, useCurrent: false);
                caseNames.UnionWith(importCases.Select(c => c.Case.Name));
                inputs.Add(new ReviewEvalComparisonInput(id, import.Variant, true, import.Source,
                    importCases.Select(c => new ReviewEvalScoredRun(c.Case.Name, 1,
                        Labelled(ReviewEvals.Score(c.Case, states.GetValueOrDefault(c.Case.Name)), c))).ToList()));
                continue;
            }

            var (evalSuite, tagged) = await EvalRunsAsync(id, ct);
            SameSuite(ref suite, evalSuite, id);
            var cases = CasesToScore(evalSuite, Snapshots(tagged), tagged.Select(t => t.Case).ToList(), useCurrent: false);
            caseNames.UnionWith(cases.Select(c => c.Case.Name));
            var byName = cases.ToDictionary(c => c.Case.Name, StringComparer.Ordinal);
            var pairs = tagged.Where(t => byName.ContainsKey(t.Case)).Select(t => (t.RunId, Case: byName[t.Case].Case)).ToList();
            var scores = await ScoreRunsAsync(pairs, Replies(tagged), ct);
            var runs = tagged.Where(t => byName.ContainsKey(t.Case))
                .Select(t => new ReviewEvalScoredRun(t.Case, t.Repeat, Labelled(scores[t.RunId], byName[t.Case]))).ToList();
            runs.AddRange(cases.Where(c => runs.All(r => r.Case != c.Case.Name))
                .Select(c => new ReviewEvalScoredRun(c.Case.Name, 1, Labelled(ReviewEvals.Score(c.Case, null), c))));
            inputs.Add(new ReviewEvalComparisonInput(id, tagged.Select(t => t.Variant).FirstOrDefault(v => v is not null), false, null, runs));
        }

        return ReviewEvalComparisons.Build(suite!, caseNames.ToList(), inputs);
    }

    /// <summary>
    /// GitHub #165: the trace diff (#130) across N evals of one suite: for each case, each eval's first run of it, aligned by
    /// (iteration, node id, item key). An imported eval has no stored trace, so its side is empty.
    /// </summary>
    public async Task<ReviewEvalTraceMultiDiff> TraceDiffManyAsync(string? evals, CancellationToken ct)
    {
        RequireInstanceScope();
        var ids = ComparedIds(evals);
        string? suite = null;
        var perEval = new List<Dictionary<string, Guid>>();
        foreach (var id in ids)
        {
            if (evalStore is not null && await evalStore.FindImportAsync(id, ct) is { } import)
            {
                SameSuite(ref suite, import.Suite, id);
                perEval.Add(new Dictionary<string, Guid>(StringComparer.Ordinal));
                continue;
            }

            var (evalSuite, tagged) = await EvalRunsAsync(id, ct);
            SameSuite(ref suite, evalSuite, id);
            perEval.Add(CaseRuns(Reviewed(tagged)));
        }

        var scope = reads.ScopeFor(viewer);
        var cases = new List<ReviewEvalTraceMultiDiffCase>();
        foreach (var name in perEval.SelectMany(p => p.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var runs = new List<Domain.Entities.ReviewRun?>();
            foreach (var map in perEval)
                runs.Add(map.TryGetValue(name, out var runId) ? await store.FindRunAsync(scope, runId, ReviewRunGraph.Detail, tracked: false, ct) : null);
            cases.Add(new ReviewEvalTraceMultiDiffCase(name, runs.Select(r => r?.Id).ToList(), ReviewTraceDiffMapper.DiffMany(runs)));
        }

        return new ReviewEvalTraceMultiDiff(suite!, ids, cases);
    }

    private static IReadOnlyList<string> ComparedIds(string? evals)
    {
        var ids = (evals ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count is < 2 or > MaxCompared)
            throw new ValidationException("evals", $"Compare 2 to {MaxCompared} eval ids (evals=a,b,c).");
        return ids;
    }

    private static void SameSuite(ref string? suite, string evalSuite, string evalId)
    {
        if (suite is not null && !string.Equals(suite, evalSuite, StringComparison.Ordinal))
            throw new ValidationException("evals", $"Eval {evalId} is of suite '{evalSuite}', not '{suite}'; compare evals of one suite.");
        suite = evalSuite;
    }

    /// <summary>
    /// GitHub #165: imports a run made elsewhere (its eval artifact bundle) into a new eval, so it is listed, scored and compared
    /// beside local evals. The bundle must be of a suite this instance has, and name at least one of its cases.
    /// </summary>
    public async Task<ReviewEvalImportedEval> ImportBundleAsync(ReviewEvalImportBundleRequest request, CancellationToken ct)
    {
        RequireInstanceScope();
        var bundle = request.Bundle ?? throw new ValidationException("bundle", "Supply the eval artifact bundle to import.");
        var suite = (bundle.Suite ?? "").Trim();
        var variant = string.IsNullOrWhiteSpace(request.Variant) ? null : request.Variant.Trim();
        var source = string.IsNullOrWhiteSpace(request.Source) ? null : request.Source.Trim();
        if (variant is not null && (!ReviewEvals.IsSlug(variant) || variant.Length > 64))
            throw new ValidationException("variant", "A variant label is a short slug (at most 64 characters).");
        if (source is { Length: > 200 })
            throw new ValidationException("source", "The source is at most 200 characters.");
        if (bundle.Cases is null || bundle.Cases.Any(c => c?.State is null || string.IsNullOrWhiteSpace(c.Case)))
            throw new ValidationException("bundle", "Every bundle case needs a case name and its run state.");
        var cases = LoadReviewCases(suite);
        if (!bundle.Cases.Any(b => cases.Any(c => c.Name == b.Case)))
            throw new ValidationException("bundle", $"The bundle names none of suite '{suite}''s cases.");
        var bundled = bundle with { Suite = suite };
        var evalId = NewEvalId();
        var score = ReviewEvalArtifactReplay.Grade(bundled with { EvalId = evalId }, cases);
        var sourceEvalId = string.IsNullOrWhiteSpace(bundle.EvalId) ? null : bundle.EvalId.Trim();
        // GitHub #206: the cases the import was graded against (the whole suite, as the grade above), so a later edit does not change its score.
        var snapshots = cases.Where(c => c.SourceText is not null)
            .ToDictionary(c => c.Name, c => new ReviewEvalCaseSnapshot(c.SourceHash ?? ReviewEvals.CaseHash(c.SourceText!), c.SourceText!), StringComparer.Ordinal);
        var import = new Domain.Entities.ReviewEvalImport
        {
            Id = Guid.NewGuid(), EvalId = evalId, Suite = suite, Variant = variant, Source = source,
            SourceEvalId = sourceEvalId is { Length: > 64 } ? sourceEvalId[..64] : sourceEvalId,
            BundleJson = System.Text.Json.JsonSerializer.Serialize(bundled, ReviewWalk.Json), Cases = bundle.Cases.Count,
            CaseSnapshotsJson = snapshots.Count == 0 ? null : System.Text.Json.JsonSerializer.Serialize(snapshots, ReviewWalk.Json),
            CostUsd = bundle.Cases.Sum(c => c.State.CostUsd), ImportedBy = viewer.Login, ImportedAt = Now(),
        };
        await Evals.AddImportAsync(import, ct);
        return new ReviewEvalImportedEval(evalId, suite, variant, source, bundle.Cases.Count,
            snapshots.Count == 0 ? score : GradeImport(import, useCurrent: false));
    }

    private static ReviewEvalArtifactBundle ReadBundle(Domain.Entities.ReviewEvalImport import) =>
        System.Text.Json.JsonSerializer.Deserialize<ReviewEvalArtifactBundle>(import.BundleJson, ReviewWalk.Json)
        ?? throw new ValidationException("bundle", $"Import {import.EvalId} no longer reads.");

    /// <summary>GitHub #206: an import's cases as it was graded at import (or the current files: before GitHub #206, or on request).</summary>
    private IReadOnlyList<ReviewEvalScoredCase> ImportCases(Domain.Entities.ReviewEvalImport import, ReviewEvalArtifactBundle bundle, bool useCurrent)
    {
        var snapshots = import.CaseSnapshotsJson is { } json
            ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, ReviewEvalCaseSnapshot>>(json, ReviewWalk.Json)
              ?? new Dictionary<string, ReviewEvalCaseSnapshot>()
            : new Dictionary<string, ReviewEvalCaseSnapshot>();
        // The import was graded against the whole suite it snapshotted (a case without a bundled run scores as missing).
        return CasesToScore(import.Suite, snapshots, snapshots.Count > 0 ? snapshots.Keys.ToList() : bundle.Cases.Select(c => c.Case).ToList(), useCurrent);
    }

    private ReviewEvalScore GradeImport(Domain.Entities.ReviewEvalImport import, bool useCurrent)
    {
        var bundle = ReadBundle(import) with { EvalId = import.EvalId };
        ReviewEvalArtifactReplay.Check(bundle);
        var cases = ImportCases(import, bundle, useCurrent);
        var states = bundle.Cases.ToDictionary(entry => entry.Case, entry => entry.State, StringComparer.Ordinal);
        return ReviewEvals.Summarise(import.EvalId, bundle.Suite,
                cases.Select(c => Labelled(ReviewEvals.Score(c.Case, states.GetValueOrDefault(c.Case.Name)), c)).ToList())
            with { Expectations = SourceOf(cases, useCurrent) };
    }

    /// <summary>GitHub #206: the eval's expectations: <c>current</c> on request or when no case kept a snapshot, else <c>snapshot</c>.</summary>
    private static string SourceOf(IReadOnlyList<ReviewEvalScoredCase> cases, bool useCurrent) =>
        !useCurrent && cases.Any(c => c.Source == ReviewEvalCaseSources.Snapshot) ? ReviewEvalCaseSources.Snapshot : ReviewEvalCaseSources.Current;

    /// <summary>GitHub #206: each case's snapshot as its lowest repeat with one kept it.</summary>
    private static Dictionary<string, ReviewEvalCaseSnapshot> Snapshots(IEnumerable<EvalRun> tagged)
    {
        var map = new Dictionary<string, ReviewEvalCaseSnapshot>(StringComparer.Ordinal);
        foreach (var run in tagged.OrderBy(t => t.Repeat))
        {
            if (run.CaseSnapshot is { } text)
                map.TryAdd(run.Case, new ReviewEvalCaseSnapshot(run.CaseHash ?? ReviewEvals.CaseHash(text), text));
        }

        return map;
    }

    /// <summary>
    /// GitHub #206: the cases to score (<see cref="ReviewEvals.CasesToScore"/>). The suite's current files are read for "case changed";
    /// when they cannot be read the eval is still scored from its snapshots, and only a case that needs its current file fails as before.
    /// </summary>
    private IReadOnlyList<ReviewEvalScoredCase> CasesToScore(string suite, IReadOnlyDictionary<string, ReviewEvalCaseSnapshot> snapshots,
        IReadOnlyCollection<string> evalCases, bool useCurrent)
    {
        var needsCurrent = useCurrent || snapshots.Count == 0 || evalCases.Any(c => !snapshots.ContainsKey(c));
        IReadOnlyList<ReviewEvalCase>? current;
        if (needsCurrent)
            current = LoadSuite(suite);
        else
        {
            try
            {
                current = LoadSuite(suite);
            }
            catch (Exception ex) when (ex is NotFoundException or ValidationException)
            {
                current = null;
            }
        }

        try
        {
            return ReviewEvals.CasesToScore(current, snapshots, evalCases, useCurrent);
        }
        catch (InvalidOperationException ex)
        {
            throw new ValidationException("suite", ex.Message);
        }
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
        var run = await scoring.ImportRunAsync(new ReviewEvalRunRequest(request.RunId), ct)
            ?? throw new NotFoundException("Review run", request.RunId);
        var findings = await scoring.ImportFindingsAsync(run, ct);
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

    public Task<ReviewEvalScore> ScoreAsync(string evalId, string? baselineEvalId, CancellationToken ct) =>
        ScoreAsync(evalId, baselineEvalId, null, ct);

    /// <summary>
    /// The eval's score, optionally against a baseline eval. GitHub #206: each eval is scored against its cases as it started
    /// (<paramref name="expectations"/> <c>snapshot</c>, the default), or with <c>current</c> both against the suite's files now.
    /// </summary>
    public async Task<ReviewEvalScore> ScoreAsync(string evalId, string? baselineEvalId, string? expectations, CancellationToken ct)
    {
        RequireInstanceScope();
        bool useCurrent;
        try
        {
            useCurrent = ReviewEvalCaseSources.UseCurrent(expectations);
        }
        catch (ArgumentException ex)
        {
            throw new ValidationException("expectations", ex.Message);
        }

        var score = await ScoreOneAsync(evalId, useCurrent, ct);
        if (string.IsNullOrWhiteSpace(baselineEvalId))
            return score;
        var baseline = await ScoreOneAsync(baselineEvalId.Trim(), useCurrent, ct);
        return score with { BaselineEvalId = baseline.EvalId, Diff = ReviewEvals.Diff(score, baseline) };
    }

    public async Task<ReviewEvalArtifactBundle> ExportArtifactsAsync(string evalId, CancellationToken ct)
    {
        RequireInstanceScope();
        if (artifacts is not { Enabled: true })
            throw new NotFoundException("Review eval artifacts", evalId);

        // GitHub #165: one run per case (its first repeat), as the replay bundle holds one artifact per case.
        var (suite, tagged) = await EvalRunsAsync(evalId, ct);
        var cases = CaseRuns(Reviewed(tagged));
        var exclude = artifactSettings?.Value.ExcludePullRequestText == true;
        var entries = new List<ReviewEvalArtifactCase>();
        var ids = cases.Values.ToList();
        var runs = await scoring.ArtifactRunsAsync(ids, ct);
        foreach (var (name, runId) in cases.OrderBy(i => i.Key, StringComparer.Ordinal))
        {
            if (runs.GetValueOrDefault(runId) is { } run && ReviewEvalArtifactReplay.Location(run) is { } location
                && await ReviewEvalArtifactReplay.LoadAsync(artifacts, location, exclude, ct) is { } state)
                entries.Add(new(name, state));
        }
        if (entries.Count == 0)
            throw new NotFoundException("Review eval artifacts", evalId);
        return new(1, evalId, suite, entries);
    }

    public ReviewEvalScore Replay(ReviewEvalArtifactBundle bundle)
    {
        RequireInstanceScope();
        return ReviewEvalArtifactReplay.Grade(bundle, LoadReviewCases(bundle.Suite));
    }

    public ReviewEvalPackComparison ComparePacks(ReviewEvalPackComparisonRequest request)
    {
        RequireInstanceScope();
        if (request.Shared is null || request.UnitsPerCheck is null || request.Shared.Suite != request.UnitsPerCheck.Suite)
            throw new ValidationException("artifacts", "Supply shared and unitsPerCheck bundles for the same suite.");
        return ReviewEvalPackComparison.Build(request.Shared, request.UnitsPerCheck, LoadReviewCases(request.Shared.Suite));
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
        var runs = CaseRuns(Reviewed(tagged));
        var baselineRuns = CaseRuns(Reviewed(baselineTagged));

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
            CacheMisses = await Cache.ReviewModelCacheExplainer.MissesAsync(scoring.CacheReads, tagged.Select(t => t.RunId).ToList(), ct),
            BaselineCacheMisses = await Cache.ReviewModelCacheExplainer.MissesAsync(scoring.CacheReads, baselineTagged.Select(t => t.RunId).ToList(), ct),
        };
    }

    /// <summary>Each case's first run (its lowest repeat).</summary>
    private static Dictionary<string, Guid> CaseRuns(IReadOnlyList<EvalRun> tagged)
    {
        var map = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var run in tagged.OrderBy(t => t.Repeat))
            map.TryAdd(run.Case, run.RunId);
        return map;
    }

    /// <summary>
    /// GitHub #165: one case run of an eval: its case, repeat and variant label. GitHub #206: and the case's text and hash as the eval
    /// started (null for runs before it, and on a host without the eval store).
    /// </summary>
    private readonly record struct EvalRun(Guid RunId, string Case, int Repeat, string? Variant, string? CaseSnapshot = null, string? CaseHash = null,
        ReviewEvalRunRow? Reply = null);

    /// <summary>GitHub #387: the case runs that are review runs, with traces and artifacts.</summary>
    private static IReadOnlyList<EvalRun> Reviewed(IReadOnlyList<EvalRun> tagged) => tagged.Where(t => t.Reply is null).ToList();

    private static Dictionary<Guid, ReviewEvalRunRow> Replies(IReadOnlyList<EvalRun> tagged) =>
        tagged.Where(t => t.Reply is not null).ToDictionary(t => t.RunId, t => t.Reply!);

    /// <summary>
    /// The eval's suite and its case runs, read from the runs' eval labels (GitHub #165; the migration labelled older eval runs from
    /// their triggers), or from the runs' first-iteration triggers on a host without the eval store; 404 when no run belongs to it.
    /// </summary>
    private async Task<(string Suite, IReadOnlyList<EvalRun> Runs)> EvalRunsAsync(string evalId, CancellationToken ct)
    {
        if (evalStore is not null)
        {
            var rows = await evalStore.EvalRunsAsync(evalId, ct);
            if (rows.Count == 0)
                throw new NotFoundException("Review eval", evalId, $"No runs belong to eval {evalId}.");
            return (rows[0].Suite, rows.Select(Tagged).ToList());
        }

        var prefix = ReviewEvals.TriggerPrefix + evalId + ":";
        var iterations = await scoring.FirstIterationsAsync(prefix, ct);
        if (iterations.Count == 0)
            throw new NotFoundException("Review eval", evalId, $"No runs belong to eval {evalId}.");

        var tagged = iterations.Select(i => (i.RunId, Tag: ReviewEvals.ParseTrigger(i.Trigger))).Where(i => i.Tag is not null).ToList();
        return (tagged[0].Tag!.Value.Suite, tagged.Select(t => new EvalRun(t.RunId, t.Tag!.Value.Case, 1, null)).ToList());
    }

    private static EvalRun Tagged(ReviewEvalRunRow r) => new(r.RunId, r.Case, r.Repeat, r.Variant, r.CaseSnapshot, r.CaseHash, r.Reply is null ? null : r);

    internal async Task<bool> ApprovesTemplateAsync(string evalId, string name, string hash, CancellationToken ct)
    {
        var score = await ScoreOneAsync(evalId, useCurrent: false, ct);
        var reviewed = score.Cases.Where(item => item.ReplyIntent is null).ToList();
        if (reviewed.Count == 0 || score.Cases.Any(item => !item.Passed) || reviewed.Any(item => item.RunId is null))
            return false;
        var runIds = reviewed.Select(item => item.RunId!.Value).ToArray();
        var runs = await scoring.TemplateRunsAsync(runIds, ct);
        if (runs.Count != runIds.Length || runs.Any(run => run.TemplateSnapshotJson is not { } json
            || System.Text.Json.JsonSerializer.Deserialize<ReviewTemplateSnapshot>(json, ReviewWalk.Json)
                ?.Templates.GetValueOrDefault(name) is not { Source: "eval", Text: { } text }
            || ReviewStateTemplate.Hash(text) != hash))
            return false;

        var marker = $"Review {name} template (eval, SHA-256 {hash}),";
        var nodes = await scoring.SucceededWarningsAsync(runIds, ct);
        return nodes.Any(node => node.Warnings!.Any(warning => warning.StartsWith(marker, StringComparison.Ordinal)));
    }

    /// <summary>GitHub #286: a case's score labelled with its source and its pull request's link on the code host.</summary>
    private ReviewEvalCaseScore Labelled(ReviewEvalCaseScore score, ReviewEvalScoredCase scored) =>
        ReviewEvals.Labelled(score, scored, codeHosts is null ? null : codeHosts.Value.RepoWebUrl);

    private async Task<ReviewEvalScore> ScoreOneAsync(string evalId, bool useCurrent, CancellationToken ct)
    {
        // GitHub #165: an imported eval is graded from its bundle.
        if (evalStore is not null && await evalStore.FindImportAsync(evalId, ct) is { } import)
            return GradeImport(import, useCurrent);
        var (suite, tagged) = await EvalRunsAsync(evalId, ct);
        return await ScoreTaggedAsync(evalId, suite, tagged, useCurrent, ct);
    }

    private Task<ReviewEvalScore> ScoreRowsAsync(string evalId, string suite, IReadOnlyList<ReviewEvalRunRow> rows, CancellationToken ct) =>
        ScoreTaggedAsync(evalId, suite, rows.Select(Tagged).ToList(), useCurrent: false, ct);

    /// <summary>
    /// The eval's score over each case's first run (repeat 1); the N-way comparison scores every repeat. GitHub #206: against each case
    /// as the eval started (its runs' snapshot), or with <paramref name="useCurrent"/> against the suite's files now.
    /// </summary>
    private async Task<ReviewEvalScore> ScoreTaggedAsync(string evalId, string suite, IReadOnlyList<EvalRun> tagged, bool useCurrent, CancellationToken ct)
    {
        var first = CaseRuns(tagged);
        var cases = CasesToScore(suite, Snapshots(tagged), first.Keys.ToList(), useCurrent);
        var scored = await ScoreRunsAsync(cases.Where(c => first.ContainsKey(c.Case.Name)).Select(c => (first[c.Case.Name], c.Case)).ToList(), Replies(tagged), ct);
        var scores = cases.Select(c => Labelled(first.TryGetValue(c.Case.Name, out var runId) ? scored[runId] : ReviewEvals.Score(c.Case, null), c))
            .ToList();

        // GitHub #136: the eval's cache misses by reason (what each miss kept when its step ran).
        var grouped = scores.Where(s => s.Groups is not null).ToList();
        return ReviewEvals.Summarise(evalId, suite, scores) with
        {
            CacheMisses = await Cache.ReviewModelCacheExplainer.MissesAsync(scoring.CacheReads, tagged.Select(t => t.RunId).ToList(), ct),
            ReviewersPerCase = grouped.Count == 0 ? null : grouped.Average(s => s.Groups!.Count),
            Expectations = SourceOf(cases, useCurrent),
        };
    }

    /// <summary>Each run scored against its case, from what the run recorded; a run that is gone scores as missing.</summary>
    private async Task<Dictionary<Guid, ReviewEvalCaseScore>> ScoreRunsAsync(IReadOnlyList<(Guid RunId, ReviewEvalCase Case)> pairs,
        IReadOnlyDictionary<Guid, ReviewEvalRunRow> replies, CancellationToken ct)
    {
        // GitHub #387: a reply-intent case is scored from what its own row recorded; a case that changed its kind since scores as missing.
        var scores = pairs.Where(p => replies.ContainsKey(p.RunId) || p.Case.ReplyIntent is not null)
            .ToDictionary(p => p.RunId, p => replies.TryGetValue(p.RunId, out var row) ? ScoreReply(row, p.Case) : ReviewEvals.Score(p.Case, null));
        pairs = pairs.Where(p => !scores.ContainsKey(p.RunId)).ToList();
        if (pairs.Count == 0)
            return scores;
        var runIds = pairs.Select(p => p.RunId).Distinct().ToList();
        var runs = await scoring.RunsAsync(runIds, ct);
        var findings = (await scoring.FindingsAsync(runIds, ct)).ToLookup(f => f.RunId);
        var decisions = await scoring.DecisionsAsync(runIds, ct);
        var decisionRows = decisions.ToLookup(n => n.RunId);
        var selects = decisions
            .Where(n => n.NodeId == "select")
            .GroupBy(n => n.RunId)
            .ToDictionary(g => g.Key, g => ReviewWalk.Output<SelectOutput>(g.OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence).First())?.Selected ?? []);

        // GitHub #156: the sampled answers whose samples disagreed, from every decision execution's answer traces.
        var flips = decisions
            .GroupBy(n => n.RunId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.OrderBy(n => n.Iteration).ThenBy(n => n.Sequence)
                .SelectMany(n => ReviewCategoriseSampling.Flips(n.NodeId, NodeDecisionFields.Read(n)?.Answers)).ToList());

        // GitHub #118: what each run's cache hits saved. GitHub #214: the spent cost is summed over all the run's executions, the
        // reviewer fan-out items included, as the run API, the cost footer and the pricing block count it.
        var saved = await scoring.SavedAsync(runIds, ct);
        var spent = await scoring.RunCostsAsync(runIds, ct);

        // GitHub #153: each run's reviewer groups as its latest fan-out recorded them.
        var fanOutRows = (await scoring.FanOutsAsync(runIds, ct))
            .GroupBy(n => n.RunId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence).First());
        var fanOuts = fanOutRows.ToDictionary(r => r.Key, r => ReviewWalk.Output<FanOutOutput>(r.Value)?.Groups);
        // GitHub #173: the reviewers' wall time, for the A/B comparison's latency.
        var latency = fanOutRows.Where(r => r.Value.StartedAt is not null && r.Value.CompletedAt is not null)
            .ToDictionary(r => r.Key, r => (double?)Math.Round((r.Value.CompletedAt!.Value - r.Value.StartedAt!.Value).TotalSeconds, 1));

        // GitHub #164: terminal reviewer caps and chain wall-time stops recorded by successful fallbacks.
        var capped = (await scoring.CappedAsync(runIds, ct))
            .Select(n => (Node: n, Description: CappedDescription(n)))
            .Where(n => n.Description is not null)
            .GroupBy(n => n.Node.RunId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.OrderBy(n => n.Node.Iteration).ThenBy(n => n.Node.Sequence)
                .Select(n => $"{n.Node.ItemKey ?? n.Node.NodeId}: {n.Description}").ToList());

        // GitHub #172: each run's reviewer reads, plan quality and pack and cache tokens.
        var nodeTokens = await scoring.NodeTokensAsync(runIds, ct);
        var context = await ContextUseAsync(runIds, nodeTokens, ct);

        // GitHub #392: the models a configured table had no row for, from the warnings the executions recorded.
        var unpricedModels = (await scoring.SucceededWarningsAsync([.. runIds], ct))
            .SelectMany(n => (n.Warnings ?? []).Select(w => (n.RunId, Warning: w)))
            .Where(w => w.Warning.StartsWith(ReviewReviewSteps.UnpricedModelMarker, StringComparison.Ordinal))
            .Select(w => (w.RunId, Model: w.Warning[ReviewReviewSteps.UnpricedModelMarker.Length..].Split(';')[0].Trim()))
            .GroupBy(w => w.RunId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(w => w.Model).Distinct(StringComparer.OrdinalIgnoreCase).ToList());

        // GitHub #152 follow-up: each run's priced calls by cost source and the table that priced them.
        var pricing = (await scoring.PricingAsync(runIds, ct))
            .GroupBy(r => r.RunId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<ReviewPricedCalls>)g
                .Select(r => new ReviewPricedCalls(r.Source, r.Table, r.Calls, r.CostUsd)).ToList());

        var pinned = new Dictionary<Guid, WorkflowDefinition>();
        foreach (var (runId, c) in pairs)
        {
            ReviewEvalRunState? state = null;
            if (runs.TryGetValue(runId, out var run))
            {
                state = ReviewEvalArtifactReplay.Project(run, findings[run.Id], selects.GetValueOrDefault(run.Id) ?? [],
                    [], saved.GetValueOrDefault(run.Id), spent.GetValueOrDefault(run.Id));
                var revision = run.WorkflowRevisionId ?? Guid.Empty;
                if (!pinned.TryGetValue(revision, out var workflow))
                    pinned[revision] = workflow = await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
                var packIds = workflow.Nodes.Where(n => n.Run == ReviewWorkflowSteps.BuildPacks).Select(n => n.Id).ToList();
                var hasVerify = c.Expect.Verify.Count > 0 || c.SoftExpect?.Verify.Count > 0;
                var verifyIds = workflow.Nodes.Where(n => hasVerify && n.Run == "VerifyFindings").Select(n => n.Id).ToList();
                // GitHub #207: the human-approval question and bot approval (code nodes) for the gate and outcome expectations.
                var outcomeIds = workflow.Nodes.Where(n => ReviewEvalArtifactReplay.OutcomeSteps.Contains(n.Run)).Select(n => n.Id).ToList();
                // GitHub #212: and the intake, whose output records a pinned range and the PR's own head beside it.
                var evidenceIds = packIds.Concat(verifyIds).Concat(outcomeIds).Append(ReviewIntake.NodeId).Distinct().ToList();
                var rows = await scoring.EvidenceAsync(runId, evidenceIds, ct);
                state = ReviewEvalArtifactReplay.WithPin(state, rows);
                state = state with
                {
                    VerifyDecisions = ReviewEvalArtifactReplay.Decisions(rows.Where(n => verifyIds.Contains(n.NodeId))),
                    PackMode = ReviewEvalArtifactReplay.PackMode(rows.Where(n => packIds.Contains(n.NodeId)))?.ToString(),
                    ScoreFlips = flips.GetValueOrDefault(runId) ?? [],
                };
                state = ReviewEvalArtifactReplay.WithOutcome(state, run, rows.Where(n => outcomeIds.Contains(n.NodeId)).Concat(decisionRows[runId]),
                    id => workflow.Node(id)?.Run);
                // GitHub #94: Score reads the reviewers' wall time from the state. One writer, before the check.
                state = state with { LatencySeconds = latency.GetValueOrDefault(runId) };
            }

            var pathPolicies = ReviewPolicyLayering.LabelledSentencesOf(run?.EffectivePolicy);
            scores[runId] = ReviewEvals.Score(c, state) with
            {
                Groups = fanOuts.GetValueOrDefault(runId),
                // CARD-2522: when shared reviewer sessions did not actually share (from the fan-out's group records).
                SessionResumed = ReviewReviewerSessions.Counts(fanOuts.GetValueOrDefault(runId)?.Select(g => g.Session))?.Resumed,
                SessionFallbacks = ReviewReviewerSessions.Counts(fanOuts.GetValueOrDefault(runId)?.Select(g => g.Session))?.Fallbacks,
                Capped = capped.GetValueOrDefault(runId),
                Context = state is null ? null : context.GetValueOrDefault(runId),
                // GitHub #173 follow-up: the reviewer calls' split usage, turns and tool-loop calls, so the CLI-vs-API A/B repeats here.
                Reviewers = state is null ? null : ReviewEvalReviewerUsage.From(nodeTokens.GetValueOrDefault(runId), fanOuts.GetValueOrDefault(runId)),
                PathPolicies = pathPolicies.Count == 0 ? null : pathPolicies,
                Pricing = pricing.GetValueOrDefault(runId),
                UnpricedModels = unpricedModels.GetValueOrDefault(runId),
            };
        }

        return scores;
    }

    private ReviewEvalCaseScore ScoreReply(ReviewEvalRunRow row, ReviewEvalCase c) => ReviewReplyIntentEvals.Score(c,
        row.Reply?.ResultJson is { } json ? System.Text.Json.JsonSerializer.Deserialize<ReviewReplyIntentCaseRun>(json, ReviewWalk.Json) : null,
        row.Status, row.CostUsd, row.Reply?.SavedUsd ?? 0m, evalSettings?.Value.ReplyIntentCloses);

    private static string? CappedDescription(ReviewNodeExecution node)
    {
        // A terminal cap already accounts for this execution, including a cap on the fallback itself.
        if (node.Outcome == ReviewNodeExecution.CappedOutcome)
            return ReviewService.CapOf(node)?.Describe() ?? "capped";

        try
        {
            return ReviewWalk.Output<ReviewerOutput>(node)?.Model is { Kind: ReviewModelChoice.ChainKind } model
                && !string.IsNullOrWhiteSpace(model.ChainFallback)
                ? ChainReviewAgentRunner.WallTimeCapFromFallback(model.Name, model.ChainFallbackReason)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// GitHub #172: per run, the reviewers' Read / Grep calls (recorded from their transcripts at collate), split by whether the pack
    /// held the file, the files opened that the context plan had marked skip, the packs' tokens (each reviewer's first request), and
    /// the prompt cache's reads and writes and every node's tokens.
    /// </summary>
    private async Task<Dictionary<Guid, ReviewEvalContextUse>> ContextUseAsync(IReadOnlyCollection<Guid> runIds,
        Dictionary<Guid, ReviewEvalNodeTokensRow> nodes, CancellationToken ct)
    {
        var reads = (await scoring.ContextReads.ForRunsAsync(runIds, ct)).ToLookup(r => r.RunId);
        var packs = await scoring.PackTokensAsync(runIds, ct);
        return runIds.Distinct().ToDictionary(id => id, id => nodes.TryGetValue(id, out var n)
            ? ReviewEvalContextUse.From(reads[id].ToList(), packs.GetValueOrDefault(id), n.CacheRead, n.CacheWrite, n.Total)
            : ReviewEvalContextUse.From(reads[id].ToList(), packs.GetValueOrDefault(id), 0, 0, 0));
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
