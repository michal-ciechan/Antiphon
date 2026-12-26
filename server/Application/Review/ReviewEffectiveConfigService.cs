using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #178: the effective review configuration of a run, and a preview of a run's before it starts, for every kind (checks,
/// prompts, workflow graph, model routing, policy) with the layer that set each value, the lock state of every override (#177),
/// and the hashes; plus a diff of two. A run's view is read from its stamp (the bundles at the stamped commits, the repo layer at
/// the stamped base, its workflow revision and policy stamp), so it does not move when the layers do. A preview resolves the layers
/// as intake would now, and records what a run would record, without creating anything.
/// </summary>
public sealed class ReviewEffectiveConfigService(
    IReviewEffectiveConfigStore store,
    IReviewStore runs,
    ReviewReadScope reads,
    ReviewViewer viewer,
    IOptions<ReviewSettings> settings,
    IOptions<ReviewReviewerSettings> reviewers,
    IOptions<ReviewAgentSettings> agents,
    IOptions<ReviewDecisionSettings> decisions,
    CodeHostRouter router,
    ReviewWorkflowService workflows,
    ReviewCheckCatalogue catalogue,
    ReviewPolicyResolver policyResolver,
    ReviewPolicyService policyService,
    ReviewIntake intake,
    ReviewLayerResolver? layerResolver = null,
    IReviewSourcePinStore? pins = null)
{
    /// <summary>What one view is built from: a run's stamp, or a preview's resolution.</summary>
    private sealed record Inputs(string Mode, Guid? RunId, ReviewHost Host, string Repo, CodeHostBinding Binding, string BaseSha,
        IReadOnlyList<string> ChangedPaths, IReadOnlyList<ReviewBundle> Bundles, ReviewConfigBundleStamp? Stamp, ReviewRunOverrides? Overrides,
        WorkflowDefinition Graph, string GraphHash, Guid? RevisionId, string BaseLayer, ReviewEffectiveConfigPolicy Policy,
        IReadOnlyList<ReviewEffectiveModelGroup> Groups, List<string> Problems, IReadOnlyList<ReviewGuardDecision>? Decisions = null);

    /// <summary>The run the viewer may read, or the same refusal for a run that is missing or out of the viewer's scope.</summary>
    private async Task<Domain.Entities.ReviewRun> ScopedRunAsync(Guid runId, CancellationToken ct) =>
        await runs.FindRunAsync(reads.ScopeFor(viewer), runId, ReviewRunGraph.Walk, tracked: false, ct) ?? throw reads.RunNotFound(runId);

    /// <summary>The base the run's repo layer is read at: the stamped repo bundle's commit, else the first iteration's base, else the subject's.</summary>
    private static string? StampedBase(Domain.Entities.ReviewRun run, ReviewConfigBundleStamp? stamp) =>
        stamp?.Bundles.FirstOrDefault(b => b.Kind == ReviewLayerKinds.Repo)?.Sha
        ?? run.Iterations.OrderBy(i => i.Iteration).FirstOrDefault()?.BaseSha ?? run.Subject.BaseSha;

    /// <summary><c>GET /api/review-runs/{id}/config</c>.</summary>
    public async Task<ReviewEffectiveConfigDto> GetRunAsync(Guid runId, CancellationToken ct)
    {
        var run = await ScopedRunAsync(runId, ct);
        var stamp = ReviewConfigBundleStamp.Read(run.ConfigBundles);
        var problems = new List<string>(stamp?.Problems ?? []);
        var binding = router.Resolve(run.Subject);
        var baseSha = StampedBase(run, stamp);
        var bundles = stamp is { Bundles.Count: > 0 } && layerResolver is not null
            ? await layerResolver.LoadAsync(stamp, binding, baseSha, problems, ct, ReviewRunOverrides.Read(run.RunOverrides)?.Files)
            : [];

        var revision = run.WorkflowRevisionId is { } revisionId
            ? await store.RunRevisionAsync(revisionId, ct)
            : null;
        var graph = revision is null ? workflows.Default : ReviewWorkflowService.FromStoredGraph(revision.GraphJson);
        var groups = Groups(run, graph);
        var policy = await policyService.GetRunPolicyAsync(run.Id, ct);
        return await ComposeAsync(new Inputs(ReviewEffectiveConfig.RunMode, run.Id, run.Subject.Host, run.Subject.Repo, binding, baseSha ?? "", [],
            bundles, stamp, ReviewRunOverrides.Read(run.RunOverrides), graph, run.WorkflowHash ?? graph.Hash(), revision?.Id,
            SavedLayer(revision?.Scope, revision?.Name),
            new ReviewEffectiveConfigPolicy(policy.Hash, policy.Source, policy.Stamped, policy.Policy, policy.Values, policy.Layers, policy.Warnings)
                { RiskTier = policy.RiskTier },
            groups, problems, stamp?.Guards), ct, record: false);
    }

    /// <summary>
    /// CARD-2338 S4, <c>GET /api/review-runs/{id}/config/repo-lock</c>: the repo root's <c>sources.lock</c> as Antiphon writes it, for the run's
    /// repo at the run's exact base and against the org, team and facet bundles the run stamped, in order, read again at their stamped commits
    /// and checked against their stamped hashes. Nothing is written anywhere: the repository owner commits the bytes through the repo's review.
    /// The same scoped lookup as the config view refuses a run the viewer cannot read before any bundle is read. A run with a candidate layer or
    /// candidate files, an unavailable or changed pin, a repo layer that reads differently from the stamp, an incomplete comparison or a
    /// touched or conflicted override gets a 409 naming why; so do a current lock and a repo root with nothing to lock (no eligible change).
    /// </summary>
    public async Task<ReviewRepoLockExport> GetRunRepoLockAsync(Guid runId, CancellationToken ct)
    {
        var run = await ScopedRunAsync(runId, ct);
        var stamp = ReviewConfigBundleStamp.Read(run.ConfigBundles);
        if (layerResolver is null || stamp is null)
            throw new ConflictException("The run recorded no layer stamp; there is no repo lock to export from it.", "review_repo_lock_unavailable");
        if (ReviewRunOverrides.Read(run.RunOverrides) is { } overrides
            && (overrides.Bundles is { Count: > 0 } || overrides.Files is { Count: > 0 } || overrides.ActivationEval || overrides.ActivationSourcePin is not null))
            throw new ConflictException("The run reads candidate layers (an eval variant's bundles or files); a candidate never publishes a repo lock.",
                "review_repo_lock_candidate");
        var baseSha = StampedBase(run, stamp) ?? "";
        if (!ReviewLayerResolver.IsFullCommit(baseSha))
            throw new ConflictException($"The run has no full base commit ('{baseSha}'); the repo lock is exported at an exact base.", "review_repo_lock_unavailable");
        var binding = router.Resolve(run.Subject);
        if (!binding.Host.Capabilities.CanReadFiles)
            throw new ConflictException("The code host reads no files; the repo lock cannot be built.", "review_repo_lock_unavailable");

        var problems = new List<string>();
        var lower = await layerResolver.LoadStampedUpstreamAsync(stamp, run.Subject.Repo, problems, ct);
        if (lower is null)
            throw new ConflictException($"The run's layers cannot be read exactly as stamped: {string.Join(" ", problems)}", "review_repo_lock_inputs");

        IReadOnlyDictionary<string, string> files;
        try
        {
            (files, _) = await ReviewBundleReader.ReadAsync(binding.Host, binding.Target, baseSha, ReviewBundleLayout.RepoRoot,
                $"repo@{ReviewBundle.Short(baseSha)}", problems, ct);
        }
        catch (CodeHostException ex)
        {
            throw new ConflictException($"The repo layer could not be read at {ReviewBundle.Short(baseSha)} ({ex.Message}).", "review_repo_lock_inputs");
        }

        if (problems.Count > 0)
            throw new ConflictException($"The repo layer did not read whole at {ReviewBundle.Short(baseSha)}: {string.Join(" ", problems)}", "review_repo_lock_inputs");
        // What layering read of the repo at intake (its named files and prompt patches) must read the same now.
        var layering = files.Where(f => ReviewBundleLayout.RepoOnlyFiles.Contains(f.Key, StringComparer.Ordinal) || ReviewPromptPatchFile.IsPatch(f.Key)
                || Deck.ReviewDeckPrompts.IsDeckPromptFile(f.Key)).ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
        var stampedRepo = stamp.Bundles.FirstOrDefault(b => b.Kind == ReviewLayerKinds.Repo);
        if (stampedRepo is null ? layering.Count > 0 : stampedRepo.Hash != ReviewBundle.HashOf(layering))
            throw new ConflictException($"The repo layer at {ReviewBundle.Short(baseSha)} reads differently from the run's stamp.", "review_repo_lock_inputs");

        var context = ReviewLayerLock.ContextOf(stamp.Bundles);
        var repo = new ReviewBundle(ReviewLayerKinds.Repo, run.Subject.Repo, run.Subject.Host, run.Subject.Repo, ReviewBundleLayout.RepoRoot, baseSha, true,
            null, files, []) { LockContext = context };
        var parents = new Dictionary<string, ReviewBundlePin>(StringComparer.Ordinal);
        foreach (var bundle in lower)
        {
            var key = bundle.Kind == ReviewLayerKinds.Facet ? $"{ReviewLayerKinds.Facet}/{bundle.Name}" : bundle.Kind;
            for (var n = 2; parents.ContainsKey(key); n++)
                key = $"{ReviewLayerKinds.Facet}/{bundle.Name}/{n}";
            parents[key] = new ReviewBundlePin(bundle.Repo, bundle.Root, bundle.Ref, bundle.Sha);
        }

        var upstream = ReviewLayerUpstream.Of(lower, ReviewLayerSystem.Of(workflows, catalogue));
        var proposal = ReviewLockProposals.Propose(repo.Label, files, upstream, repo.Lock, parents, context,
            new ReviewLockGenerated(run.Subject.Repo, baseSha));
        return proposal.Outcome switch
        {
            ReviewLockProposal.Proposed => new ReviewRepoLockExport(proposal.Text!, baseSha, context, proposal.Items),
            ReviewLockProposal.Incomplete => throw new ConflictException($"The repo layer's comparison is incomplete: {string.Join(" ", proposal.Problems)}",
                "review_repo_lock_incomplete"),
            ReviewLockProposal.Drifted => throw new ConflictException("An override of the repo layer drifted under a part it touches or is in conflict ("
                + string.Join("; ", proposal.Items.Where(i => ReviewDriftStates.Flags(i.State)).Select(i => $"{i.File}: {i.State}"))
                + "); it needs a re-merge before a new lock.", "review_repo_lock_drifted"),
            ReviewLockProposal.Current => throw new ConflictException("The repo's sources.lock is current: no eligible change.", "review_repo_lock_current"),
            _ => throw new ConflictException("The repo layer overrides no upstream part: no eligible change, nothing to lock.", "review_repo_lock_nothing"),
        };
    }

    /// <summary><c>POST /api/review-config/preview</c>: what a run would get now; nothing is created or stored.</summary>
    public Task<ReviewEffectiveConfigDto> PreviewAsync(ReviewConfigPreviewRequest request, CancellationToken ct) => PreviewAsync(request, ct, null);

    /// <summary>
    /// GitHub #181: the preview with <paramref name="candidate"/> applied to the resolved layer bundles first (a prompt change request's
    /// patch file added to the layer it writes), so the view shows what a run would get once that change is merged.
    /// </summary>
    internal async Task<ReviewEffectiveConfigDto> PreviewAsync(ReviewConfigPreviewRequest request, CancellationToken ct,
        Func<IReadOnlyList<ReviewBundle>, IReadOnlyList<ReviewBundle>>? candidate)
    {
        if (request.Repo?.Trim().Split('/') is not [{ Length: > 0 }, { Length: > 0 }])
            throw new BadRequestException("Repo must be owner/name.");
        var repo = request.Repo.Trim();
        string? granted = null;
        if (!reads.HasInstanceScope(viewer)
            && (granted = await reads.GrantedRepositoryKeyAsync(viewer, request.Host, repo, ct)) is null)
            throw new ForbiddenException("You need access to the repository to preview its review configuration.", "review_run_repo_scope");
        var selection = new ReviewLayerSelection
        {
            Team = string.IsNullOrWhiteSpace(request.Team) ? null : request.Team.Trim(),
            Facets = request.Facets?.ToList(),
            ExcludeFacets = request.ExcludeFacets?.ToList(),
        };
        if (selection.Problem() is { } selectionProblem)
            throw new BadRequestException(selectionProblem);
        if ((request.Bundles ?? []).Select(b => b.Problem()).FirstOrDefault(p => p is not null) is { } bundleProblem)
            throw new BadRequestException(bundleProblem);
        if (request.ChangedPaths is { Count: > 5_000 })
            throw new BadRequestException("A preview takes at most 5,000 changed paths.");

        var repositoryKey = request.RepositoryKey?.Trim() ?? granted ?? await store.LatestRepositoryKeyAsync(new ReviewEffectiveSubjectRequest(request.Host), repo, ct);
        var baseSha = request.BaseSha?.Trim() ?? "";
        var changed = (request.ChangedPaths ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList();
        var problems = new List<string>();
        IReadOnlyList<string>? labels = null;
        // A pull request gives the base and the changed files a run of it would read, where the request does not.
        if (request.PrNumber is { } pr && (baseSha.Length == 0 || request.ChangedPaths is null))
        {
            try
            {
                var snapshot = await intake.ReadAsync(request.Host, repo, pr, null, null, ct);
                if (baseSha.Length == 0)
                    baseSha = snapshot.PullRequest.BaseSha;
                if (request.ChangedPaths is null)
                    changed = snapshot.Files.Select(f => f.Path).ToList();
                repositoryKey ??= snapshot.PullRequest.Repository?.Key;
                // GitHub #196: the PR's labels, for the instance's risk-tier label rules.
                labels = snapshot.PullRequest.Labels;
            }
            catch (CodeHostException ex)
            {
                problems.Add($"Pull request #{pr} could not be read ({ex.Message}); the preview uses the base and paths given.");
            }
        }

        if (baseSha.Length == 0)
            problems.Add("No baseSha: the repo layer (.antiphon/review, repo checks, reviewer prompt and policy file) was not read.");
        var binding = router.Resolve(request.Host, repo, null, null, null);
        binding = binding with { Target = binding.Target with { Repository = CodeHostRepositoryIdentity.Parse(repositoryKey) } };

        var layers = layerResolver is null ? ReviewResolvedLayers.None
            : await layerResolver.ResolveAsync(new ReviewLayerResolver.Context(request.Host, repo, repositoryKey, null, null, null,
                baseSha.Length == 0 ? null : baseSha, changed, Overrides: request.Bundles, Selection: selection.IsEmpty ? null : selection), ct);
        if (candidate is not null && candidate(layers.Bundles) is var changedBundles && !ReferenceEquals(changedBundles, layers.Bundles))
            layers = new ReviewResolvedLayers(changedBundles, layers.Stamp is { } before
                ? before with { Bundles = changedBundles.Select(b => b.Entry()).ToList() }
                : ReviewConfigBundleStamp.Of(changedBundles, null, [], [], null));

        // The graph intake would pick: a named revision, else a saved revision, else the effective default with the layers' overlays.
        var notes = new List<string>();
        var items = new List<ReviewLayerItemState>();
        // GitHub #179: the guards a run would be under, and what they refuse in the graph and the policy.
        var guards = ReviewGuardSet.From(settings.Value.Layers, layers.Bundles, policyResolver.Instance.Guards);
        var guardDecisions = new List<ReviewGuardDecision>();
        var (graph, hash, revisionId, name, baseLayer) = await PreviewGraphAsync(request.WorkflowRevisionId, repositoryKey, layers, notes, items, ct,
            guards, guardDecisions);
        var stamp = layers.Stamp is { } layerStamp ? (layerStamp with { Workflow = notes }).WithItems(items) : null;
        problems.AddRange(stamp?.Problems ?? []);

        var resolved = await policyResolver.ResolveAsync(new ReviewPolicyResolver.Context(request.Host, repo, repositoryKey, null, null, null,
            baseSha.Length == 0 ? null : baseSha, changed, name, revisionId, request.PolicyOverrides, ReviewPolicyService.IsPolicyAdmin(reads, viewer),
            Team: layers.Stamp?.Team, RepoFileContent: request.RepoPolicyYaml, Bundles: layers.Bundles.Count == 0 ? null : layers.Bundles,
            Labels: labels), ct);
        guardDecisions.AddRange(resolved.Guards ?? []);
        var overrides = request.Bundles is { Count: > 0 } ? new ReviewRunOverrides { Bundles = request.Bundles } : null;
        return await ComposeAsync(new Inputs(ReviewEffectiveConfig.PreviewMode, null, request.Host, repo, binding, baseSha, changed, layers.Bundles,
            stamp, overrides, graph, hash, revisionId, baseLayer, ReviewEffectiveConfigPolicy.Of(resolved, stamped: false), [], problems, guardDecisions),
            ct, record: true);
    }

    /// <summary><c>POST /api/review-config/diff</c>: two runs, two previews, or one of each.</summary>
    public async Task<ReviewConfigDiffDto> DiffAsync(ReviewConfigDiffRequest request, CancellationToken ct)
    {
        var left = await SideAsync(request.Left, "left", ct);
        var right = await SideAsync(request.Right, "right", ct);
        return ReviewEffectiveConfig.Diff(left, right);
    }

    private Task<ReviewEffectiveConfigDto> SideAsync(ReviewConfigDiffSide? side, string name, CancellationToken ct) => side switch
    {
        { RunId: { } id, Preview: null } => GetRunAsync(id, ct),
        { RunId: null, Preview: { } preview } => PreviewAsync(preview, ct),
        _ => throw new BadRequestException($"The {name} side needs either runId or preview."),
    };

    private async Task<ReviewEffectiveConfigDto> ComposeAsync(Inputs inputs, CancellationToken ct, bool record)
    {
        var review = settings.Value;
        var problems = inputs.Problems;
        var bundles = inputs.Bundles;
        var stamp = inputs.Stamp;
        var repoBundle = bundles.FirstOrDefault(b => b.Kind == ReviewLayerKinds.Repo);
        var repoLabel = repoBundle?.Label ?? (inputs.BaseSha.Length > 0 ? $"repo@{ReviewBundle.Short(inputs.BaseSha)}" : "repo");

        // Checks: the catalogue as the run reads it (no catalogue change is reported for a view).
        ReviewCheckSet set;
        try
        {
            set = await catalogue.LoadAsync(inputs.Binding, inputs.BaseSha, ct, inputs.Overrides?.ChecksFolder, bundles.Count == 0 ? null : bundles, observe: false);
        }
        catch (CodeHostException ex)
        {
            problems.Add($"The repo's checks could not be read ({ex.Message}); the view shows the instance catalogue.");
            set = catalogue.LoadLocal();
        }

        var checkEntries = set.Prompts;
        problems.AddRange(set.Problems.Where(p => !problems.Contains(p)));
        if (record && stamp is not null)
        {
            foreach (var entry in checkEntries)
                stamp = stamp.WithPrompt(entry);
            stamp = stamp.WithItems(set.LayerItems);
        }

        // GitHub #179: the guards in force and every change they refused (or route they raised), from what the run recorded and what
        // resolving the kinds again gives.
        var guards = ReviewGuardSet.From(review.Layers, bundles, policyResolver.Instance.Guards);
        problems.AddRange(guards.Problems.Where(p => !problems.Contains(p)));
        var decisions = new List<ReviewGuardDecision>(inputs.Decisions ?? []);
        var applied = inputs.Overrides is { } overrides ? overrides.Apply(set, guards) : set;
        decisions.AddRange(applied.Guards);
        var checks = applied.Checks;

        // Prompts: the reviewer instructions and brief as the packs step resolves them, and the state templates.
        var patchSet = bundles.Count == 0 ? null : ReviewPromptPatchSet.From(bundles, review.Layers);
        var resolvedPrompts = new List<(string Target, string Title, string Text, IReadOnlyList<ReviewPromptSegment> Segments, ReviewPromptStampEntry? Entry)>();
        var instructions = await InstructionsAsync(inputs, bundles, patchSet, problems, ct);
        if (instructions.Section.Length > 0 || instructions.Prompt is not null)
            resolvedPrompts.Add((ReviewPromptTargets.Reviewer, "Reviewer instructions", instructions.Section, instructions.Segments, instructions.Prompt));
        var brief = new ReviewPromptResolution(ReviewPromptTargets.ReviewerBrief, patchSet ?? ReviewPromptPatchSet.Empty);
        brief.Add(ReviewPromptAnchors.BuiltIn, DelegationReviewAgentRunner.CanonicalBrief());
        var briefPatched = patchSet is not null && patchSet.For(ReviewPromptTargets.ReviewerBrief).Any();
        if (briefPatched)
        {
            foreach (var patch in patchSet!.For(ReviewPromptTargets.ReviewerBrief))
                brief.Apply(patch);
        }

        var briefDocument = brief.Documents[0].Doc;
        resolvedPrompts.Add((ReviewPromptTargets.ReviewerBrief, "Reviewer brief (built-in, with a neutral run identity)", briefDocument.Render(),
            ReviewPromptSegment.Of(briefDocument), briefPatched ? brief.Entry() : null));
        foreach (var template in await TemplatesAsync(inputs, bundles, patchSet, ct))
            resolvedPrompts.Add(template);
        if (record && stamp is not null)
        {
            foreach (var entry in resolvedPrompts.Select(p => p.Entry).OfType<ReviewPromptStampEntry>())
                stamp = stamp.WithPrompt(entry);
            if (patchSet?.For(ReviewPromptTargets.Unknown).ToList() is { Count: > 0 } unknown)
            {
                var invalid = new ReviewPromptResolution(ReviewPromptTargets.Unknown, patchSet);
                foreach (var patch in unknown)
                    invalid.Apply(patch);
                stamp = stamp.WithPrompt(invalid.Entry());
            }
        }

        if (patchSet is not null)
            problems.AddRange(patchSet.Problems.Where(p => !problems.Contains(p)));
        var items = stamp?.Items ?? [];
        // A run's view reads what the run did from its stamp; a preview's from what it just resolved.
        var stamped = (stamp?.Prompts ?? []).GroupBy(p => p.Target, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
        ReviewPromptStampEntry? EntryOf(string target, ReviewPromptStampEntry? resolved) =>
            stamped.TryGetValue(target, out var recorded) ? recorded : resolved;

        string LayerOf(ReviewCheck check) => check.Layer == "repo" ? repoLabel : check.Layer;
        var prompts = resolvedPrompts.Select(p => ReviewEffectiveConfig.Prompt(p.Target, p.Title, p.Text, p.Segments.Select(s => s.Layer == "repo"
                ? s with { Layer = repoLabel } : s).ToList(), EntryOf(p.Target, p.Entry), items))
            .Concat(checks.OrderBy(c => c.Id, StringComparer.Ordinal).Select(c =>
                ReviewEffectiveConfig.CheckPrompt(c, LayerOf(c), EntryOf(ReviewPromptTargets.Check(c.Id), checkEntries.FirstOrDefault(e =>
                    ReviewPromptTargets.Same(e.Target, ReviewPromptTargets.Check(c.Id)))), items)))
            .ToList();

        // Checks with what each layer did, field by field.
        var seeds = catalogue.LoadSeeds([]).Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var seedsUsed = review.IncludeSeeds || set.Checks.Any(c => c.Layer == "seed");
        var local = catalogue.LoadLocal().Checks.ToDictionary(c => c.Id, c => c.Layer, StringComparer.OrdinalIgnoreCase);
        var above = bundles.Where(b => ReviewLayerKinds.AboveRepo(b.Kind)).ToList();
        var pathBundles = bundles.Where(b => b.Kind == ReviewLayerKinds.Path).ToList();
        var ordered = above.Concat(pathBundles).ToList();
        var bundleIds = ordered.Select(b => b.CheckFiles.Select(f => ReviewCheckParser.Parse(f.Text, f.Relative).Check?.Id)
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)).ToList();
        var patches = new List<(string Layer, int Order, ReviewChecksPatch Patch)>();
        for (var i = 0; i < above.Count; i++)
        {
            if (ReviewChecksPatch.Parse(above[i].File(ReviewBundleLayout.ChecksPatchFile), above[i].Label, []) is { } patch)
                patches.Add((above[i].Label, i, patch));
        }

        if (repoBundle is not null && ReviewChecksPatch.Parse(repoBundle.File(ReviewBundleLayout.ChecksPatchFile), repoBundle.Label, []) is { } repoPatch)
            patches.Add((repoBundle.Label, above.Count, repoPatch));
        for (var i = 0; i < pathBundles.Count; i++)
        {
            if (ReviewChecksPatch.Parse(pathBundles[i].File(ReviewBundleLayout.ChecksPatchFile), pathBundles[i].Label, []) is { } pathPatch)
                patches.Add((pathBundles[i].Label, above.Count + 1 + i, pathPatch));
        }
        var byId = checks.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<(string Layer, int Order)> Definers(string id)
        {
            var list = new List<(string Layer, int Order)>();
            if (seedsUsed && seeds.Contains(id))
                list.Add(("seed", -3));
            if (byId.TryGetValue(id, out var final) && final.Layer.StartsWith("source ", StringComparison.Ordinal))
                list.Add((final.Layer, -2));
            if (local.TryGetValue(id, out var low) && low == "instance")
                list.Add(("instance", -1));
            for (var i = 0; i < above.Count; i++)
            {
                if (bundleIds[i].Contains(id))
                    list.Add((above[i].Label, i));
            }

            if (final is not null && final.Layer == "repo")
                list.Add((repoLabel, above.Count));
            for (var i = 0; i < pathBundles.Count; i++)
            {
                if (bundleIds[above.Count + i].Contains(id))
                    list.Add((pathBundles[i].Label, above.Count + 1 + i));
            }

            if (final is not null && (list.Count == 0 || list[^1].Layer != LayerOf(final)))
                list.Add((LayerOf(final), above.Count + pathBundles.Count + 1));
            return list;
        }

        (string? File, string? Link) FileOf(ReviewCheck check)
        {
            var source = check.Source.Replace('\\', '/');
            if (source.StartsWith(ReviewCheck.BundlePrefix, StringComparison.Ordinal)
                && bundles.FirstOrDefault(b => b.Label == check.Layer) is { } bundle)
            {
                var path = (bundle.Root.Length == 0 ? "" : bundle.Root + "/") + ReviewBundleLayout.ChecksFolder + source[(source.LastIndexOf(':') + 1)..];
                return ($"{bundle.Repo}:{path}", ReviewEffectiveConfig.FileLink(bundle.Host, bundle.Repo, bundle.Sha, path));
            }

            if (source.StartsWith(ReviewCheckCatalogue.RepoChecksDirectory + "/", StringComparison.Ordinal))
                return ($"{inputs.Repo}:{source}", ReviewEffectiveConfig.FileLink(inputs.Host, inputs.Repo, inputs.BaseSha, source));
            return (source, null);
        }

        var checkRows = ReviewEffectiveConfig.Checks(checks, Definers, patches, LayerOf, FileOf, items)
            .Select(r => guards.LockedCheck(r.Id, ReviewGuardSet.RunIndex) is { } rule ? r with { Guard = $"{rule.Describe()} by {rule.Layer}" } : r).ToList();
        var reviewerModels = ReviewBundleModels.Resolve(reviewers.Value, bundles, agents.Value, inputs.Overrides?.Reviewers);
        var models = ReviewEffectiveConfig.Models(reviewerModels, agents.Value.EffectiveTiers, checks,
            checkRows.ToDictionary(r => r.Id, StringComparer.OrdinalIgnoreCase), inputs.Groups, guards, decisions);
        problems.AddRange(models.Problems.Where(p => !problems.Contains(p)));
        decisions.AddRange(prompts.Select(p => EntryOf(p.Target, null)).OfType<ReviewPromptStampEntry>().SelectMany(e => e.GuardDecisions()));
        decisions.AddRange(resolvedPrompts.Select(p => p.Entry).OfType<ReviewPromptStampEntry>().SelectMany(e => e.GuardDecisions()));
        decisions.AddRange(checkEntries.SelectMany(e => e.GuardDecisions()));

        // The graph, node by node, with the nodes each applied overlay took out.
        var notes = stamp?.Workflow ?? [];
        var dropped = new List<(string Layer, string Node, string Change)>();
        foreach (var (label, yaml) in new ReviewResolvedLayers(bundles, stamp).WorkflowOverlays)
        {
            if (notes.Contains($"{label} workflow.yaml applied"))
                dropped.AddRange(ReviewWorkflowOverlay.Dropped(yaml).Select(d => (label, d.Node, d.Change)));
        }

        if (inputs.BaseLayer == ReviewEffectiveConfig.SystemLayer && review.WorkflowOverlayPath is { Length: > 0 } overlayPath && File.Exists(overlayPath.Trim()))
            dropped.AddRange(ReviewWorkflowOverlay.Dropped(await File.ReadAllTextAsync(overlayPath.Trim(), ct))
                .Select(d => (ReviewEffectiveConfig.InstanceLayer, d.Node, d.Change)));
        // GitHub #81 follow-up: the nodes the run recorded as skipped at intake (its own run-layer overlay's too) that the overlays above
        // do not already name.
        foreach (var skipped in stamp?.SkippedNodes ?? [])
        {
            if (!dropped.Any(d => d.Node == skipped.Node))
                dropped.Add((skipped.Layer ?? ReviewEffectiveConfig.RunLayer, skipped.Node, "skipped"));
        }
        // As a revision stores it, so a run's stored graph and a preview's in-memory one compare param by param.
        var stored = ReviewWorkflowService.FromStoredGraph(System.Text.Json.JsonSerializer.Serialize(ReviewWorkflowService.ToDto(inputs.Graph, null),
            ReviewWorkflowService.GraphJsonOptions));
        var workflow = ReviewEffectiveConfig.Workflow(stored, inputs.GraphHash, inputs.RevisionId, inputs.BaseLayer, dropped, workflows.Default,
            notes, items);
        workflow = workflow with
        {
            Nodes = workflow.Nodes.Select(n => guards.LockedNode(n.Id, ReviewGuardSet.RunIndex) is { } rule ? n with { Guard = $"{rule.Describe()} by {rule.Layer}" } : n)
                .ToList(),
        };

        var layers = Layers(inputs, stamp, repoBundle, repoLabel);
        var hashes = ReviewEffectiveConfig.Hashes(checkRows, prompts, workflow, models, inputs.Policy);
        return new ReviewEffectiveConfigDto
        {
            Mode = inputs.Mode,
            RunId = inputs.RunId,
            Host = inputs.Host,
            Repo = inputs.Repo,
            BaseSha = inputs.BaseSha.Length == 0 ? null : inputs.BaseSha,
            ChangedPaths = inputs.ChangedPaths,
            Team = stamp?.Team,
            TeamReason = stamp?.TeamReason,
            Facets = stamp?.Facets ?? [],
            SkippedFacets = stamp?.SkippedFacets ?? [],
            Layers = layers,
            Hashes = hashes,
            RecordedConfigHash = stamp?.ConfigHash,
            RecordedKinds = stamp?.Kinds,
            WorkflowHash = inputs.GraphHash,
            PolicyHash = inputs.Policy.Hash,
            Checks = checkRows,
            CheckSources = set.Sources,
            Prompts = prompts,
            Workflow = workflow,
            Models = models with { CliTierModels = ReviewEffectiveTierModel.Of(agents.Value.Cli) },
            Policy = inputs.Policy,
            Items = items,
            Drift = stamp?.Drift ?? [],
            Problems = problems.Distinct(StringComparer.Ordinal).ToList(),
            Guards = new ReviewEffectiveGuards(guards.Rules, decisions.GroupBy(d => d.Key, StringComparer.Ordinal).Select(g => g.First()).ToList()),
            PromptInputs = new ReviewFinalPromptInputs(checks, instructions, patchSet, bundles, guards, inputs.Binding, inputs.BaseSha, repoLabel),
        };
    }

    /// <summary>The reviewer instructions as the packs step composes them (sources, trust context, instance, per-repo, bundles, repo, patches).</summary>
    private async Task<ReviewerInstructions> InstructionsAsync(Inputs inputs, IReadOnlyList<ReviewBundle> bundles, ReviewPromptPatchSet? patchSet,
        List<string> problems, CancellationToken ct)
    {
        var review = settings.Value;
        var sourceLayers = review.Sources is { Count: > 0 } sources
            ? await ReviewSources.LoadInstructionsAsync(router, sources, problems, ct, pins is null ? null : await ReviewSourcePins.EffectiveAsync(pins, sources, ct))
            : [];
        var bundlePrompts = bundles
            .Where(b => ReviewLayerKinds.AboveRepo(b.Kind) && (patchSet is { IsEmpty: false } || b.File(ReviewBundleLayout.ReviewerPrompt) is not null))
            .Select(b => (ReviewReviewerInstructions.BundlePrefix + b.Label, b.File(ReviewBundleLayout.ReviewerPrompt) ?? "")).ToList();
        var pathPrompts = bundles
            .Where(b => b.Kind == ReviewLayerKinds.Path && (patchSet is { IsEmpty: false } || b.File(ReviewBundleLayout.ReviewerPrompt) is not null))
            .Select(b => (ReviewReviewerInstructions.BundlePrefix + b.Label, b.File(ReviewBundleLayout.ReviewerPrompt) ?? "")).ToList();
        try
        {
            return await ReviewReviewerInstructions.LoadAsync(review.ReviewerInstructionsPath, inputs.Binding.Host, inputs.Binding.Target, inputs.BaseSha, ct,
                sourceLayers, review.RepoReviewerInstructions, review.TrustContextFor(inputs.Binding.Target.Repo), bundlePrompts, patchSet,
                bundles.FirstOrDefault(b => b.Kind == ReviewLayerKinds.Repo)?.Label, pathPrompts);
        }
        catch (CodeHostException ex)
        {
            problems.Add($"The repo's reviewer prompt could not be read ({ex.Message}).");
            return ReviewerInstructions.None;
        }
    }

    /// <summary>
    /// The state templates as a run resolves them (GitHub #176): the instance's, each org, team and facet bundle's own copy and anchored
    /// patches, then the repo's copy and the repo bundle's patches. The templates the instance configures and any a layer touches.
    /// </summary>
    private async Task<IReadOnlyList<(string Target, string Title, string Text, IReadOnlyList<ReviewPromptSegment> Segments, ReviewPromptStampEntry? Entry)>>
        TemplatesAsync(Inputs inputs, IReadOnlyList<ReviewBundle> bundles, ReviewPromptPatchSet? patchSet, CancellationToken ct)
    {
        var instance = decisions.Value.StateTemplates;
        var names = new SortedSet<string>(instance.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var bundle in bundles.Where(b => b.Kind != ReviewLayerKinds.Repo))
        {
            foreach (var path in bundle.Files.Keys.Where(p => p.StartsWith(ReviewBundleLayout.PromptsFolder, StringComparison.Ordinal)
                         && p.EndsWith(".tpl", StringComparison.OrdinalIgnoreCase)))
                names.Add(path[ReviewBundleLayout.PromptsFolder.Length..^4]);
        }

        foreach (var patch in patchSet?.Patches ?? [])
        {
            if (patch.Target.StartsWith(ReviewPromptTargets.TemplatePrefix, StringComparison.Ordinal))
                names.Add(patch.Target[ReviewPromptTargets.TemplatePrefix.Length..]);
        }

        var templates = new List<(string, string, string, IReadOnlyList<ReviewPromptSegment>, ReviewPromptStampEntry?)>();
        foreach (var name in names)
        {
            var target = ReviewPromptTargets.Template(name);
            var set = patchSet ?? ReviewPromptPatchSet.Empty;
            var resolution = new ReviewPromptResolution(target, set);
            if (instance.GetValueOrDefault(name) is { } text)
                resolution.Add("instance", ReviewPromptAnchors.Parse(text, "instance"));
            var touched = set.For(target).Any();
            foreach (var bundle in bundles.Where(b => ReviewLayerKinds.AboveRepo(b.Kind)))
            {
                if (bundle.TemplateFile(name) is { } copy)
                {
                    resolution.Replace(bundle.Label, ReviewPromptAnchors.Parse(copy, bundle.Label));
                    touched = true;
                }

                resolution.ApplyLayer(bundle.Label);
            }

            if (await RepoFileAsync(inputs, $"{ReviewBundleLayout.RepoRoot}/{ReviewBundleLayout.PromptsFolder}{name}.tpl", ct) is { } repoCopy)
                resolution.Replace("repo", ReviewPromptAnchors.Parse(repoCopy, "repo"));
            resolution.ApplyLayer(bundles.FirstOrDefault(b => b.Kind == ReviewLayerKinds.Repo)?.Label);
            foreach (var bundle in bundles.Where(b => b.Kind == ReviewLayerKinds.Path))
            {
                if (bundle.TemplateFile(name) is { } copy)
                {
                    resolution.Replace(bundle.Label, ReviewPromptAnchors.Parse(copy, bundle.Label));
                    touched = true;
                }

                resolution.ApplyLayer(bundle.Label);
            }

            resolution.ApplyRemaining();
            if (resolution.Documents.Count == 0)
                continue;
            var document = resolution.Documents[^1].Doc;
            templates.Add((target, $"State template {name}", document.Render(), ReviewPromptSegment.Of(document), touched ? resolution.Entry() : null));
        }

        return templates;
    }

    private static async Task<string?> RepoFileAsync(Inputs inputs, string path, CancellationToken ct)
    {
        if (!inputs.Binding.Host.Capabilities.CanReadFiles || inputs.BaseSha.Length == 0)
            return null;
        try
        {
            return await inputs.Binding.Host.ReadFileAsync(inputs.Binding.Target, inputs.BaseSha, path, ct);
        }
        catch (CodeHostException)
        {
            return null;
        }
    }

    /// <summary>The layer stack: system defaults, the instance, each bundle the run read (or a preview would), the repo layer and the run's own.</summary>
    private static IReadOnlyList<ReviewEffectiveLayer> Layers(Inputs inputs, ReviewConfigBundleStamp? stamp, ReviewBundle? repoBundle, string repoLabel)
    {
        var layers = new List<ReviewEffectiveLayer>
        {
            new(ReviewEffectiveConfig.SystemLayer, ReviewEffectiveConfig.SystemLayer)
            {
                Name = "Antiphon", Sha = AntiphonVersion.Sha,
                Selected = "built-in defaults: the seed checks, the reviewer brief, the default workflow graph and the default policy",
            },
            new(ReviewEffectiveConfig.InstanceLayer, ReviewEffectiveConfig.InstanceLayer)
            {
                Name = "instance", Selected = "instance settings and files (Review:*), pinned sources, stored org/team/graph policy layers",
            },
        };
        foreach (var entry in stamp?.Bundles ?? [])
        {
            layers.Add(new ReviewEffectiveLayer(ReviewConfigBundleStamp.Label(entry), entry.Kind)
            {
                Name = entry.Name, Repo = entry.Repo, Path = entry.Path, Sha = entry.Sha, Ref = entry.Ref, Pinned = entry.Pinned, Hash = entry.Hash,
                Files = entry.Files, Selected = entry.Selected, Candidate = entry.Candidate,
                Link = ReviewEffectiveConfig.CommitLink(entry.Host, entry.Repo, entry.Sha),
            });
        }

        if (repoBundle is null && inputs.BaseSha.Length > 0)
            layers.Add(new ReviewEffectiveLayer(repoLabel, ReviewLayerKinds.Repo)
            {
                Name = inputs.Repo, Repo = inputs.Repo, Path = ReviewBundleLayout.RepoRoot, Sha = inputs.BaseSha, Pinned = true,
                Selected = "the repo's .antiphon/review at the base SHA", Link = ReviewEffectiveConfig.CommitLink(inputs.Host, inputs.Repo, inputs.BaseSha),
            });
        if (inputs.Overrides is not null || inputs.Policy.Layers.Any(l => l.Applied && l.Layer == ReviewPolicyLayering.RunLayer))
            layers.Add(new ReviewEffectiveLayer(ReviewEffectiveConfig.RunLayer, ReviewEffectiveConfig.RunLayer)
            {
                Name = "run", Selected = "the run's own overrides (an eval variant's checks, routes and bundles; policyOverrides)",
            });
        return layers;
    }

    /// <summary>The layer the unmarked nodes of a graph belong to: the default's (system), or a saved revision's.</summary>
    private static string SavedLayer(ReviewWorkflowScope? scope, string? name) => scope switch
    {
        ReviewWorkflowScope.Repository => $"repo saved revision {name}",
        ReviewWorkflowScope.Instance => $"instance saved revision {name}",
        _ => ReviewEffectiveConfig.SystemLayer,
    };

    /// <summary>The run's latest reviewer groups (its last grouping step's output), each with its tier and route.</summary>
    private static IReadOnlyList<ReviewEffectiveModelGroup> Groups(Domain.Entities.ReviewRun run, WorkflowDefinition graph)
    {
        var steps = graph.Nodes.Where(n => n.Run == ReviewWorkflowSteps.GroupChecks).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var latest = run.Nodes.Where(n => steps.Contains(n.NodeId) && n.OutputJson is not null)
            .OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence).FirstOrDefault();
        return (ReviewWalk.Output<GroupOutput>(latest)?.Groups ?? [])
            .Select(g => new ReviewEffectiveModelGroup(g.Key, g.Tier, g.EffectiveRoute.Describe(), g.CheckIds)).ToList();
    }

    /// <summary>
    /// The graph intake would pick now (as <c>SelectIntakeRevisionAsync</c>, without storing a revision): a named revision, else a saved
    /// instance or repo revision, else the effective default (with the instance overlay) and the layers' overlay stack on it.
    /// </summary>
    private async Task<(WorkflowDefinition Graph, string Hash, Guid? RevisionId, string Name, string BaseLayer)> PreviewGraphAsync(Guid? named,
        string? repositoryKey, ReviewResolvedLayers layers, List<string> notes, List<ReviewLayerItemState> items, CancellationToken ct,
        ReviewGuardSet? guards = null, List<ReviewGuardDecision>? decisions = null)
    {
        var overlays = layers.WorkflowOverlays;
        if (named is { } id)
        {
            var revision = await store.NamedRevisionAsync(id, ct)
                ?? throw new BadRequestException($"Workflow revision {id} does not exist.");
            if (revision.Scope == ReviewWorkflowScope.Repository && revision.RepositoryKey != repositoryKey)
                throw new BadRequestException($"Workflow revision {id} is saved for another repository.");
            // GitHub #179: as at intake, a run's own graph may not drop a locked node.
            if (workflows.MissingLockedNodes(ReviewWorkflowService.FromStoredGraph(revision.GraphJson), guards, ReviewGuardSet.RunIndex) is { Count: > 0 } missing)
                throw new BadRequestException($"Workflow revision {revision.Name} drops {string.Join(", ", missing.Select(m =>
                    $"node '{m.Target}', locked by {m.Layer} ({m.Describe()})"))}; a run cannot start on a graph without a locked node.", "review_guard_rejected");
            if (overlays.Count > 0)
                notes.Add($"The layers' workflow overlays ({string.Join(", ", overlays.Select(o => o.Layer))}) were not applied: the run was started on a named revision.");
            return (ReviewWorkflowService.FromStoredGraph(revision.GraphJson), revision.Hash, revision.Id, revision.Name, SavedLayer(revision.Scope, revision.Name));
        }

        var saved = await store.SavedRevisionAsync(repositoryKey, ct);
        if (saved is not null && saved.Scope == ReviewWorkflowScope.Repository && guards is not null
            && workflows.MissingLockedNodes(ReviewWorkflowService.FromStoredGraph(saved.GraphJson), guards, guards.RepoIndex) is { Count: > 0 } dropped)
        {
            foreach (var rule in dropped)
                decisions?.Add(ReviewGuardDecision.Of(rule, $"repo saved revision {saved.Name}", rule.Target, "remove", ReviewGuardDecision.Refused,
                    $"The repository's saved workflow revision {saved.Name} drops node '{rule.Target}', which is locked by {rule.Layer} ({rule.Describe()}); "
                    + "the run uses the effective default graph with the layers instead."));
            saved = null;
        }

        if (saved is not null)
        {
            if (overlays.Count > 0)
                notes.Add($"The layers' workflow overlays ({string.Join(", ", overlays.Select(o => o.Layer))}) were not applied: the run uses the saved revision {saved.Name}.");
            return (ReviewWorkflowService.FromStoredGraph(saved.GraphJson), saved.Hash, saved.Id, saved.Name, SavedLayer(saved.Scope, saved.Name));
        }

        var (effective, _, overlay) = workflows.ResolveEffective();
        WorkflowDefinition baseline;
        string hash;
        if (effective is not null)
        {
            baseline = effective;
            hash = overlay is null ? workflows.DefaultHash : effective.Hash();
        }
        else
        {
            // The instance overlay does not apply: a run keeps the last good effective graph.
            var prefix = workflows.OverlayRevisionPrefix + " ";
            var lastGood = await store.LastGoodOverlayAsync(prefix, ct);
            baseline = lastGood is null ? workflows.Default : ReviewWorkflowService.FromStoredGraph(lastGood.GraphJson);
            hash = lastGood?.Hash ?? workflows.DefaultHash;
            notes.Add("The instance workflow overlay does not apply; a run keeps the last good effective graph.");
        }

        var graph = baseline;
        if (overlays.Count > 0)
        {
            var (layered, _, layerNotes, layerItems, layerGuards) = workflows.ResolveLayered(baseline, overlays, layers.Locks, guards);
            notes.AddRange(layerNotes);
            items.AddRange(layerItems);
            decisions?.AddRange(layerGuards);
            var layeredHash = layered.Hash();
            if (layeredHash != hash && layeredHash != baseline.Hash())
                (graph, hash) = (layered, layeredHash);
        }

        var revisionId = await store.UnscopedRevisionIdAsync(hash, ct);
        return (graph, hash, revisionId, workflows.Default.Name, ReviewEffectiveConfig.SystemLayer);
    }
}
