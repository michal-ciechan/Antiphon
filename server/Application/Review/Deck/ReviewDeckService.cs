using System.Collections.Concurrent;
using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #217: a deck as the Deck tab and the standalone page list it. <see cref="StandalonePath"/> is the stable web page of this deck
/// (add <c>#/3</c> for slide 3); <see cref="DownloadPath"/> is the single-file HTML; <see cref="CurrentRun"/> is false for a deck of
/// another run of the same PR. GitHub #218: the call's tokens and cost, the regenerations' cost and the total; <see cref="Stale"/> when the
/// deck describes another head SHA or an older prompt version than the run's (it stays readable, labelled with its SHA).
/// </summary>
public sealed record ReviewDeckSummaryDto(Guid Id, Guid RunId, string Repo, int? PrNumber, string HeadSha, int Iteration, string Kind, string Title,
    string? FocusFile, string Source, string? CreatedBy, int Slides, string? Model, decimal CostUsd, DateTime CreatedAt, bool CurrentRun,
    string StandalonePath, string DownloadPath, string PromptVersion = "", long InputTokens = 0, long OutputTokens = 0,
    decimal RegenerationCostUsd = 0, decimal TotalCostUsd = 0, bool Stale = false, string? StaleReason = null, Guid? PreviousDeckId = null,
    string? PreviousHeadSha = null, string? UpdateMode = null);

/// <summary>
/// GitHub #217: a run's decks and every readable deck of its PR. <see cref="DeckNode"/> is the run's workflow deck node, or null when its
/// graph has none (the default). GitHub #218: <see cref="Generation"/> is the deck setting in force for this viewer and who set it;
/// <see cref="State"/> is <c>ready</c> (a deck exists at the run's head and prompt version), <c>stale</c> (only older ones exist),
/// <c>none</c> (never generated) or <c>disabled</c> (<c>never</c>); <see cref="CurrentDeckId"/> is the ready deck;
/// <see cref="EstimatedCostUsd"/> is what a generation is likely to cost (the repo's recent decks), or null with no history.
/// </summary>
public sealed record ReviewDeckListDto(Guid RunId, IReadOnlyList<ReviewDeckSummaryDto> Decks, string? DeckNode,
    ReviewDeckGenerationSetting? Generation = null, string? HeadSha = null, string? PromptVersion = null, string State = "none",
    Guid? CurrentDeckId = null, decimal? EstimatedCostUsd = null, bool Incremental = true, int BudgetChars = 0);

/// <summary>
/// GitHub #217: one deck with its story and hunks JSON and the engine's notes. GitHub #218: <see cref="SlideVersions"/> holds every version
/// of each regenerated slide (the story holds the latest).
/// </summary>
public sealed record ReviewDeckDto(ReviewDeckSummaryDto Deck, JsonElement Story, JsonElement Hunks, IReadOnlyList<string> Problems,
    IReadOnlyList<ReviewDeckSlideVersion>? SlideVersions = null, ReviewDeckUpdate? Update = null);

/// <summary>
/// GitHub #217: an on-demand deck request; <see cref="Focus"/> is a changed path or a diff anchor from the request URL. GitHub #218
/// follow-up: <see cref="Rebuild"/> writes the deck from scratch, ignoring any previous deck of the PR (the Deck tab's "Rebuild from scratch").
/// </summary>
public sealed record ReviewDeckGenerateRequest(string? Focus, bool Rebuild = false);

/// <summary>
/// GitHub #218: what opening the deck gave: the deck at the run's head and prompt version, whether it came from the cache (no model call)
/// and how many model calls opening it made (0 from the cache, else the one generation call and any fallbacks of its chain).
/// </summary>
public sealed record ReviewDeckOpenDto(ReviewDeckSummaryDto Deck, bool Cached, int ModelCalls);

/// <summary>GitHub #218: a regenerated slide: the deck after it and the new version with its model, tokens and cost.</summary>
public sealed record ReviewDeckSlideRegeneratedDto(ReviewDeckDto Deck, ReviewDeckSlideVersion Version);

/// <summary>
/// GitHub #217: the deck routes behind the run's read scope. A viewer who cannot read the run gets 403 (the run exists, but not for
/// them) and an unknown run is 404; any user who can read the run can list, open, download and generate its decks. GitHub #218: the
/// deck is lazy by default: <see cref="OpenAsync"/> serves the deck cached under repo, PR, head SHA, kind and prompt version, or makes the
/// one generation call the first time; <c>deck.generation: never</c> (a layer, or the viewer's own preference) refuses generation and the
/// download.
/// </summary>
public sealed class ReviewDeckService(IReviewStore store, IReviewDeckStore decks, ReviewReadScope reads, ReviewViewer viewer,
    IServiceProvider services, IReviewWalkStore walkStore, IUnitOfWork work, ReviewWorkflowService workflows, TimeProvider time,
    IOptions<ReviewPolicySettings> policy, IReviewUserPreferenceStore preferences)
{
    // One generation per cache key at a time in this process, so two viewers opening a fresh deck together make one call.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Generating = new(StringComparer.Ordinal);

    public async Task<ReviewDeckListDto> ListAsync(Guid runId, CancellationToken ct)
    {
        var run = await ReadableRunAsync(runId, ReviewRunGraph.Walk, ct);
        var setting = await SettingAsync(run, ct);
        var head = HeadOf(run);
        var scope = reads.ScopeFor(viewer);
        var visible = new Dictionary<Guid, bool> { [runId] = true };
        var rows = new List<ReviewDeckSummaryDto>();
        foreach (var header in await decks.ListAsync(runId, run.Subject.Repo, run.Subject.PrNumber, ct))
        {
            if (!visible.TryGetValue(header.RunId, out var ok))
                visible[header.RunId] = ok = await store.RunVisibleAsync(scope, header.RunId, ct);
            if (ok)
                rows.Add(Summary(header, runId, head));
        }

        var workflow = await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
        var node = workflow.Nodes.FirstOrDefault(n => n.Run == ReviewDeckSteps.Step)?.Id;
        var current = rows.FirstOrDefault(r => !r.Stale && r.Kind == ReviewDeckSteps.ReviewerKind);
        var state = setting.Disabled ? "disabled" : current is not null ? "ready" : rows.Count > 0 ? "stale" : "none";
        var incremental = ReviewDeckIncrementalSettings.Of(RunPolicy(run).ForRepo(run.Subject.Repo).Policy);
        return new ReviewDeckListDto(runId, rows, node, setting, head, ReviewDeckBuilder.PromptVersion, state, current?.Id,
            await decks.RecentCostAsync(run.Subject.Repo, ct), incremental.Enabled, incremental.BudgetChars);
    }

    public async Task<ReviewDeckDto> GetAsync(Guid runId, Guid deckId, CancellationToken ct)
    {
        var (run, deck) = await DeckAsync(runId, deckId, ct);
        return Detail(deck, runId, HeadOf(run));
    }

    /// <summary>The single-file HTML and its download name; refused while deck generation is <c>never</c> for this viewer.</summary>
    public async Task<(string Html, string FileName)> DownloadAsync(Guid runId, Guid deckId, CancellationToken ct)
    {
        var (run, deck) = await DeckAsync(runId, deckId, ct);
        RequireEnabled(await SettingAsync(run, ct));
        var name = $"{deck.Repo.Replace('/', '-')}{(deck.PrNumber is { } n ? $"-pr{n}" : "")}-{deck.HeadSha[..Math.Min(7, deck.HeadSha.Length)]}-deck.html";
        return (ReviewDeckHtml.Render(deck), name);
    }

    /// <summary>
    /// GitHub #218: the first open of a deck (the Deck tab, the standalone link or the download). A deck already stored for the run's head
    /// SHA, kind and prompt version (this run's, or another readable run's of the same PR) is served with no model call; otherwise one
    /// generation call writes every slide. A new push (another head SHA) or a prompt change misses the cache, so the next open regenerates.
    /// </summary>
    public async Task<ReviewDeckOpenDto> OpenAsync(Guid runId, CancellationToken ct)
    {
        var run = await ReadableRunAsync(runId, ReviewRunGraph.Walk, ct);
        RequireEnabled(await SettingAsync(run, ct));
        var head = HeadOf(run) ?? throw new ConflictException("The run has no iteration to explain yet.", "review_deck_no_iteration");
        var key = $"{run.Subject.Repo}|{run.Subject.PrNumber?.ToString() ?? run.Id.ToString("N")}|{head}|{ReviewDeckSteps.ReviewerKind}|{ReviewDeckBuilder.PromptVersion}";
        var gate = Generating.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (await CachedAsync(run, head, ct) is { } cached)
                return new ReviewDeckOpenDto(Summary(cached, runId, head), true, 0);
            var made = await GenerateForAsync(run, null, ReviewDeckSteps.LazySource, false, ct);
            return new ReviewDeckOpenDto(Summary(Header(made.Deck), runId, head), false, made.Usage.Calls.Count);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Generates a deck now, from what the run holds, at its latest iteration's pinned head: one model call on the run's deck node chain
    /// (else the default completion chain). Always available unless deck generation is <c>never</c>, whether or not the workflow has the
    /// deck node; it ignores the cache (a person asked for a new deck).
    /// </summary>
    public async Task<ReviewDeckSummaryDto> GenerateAsync(Guid runId, ReviewDeckGenerateRequest? request, CancellationToken ct)
    {
        var run = await ReadableRunAsync(runId, ReviewRunGraph.Walk, ct);
        RequireEnabled(await SettingAsync(run, ct));
        var focus = request?.Focus is { Length: > 0 and <= 1024 } asked ? asked : null;
        var made = await GenerateForAsync(run, focus, ReviewDeckSteps.OnDemandSource, request?.Rebuild == true, ct);
        return Summary(Header(made.Deck), runId, HeadOf(run));
    }

    /// <summary>
    /// GitHub #218: regenerates one slide (1-based <paramref name="slide"/>) with one call that sends the deck as context; the other slides
    /// are unchanged and the slide's earlier versions are kept. 409 for a slide code writes alone (read first, test plan).
    /// </summary>
    public async Task<ReviewDeckSlideRegeneratedDto> RegenerateSlideAsync(Guid runId, Guid deckId, int slide, CancellationToken ct)
    {
        var (run, deck) = await DeckAsync(runId, deckId, ct);
        RequireEnabled(await SettingAsync(run, ct));
        var walkRun = await ReadableRunAsync(runId, ReviewRunGraph.Walk, ct);
        var iteration = walkRun.Iterations.FirstOrDefault(i => i.Iteration == deck.Iteration) ?? walkRun.Iterations.MaxBy(i => i.Iteration)
            ?? throw new ConflictException("The run has no iteration to explain yet.", "review_deck_no_iteration");
        var workflow = await workflows.LoadPinnedAsync(store, walkRun.WorkflowRevisionId, ct);
        var walk = new ReviewWalk(services, walkStore, work, walkRun, iteration, workflow, time);
        try
        {
            var (updated, version) = await ReviewDeckSteps.RegenerateSlideAsync(walk, deck, slide - 1, ChainOf(walk, workflow), viewer.Login, ct);
            return new ReviewDeckSlideRegeneratedDto(Detail(updated, runId, HeadOf(walkRun)), version);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            throw new BadRequestException(ex.Message.Split(" (Parameter", 2)[0]);
        }
        catch (InvalidOperationException ex)
        {
            throw new ConflictException(ex.Message, "review_deck_slide_code_written");
        }
        catch (DecisionChainException ex)
        {
            throw new ServiceUnavailableException($"The deck chain gave no usable slide: {DecisionChainException.SummarizeCalls(ex.Calls)}",
                "review_deck_model_failed");
        }
        catch (FormatException ex)
        {
            throw new ServiceUnavailableException($"The deck chain gave no usable slide: {ex.Message}", "review_deck_model_failed");
        }
    }

    private async Task<ReviewDeckGenerated> GenerateForAsync(ReviewRun run, string? focus, string source, bool rebuild, CancellationToken ct)
    {
        var iteration = run.Iterations.MaxBy(i => i.Iteration)
            ?? throw new ConflictException("The run has no iteration to explain yet.", "review_deck_no_iteration");
        var workflow = await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
        var walk = new ReviewWalk(services, walkStore, work, run, iteration, workflow, time);
        var chain = ChainOf(walk, workflow);
        try
        {
            // GitHub #218 follow-up: an update of the newest readable deck of the PR at an earlier head, unless rebuilding or deck.incremental is off.
            var scope = reads.ScopeFor(viewer);
            var previous = rebuild ? null : await ReviewDeckSteps.PreviousAsync(walk, id => store.RunVisibleAsync(scope, id, ct), ct);
            return await ReviewDeckSteps.GenerateAsync(walk, chain, focus, source, null, viewer.Login, ct, previous, rebuild);
        }
        catch (DecisionChainException ex)
        {
            throw new ServiceUnavailableException($"The deck chain '{chain}' gave no usable answer: {DecisionChainException.SummarizeCalls(ex.Calls)}",
                "review_deck_model_failed");
        }
    }

    private static string ChainOf(ReviewWalk walk, Workflows.WorkflowDefinition workflow) =>
        workflow.Nodes.FirstOrDefault(n => n.Run == ReviewDeckSteps.Step) is { } node ? walk.ChainName(node) : ReviewCompletionSettings.DefaultChain;

    /// <summary>The newest readable deck under the run's cache key, or null.</summary>
    private async Task<ReviewDeckHeader?> CachedAsync(ReviewRun run, string head, CancellationToken ct)
    {
        var scope = reads.ScopeFor(viewer);
        foreach (var header in await decks.FindCachedAsync(run.Id, run.Subject.Repo, run.Subject.PrNumber, head, ReviewDeckSteps.ReviewerKind,
                     ReviewDeckBuilder.PromptVersion, ct))
        {
            if (header.RunId == run.Id || await store.RunVisibleAsync(scope, header.RunId, ct))
                return header;
        }

        return null;
    }

    /// <summary>GitHub #218: the deck setting for this run and this viewer (their preference may only lower it).</summary>
    private async Task<ReviewDeckGenerationSetting> SettingAsync(ReviewRun run, CancellationToken ct)
    {
        var runPolicy = RunPolicy(run);
        var preference = string.IsNullOrEmpty(viewer.Login) ? null : (await preferences.FindAsync(viewer.Login, ct))?.DeckGeneration;
        return ReviewDeckGeneration.Resolve(runPolicy.ForRepo(run.Subject.Repo).Policy, run.EffectivePolicy, ReviewDeckSteps.ReviewerKind, preference);
    }

    private ReviewPolicySettings RunPolicy(ReviewRun run) => ReviewPolicyLayering.LayeredPolicyOf(run.EffectivePolicy) ?? policy.Value;

    private static void RequireEnabled(ReviewDeckGenerationSetting setting)
    {
        if (setting.Disabled)
            throw new ConflictException(setting.Source == ReviewDeckGeneration.UserLayer
                    ? "You turned PR explainer decks off for yourself (deck generation: never)."
                    : $"PR explainer decks are off for this run: deck.generation is never (set by {setting.Source}).",
                "review_deck_disabled");
    }

    private static string? HeadOf(ReviewRun run) => run.Iterations.MaxBy(i => i.Iteration)?.HeadSha ?? run.Subject.HeadSha;

    private async Task<(ReviewRun Run, ReviewDeck Deck)> DeckAsync(Guid runId, Guid deckId, CancellationToken ct)
    {
        var run = await ReadableRunAsync(runId, ReviewRunGraph.Walk, ct);
        var deck = await decks.FindAsync(deckId, ct);
        return deck is not null && deck.RunId == runId ? (run, deck) : throw new NotFoundException("Review deck", deckId);
    }

    private async Task<ReviewRun> ReadableRunAsync(Guid runId, ReviewRunGraph graph, CancellationToken ct)
    {
        if (await store.FindRunAsync(reads.ScopeFor(viewer), runId, graph, tracked: false, ct) is { } run)
            return run;
        if (await store.RunVisibleAsync(ReviewRunScope.Instance, runId, ct))
            throw new ForbiddenException("You cannot read this review run, so you cannot open its decks.", "review_deck_forbidden");
        throw reads.RunNotFound(runId);
    }

    private static ReviewDeckDto Detail(ReviewDeck deck, Guid runId, string? head)
    {
        using var story = JsonDocument.Parse(deck.StoryJson);
        using var hunks = JsonDocument.Parse(deck.HunksJson);
        return new ReviewDeckDto(Summary(Header(deck), runId, head), story.RootElement.Clone(), hunks.RootElement.Clone(),
            JsonSerializer.Deserialize<List<string>>(deck.ProblemsJson) ?? [], ReviewDeckSlideVersion.Read(deck.SlideVersionsJson),
            ReviewDeckUpdate.Read(deck.UpdateJson));
    }

    private static ReviewDeckHeader Header(ReviewDeck d) => new(d.Id, d.RunId, d.Repo, d.PrNumber, d.HeadSha, d.Iteration, d.Kind, d.Title,
        d.FocusFile, d.Source, d.CreatedBy, d.Slides, d.Model, d.CostUsd, d.CreatedAt, d.PromptVersion, d.InputTokens, d.OutputTokens,
        d.RegenerationCostUsd, d.PreviousDeckId, d.PreviousHeadSha, d.UpdateMode);

    private static ReviewDeckSummaryDto Summary(ReviewDeckHeader h, Guid runId, string? head)
    {
        var reason = head is not null && !string.Equals(h.HeadSha, head, StringComparison.OrdinalIgnoreCase)
            ? $"Describes {Short(h.HeadSha)}; the pull request's head is now {Short(head)}."
            : h.PromptVersion != ReviewDeckBuilder.PromptVersion
                ? "Written by an older deck prompt."
                : null;
        return new(h.Id, h.RunId, h.Repo, h.PrNumber, h.HeadSha, h.Iteration, h.Kind, h.Title, h.FocusFile, h.Source, h.CreatedBy, h.Slides, h.Model,
            h.CostUsd, h.CreatedAt, h.RunId == runId, $"/reviews/{h.RunId:D}/decks/{h.Id:D}", $"/api/review-runs/{h.RunId:D}/decks/{h.Id:D}/download",
            h.PromptVersion, h.InputTokens, h.OutputTokens, h.RegenerationCostUsd, h.CostUsd + h.RegenerationCostUsd, reason is not null, reason,
            h.PreviousDeckId, h.PreviousHeadSha, h.UpdateMode);
    }

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;
}

/// <summary>GitHub #218: a review viewer's own preferences: <see cref="DeckGeneration"/> is <c>never</c>, <c>lazy</c> or null (follow the policy).</summary>
public sealed record ReviewPreferencesDto(string Login, string? DeckGeneration, DateTime? UpdatedAt);

/// <summary>GitHub #218: the body of <c>PUT /api/review-preferences</c>.</summary>
public sealed record ReviewPreferencesUpdate(string? DeckGeneration);

/// <summary>
/// GitHub #218: the signed-in review viewer's own preferences. A deck preference may only lower the policy's setting: <c>never</c> hides
/// decks for this viewer, <c>lazy</c> allows on-demand generation where the policy allows it; <c>auto</c> is refused, because a viewer
/// cannot spend a repo's or team's budget on every run.
/// </summary>
public sealed class ReviewPreferenceService(ReviewViewer viewer, IReviewUserPreferenceStore preferences, TimeProvider time)
{
    public async Task<ReviewPreferencesDto> GetAsync(CancellationToken ct)
    {
        var row = await preferences.FindAsync(Login(), ct);
        return new(Login(), row?.DeckGeneration, row?.UpdatedAt);
    }

    public async Task<ReviewPreferencesDto> SetAsync(ReviewPreferencesUpdate update, CancellationToken ct)
    {
        string? value = null;
        if (!string.IsNullOrWhiteSpace(update.DeckGeneration))
        {
            value = ReviewDeckGenerationMode.Parse(update.DeckGeneration.Trim())
                ?? throw new BadRequestException($"deckGeneration must be {ReviewDeckGenerationMode.Never}, {ReviewDeckGenerationMode.Lazy} or null.");
            if (value == ReviewDeckGenerationMode.Auto)
                throw new BadRequestException("A personal deck preference can only lower deck generation (never or lazy); auto is set by the instance, team or repo policy.");
        }

        var row = await preferences.SetDeckGenerationAsync(Login(), value, time.GetUtcNow().UtcDateTime, ct);
        return new(row.Login, row.DeckGeneration, row.UpdatedAt);
    }

    private string Login() => string.IsNullOrWhiteSpace(viewer.Login)
        ? throw new BadRequestException("Preferences need a signed-in review viewer.")
        : viewer.Login.Length > 200 ? viewer.Login[..200] : viewer.Login;
}
