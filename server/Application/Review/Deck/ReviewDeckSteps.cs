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

    /// <summary>The deck kind this engine writes (GitHub #219 adds others).</summary>
    public const string ReviewerKind = "reviewer";

    /// <summary>GitHub #218: the run's deck generation setting (no viewer preference: the run's own).</summary>
    internal static ReviewDeckGenerationSetting SettingOf(ReviewWalk walk) =>
        ReviewDeckGeneration.Resolve(walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy, walk.Run.EffectivePolicy, ReviewerKind, null);

    internal static async Task<NodeResult> DeckAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        // GitHub #218: a graph's deck node keeps #217's eager deck while no layer sets deck.generation; a layer's lazy or never wins.
        var setting = SettingOf(walk);
        if (setting.Set && setting.Mode != ReviewDeckGenerationMode.Auto)
            return NodeResult.Ok(null, $"No deck written: deck.generation is {setting.Mode} (set by {setting.Source}); no deck model call. "
                + (setting.Mode == ReviewDeckGenerationMode.Lazy ? "The deck is generated the first time someone opens it." : "Decks are off."));

        var chain = walk.ChainName(node);
        try
        {
            var made = await GenerateAsync(walk, chain, node.StringParam("focus"), NodeSource, execution.Id, null, ct, await PreviousAsync(walk, null, ct));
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
        string? createdBy, CancellationToken ct, ReviewDeck? previous = null, bool rebuild = false)
    {
        var inputs = await InputsAsync(walk, focus, ct);
        var draft = ReviewDeckBuilder.Prepare(inputs, walk.Services.GetRequiredService<ReviewFileClassifier>());
        if (!rebuild && previous is not null && ReviewDeckPrevious.Parse(previous) is { } parsed)
            return await UpdateAsync(walk, chain, draft, parsed, source, executionId, createdBy, ct);

        var completions = walk.Services.GetRequiredService<CompletionChain>();
        var answered = await completions.CompleteAsync(chain, draft.Request with { CorrelationId = $"deck-{walk.Run.Id:N}-{walk.Iteration.Iteration}" },
            ReviewDeckBuilder.RejectAnswer, 0, ct);
        var head = inputs.HeadSha;
        var result = await ReviewDeckBuilder.AssembleAsync(draft, answered.Text, (path, token) => walk.ReadReviewFileAsync(head, path, token), ct);

        var deck = new ReviewDeck
        {
            Id = Guid.NewGuid(), RunId = walk.Run.Id, ExecutionId = executionId, Repo = inputs.Repo, PrNumber = inputs.Number, HeadSha = head,
            BaseSha = inputs.BaseSha, Iteration = walk.Iteration.Iteration, Kind = ReviewerKind, PromptVersion = ReviewDeckBuilder.PromptVersion,
            InputTokens = answered.Calls.Sum(c => c.InputTokens), OutputTokens = answered.Calls.Sum(c => c.OutputTokens),
            Title = $"{inputs.Repo}{(inputs.Number is { } n ? $"#{n}" : "")} at {Short(head)}", FocusFile = draft.FocusFile, Source = source,
            CreatedBy = createdBy, Slides = result.Story.Slides.Count,
            StoryJson = JsonSerializer.Serialize(result.Story, ReviewWalk.Json), HunksJson = JsonSerializer.Serialize(result.Hunks, ReviewWalk.Json),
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

    private static ReviewDeckCallUsage Usage(string name, CompletionChainResult answered, int chars) =>
        new(name, answered.ServedBy.ResolvedModel, answered.Calls.Sum(c => c.InputTokens), answered.Calls.Sum(c => c.OutputTokens), answered.CostUsd, chars);

    /// <summary>
    /// GitHub #218 follow-up: the deck a new deck at the walk's head should update: the newest deck of the same PR and kind at another
    /// head whose story this engine can read, when <c>deck.incremental</c> is on (the default). <paramref name="visible"/> filters another
    /// run's decks by the viewer's read scope (null: the engine itself, every run of the PR).
    /// </summary>
    internal static async Task<ReviewDeck?> PreviousAsync(ReviewWalk walk, Func<Guid, Task<bool>>? visible, CancellationToken ct)
    {
        if (!ReviewDeckIncrementalSettings.Of(walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy).Enabled)
            return null;
        await using var scope = walk.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IReviewDeckStore>();
        foreach (var header in await store.FindPreviousAsync(walk.Run.Id, walk.Run.Subject.Repo, walk.Run.Subject.PrNumber, walk.WholeRange.HeadSha,
                     ReviewerKind, ct))
        {
            if (header.RunId != walk.Run.Id && visible is not null && !await visible(header.RunId))
                continue;
            if (await store.FindAsync(header.Id, ct) is { } deck && ReviewDeckPrevious.Parse(deck) is not null)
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
        var plan = ReviewDeckIncremental.Plan(draft, previous, interdiff, settings.BudgetChars);
        var completions = walk.Services.GetRequiredService<CompletionChain>();
        var state = ReviewDeckIncremental.Start(previous, draft);
        var calls = new List<DecisionCall>();
        var usages = new List<ReviewDeckCallUsage>();
        CompletionChainResult? last = null;
        var number = 0;

        async Task CallAsync(string name, CompletionRequest request, IReadOnlySet<string>? scope, bool mayAdd)
        {
            number++;
            var answered = await completions.CompleteAsync(chain, request with { CorrelationId = $"deck-{walk.Run.Id:N}-{walk.Iteration.Iteration}-u{number}" },
                ReviewDeckIncremental.RejectUpdate, 0, ct);
            calls.AddRange(answered.Calls);
            usages.Add(Usage(name, answered, ReviewDeckIncremental.RequestChars(request)));
            last = answered;
            state.Apply(answered.Text, scope, mayAdd);
        }

        foreach (var call in plan.Calls)
            await CallAsync(call.Name, call.Request, call.Scope, call.MayAdd);
        if (plan.NeedsMerge)
            await CallAsync("merge", ReviewDeckIncremental.MergeRequest(draft, previous, interdiff, state), new HashSet<string>(["change", "rollout"]), false);

        var result = await ReviewDeckBuilder.AssembleAsync(draft, state.Answer(), (path, token) => walk.ReadReviewFileAsync(head, path, token), ct);
        var (story, changes, carried) = ReviewDeckIncremental.Compare(previous, result.Story, state);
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
            BaseSha = inputs.BaseSha, Iteration = walk.Iteration.Iteration, Kind = ReviewerKind, PromptVersion = ReviewDeckBuilder.PromptVersion,
            InputTokens = calls.Sum(c => c.InputTokens), OutputTokens = calls.Sum(c => c.OutputTokens),
            Title = $"{inputs.Repo}{(inputs.Number is { } n ? $"#{n}" : "")} at {Short(head)}", FocusFile = draft.FocusFile, Source = source,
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
        if (node.Run != "Publish" || result.Kind != NodeResultKind.Succeeded || walk.Workflow.Nodes.Any(n => n.Run == Step))
            return result;
        var setting = SettingOf(walk);
        if (setting.Mode != ReviewDeckGenerationMode.Auto)
            return result;

        var head = walk.WholeRange.HeadSha;
        await using (var scope = walk.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope())
        {
            var cached = await scope.ServiceProvider.GetRequiredService<IReviewDeckStore>().FindCachedAsync(walk.Run.Id, walk.Run.Subject.Repo,
                walk.Run.Subject.PrNumber, head, ReviewerKind, ReviewDeckBuilder.PromptVersion, ct);
            if (cached.Any(d => d.RunId == walk.Run.Id))
                return result;
        }

        try
        {
            var made = await GenerateAsync(walk, ReviewCompletionSettings.DefaultChain, null, AutoSource, execution.Id, null, ct,
                await PreviousAsync(walk, null, ct));
            return result with
            {
                Summary = $"{result.Summary}\nDeck written: {made.Deck.Slides} slides at {Short(head)} (deck.generation auto, set by {setting.Source}).",
                Usage = NodeUsage.Add(result.Usage, made.Usage),
            };
        }
        catch (DecisionChainException ex)
        {
            walk.Warnings.Add($"Deck not written (deck.generation auto): {DecisionChainException.SummarizeCalls(ex.Calls)}");
            return ex.Calls.Any(c => c.ResolvedModel is not null)
                ? result with { Usage = NodeUsage.Add(result.Usage, NodeUsage.From(ex.Calls, ex.Calls.Sum(c => c.CostUsd))) }
                : result;
        }
        catch (Exception ex) when (ex is CodeHostException or FormatException)
        {
            walk.Warnings.Add($"Deck not written (deck.generation auto): {ex.Message}");
            return result;
        }
    }

    /// <summary>
    /// GitHub #218: regenerates slide <paramref name="index"/> of <paramref name="deck"/>: one call that sends the deck so far as context and
    /// asks for that slide's fields only, checked against the diff like a whole deck. The other slides are unchanged; the slide's earlier
    /// versions are kept (the first is the deck's own). Throws <see cref="InvalidOperationException"/> for a slide code writes alone.
    /// </summary>
    internal static async Task<(ReviewDeck Deck, ReviewDeckSlideVersion Version)> RegenerateSlideAsync(ReviewWalk walk, ReviewDeck deck, int index,
        string chain, string? createdBy, CancellationToken ct)
    {
        var story = JsonSerializer.Deserialize<DeckStory>(deck.StoryJson, ReviewWalk.Json)
            ?? throw new InvalidOperationException("The deck's story cannot be read.");
        if (index < 0 || index >= story.Slides.Count)
            throw new ArgumentOutOfRangeException(nameof(index), $"The deck has {story.Slides.Count} slides.");
        var slide = story.Slides[index];
        var section = ReviewDeckBuilder.SectionOf(slide)
            ?? throw new InvalidOperationException($"Slide {index + 1} ({slide.Kicker}) is written by code from the diff, not by the model; there is nothing to regenerate.");
        var flowIndex = story.Slides.Take(index).Count(s => s.Kicker == "Call path");

        var inputs = await InputsAsync(walk, deck.FocusFile, ct);
        var draft = ReviewDeckBuilder.Prepare(inputs, walk.Services.GetRequiredService<ReviewFileClassifier>());
        var request = ReviewDeckBuilder.SlideRequest(draft, deck.StoryJson, index, slide, section);
        var answered = await walk.Services.GetRequiredService<CompletionChain>().CompleteAsync(chain,
            request with { CorrelationId = $"deck-slide-{deck.Id:N}-{index + 1}" }, ReviewDeckBuilder.RejectSlideAnswer(section), 0, ct);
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

        var slides = story.Slides.ToList();
        slides[index] = made;
        deck.StoryJson = JsonSerializer.Serialize(story with { Slides = slides }, ReviewWalk.Json);
        deck.SlideVersionsJson = JsonSerializer.Serialize(versions, ReviewWalk.Json);
        deck.RegenerationCostUsd += answered.CostUsd;
        await using (var scope = walk.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IReviewDeckStore>().UpdateSlidesAsync(deck.Id, deck.StoryJson, deck.SlideVersionsJson,
                deck.RegenerationCostUsd, ct);
        return (deck, version);
    }

    /// <summary>
    /// The deck's inputs from what the run already holds: the PR (title, body, author, pinned SHAs), the changed files and the diff at the
    /// iteration's pinned range, categorise and select, the findings collate kept and verify did not drop, the size, and the check runs
    /// and review states when the host can read them.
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
            signals = await walk.Host.GetPullRequestSignalsAsync(walk.Binding.Target, range.HeadSha, ct);
        }
        catch (CodeHostException)
        {
            signals = null;
        }

        var collate = ReviewWalk.Output<CollateOutput>(walk.LatestOf(ReviewWorkflowSteps.CollateFindings));
        var verify = ReviewWalk.Output<VerifyOutput>(walk.LatestOf("VerifyFindings"));
        var kept = verify?.Kept.ToHashSet(StringComparer.Ordinal);
        var findings = (collate?.Candidates ?? []).Where(c => c is not null && (kept is null || kept.Contains(c.Cid))).ToList();
        return new ReviewDeckInputs(subject.Host.ToString(), subject.Repo, subject.PrNumber, pr?.Title ?? subject.Title, range.BaseSha, range.HeadSha,
            pr?.AuthorLogin ?? subject.AuthorLogin, pr?.Url, pr?.Description, diff, files,
            ReviewWalk.Output<CategorisationOutcome>(walk.LatestOf("Categorise")),
            ReviewWalk.Output<SelectOutput>(walk.LatestOf(ReviewWorkflowSteps.SelectChecks)),
            findings, ReviewWalk.Output<ReviewIntake.IntakeOutput>(walk.LatestOf("Intake"))?.Size?.Bucket, signals, focus);
    }

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;
}
