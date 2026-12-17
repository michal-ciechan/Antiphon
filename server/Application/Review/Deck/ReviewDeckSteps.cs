using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>GitHub #217: what the deck node stores as its output: the deck it wrote and the engine's notes, never the deck itself.</summary>
public sealed record ReviewDeckNodeOutput(Guid DeckId, string Title, string HeadSha, int Slides, IReadOnlyList<string> Problems);

/// <summary>
/// GitHub #218: one version of a regenerated slide. Version 1 is the slide as the deck's own call wrote it (its cost is in the deck's);
/// later versions each cost one slide call. <see cref="Content"/> is the slide JSON (story schema <c>$defs/slide</c>).
/// </summary>
public sealed record ReviewDeckSlideVersion(int Slide, int Version, string Kicker, string Title, JsonElement Content, string Source, string? Model,
    long InputTokens, long OutputTokens, decimal CostUsd, string? CreatedBy, DateTime CreatedAt, IReadOnlyList<string> Problems)
{
    public static List<ReviewDeckSlideVersion> Read(string? json) =>
        string.IsNullOrWhiteSpace(json) ? [] : JsonSerializer.Deserialize<List<ReviewDeckSlideVersion>>(json, ReviewWalk.Json) ?? [];
}

/// <summary>A generated and stored deck, the engine's notes and the model spend.</summary>
public sealed record ReviewDeckGenerated(ReviewDeck Deck, IReadOnlyList<string> Problems, NodeUsage Usage);

/// <summary>
/// GitHub #217: the <c>ExplainerDeck</c> step (a completion node that sits after <c>verify</c>) and the generation it shares with the run
/// page's on-demand "Generate deck". The deck is stored as a run artifact (<see cref="IReviewDeckStore"/>) keyed by repo, PR and head SHA.
/// The node is not in the default graph: a deck costs a model call per run, so a workflow adds it (or a person asks from the run page).
/// </summary>
public static class ReviewDeckSteps
{
    public const string Step = "ExplainerDeck";
    public const string NodeSource = "node";
    public const string OnDemandSource = "on-demand";

    /// <summary>GitHub #218: a deck the run wrote when it published (<c>deck.generation: auto</c>, a graph without the deck node).</summary>
    public const string AutoSource = "auto";

    /// <summary>GitHub #218: a deck generated the first time someone opened it (<c>deck.generation: lazy</c>).</summary>
    public const string LazySource = "lazy";

    /// <summary>The reviewer deck kind (GitHub #219 adds release, summary, linked and release-range: <see cref="ReviewDeckKinds"/>).</summary>
    public const string ReviewerKind = ReviewDeckKinds.Reviewer;

    /// <summary>GitHub #218 (reopened): a deck written outline first, each slide on its first open.</summary>
    public const string PerSlideMode = "per-slide";

    /// <summary>The run's deck policy (<c>deck.*</c>) for its repo, or null when no layer sets one.</summary>
    internal static ReviewDeckPolicySettings? DeckPolicy(ReviewWalk walk) => walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy.Deck;

    /// <summary>
    /// GitHub #218 (reopened): the chain a deck call runs on: the graph's deck node's chain when it has one, else <c>deck.chain</c>, else
    /// the default completion chain (the first cut's behaviour).
    /// </summary>
    internal static string ChainFor(ReviewWalk walk, WorkflowDefinition workflow) =>
        workflow.Nodes.FirstOrDefault(n => n.Run == Step) is { } node ? walk.ChainName(node)
            : DeckPolicy(walk)?.Chain is { Length: > 0 } chain ? chain.Trim() : ReviewCompletionSettings.DefaultChain;

    /// <summary>GitHub #218 (reopened): a deck call with <c>deck.timeoutSeconds</c> in place of each provider's own timeout, when set.</summary>
    internal static CompletionRequest Timed(ReviewWalk walk, CompletionRequest request) =>
        DeckPolicy(walk)?.TimeoutSeconds is { } seconds ? request with { TimeoutSeconds = Math.Max(ReviewDeckPolicySettings.MinTimeoutSeconds, seconds) } : request;

    /// <summary>
    /// GitHub #218 (reopened): whether a lazy open of <paramref name="kind"/> writes the outline only (<c>deck.perSlide</c>, on by default).
    /// A summary card is one slide, so it is always written whole.
    /// </summary>
    internal static bool PerSlide(ReviewPolicySettings policy, string kind) =>
        policy.Deck?.PerSlide != false && kind is ReviewDeckKinds.Reviewer or ReviewDeckKinds.Release;

    /// <summary>
    /// GitHub #218 (reopened): the outline-first deck: one small outline call (the headline, the flow titles, whether more questions are
    /// needed), stored with code's slides written and the model's slides pending. Each pending slide is written the first time someone
    /// opens it (<see cref="WriteSlideAsync"/>).
    /// </summary>
    internal static async Task<ReviewDeckGenerated> OutlineAsync(ReviewWalk walk, string chain, string source, string? createdBy, string kind,
        CancellationToken ct)
    {
        var inputs = await InputsAsync(walk, null, ct);
        var prompt = await ReviewDeckPrompts.ForWalkAsync(walk, kind, ct);
        var draft = ReviewDeckBuilder.Prepare(inputs, walk.Services.GetRequiredService<ReviewFileClassifier>(), kind, prompt);
        var answered = await walk.Services.GetRequiredService<CompletionChain>().CompleteAsync(chain,
            Timed(walk, ReviewDeckBuilder.OutlineRequest(draft)) with { CorrelationId = $"deck-outline-{kind}-{walk.Run.Id:N}-{walk.Iteration.Iteration}" },
            ReviewDeckBuilder.RejectOutline, 0, ct);
        var head = inputs.HeadSha;
        var result = await ReviewDeckBuilder.AssembleOutlineAsync(draft, answered.Text, (path, token) => walk.ReadReviewFileAsync(head, path, token), ct);
        var story = result.Story with { Prompts = prompt.Stamp, WorkflowRevisionId = walk.Run.WorkflowRevisionId };
        prompt.Record(walk);
        var deck = new ReviewDeck
        {
            Id = Guid.NewGuid(), RunId = walk.Run.Id, Repo = inputs.Repo, PrNumber = inputs.Number, HeadSha = head,
            BaseSha = inputs.BaseSha, Iteration = walk.Iteration.Iteration, Kind = kind, PromptVersion = prompt.Version,
            InputTokens = answered.Calls.Sum(c => c.InputTokens), OutputTokens = answered.Calls.Sum(c => c.OutputTokens),
            Title = TitleOf(kind, inputs, head), FocusFile = draft.FocusFile, Source = source, CreatedBy = createdBy, Slides = story.Slides.Count,
            StoryJson = JsonSerializer.Serialize(story, ReviewWalk.Json), HunksJson = JsonSerializer.Serialize(result.Hunks, ReviewWalk.Json),
            ProblemsJson = JsonSerializer.Serialize(result.Problems, ReviewWalk.Json), Model = answered.ServedBy.ResolvedModel, CostUsd = answered.CostUsd,
            CreatedAt = walk.Now(), UpdateMode = PerSlideMode,
        };
        await using (var scope = walk.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IReviewDeckStore>().AddAsync(deck, ct);
        return new ReviewDeckGenerated(deck, result.Problems, NodeUsage.From(answered.Calls, answered.CostUsd));
    }

    /// <summary>
    /// GitHub #218 (reopened): writes pending slide <paramref name="index"/> of an outline-first deck: one call that sends the deck so far
    /// and asks for that slide's fields only, checked against the diff like a whole deck. Returns the slide and the call; the caller
    /// stores it (under its own lock, so two slides written at once do not overwrite each other).
    /// </summary>
    internal static async Task<(DeckSlide Slide, CompletionChainResult Answered, ReviewDeckInputs Inputs)> WriteSlideAsync(ReviewWalk walk, ReviewDeck deck, int index,
        string chain, CancellationToken ct)
    {
        var story = JsonSerializer.Deserialize<DeckStory>(deck.StoryJson, ReviewWalk.Json)
            ?? throw new InvalidOperationException("The deck's story cannot be read.");
        if (index < 0 || index >= story.Slides.Count)
            throw new ArgumentOutOfRangeException(nameof(index), $"The deck has {story.Slides.Count} slides.");
        var slide = story.Slides[index];
        var section = ReviewDeckBuilder.SectionOf(slide)
            ?? throw new InvalidOperationException($"Slide {index + 1} ({slide.Kicker}) is written by code from the diff, not by the model.");
        // GitHub #314: the flows on earlier slides (a story slide holds one too), so the flow keeps its id.
        var flowIndex = ReviewDeckBuilder.FlowsBefore(story, index);
        var inputs = await InputsAsync(walk, deck.FocusFile, ct);
        var prompt = await ReviewDeckPrompts.ForWalkAsync(walk, deck.Kind, ct);
        var draft = ReviewDeckBuilder.Prepare(inputs, walk.Services.GetRequiredService<ReviewFileClassifier>(), deck.Kind, prompt);
        var request = ReviewDeckBuilder.SlideRequest(draft, story, index, section, first: true);
        var answered = await walk.Services.GetRequiredService<CompletionChain>().CompleteAsync(chain,
            Timed(walk, request) with { CorrelationId = $"deck-open-{deck.Id:N}-{index + 1}" }, ReviewDeckBuilder.RejectSlideAnswer(section), 0, ct);
        var head = inputs.HeadSha;
        var (made, _) = await ReviewDeckBuilder.AssembleSlideAsync(draft, answered.Text, section, flowIndex,
            (path, token) => walk.ReadReviewFileAsync(head, path, token), ct);
        if (made is null)
            throw new FormatException($"The answer made no {slide.Kicker} slide.");
        return (WithCoverageOverride(story, made), answered, inputs);
    }

    // Apply to the latest stored story under the caller's lock. Regeneration also completes a pending slide.
    internal static DeckStory ReplaceSlide(DeckStory story, int index, DeckSlide written, ReviewDeckInputs inputs)
    {
        var slides = story.Slides.ToList();
        slides[index] = written;
        var pending = story.Pending?.Where(p => p != index).ToList();
        var updated = story with { Slides = slides, Pending = pending is { Count: > 0 } ? pending : null };
        return written.Kicker == "Questions" ? ReviewDeckBuilder.RefreshEvidence(updated, inputs) : updated;
    }

    // Avoid repeating a large PR's complete path list on every slide written from the same diff as its outline.
    private static DeckSlide WithCoverageOverride(DeckStory story, DeckSlide slide) =>
        story.DiffCoverage is { } shared && slide.DiffCoverage is { } files && files.SequenceEqual(shared)
            ? slide.WithoutCoverage() : slide;

    /// <summary>GitHub #218 (reopened): whether a deck's story still has slides an outline-first deck has not written.</summary>
    internal static bool HasPending(string storyJson)
    {
        try
        {
            return JsonSerializer.Deserialize<DeckStory>(storyJson, ReviewWalk.Json)?.Pending is { Count: > 0 };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>GitHub #218: the run's deck generation setting for <paramref name="kind"/> (no viewer preference: the run's own).</summary>
    internal static ReviewDeckGenerationSetting SettingOf(ReviewWalk walk, string kind = ReviewerKind) =>
        ReviewDeckGeneration.Resolve(walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy, walk.Run.EffectivePolicy, kind, null);

    internal static async Task<NodeResult> DeckAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        // GitHub #219: the node's "kind" param picks a per-PR deck kind (reviewer by default).
        var kind = ReviewDeckKinds.Find(node.StringParam("kind")) is { Scope: ReviewDeckKinds.PrScope } asked ? asked.Id : ReviewerKind;
        // GitHub #218: a graph's deck node keeps #217's eager deck while no layer sets deck.generation; a layer's lazy or never wins.
        var setting = SettingOf(walk, kind);
        if (setting.Set && setting.Mode != ReviewDeckGenerationMode.Auto)
            return NodeResult.Ok(null, $"No deck written: deck.generation is {setting.Mode} (set by {setting.Source}); no deck model call. "
                + (setting.Mode == ReviewDeckGenerationMode.Lazy ? "The deck is generated the first time someone opens it." : "Decks are off."));

        var missing = ReviewDeckReadiness.MissingInputs(walk);
        if (missing.Count > 0)
            return NodeResult.Ok(null, $"No deck written: waiting for {string.Join(" and ", missing)}. No deck model call.");

        var chain = walk.ChainName(node);
        try
        {
            var made = await GenerateAsync(walk, chain, node.StringParam("focus"), NodeSource, execution.Id, null, ct, await PreviousAsync(walk, null, ct, kind),
                kind: kind);
            return NodeResult.Ok(null, $"Deck written: {made.Deck.Slides} slides at {Short(made.Deck.HeadSha)}"
                    + (made.Problems.Count > 0 ? $"; {made.Problems.Count} model reference(s) dropped or downgraded" : ""),
                new ReviewDeckNodeOutput(made.Deck.Id, made.Deck.Title, made.Deck.HeadSha, made.Deck.Slides, made.Problems), made.Usage);
        }
        catch (DecisionChainException ex)
        {
            return NodeResult.Fail($"Deck chain '{chain}' failed: {DecisionChainException.SummarizeCalls(ex.Calls)}",
                ex.Calls.Count > 0 && ex.Calls.Any(c => c.ResolvedModel is not null) ? NodeUsage.From(ex.Calls, ex.Calls.Sum(c => c.CostUsd)) : null);
        }
    }

    /// <summary>
    /// Builds, checks and stores one deck for the walk's iteration; <paramref name="focus"/> is a path or diff anchor, or null. GitHub #218
    /// follow-up: with <paramref name="previous"/> (a deck of the same PR and kind at an earlier head) the deck is an incremental update of
    /// it; <paramref name="rebuild"/> records a deck a person asked to write from scratch.
    /// </summary>
    internal static async Task<ReviewDeckGenerated> GenerateAsync(ReviewWalk walk, string chain, string? focus, string source, Guid? executionId,
        string? createdBy, CancellationToken ct, ReviewDeck? previous = null, bool rebuild = false, string kind = ReviewerKind)
    {
        var inputs = await InputsAsync(walk, focus, ct);
        var prompt = await ReviewDeckPrompts.ForWalkAsync(walk, kind, ct);
        var draft = ReviewDeckBuilder.Prepare(inputs, walk.Services.GetRequiredService<ReviewFileClassifier>(), kind, prompt);
        if (!rebuild && previous is not null && ReviewDeckPrevious.Parse(previous) is { } parsed)
            return await UpdateAsync(walk, chain, draft, parsed, source, executionId, createdBy, ct);

        var completions = walk.Services.GetRequiredService<CompletionChain>();
        var correlation = kind == ReviewerKind ? $"deck-{walk.Run.Id:N}-{walk.Iteration.Iteration}" : $"deck-{kind}-{walk.Run.Id:N}-{walk.Iteration.Iteration}";
        var answered = await completions.CompleteAsync(chain, Timed(walk, draft.Request) with { CorrelationId = correlation },
            ReviewDeckBuilder.RejectAnswerFor(kind), 0, ct);
        var head = inputs.HeadSha;
        var result = await ReviewDeckBuilder.AssembleAsync(draft, answered.Text, (path, token) => walk.ReadReviewFileAsync(head, path, token), ct);
        var story = result.Story with { Prompts = prompt.Stamp, WorkflowRevisionId = walk.Run.WorkflowRevisionId };
        prompt.Record(walk);

        var deck = new ReviewDeck
        {
            Id = Guid.NewGuid(), RunId = walk.Run.Id, ExecutionId = executionId, Repo = inputs.Repo, PrNumber = inputs.Number, HeadSha = head,
            BaseSha = inputs.BaseSha, Iteration = walk.Iteration.Iteration, Kind = kind, PromptVersion = prompt.Version,
            InputTokens = answered.Calls.Sum(c => c.InputTokens), OutputTokens = answered.Calls.Sum(c => c.OutputTokens),
            Title = TitleOf(kind, inputs, head), FocusFile = draft.FocusFile, Source = source,
            CreatedBy = createdBy, Slides = story.Slides.Count,
            StoryJson = JsonSerializer.Serialize(story, ReviewWalk.Json), HunksJson = JsonSerializer.Serialize(result.Hunks, ReviewWalk.Json),
            ProblemsJson = JsonSerializer.Serialize(result.Problems, ReviewWalk.Json), Model = answered.ServedBy.ResolvedModel, CostUsd = answered.CostUsd,
            CreatedAt = walk.Now(),
        };
        if (rebuild)
        {
            deck.UpdateMode = ReviewDeckUpdate.Rebuild;
            deck.UpdateJson = JsonSerializer.Serialize(new ReviewDeckUpdate(ReviewDeckUpdate.Rebuild, null, null, null,
                "Rebuilt from scratch on request: the previous deck was not sent.", [], 0, ReviewDeckIncremental.RequestChars(draft.Request),
                ReviewDeckUpdate.SingleCall, [Usage("deck", answered, ReviewDeckIncremental.RequestChars(draft.Request))], []), ReviewWalk.Json);
        }

        // A scope of its own: the walk's unit of work is the executor's, and a deck save must not flush the walk's pending rows.
        await using (var scope = walk.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IReviewDeckStore>().AddAsync(deck, ct);

        return new ReviewDeckGenerated(deck, result.Problems, NodeUsage.From(answered.Calls, answered.CostUsd));
    }

    /// <summary>A per-PR deck's title: <c>owner/repo#7 at abc1234</c>, with the kind's label in front for a kind other than reviewer.</summary>
    private static string TitleOf(string kind, ReviewDeckInputs inputs, string head)
    {
        var title = $"{inputs.Repo}{(inputs.Number is { } n ? $"#{n}" : "")} at {Short(head)}";
        return kind == ReviewerKind ? title : $"{ReviewDeckKinds.LabelOf(kind)}: {title}";
    }

    internal static ReviewDeckCallUsage Usage(string name, CompletionChainResult answered, int chars) =>
        new(name, answered.ServedBy.ResolvedModel, answered.Calls.Sum(c => c.InputTokens), answered.Calls.Sum(c => c.OutputTokens), answered.CostUsd, chars);

    /// <summary>
    /// GitHub #218 follow-up: the deck a new deck at the walk's head should update: the newest deck of the same PR and kind at another
    /// head whose story this engine can read, when <c>deck.incremental</c> is on (the default). <paramref name="visible"/> filters another
    /// run's decks by the viewer's read scope (null: the engine itself, every run of the PR).
    /// </summary>
    internal static async Task<ReviewDeck?> PreviousAsync(ReviewWalk walk, Func<Guid, Task<bool>>? visible, CancellationToken ct,
        string kind = ReviewerKind)
    {
        if (!ReviewDeckIncrementalSettings.Of(walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy).Enabled)
            return null;
        await using var scope = walk.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewDeckStore>();
        foreach (var header in await store.FindPreviousAsync(walk.Run.Id, walk.Run.Subject.Repo, walk.Run.Subject.PrNumber, walk.WholeRange.HeadSha,
                     kind, ct))
        {
            if (header.RunId != walk.Run.Id && visible is not null && !await visible(header.RunId))
                continue;
            // GitHub #218 (reopened): an outline-first deck with slides still pending holds placeholders, not slides to carry forward.
            if (await store.FindAsync(header.Id, ct) is { } deck && ReviewDeckPrevious.Parse(deck) is not null && !HasPending(deck.StoryJson))
                return deck;
        }

        return null;
    }

    /// <summary>
    /// GitHub #218 follow-up: the change from <paramref name="since"/> (the previous deck's head) to the walk's head, as the engine's later
    /// rounds compute it (GitHub #65/#66/#115): the range diff since that head, after checking with the code host's commit list that the head
    /// is still an ancestor. After a force push (the head is not on the new head's first-parent chain, or the host cannot reach it) the
    /// whole diff base..head is used instead, and the note says so.
    /// </summary>
    internal static async Task<ReviewDeckInterdiff> InterdiffAsync(ReviewWalk walk, string since, string? wholeDiff, CancellationToken ct)
    {
        var range = walk.WholeRange;
        string? why = null;
        try
        {
            if (await walk.Host.ListCommitsAsync(walk.Binding.Target, since, range.HeadSha, ct) is { Count: > 0 } commits)
            {
                ReviewAuthorChange.FirstParentChain(commits, range.HeadSha, since, out var reached);
                if (!reached)
                    why = $"The previous deck's head {Short(since)} is not an ancestor of {Short(range.HeadSha)} (a force push or rebase)";
            }
        }
        catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.InvalidRequest or CodeHostFailureKind.Unsupported)
        {
            why = $"The previous deck's head {Short(since)} is not reachable ({ex.Message})";
        }

        if (why is null)
        {
            try
            {
                if (await walk.DiffAsync(new CodeHostRange(range.BaseSha, range.HeadSha, since), ct) is { } diff)
                    return new ReviewDeckInterdiff(since, range.HeadSha, ReviewDeckInterdiff.InterdiffMethod, null, diff);
                why = "The code host will not render the change since the previous deck's head (too large)";
            }
            catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.InvalidRequest)
            {
                why = $"The previous deck's head {Short(since)} is not reachable ({ex.Message})";
            }
        }

        return new ReviewDeckInterdiff(since, range.HeadSha, ReviewDeckInterdiff.FullDiff,
            $"{why}; the interdiff is the whole diff {Short(range.BaseSha)}..{Short(range.HeadSha)}.", wholeDiff);
    }

    /// <summary>
    /// GitHub #218 follow-up: an incremental deck: the pack, the interdiff and the previous deck go to the model (split against
    /// <c>deck.budgetChars</c>), its answers modify the previous deck's model half, the same code assembles and checks the deck, and slides
    /// that come out as before are carried over with their version history.
    /// </summary>
    private static async Task<ReviewDeckGenerated> UpdateAsync(ReviewWalk walk, string chain, ReviewDeckDraft draft, ReviewDeckPrevious previous,
        string source, Guid? executionId, string? createdBy, CancellationToken ct)
    {
        var inputs = draft.Inputs;
        var head = inputs.HeadSha;
        var settings = ReviewDeckIncrementalSettings.Of(walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy);
        var interdiff = await InterdiffAsync(walk, previous.Deck.HeadSha, inputs.Diff, ct);
        var updateInstructions = draft.Prompt is { StyleChanged: true } styled
            ? ReviewDeckPrompts.WithStyle(ReviewDeckIncremental.UpdateInstructions, styled) : null;
        var plan = ReviewDeckIncremental.Plan(draft, previous, interdiff, settings.BudgetChars, updateInstructions);
        var completions = walk.Services.GetRequiredService<CompletionChain>();
        var kind = draft.Kind;
        var state = ReviewDeckIncremental.Start(previous, draft);
        var calls = new List<DecisionCall>();
        var usages = new List<ReviewDeckCallUsage>();
        CompletionChainResult? last = null;
        var number = 0;

        async Task CallAsync(string name, CompletionRequest request, IReadOnlySet<string>? scope, bool mayAdd)
        {
            number++;
            var answered = await completions.CompleteAsync(chain, Timed(walk, request) with { CorrelationId = $"deck-{walk.Run.Id:N}-{walk.Iteration.Iteration}-u{number}" },
                ReviewDeckIncremental.RejectUpdate, 0, ct);
            calls.AddRange(answered.Calls);
            usages.Add(Usage(name, answered, ReviewDeckIncremental.RequestChars(request)));
            last = answered;
            state.Apply(answered.Text, scope, mayAdd);
        }

        foreach (var call in plan.Calls)
            await CallAsync(call.Name, call.Request, call.Scope, call.MayAdd);
        if (plan.NeedsMerge)
            await CallAsync("merge", ReviewDeckIncremental.MergeRequest(draft, previous, interdiff, state,
                draft.Prompt is { StyleChanged: true } mergeStyle ? ReviewDeckPrompts.WithStyle(ReviewDeckIncremental.MergeText, mergeStyle) : null),
                new HashSet<string>(["change", "rollout", "rollback", "watch", "card"]), false);

        var result = await ReviewDeckBuilder.AssembleAsync(draft, state.Answer(), (path, token) => walk.ReadReviewFileAsync(head, path, token), ct);
        var (story, changes, carried) = ReviewDeckIncremental.Compare(previous, result.Story, state);
        // Split updates send only the interdiff. Do not attribute the unused whole-deck input to them.
        if (plan.Split != ReviewDeckUpdate.SingleCall)
            story = story with { DiffCoverage = null };
        if (draft.Prompt is { } updatePrompt)
        {
            story = story with { Prompts = updatePrompt.Stamp };
            updatePrompt.Record(walk);
        }
        story = story with { WorkflowRevisionId = walk.Run.WorkflowRevisionId };
        var problems = result.Problems.Concat(state.Problems).ToList();

        // Carried slides keep their version history (provenance and cost); the others start again from this deck's own version.
        var oldToNew = carried.ToDictionary(c => c.Value, c => c.Key);
        var versions = ReviewDeckSlideVersion.Read(previous.Deck.SlideVersionsJson).Where(v => oldToNew.ContainsKey(v.Slide))
            .Select(v => v with { Slide = oldToNew[v.Slide] }).ToList();
        var cost = calls.Sum(c => c.CostUsd);
        var update = new ReviewDeckUpdate(ReviewDeckUpdate.Incremental, previous.Deck.Id, previous.Deck.HeadSha, interdiff.Method, interdiff.Note,
            interdiff.Sections.Keys.ToList(), settings.BudgetChars, usages.Sum(u => u.InputChars), plan.Split, usages, changes);
        var deck = new ReviewDeck
        {
            Id = Guid.NewGuid(), RunId = walk.Run.Id, ExecutionId = executionId, Repo = inputs.Repo, PrNumber = inputs.Number, HeadSha = head,
            BaseSha = inputs.BaseSha, Iteration = walk.Iteration.Iteration, Kind = kind, PromptVersion = draft.Prompt?.Version ?? ReviewDeckKinds.PromptVersionOf(kind),
            InputTokens = calls.Sum(c => c.InputTokens), OutputTokens = calls.Sum(c => c.OutputTokens),
            Title = TitleOf(kind, inputs, head), FocusFile = draft.FocusFile, Source = source,
            CreatedBy = createdBy, Slides = story.Slides.Count,
            StoryJson = JsonSerializer.Serialize(story, ReviewWalk.Json), HunksJson = JsonSerializer.Serialize(result.Hunks, ReviewWalk.Json),
            ProblemsJson = JsonSerializer.Serialize(problems, ReviewWalk.Json), Model = last?.ServedBy.ResolvedModel, CostUsd = cost,
            CreatedAt = walk.Now(), SlideVersionsJson = JsonSerializer.Serialize(versions, ReviewWalk.Json),
            PreviousDeckId = previous.Deck.Id, PreviousHeadSha = previous.Deck.HeadSha, UpdateMode = ReviewDeckUpdate.Incremental,
            UpdateJson = JsonSerializer.Serialize(update, ReviewWalk.Json),
        };

        await using (var scope = walk.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IReviewDeckStore>().AddAsync(deck, ct);

        return new ReviewDeckGenerated(deck, problems, NodeUsage.From(calls, cost));
    }

    /// <summary>
    /// GitHub #218: <c>deck.generation: auto</c> on a graph without the deck node: when the run's <c>Publish</c> node succeeds, one deck call
    /// writes the deck (inside the publish step, so the call is in that execution's usage and trace), unless a deck already exists for
    /// this head and prompt version. Any other setting, or a graph with the deck node (which decides itself), leaves the result alone.
    /// </summary>
    internal static async Task<NodeResult> AfterPublishAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, NodeResult result,
        CancellationToken ct)
    {
        if (node.Run != "Publish" || result.Kind != NodeResultKind.Succeeded || ReviewDeckReadiness.MissingInputs(walk).Count > 0)
            return result;
        // GitHub #219: each per-PR kind whose setting is auto (the reviewer deck by deck.generation or deck.kinds.reviewer; the release deck
        // and summary card only by their own deck.kinds entry). A graph with the deck node decides the reviewer deck itself.
        var hasNode = walk.Workflow.Nodes.Any(n => n.Run == Step);
        foreach (var kind in ReviewDeckKinds.PerPr.Select(k => k.Id))
        {
            if (kind == ReviewerKind && hasNode)
                continue;
            result = await AutoKindAsync(walk, execution, result, kind, ct);
        }

        return result;
    }

    private static async Task<NodeResult> AutoKindAsync(ReviewWalk walk, ReviewNodeExecution execution, NodeResult result, string kind, CancellationToken ct)
    {
        var setting = SettingOf(walk, kind);
        if (setting.Mode != ReviewDeckGenerationMode.Auto)
            return result;

        var head = walk.WholeRange.HeadSha;
        var label = kind == ReviewerKind ? "Deck" : ReviewDeckKinds.LabelOf(kind);
        await using (var scope = walk.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope())
        {
            string version;
            try
            {
                version = (await ReviewDeckPrompts.ForWalkAsync(walk, kind, ct)).Version;
            }
            catch (Exception ex) when (ex is CodeHostException or InvalidOperationException)
            {
                version = ReviewDeckKinds.PromptVersionWithBudget(kind, DeckPolicy(walk)?.DiffChars);
            }

            var decks = scope.ServiceProvider.GetRequiredService<IReviewDeckStore>();
            var cached = await decks.FindCachedAsync(walk.Run.Id, walk.Run.Subject.Repo,
                walk.Run.Subject.PrNumber, head, kind, version, ct);
            foreach (var header in cached)
                if (header.RunId == walk.Run.Id && await ReviewDeckReadiness.CanReuseAsync(walk, decks, header, ct))
                    return result;
        }

        try
        {
            var made = await GenerateAsync(walk, ChainFor(walk, walk.Workflow), null, AutoSource, execution.Id, null, ct,
                await PreviousAsync(walk, null, ct, kind), kind: kind);
            return result with
            {
                Summary = $"{result.Summary}\n{label} written: {made.Deck.Slides} slides at {Short(head)} ("
                    + (kind == ReviewerKind ? "deck.generation" : $"deck.kinds.{kind}") + $" auto, set by {setting.Source}).",
                Usage = NodeUsage.Add(result.Usage, made.Usage),
            };
        }
        catch (DecisionChainException ex)
        {
            walk.Warnings.Add($"{label} not written (auto): {DecisionChainException.SummarizeCalls(ex.Calls)}");
            return ex.Calls.Any(c => c.ResolvedModel is not null)
                ? result with { Usage = NodeUsage.Add(result.Usage, NodeUsage.From(ex.Calls, ex.Calls.Sum(c => c.CostUsd))) }
                : result;
        }
        catch (Exception ex) when (ex is CodeHostException or FormatException)
        {
            walk.Warnings.Add($"{label} not written (auto): {ex.Message}");
            return result;
        }
    }

    /// <summary>
    /// GitHub #219: the PR comment's link to the run's summary card, with a short text preview: the card's headline and risk when one is
    /// stored at this head, else code's own risk line. Only with <c>deck.commentCard: true</c> and a valid <c>Review:PublicBaseUrl</c>, and
    /// never when the summary card's generation is <c>never</c>; null otherwise (the comment is unchanged). The link opens the card
    /// lazily (<c>/reviews/{run}/decks/current?kind=summary</c>), so posting the comment makes no model call.
    /// </summary>
    internal static async Task<string?> SummaryCardLinkAsync(ReviewWalk walk, CancellationToken ct)
    {
        var policy = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy;
        if (policy.Deck?.CommentCard != true || SettingOf(walk, ReviewDeckKinds.Summary).Disabled)
            return null;
        var baseUrl = walk.Services.GetService<Microsoft.Extensions.Options.IOptions<ReviewSettings>>()?.Value.PublicBaseUrl;
        if (ReviewRunUrl.Root(baseUrl) is not { } root)
            return null;

        string? preview = null;
        if (ReviewDeckReadiness.MissingInputs(walk).Count == 0)
        {
            await using var scope = walk.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IReviewDeckStore>();
            string version;
            try
            {
                version = (await ReviewDeckPrompts.ForWalkAsync(walk, ReviewDeckKinds.Summary, ct)).Version;
            }
            catch (Exception ex) when (ex is CodeHostException or InvalidOperationException)
            {
                version = ReviewDeckKinds.PromptVersionWithBudget(ReviewDeckKinds.Summary, DeckPolicy(walk)?.DiffChars);
            }

            var cached = await store.FindCachedAsync(walk.Run.Id, walk.Run.Subject.Repo, walk.Run.Subject.PrNumber, walk.WholeRange.HeadSha,
                ReviewDeckKinds.Summary, version, ct);
            if (cached.FirstOrDefault() is { } card && await store.FindAsync(card.Id, ct) is { } deck)
                preview = PreviewOf(deck.StoryJson);
        }

        if (preview is null)
        {
            var findings = VerifiedCandidates(walk.LatestOf(ReviewWorkflowSteps.CollateFindings), walk.LatestOf("VerifyFindings"));
            var inputs = new ReviewDeckInputs("", walk.Run.Subject.Repo, walk.Run.Subject.PrNumber, walk.Run.Subject.Title, "", "", null, null, null, null, [],
                ReviewInputResolver.Read<CategorisationOutcome>(walk.LatestOf("Categorise")), null, findings, null, null, null);
            var (level, reason) = ReviewDeckBuilder.CodeRisk(inputs);
            preview = $"{level} risk. {reason}";
        }

        return $"[Summary card](<{root}/reviews/{walk.Run.Id:D}/decks/current?kind={ReviewDeckKinds.Summary}>): {Preview(preview)}";
    }

    /// <summary>The summary card's headline and risk, from its story JSON; null when it has none.</summary>
    internal static string? PreviewOf(string storyJson)
    {
        try
        {
            var story = JsonSerializer.Deserialize<DeckStory>(storyJson, ReviewWalk.Json);
            return story?.Slides.SelectMany(s => s.Columns.SelectMany(c => c)).OfType<DeckSummaryBlock>().FirstOrDefault() is { } summary
                ? $"{summary.Headline.Text} ({summary.Risk.Level} risk)"
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Preview(string text)
    {
        var line = text.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return line.Length <= 160 ? line : line[..157] + "...";
    }

    /// <summary>
    /// GitHub #218: regenerates slide <paramref name="index"/> of <paramref name="deck"/>: one call that sends the deck so far as context and
    /// asks for that slide's fields only, checked against the diff like a whole deck. The other slides are unchanged; the slide's earlier
    /// versions are kept (the first is the deck's own). Throws <see cref="InvalidOperationException"/> for a slide code writes alone.
    /// </summary>
    internal static async Task<(ReviewDeck Deck, ReviewDeckSlideVersion Version)> RegenerateSlideAsync(ReviewWalk walk, ReviewDeck deck, int index,
        string chain, string? createdBy, CancellationToken ct)
    {
        if (ReviewDeckKinds.IsMulti(deck.Kind))
            throw new InvalidOperationException("A deck over several pull requests is regenerated whole (Update deck), not slide by slide.");
        var story = JsonSerializer.Deserialize<DeckStory>(deck.StoryJson, ReviewWalk.Json)
            ?? throw new InvalidOperationException("The deck's story cannot be read.");
        if (index < 0 || index >= story.Slides.Count)
            throw new ArgumentOutOfRangeException(nameof(index), $"The deck has {story.Slides.Count} slides.");
        var slide = story.Slides[index];
        var section = ReviewDeckBuilder.SectionOf(slide)
            ?? throw new InvalidOperationException($"Slide {index + 1} ({slide.Kicker}) is written by code from the diff, not by the model; there is nothing to regenerate.");
        // GitHub #314: the flows on earlier slides (a story slide holds one too), so the flow keeps its id.
        var flowIndex = ReviewDeckBuilder.FlowsBefore(story, index);

        var inputs = await InputsAsync(walk, deck.FocusFile, ct);
        var prompt = await ReviewDeckPrompts.ForWalkAsync(walk, deck.Kind, ct);
        var draft = ReviewDeckBuilder.Prepare(inputs, walk.Services.GetRequiredService<ReviewFileClassifier>(), deck.Kind, prompt);
        var request = ReviewDeckBuilder.SlideRequest(draft, story, index, section);
        var answered = await walk.Services.GetRequiredService<CompletionChain>().CompleteAsync(chain,
            Timed(walk, request) with { CorrelationId = $"deck-slide-{deck.Id:N}-{index + 1}" }, ReviewDeckBuilder.RejectSlideAnswer(section), 0, ct);
        var head = inputs.HeadSha;
        var (made, problems) = await ReviewDeckBuilder.AssembleSlideAsync(draft, answered.Text, section, flowIndex,
            (path, token) => walk.ReadReviewFileAsync(head, path, token), ct);
        if (made is null)
            throw new FormatException($"The answer made no {slide.Kicker} slide.");

        var versions = ReviewDeckSlideVersion.Read(deck.SlideVersionsJson);
        var now = walk.Now();
        if (!versions.Any(v => v.Slide == index))
            versions.Add(new ReviewDeckSlideVersion(index, 1, slide.Kicker, slide.Title, JsonSerializer.SerializeToElement(slide, ReviewWalk.Json), "deck",
                deck.Model, 0, 0, 0m, deck.CreatedBy, deck.CreatedAt, []));
        var version = new ReviewDeckSlideVersion(index, versions.Where(v => v.Slide == index).Max(v => v.Version) + 1, made.Kicker, made.Title,
            JsonSerializer.SerializeToElement(made, ReviewWalk.Json), "regenerate", answered.ServedBy.ResolvedModel,
            answered.Calls.Sum(c => c.InputTokens), answered.Calls.Sum(c => c.OutputTokens), answered.CostUsd, createdBy, now, problems);
        versions.Add(version);

        var updated = ReplaceSlide(story, index, WithCoverageOverride(story, made), inputs);
        deck.StoryJson = JsonSerializer.Serialize(updated with { Prompts = prompt.Stamp }, ReviewWalk.Json);
        prompt.Record(walk);
        deck.SlideVersionsJson = JsonSerializer.Serialize(versions, ReviewWalk.Json);
        deck.RegenerationCostUsd += answered.CostUsd;
        await using (var scope = walk.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IReviewDeckStore>().UpdateSlidesAsync(deck.Id, deck.StoryJson, deck.SlideVersionsJson,
                deck.RegenerationCostUsd, ct);
        return (deck, version);
    }

    /// <summary>
    /// The PR and whole diff at the pinned range, review evidence through this iteration, and host signals when available.
    /// </summary>
    internal static async Task<ReviewDeckInputs> InputsAsync(ReviewWalk walk, string? focus, CancellationToken ct)
    {
        var subject = walk.Run.Subject;
        var range = walk.WholeRange;
        var pr = await walk.PullRequestAsync(ct);
        IReadOnlyList<CodeHostChangedFile> files;
        try
        {
            files = await walk.Host.ListChangedFilesAsync(walk.Binding.Target, range, ct);
        }
        catch (CodeHostException)
        {
            files = [];
        }

        string? diff;
        try
        {
            diff = await walk.DiffAsync(range, ct);
        }
        catch (CodeHostException)
        {
            diff = null;
        }

        CodeHostPullRequestSignals? signals;
        try
        {
            signals = await SignalsAsync(walk, range.HeadSha, ct);
        }
        catch (CodeHostException)
        {
            signals = null;
        }

        var categorisation = DecisionHistory<CategorisationOutcome>(walk)
            .FirstOrDefault(c => c is { ChangeKind: not null, Categories: not null });
        return new ReviewDeckInputs(subject.Host.ToString(), subject.Repo, subject.PrNumber, pr?.Title ?? subject.Title, range.BaseSha, range.HeadSha,
            pr?.AuthorLogin ?? subject.AuthorLogin, pr?.Url, pr?.Description, diff, files, categorisation, Selection(walk),
            await FindingsAsync(walk, ct), ReviewWalk.Output<ReviewIntake.IntakeOutput>(walk.LatestOf("Intake"))?.Size?.Bucket, signals, focus);
    }

    // The run retains only its current graph. Like NodeDecisionFields, identify historical decisions by
    // their saved kind and output fields. Read the full records here so projection limits never clip check IDs.
    private static IEnumerable<T> DecisionHistory<T>(ReviewWalk walk) where T : class =>
        walk.Run.Nodes.Where(n => n.Iteration <= walk.Iteration.Iteration && n.ItemKey is null && !n.IsSuperseded
                && n.Kind == ReviewNodeKind.Decision)
            .OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence)
            .DistinctBy(n => (n.Iteration, n.NodeId))
            .Select(ReviewInputResolver.Read<T>).OfType<T>();

    private static SelectOutput? Selection(ReviewWalk walk)
    {
        var rounds = DecisionHistory<SelectOutput>(walk)
            .Where(r => r is { Sources: not null, Candidates: not null, Problems: not null }).ToList();
        if (rounds.Count == 0)
            return null;
        // A later interdiff can skip a check that still applies to the whole PR. Prefer its latest selected description.
        var checks = rounds.SelectMany(r => r.Candidates).Where(c => c is { Selected: true, Id: not null, Title: not null })
            .DistinctBy(c => c.Id, StringComparer.OrdinalIgnoreCase).ToList();
        return rounds[0] with { Candidates = checks };
    }

    private static IReadOnlyList<FindingCandidate> VerifiedCandidates(ReviewNodeExecution? collate, ReviewNodeExecution? verify)
    {
        // Candidate IDs restart at each collate. Never apply an earlier verdict to a newer batch.
        if (collate is null || verify is null || verify.Iteration != collate.Iteration || verify.Sequence <= collate.Sequence
            || verify.IsSuperseded || collate.IsSuperseded || ReviewInputResolver.Read<CollateOutput>(collate)?.Candidates is not { } original)
            return [];

        // Stop-on-failure still saves the individual verdicts. This is evidence for the deck only,
        // not permission for a downstream workflow step to consume a failed execution.
        VerifyOutput? result;
        try
        {
            result = verify.Status == ReviewNodeStatus.Failed
                ? ReviewWalk.Output<VerifyOutput>(verify) : ReviewInputResolver.Read<VerifyOutput>(verify);
        }
        catch (JsonException)
        {
            return [];
        }
        if (result is not { Kept: not null, Dropped: not null })
            return [];

        // Kept also includes pass-throughs with no facts score. Only a complete verification,
        // an individual facts verdict or a deterministic check substantiates a kept candidate.
        var kept = result.Kept.ToHashSet(StringComparer.Ordinal);
        kept.IntersectWith(original.OfType<FindingCandidate>().Select(c => c.Cid));
        return (result.Candidates ?? original).Where(c =>
            c is { Cid.Length: > 0, File: not null, Anchor: not null, Check: not null, Title: not null }
            && kept.Contains(c.Cid) && (result.Verified || ReviewReviewSteps.IsDeterministicGroup(c.Group)
                || result.Assessments?.GetValueOrDefault(c.Cid)?.Facts is not null)).ToList();
    }

    // Publish deduplicates within a round by fingerprint and case-insensitive check ID.
    private static (int Round, string Print, string Check) Identity(int round, string file, string anchor, string check) =>
        (round, ReviewReviewSteps.Fingerprint(file, anchor), check.ToUpperInvariant());

    private static Dictionary<string, IReadOnlyList<string>> FoldedChecks(ReviewWalk walk, IReadOnlyList<ReviewFinding> stored)
    {
        var folded = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var open = stored.Where(f => ReviewRoundsPolicy.OpenStatuses.Contains(f.Status)).ToDictionary(f => f.Key,
            f => Identity(f.RoundRaised, f.FilePath, f.Anchor, f.CheckId ?? "none"), StringComparer.Ordinal);
        var raised = open.Values.Select(id => id.Round).ToHashSet();
        var rounds = walk.Run.Iterations.Where(i => i.Iteration <= walk.Iteration.Iteration && raised.Contains(i.Round))
            .ToDictionary(i => i.Iteration, i => i.Round);
        var history = walk.Run.Nodes.Where(n => rounds.ContainsKey(n.Iteration) && n.ItemKey is null && !n.IsSuperseded
                && n.Kind is ReviewNodeKind.Join or ReviewNodeKind.Completion or ReviewNodeKind.Code)
            .OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence).ToList();
        var byIteration = history.ToLookup(n => n.Iteration);

        // Rechecks share a round and can reuse candidate IDs. Only a successful Publish names the finding keys it produced.
        foreach (var publish in history.Where(n => n.Kind == ReviewNodeKind.Code && n.Status == ReviewNodeStatus.Succeeded))
        {
            if (ReviewInputResolver.Read<PublishOutput>(publish) is not { Inline: not null, SummaryOnly: not null, BelowBar: not null } output)
                continue;
            var iteration = byIteration[publish.Iteration];
            var collate = iteration.FirstOrDefault(n => n.Kind == ReviewNodeKind.Join && n.Sequence < publish.Sequence);
            if (collate is null || ReviewInputResolver.Read<CollateOutput>(collate)?.Candidates is not { } original)
                continue;

            // Mirror PublishAsync's choice of survivors, including a verifier's post-fold candidates.
            var verify = iteration.Where(n => n.Kind == ReviewNodeKind.Completion && n.Sequence > collate.Sequence && n.Sequence < publish.Sequence)
                .Select(ReviewInputResolver.Read<VerifyOutput>).FirstOrDefault(v => v is { Kept: not null, Dropped: not null });
            var kept = verify?.Kept.ToHashSet(StringComparer.Ordinal);
            var survivors = (verify?.Candidates ?? original)
                .Where(c => c is { Cid.Length: > 0, File: not null, Anchor: not null, Check: not null } && (kept is null || kept.Contains(c.Cid)))
                .ToLookup(c => Identity(rounds[publish.Iteration], c.File, c.Anchor, c.Check));
            foreach (var key in output.Inline.Concat(output.SummaryOnly).Concat(output.BelowBar))
                if (key is not null && open.TryGetValue(key, out var identity) && survivors[identity].FirstOrDefault() is { } survivor)
                    folded.TryAdd(key, survivor.AlsoChecks ?? []);
        }
        return folded;
    }

    private static async Task<IReadOnlyList<FindingCandidate>> FindingsAsync(ReviewWalk walk, CancellationToken ct)
    {
        var published = walk.LatestOf("Publish")?.Status == ReviewNodeStatus.Succeeded;
        var stored = published ? await ReviewIntakeSteps.OpenFindingsAsync(walk, ct) : await walk.Store.TrackedFindingsAsync(walk.Run, ct);
        var folded = FoldedChecks(walk, stored);
        var pending = new Dictionary<(int Round, string Print, string Check), FindingCandidate>();
        if (!published)
            foreach (var c in VerifiedCandidates(walk.LatestOf(ReviewWorkflowSteps.CollateFindings), walk.LatestOf("VerifyFindings")))
                pending.TryAdd(Identity(walk.Iteration.Round, c.File, c.Anchor, c.Check), c);

        var findings = new List<FindingCandidate>();
        foreach (var row in stored.Where(f => f.RoundRaised <= walk.Iteration.Round).OrderBy(f => f.CreatedAt).ThenBy(f => f.Key, StringComparer.Ordinal))
        {
            // Stored status and location win, but only the candidate carries folded check IDs.
            var check = row.CheckId ?? "none";
            var identity = Identity(row.RoundRaised, row.FilePath, row.Anchor, check);
            pending.Remove(identity, out var match);
            if (ReviewRoundsPolicy.OpenStatuses.Contains(row.Status))
                findings.Add(new(row.Key, "", check, row.Severity, row.Confidence, row.FilePath, row.LineStart ?? 0, row.LineEnd,
                    false, row.Anchor, row.Title, row.Body, row.Suggestion, row.Flags, row.Hunk,
                    match is null ? folded.GetValueOrDefault(row.Key) : match.AlsoChecks));
        }

        // The workflow node can precede Publish, and auto generation runs before Publish's unit of work is saved.
        findings.AddRange(pending.Values);
        return findings;
    }

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;

    /// <summary>GitHub #318: the PR's check runs and review states, without the engine's own reviews (its account is not a reviewer).</summary>
    private static async Task<CodeHostPullRequestSignals?> SignalsAsync(ReviewWalk walk, string headSha, CancellationToken ct)
    {
        // A host that cannot read signals answers null.
        var signals = await walk.Host.GetPullRequestSignalsAsync(walk.Binding.Target, headSha, ct);
        if (signals?.Reviews is not { Count: > 0 })
            return signals;
        string? own;
        try
        {
            own = await walk.Host.GetPostingLoginAsync(walk.Binding.Target, ct);
        }
        catch (CodeHostException)
        {
            own = null;
        }

        return WithoutOwnReviews(signals, own);
    }

    internal static CodeHostPullRequestSignals WithoutOwnReviews(CodeHostPullRequestSignals signals, string? own) =>
        string.IsNullOrWhiteSpace(own)
            ? signals
            : signals with { Reviews = [.. signals.Reviews.Where(r => !string.Equals(r.Login, own.Trim(), StringComparison.OrdinalIgnoreCase))] };
}
