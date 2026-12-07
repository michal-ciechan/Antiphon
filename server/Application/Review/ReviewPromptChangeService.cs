using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #181: a recorded prompt change request, its proposal (layer, patch, final-prompt diff) and its pull request.</summary>
public sealed record ReviewPromptChangeDto(Guid Id, Guid? RunId, ReviewHost Host, string Repo, string Target, string? Anchor, string? PromptKey,
    string Request, string RequestedBy, string Status)
{
    public string? LayerKind { get; init; }
    public string? Layer { get; init; }
    public string? LayerRepo { get; init; }
    public string? FilePath { get; init; }
    public string? Why { get; init; }
    public string? Summary { get; init; }
    public string? PatchText { get; init; }
    public string? BeforePrompt { get; init; }
    public string? AfterPrompt { get; init; }
    public string? PromptDiff { get; init; }
    public string? Guard { get; init; }
    public string? Problem { get; init; }
    public string? Model { get; init; }
    public decimal CostUsd { get; init; }
    public int? PullRequestNumber { get; init; }
    public string? PullRequestUrl { get; init; }
    public string? Branch { get; init; }
    public string? EvalVariant { get; init; }
    public string? EvalId { get; init; }
    public string? ConfirmedBy { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime UpdatedAt { get; init; }
    public DateTime? ConfirmedAt { get; init; }

    /// <summary>The proposal's section changes of the final prompt (only on the response that made the proposal).</summary>
    public IReadOnlyList<ReviewFinalPromptChange> Changes { get; init; } = [];

    public static ReviewPromptChangeDto From(ReviewPromptChangeRequest r) => new(r.Id, r.RunId, r.Host, r.Repo, r.Target, r.Anchor, r.PromptKey,
        r.Request, r.RequestedBy, r.Status)
    {
        LayerKind = r.LayerKind, Layer = r.Layer, LayerRepo = r.LayerRepo, FilePath = r.FilePath, Why = r.Why, Summary = r.Summary,
        PatchText = r.PatchText, BeforePrompt = r.BeforePrompt, AfterPrompt = r.AfterPrompt, PromptDiff = r.PromptDiff, Guard = r.Guard,
        Problem = r.Problem, Model = r.Model, CostUsd = r.CostUsd, PullRequestNumber = r.PullRequestNumber, PullRequestUrl = r.PullRequestUrl,
        Branch = r.Branch, EvalVariant = r.EvalVariant, EvalId = r.EvalId, ConfirmedBy = r.ConfirmedBy, CreatedAt = r.CreatedAt,
        UpdatedAt = r.UpdatedAt, ConfirmedAt = r.ConfirmedAt,
    };
}

/// <summary>
/// GitHub #181: <c>POST /api/review-prompt-changes</c>: a change to <see cref="Target"/> (and the section <see cref="Anchor"/>) in plain words,
/// made on a run's prompts (<see cref="RunId"/>: the repo, PR, base and groups now) or a preview; <see cref="Layer"/> asks for a layer
/// (<c>repo</c>, <c>team</c>, <c>org</c>), else the agent picks; <see cref="PromptKey"/> is the final prompt whose before and after are shown.
/// </summary>
public sealed record ReviewPromptChangeCreateRequest(string? Request, string? Target, string? Anchor = null, Guid? RunId = null,
    ReviewConfigPreviewRequest? Preview = null, string? PromptKey = null, string? Layer = null, IReadOnlyList<ReviewFinalPromptGroup>? Groups = null);

/// <summary>GitHub #181: <c>POST /api/review-prompt-changes/{id}/confirm</c>: open the pull request; optionally evaluate it on a suite (#165).</summary>
public sealed record ReviewPromptChangeConfirmRequest(string? EvalSuite = null, string? BaseRef = null);

/// <summary>
/// GitHub #181: change by prompt. A person describes a change to a prompt in words; the change agent (<see cref="IReviewPromptChangeAgent"/>,
/// the top-tier completion chain by default) picks the layer it belongs in (the repo's <c>.antiphon/review</c>, the team bundle, the org
/// bundle) among those the person may write, and writes the smallest change there: an anchored patch (#176). The patch is applied to a
/// preview of the layers (#178) as if merged, so the final prompt before and after is shown and every guard (#179) applies: a change a
/// guard refuses is recorded as refused, naming the guard. On confirmation the pull request is opened against the repo that owns the layer
/// through the code host (with the request, the layer and why, and the final prompt before and after), optionally with an eval variant
/// (#165) pointing at its branch. Repo write access is needed for the repo layer, team membership for a team bundle, and a review policy
/// administrator for the org layer.
/// </summary>
public sealed class ReviewPromptChangeService(
    AppDbContext db,
    IReviewStore runs,
    ReviewReadScope reads,
    ReviewViewer viewer,
    ReviewFinalPromptService prompts,
    CodeHostRouter router,
    IOptions<ReviewSettings> settings,
    IReviewPromptChangeAgent agent,
    TimeProvider time,
    ReviewTriggerSnapshot? triggers = null,
    IReviewRepoAccess? access = null,
    ReviewEvalService? evals = null)
{
    public const string Proposed = "proposed";
    public const string Refused = "refused";
    public const string Failed = "failed";
    public const string Opened = "opened";

    public async Task<IReadOnlyList<ReviewPromptChangeDto>> ListAsync(Guid? runId, string? repo, CancellationToken ct)
    {
        if (runId is { } id)
            await reads.RequireRunAsync(id, viewer, ct);
        else if (string.IsNullOrWhiteSpace(repo))
            throw new BadRequestException("Name a runId or a repo.");
        else
            await RequireRepoReadAsync(ReviewHost.GitHub, repo.Trim(), ct);
        return await prompts.ChangesAsync(runId, runId is null ? repo!.Trim() : null, ct);
    }

    public async Task<ReviewPromptChangeDto> GetAsync(Guid id, CancellationToken ct)
    {
        var request = await db.ReviewPromptChangeRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct)
            ?? throw new NotFoundException("Review prompt change", id);
        await RequireRepoReadAsync(request.Host, request.Repo, ct);
        return ReviewPromptChangeDto.From(request);
    }

    /// <summary><c>POST /api/review-prompt-changes</c>: the agent's proposal with the final prompt before and after, recorded; nothing is opened yet.</summary>
    public async Task<ReviewPromptChangeDto> CreateAsync(ReviewPromptChangeCreateRequest request, CancellationToken ct)
    {
        var words = request.Request?.Trim() ?? "";
        if (words.Length is 0 or > 4000)
            throw new BadRequestException("Describe the change in 1 to 4,000 characters (request).");
        if (ReviewPromptTargets.Normalize(request.Target, out var targetProblem) is not { } target || target == ReviewPromptTargets.Unknown)
            throw new BadRequestException($"target: {targetProblem ?? "name a prompt (reviewer-brief, reviewer, check:<id>, template:<name>)."}");
        var anchor = string.IsNullOrWhiteSpace(request.Anchor) ? null : request.Anchor.Trim();
        if (anchor is not null && !ReviewPromptAnchors.IsAnchorId(anchor))
            throw new BadRequestException("anchor: an anchor is letters, digits, '-', '_' or '.'.");
        var layers = settings.Value.Layers ?? new ReviewLayerSettings();
        if (!layers.IsConfigured)
            throw new BadRequestException("A prompt change is written as an anchored patch (GitHub #176) in a layer bundle, which a run reads only with "
                + "Review:Layers configured; set Review:Layers:RepoBundle: true to read the repo's .antiphon/review patches.", "review_layers_not_configured");

        var (preview, groups) = await ContextAsync(request, ct);
        var (before, view) = await prompts.PreviewViewAsync(preview, groups, null, ct, null);
        var inputs = view.PromptInputs!;
        var prompt = view.Prompts.FirstOrDefault(p => ReviewPromptTargets.Same(p.Target, target))
            ?? throw new BadRequestException($"The prompt {target} is not in this configuration.");

        // The layers the change may be written to, with whether the viewer may write each.
        var candidates = new List<(ReviewPromptChangeLayer Layer, ReviewBundle? Bundle)>();
        var repoBundle = inputs.Bundles.FirstOrDefault(b => b.Kind == ReviewLayerKinds.Repo);
        var repositoryKey = preview.RepositoryKey;
        var repoAllowed = await MayWriteAsync(ReviewLayerKinds.Repo, preview.Repo, repositoryKey, null, ct);
        candidates.Add((new ReviewPromptChangeLayer(ReviewLayerKinds.Repo, repoBundle?.Label ?? inputs.RepoLabel, preview.Repo, ReviewBundleLayout.RepoRoot,
            repoAllowed.Allowed, repoAllowed.Why), repoBundle));
        foreach (var bundle in inputs.Bundles.Where(b => b.Kind is ReviewLayerKinds.Team or ReviewLayerKinds.Org))
        {
            var allowed = await MayWriteAsync(bundle.Kind, bundle.Repo, null, bundle.Kind == ReviewLayerKinds.Team ? bundle.Name : null, ct);
            candidates.Add((new ReviewPromptChangeLayer(bundle.Kind, bundle.Label, bundle.Repo, bundle.Root.Length == 0 ? "." : bundle.Root, allowed.Allowed,
                allowed.Why), bundle));
        }

        if (candidates.All(c => !c.Layer.Allowed))
            throw new ForbiddenException("A prompt change needs write access to the repo, membership of its team (for the team bundle) or a review "
                + $"policy administrator (for the org layer): {string.Join("; ", candidates.Select(c => $"{c.Layer.Kind}: {c.Layer.Why}"))}.",
                "review_prompt_change_forbidden");

        var preferred = string.IsNullOrWhiteSpace(request.Layer) ? null : request.Layer.Trim().ToLowerInvariant();
        if (preferred is not null && candidates.All(c => c.Layer.Kind != preferred))
            throw new BadRequestException($"layer: '{request.Layer}' is not one of the layers this repo's prompts read ({string.Join(", ", candidates.Select(c => c.Layer.Kind))}).");
        var locks = inputs.PatchSet ?? ReviewPromptPatchSet.Empty;
        var sections = prompt.Segments.Select(s => new ReviewPromptChangeSection(s.Anchor, s.Text, s.SetBy,
            s.Anchor is { } a && locks.LockOf(prompt.Target, a, ReviewGuardSet.RunIndex) is { } locked
                ? locked.Guard ?? $"built-in lock {prompt.Target}#{a}" : null)).ToList();

        var now = time.GetUtcNow().UtcDateTime;
        var record = new ReviewPromptChangeRequest
        {
            Id = Guid.NewGuid(), RunId = request.RunId, Host = preview.Host, Repo = preview.Repo, Target = prompt.Target, Anchor = anchor,
            Request = words, RequestedBy = viewer.Login, Status = Failed, CreatedAt = now, UpdatedAt = now,
            PreviewJson = JsonSerializer.Serialize(new StoredContext(preview, groups?.Select(g => new ReviewFinalPromptGroup(g.Key, g.CheckIds, g.Tier)).ToList()),
                ReviewWalk.Json),
        };
        var proposal = await agent.ProposeAsync(new ReviewPromptChangeAgentRequest(words, prompt.Target, anchor, prompt.Text, sections,
            candidates.Select(c => c.Layer).ToList(), preferred, layers.EffectivePromptChangeChain), ct);
        record.Model = proposal.Model;
        record.CostUsd = proposal.CostUsd;
        record.Why = Cap(proposal.Why, 4000);
        record.Summary = Cap(proposal.Summary, 1000);
        IReadOnlyList<ReviewFinalPromptChange> changes = [];
        var chosen = candidates.FirstOrDefault(c => c.Layer.Kind == (preferred ?? proposal.Layer));
        if (proposal.Problem is { } problem)
            record.Problem = Cap(problem, 2000);
        else if (chosen.Layer is null)
            record.Problem = $"The agent chose the layer '{proposal.Layer}', which is not one this repo's prompts read.";
        else if (!chosen.Layer.Allowed)
        {
            (record.Status, record.LayerKind, record.Layer, record.LayerRepo) = (Refused, chosen.Layer.Kind, chosen.Layer.Label, chosen.Layer.Repo);
            record.Problem = $"The change belongs in the {chosen.Layer.Kind} layer ({chosen.Layer.Label}), which you may not write: {chosen.Layer.Why}.";
        }
        else
        {
            changes = await ProposeAsync(record, proposal, chosen.Layer, chosen.Bundle, preview, groups, before, prompt.Text, request.PromptKey, ct);
        }

        db.ReviewPromptChangeRequests.Add(record);
        await db.SaveChangesAsync(ct);
        return ReviewPromptChangeDto.From(record) with { Changes = changes };
    }

    /// <summary>
    /// The proposal as a patch file in <paramref name="layer"/>: applied to the layers as if merged, so the guards decide (a refused operation
    /// refuses the request, naming the guard) and the final prompt before and after are recorded with their diff.
    /// </summary>
    private async Task<IReadOnlyList<ReviewFinalPromptChange>> ProposeAsync(ReviewPromptChangeRequest record, ReviewPromptChangeProposal proposal,
        ReviewPromptChangeLayer layer, ReviewBundle? bundle, ReviewConfigPreviewRequest preview, IReadOnlyList<ReviewGroup>? groups,
        ReviewFinalPromptsDto before, string beforeText, string? promptKey, CancellationToken ct)
    {
        (record.LayerKind, record.Layer, record.LayerRepo) = (layer.Kind, layer.Label, layer.Repo);
        var relative = $"{ReviewBundleLayout.PromptsFolder}request-{record.Id.ToString("N")[..8]}{ReviewPromptPatchFile.Suffix}";
        var root = layer.Path is "." or "" ? "" : layer.Path.Trim('/');
        record.FilePath = root.Length == 0 ? relative : $"{root}/{relative}";
        var text = PatchText(record.Target, proposal);
        record.PatchText = text;
        var parsed = ReviewPromptPatchFile.Parse(text, layer.Label, 0, relative);
        if (text.Length == 0 || parsed.Problem is not null)
        {
            record.Problem = Cap(parsed.Problem ?? "The agent proposed no change (no operation and no text to add).", 2000);
            return [];
        }

        // The layers as if the change were merged: the patch file in its layer's bundle (a repo bundle of its own when the repo has none yet).
        IReadOnlyList<ReviewBundle> Candidate(IReadOnlyList<ReviewBundle> bundles)
        {
            var list = bundles.ToList();
            var index = bundle is null ? -1 : list.FindIndex(b => b.Label == bundle.Label);
            if (index >= 0)
                list[index] = list[index] with { Files = new Dictionary<string, string>(list[index].Files, StringComparer.Ordinal) { [relative] = text } };
            else if (layer.Kind == ReviewLayerKinds.Repo && preview.BaseSha is { Length: > 0 } sha)
                list.Add(new ReviewBundle(ReviewLayerKinds.Repo, preview.Repo, preview.Host, preview.Repo, ReviewBundleLayout.RepoRoot, sha, true, null,
                    new Dictionary<string, string>(StringComparer.Ordinal) { [relative] = text }, []) { Selected = "the repo's .antiphon/review at the base SHA" });
            return list;
        }

        var (after, afterView) = await prompts.PreviewViewAsync(preview with { BaseSha = before.BaseSha ?? preview.BaseSha }, groups, null, ct, Candidate);
        var resolved = afterView.Prompts.FirstOrDefault(p => ReviewPromptTargets.Same(p.Target, record.Target));
        var records = (resolved?.Patches ?? []).Where(r => r.File == relative).ToList();
        if (records.FirstOrDefault(r => r.Outcome == ReviewPromptPatchRecord.Refused) is { } refused)
        {
            record.Status = Refused;
            record.Guard = Cap($"{refused.Guard ?? $"built-in lock {record.Target}#{refused.Anchor}"} (set by {refused.GuardLayer ?? ReviewPromptAnchors.BuiltIn})", 500);
            record.Problem = Cap($"A guard refuses this change: @{refused.Op} {refused.Anchor} of {record.Target} is locked by "
                + $"{refused.Guard ?? "the built-in lock"} set by {refused.GuardLayer ?? ReviewPromptAnchors.BuiltIn}; only an append or prepend to it is allowed."
                + (refused.Problem is { } why ? $" {why}" : ""), 2000);
            return [];
        }

        if (records.FirstOrDefault(r => r.IsConflict) is { } conflict)
        {
            record.Problem = Cap($"The patch does not apply: @{conflict.Op} {conflict.Anchor}: {conflict.Problem ?? conflict.Outcome}.", 2000);
            return [];
        }

        if (records.Count == 0 && resolved?.Text == beforeText)
        {
            record.Problem = $"The patch changed nothing in {record.Target} (the run does not read it there).";
            return [];
        }

        // The final prompt the request was made on (or the first that holds the prompt), before and after.
        var key = before.Prompts.Any(p => p.Key == promptKey) ? promptKey
            : before.Prompts.FirstOrDefault(p => p.Parts.Any(part => part.Sections.Any(s => s.Target is { } t && ReviewPromptTargets.Same(t, record.Target))))?.Key
            ?? before.Prompts.FirstOrDefault()?.Key;
        var old = before.Prompts.FirstOrDefault(p => p.Key == key);
        var @new = after.Prompts.FirstOrDefault(p => p.Key == key);
        record.PromptKey = key;
        record.Status = Proposed;
        if (old is not null && @new is not null)
        {
            record.BeforePrompt = old.Text;
            record.AfterPrompt = @new.Text;
            record.PromptDiff = ReviewFinalPrompts.PromptDiff(old, @new).Text;
            return ReviewFinalPrompts.Diff(before, after).Changes.Where(c => c.Prompt == key).ToList();
        }

        // A prompt no reviewer prompt holds (a state template): its own text before and after.
        record.BeforePrompt = beforeText;
        record.AfterPrompt = resolved?.Text;
        record.PromptDiff = ReviewFinalPrompts.LineDiff(beforeText, resolved?.Text ?? "").Text;
        return [];
    }

    /// <summary><c>POST /api/review-prompt-changes/{id}/confirm</c>: opens the pull request against the repo that owns the layer.</summary>
    public async Task<ReviewPromptChangeDto> ConfirmAsync(Guid id, ReviewPromptChangeConfirmRequest request, CancellationToken ct)
    {
        var record = await db.ReviewPromptChangeRequests.FirstOrDefaultAsync(r => r.Id == id, ct) ?? throw new NotFoundException("Review prompt change", id);
        await RequireRepoReadAsync(record.Host, record.Repo, ct);
        if (record.Status != Proposed || record.LayerKind is null || record.LayerRepo is null || record.FilePath is null || record.PatchText is null)
            throw new ConflictException($"Prompt change {id} is {record.Status}; only a proposed change can be confirmed.", "review_prompt_change_not_proposed");
        var team = record.LayerKind == ReviewLayerKinds.Team && record.Layer is { } label ? TeamOf(label) : null;
        var allowed = await MayWriteAsync(record.LayerKind, record.LayerKind == ReviewLayerKinds.Repo ? record.Repo : record.LayerRepo,
            record.LayerKind == ReviewLayerKinds.Repo ? StoredContext.Read(record.PreviewJson)?.Preview?.RepositoryKey : null, team, ct);
        if (!allowed.Allowed)
            throw new ForbiddenException($"Opening this change needs {allowed.Why}.", "review_prompt_change_forbidden");

        var binding = PullRequestHost(router, record.Host, record.LayerRepo);
        var suite = string.IsNullOrWhiteSpace(request.EvalSuite) ? null : request.EvalSuite.Trim();
        var branch = $"antiphon/prompt-change-{record.Id.ToString("N")[..12]}";
        var variant = suite is not null && record.LayerKind is ReviewLayerKinds.Team or ReviewLayerKinds.Org ? $"prompt-change-{record.Id.ToString("N")[..8]}" : null;
        var title = $"Review prompts: {Short(record.Summary is { Length: > 0 } summary ? summary : record.Request, 90)}";
        var body = Body(record, branch, suite, variant);
        CodeHostOpenedPullRequest opened;
        try
        {
            opened = await binding.Host.OpenPullRequestAsync(binding.Target, new CodeHostPullRequestDraft(branch, string.IsNullOrWhiteSpace(request.BaseRef) ? null : request.BaseRef.Trim(),
                title, body, new Dictionary<string, string>(StringComparer.Ordinal) { [record.FilePath] = record.PatchText },
                $"review prompts: {Short(record.Summary is { Length: > 0 } s ? s : record.Request, 60)} (prompt change {record.Id.ToString("N")[..8]})"), ct);
        }
        catch (CodeHostException ex)
        {
            record.Problem = Cap($"Opening the pull request failed: {ex.Message}", 2000);
            record.UpdatedAt = time.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct);
            throw new BadRequestException(record.Problem, "review_prompt_change_pr_failed");
        }

        var now = time.GetUtcNow().UtcDateTime;
        (record.Status, record.PullRequestNumber, record.PullRequestUrl, record.Branch) = (Opened, opened.Number, opened.Url, opened.Branch);
        (record.ConfirmedBy, record.ConfirmedAt, record.UpdatedAt) = (viewer.Login, now, now);
        record.Problem = null;

        // GitHub #165: an eval of the change on a suite: a variant with the layer read from the pull request's branch.
        if (suite is not null)
        {
            if (variant is null || evals is null)
                record.Problem = "No eval was started: an eval variant points at an org, team or facet layer (the repo layer is each case's own base); "
                    + "review the pull request itself to see the change.";
            else
            {
                try
                {
                    await evals.SaveVariantAsync(variant, new ReviewEvalVariantRequest
                    {
                        Name = variant, Description = Short($"Prompt change {record.Id.ToString("N")[..8]}: {record.Summary ?? record.Request}", 900),
                        Bundles = [new ReviewBundleOverride { Layer = record.LayerKind, Ref = opened.Branch }],
                    }, ct);
                    record.EvalVariant = variant;
                    record.EvalId = (await evals.StartAsync(new ReviewEvalStartRequest(suite, Variant: variant), ct)).EvalId;
                }
                catch (Exception ex) when (ex is HttpException or CodeHostException or InvalidOperationException)
                {
                    record.Problem = Cap($"The pull request is open; the eval on {suite} did not start: {ex.Message}", 2000);
                }
            }
        }

        await db.SaveChangesAsync(ct);
        return ReviewPromptChangeDto.From(record);
    }

    /// <summary>
    /// The code host that opens a pull request on <paramref name="repo"/> (the repo that owns a layer): 400 <c>review_prompt_change_no_host</c>
    /// when none serves it or it cannot open pull requests. GitHub #191: the learn workflow opens its per-layer pull requests the same way.
    /// </summary>
    internal static CodeHostBinding PullRequestHost(CodeHostRouter router, ReviewHost host, string repo)
    {
        CodeHostBinding binding;
        try
        {
            binding = router.Resolve(host, repo, null, null, null);
        }
        catch (CodeHostException ex)
        {
            throw new BadRequestException($"No code host serves {repo}: {ex.Message}", "review_prompt_change_no_host");
        }

        if (!binding.Host.Capabilities.CanOpenPullRequests)
            throw new BadRequestException($"The code host of {repo} cannot open pull requests.", "review_prompt_change_no_host");
        return binding;
    }

    /// <summary>The preview the change is made against: a run's repo, PR, base, team and groups, else the request's preview.</summary>
    private async Task<(ReviewConfigPreviewRequest Preview, IReadOnlyList<ReviewGroup>? Groups)> ContextAsync(ReviewPromptChangeCreateRequest request,
        CancellationToken ct)
    {
        var groups = ReviewFinalPromptService.Groups(request.Groups);
        if (request.RunId is not { } runId)
            return (request.Preview ?? throw new BadRequestException("Name the run (runId) or the preview (preview) the change is made on."), groups);

        var run = await runs.FindRunAsync(reads.ScopeFor(viewer), runId, ReviewRunGraph.Walk, tracked: false, ct) ?? throw reads.RunNotFound(runId);
        var stamp = ReviewConfigBundleStamp.Read(run.ConfigBundles);
        var iteration = run.Iterations.OrderByDescending(i => i.Iteration).FirstOrDefault();
        var preview = new ReviewConfigPreviewRequest(run.Subject.Repo, run.Subject.Host, iteration?.BaseSha ?? run.Subject.BaseSha, Team: stamp?.Team,
            PrNumber: run.Subject.PrNumber, RepositoryKey: run.Subject.ProviderRepositoryKey);
        return (preview, groups ?? await prompts.RunGroupsAsync(runId, ct));
    }

    /// <summary>Whether the viewer may write a layer: repo write access (or a grant to write it), team membership, or an administrator.</summary>
    private async Task<(bool Allowed, string? Why)> MayWriteAsync(string kind, string repo, string? repositoryKey, string? team, CancellationToken ct)
    {
        if (ReviewPolicyService.IsPolicyAdmin(reads, viewer))
            return (true, null);
        switch (kind)
        {
            case ReviewLayerKinds.Repo:
                if (repositoryKey is not null && viewer.WritableRepositoryKeys?.Contains(repositoryKey) == true)
                    return (true, null);
                if (!settings.Value.Auth.IsGitHub && viewer.ByoaKeyId is null && access is not null
                    && ReviewAuthSettings.Rank(repositoryKey is null
                        ? await access.GetLoginPermissionAsync(repo, viewer.Login, ct)
                        : await access.GetLoginPermissionAsync(repo, repositoryKey, viewer.Login, ct)) >= ReviewAuthSettings.Rank("write"))
                    return (true, null);
                return (false, $"write access to {repo}");
            case ReviewLayerKinds.Team:
                if (team is not null && viewer.ByoaKeyId is null && triggers is not null
                    && await triggers.IsTeamMemberAsync(new ReviewPollingRepo { Repo = team }, team, viewer.Login, ct))
                    return (true, null);
                return (false, $"membership of team {team ?? "(unknown)"}");
            default:
                return (false, "a review policy administrator (instance-wide access, on Review:WorkflowEditors)");
        }
    }

    private async Task RequireRepoReadAsync(ReviewHost host, string repo, CancellationToken ct)
    {
        if (!reads.HasInstanceScope(viewer) && await reads.GrantedRepositoryKeyAsync(viewer, host, repo, ct) is null)
            throw new ForbiddenException("You need access to the repository to see its prompt changes.", "review_run_repo_scope");
    }

    /// <summary>The patch file: front matter naming the prompt, then each operation; or an <c>extends</c> patch for a prompt without anchors.</summary>
    internal static string PatchText(string target, ReviewPromptChangeProposal proposal)
    {
        var ops = proposal.Ops.Where(o => o.Op.Length > 0 && o.Anchor.Length > 0).ToList();
        if (ops.Count == 0)
            return proposal.Extends is { Length: > 0 } extends ? $"---\nextends: {target}\n---\n{extends.Trim('\n')}\n" : "";
        var text = new StringBuilder("---\npatches: ").Append(target).Append("\n---\n");
        foreach (var op in ops)
        {
            text.Append('@').Append(op.Op).Append(' ').Append(op.Anchor).Append('\n');
            if (op.Op != "remove")
                text.Append(op.Text.ReplaceLineEndings("\n").Trim('\n')).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>The pull request's body: the request, the layer and why, the patch, the final prompt diff and the eval.</summary>
    private static string Body(ReviewPromptChangeRequest record, string branch, string? suite, string? variant)
    {
        var body = new StringBuilder()
            .AppendLine("A review prompt change requested through Antiphon (GitHub #181).").AppendLine()
            .AppendLine("**Request** (by " + record.RequestedBy + "):").AppendLine()
            .AppendLine("> " + record.Request.ReplaceLineEndings("\n").Replace("\n", "\n> ")).AppendLine()
            .AppendLine($"**Prompt:** `{record.Target}`{(record.Anchor is { } anchor ? $" section `{anchor}`" : "")}")
            .AppendLine($"**Layer:** {record.LayerKind} (`{record.Layer}`), file `{record.FilePath}`")
            .AppendLine($"**Why this layer:** {record.Why}").AppendLine()
            .AppendLine("**Patch** (an anchored patch, GitHub #176):").AppendLine().AppendLine("```markdown").AppendLine(record.PatchText?.TrimEnd()).AppendLine("```")
            .AppendLine().AppendLine($"**Final prompt before and after** (`{record.PromptKey}`; generated text and run values as placeholders):").AppendLine()
            .AppendLine("```diff").AppendLine(Short(record.PromptDiff ?? "(no change in the final prompt)", 20_000).TrimEnd()).AppendLine("```");
        if (suite is not null)
            body.AppendLine().AppendLine(variant is null
                ? $"**Eval:** not started on {suite}: the repo layer is each case's own base."
                : $"**Eval:** variant `{variant}` reads the {record.LayerKind} layer from `{branch}`; started on suite `{suite}`.");
        body.AppendLine().AppendLine($"Prompt change `{record.Id}`; proposed by the change agent{(record.Model is { } model ? $" ({model})" : "")}.");
        return body.ToString().ReplaceLineEndings("\n");
    }

    /// <summary>The team of a team layer's label (<c>team acme/payments@sha12</c> is <c>acme/payments</c>).</summary>
    private static string? TeamOf(string label)
    {
        var name = label.StartsWith(ReviewLayerKinds.Team + " ", StringComparison.Ordinal) ? label[(ReviewLayerKinds.Team.Length + 1)..] : label;
        var at = name.LastIndexOf('@');
        return at > 0 ? name[..at] : name;
    }

    private static string? Cap(string? text, int max) => text is null ? null : text.Length <= max ? text : text[..max];

    private static string Short(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";

    /// <summary>What a change request was made against, so confirming reads the same context.</summary>
    private sealed record StoredContext(ReviewConfigPreviewRequest? Preview, IReadOnlyList<ReviewFinalPromptGroup>? Groups)
    {
        public static StoredContext? Read(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;
            try
            {
                return JsonSerializer.Deserialize<StoredContext>(json, ReviewWalk.Json);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
