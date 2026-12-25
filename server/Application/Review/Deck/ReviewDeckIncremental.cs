using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using static Antiphon.Server.Application.Review.Deck.ReviewDeckBuilder;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #218 follow-up: what happened to one slide in an incremental deck update. <see cref="Status"/> is <c>unchanged</c> (carried
/// over from the previous deck with no model output; <see cref="CarriedFrom"/> is the SHA it was written at), <c>updated</c>, <c>added</c>
/// or <c>removed</c> (then <see cref="Slide"/> is -1 and the kicker and title are the previous deck's). <see cref="Id"/> is the slide id the
/// model saw (<c>change</c>, <c>flow1</c>, <c>read-first</c>, <c>questions</c>, <c>rollout</c>, <c>tests</c>).
/// </summary>
public sealed record ReviewDeckSlideChange(int Slide, string Id, string Kicker, string Title, string Status, string Note, string? CarriedFrom = null)
{
    public const string Unchanged = "unchanged";
    public const string Updated = "updated";
    public const string Added = "added";
    public const string Removed = "removed";
}

/// <summary>GitHub #218 follow-up: one model call of a deck update: its name (<c>update</c>, <c>group flow1</c>, <c>merge</c>, ...), model, tokens, cost and input size.</summary>
public sealed record ReviewDeckCallUsage(string Name, string? Model, long InputTokens, long OutputTokens, decimal CostUsd, int InputChars);

/// <summary>
/// GitHub #218 follow-up: the record of how a deck was made when it was not a plain first deck. <see cref="Mode"/> is <c>incremental</c>
/// (updated from <see cref="PreviousDeckId"/> at <see cref="PreviousHeadSha"/>) or <c>rebuild</c> (from scratch on request).
/// <see cref="Interdiff"/> is <c>interdiff</c> (the change since the previous head) or <c>full-diff</c> (the previous head was not reachable,
/// e.g. after a force push; <see cref="InterdiffNote"/> says why). <see cref="Split"/> is <c>single</c> (one call with everything),
/// <c>named-inputs</c> (one call, the previous deck per slide and the interdiff per file as separate inputs) or <c>multi-call</c> (one call per
/// touched slide group plus a merge call), chosen against <see cref="BudgetChars"/>.
/// </summary>
public sealed record ReviewDeckUpdate(string Mode, Guid? PreviousDeckId, string? PreviousHeadSha, string? Interdiff, string? InterdiffNote,
    IReadOnlyList<string> InterdiffFiles, int BudgetChars, int InputChars, string Split, IReadOnlyList<ReviewDeckCallUsage> Calls,
    IReadOnlyList<ReviewDeckSlideChange> Changes)
{
    public const string Incremental = "incremental";
    public const string Rebuild = "rebuild";
    public const string SingleCall = "single";
    public const string NamedInputs = "named-inputs";
    public const string MultiCall = "multi-call";

    public static ReviewDeckUpdate? Read(string? json) =>
        string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<ReviewDeckUpdate>(json, ReviewWalk.Json);
}

/// <summary>GitHub #218 follow-up: <c>deck.incremental</c> (default on) and <c>deck.budgetChars</c> for a repo's policy.</summary>
public sealed record ReviewDeckIncrementalSettings(bool Enabled, int BudgetChars)
{
    public static ReviewDeckIncrementalSettings Of(ReviewPolicySettings policy) =>
        new(policy.Deck?.Incremental ?? true,
            Math.Max(ReviewDeckPolicySettings.MinBudgetChars, policy.Deck?.BudgetChars ?? ReviewDeckPolicySettings.DefaultBudgetChars));
}

/// <summary>
/// GitHub #218 follow-up: the change from the previous deck's head to the new head. <see cref="Method"/> is <c>interdiff</c> or
/// <c>full-diff</c> (the fallback when the previous head is not reachable, <see cref="Note"/> says why).
/// </summary>
public sealed record ReviewDeckInterdiff(string Since, string Head, string Method, string? Note, string? Diff)
{
    public const string InterdiffMethod = "interdiff";
    public const string FullDiff = "full-diff";

    /// <summary>The interdiff per file.</summary>
    public IReadOnlyDictionary<string, string> Sections { get; } = ReviewDiffAnchors.Sections(Diff);
}

/// <summary>The previous deck an update starts from, parsed, with each slide's id.</summary>
public sealed record ReviewDeckPrevious(ReviewDeck Deck, DeckStory Story, DeckHunks Hunks, IReadOnlyList<string> Keys)
{
    public static ReviewDeckPrevious? Parse(ReviewDeck deck)
    {
        try
        {
            var story = JsonSerializer.Deserialize<DeckStory>(deck.StoryJson, ReviewWalk.Json);
            var hunks = JsonSerializer.Deserialize<DeckHunks>(deck.HunksJson, ReviewWalk.Json);
            return story is { Version: ReviewDeckSchema.Version, Slides.Count: > 0 } && hunks is not null
                ? new ReviewDeckPrevious(deck, story, hunks, ReviewDeckIncremental.Keys(story))
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>One planned call of a deck update; <see cref="Scope"/> is the slide ids it may change (null: all), <see cref="MayAdd"/> whether it may add flows.</summary>
public sealed record ReviewDeckCallPlan(string Name, CompletionRequest Request, IReadOnlySet<string>? Scope, bool MayAdd);

/// <summary>How a deck update's inputs are sent: the split chosen, the calls before the merge, whether a merge call follows, and the touched slide ids.</summary>
public sealed record ReviewDeckUpdatePlan(string Split, int InputChars, IReadOnlyList<ReviewDeckCallPlan> Calls, bool NeedsMerge, IReadOnlySet<string> Touched);

/// <summary>
/// GitHub #218 follow-up: incremental deck updates. When a PR already has a deck at an earlier head, the next deck is an update of it: the
/// call gets the latest pack (the first deck call's inputs), the interdiff since the previous deck's head and the previous deck (story and
/// every slide's current version, each slide with an id), and is asked to modify it: keep unchanged slides, update only the affected
/// slides, flows and questions, add or remove slides only when the change needs it, and name a change per slide. The engine rebuilds the
/// model half from the previous deck plus the model's changes and assembles it with the same code as a whole deck (so the PR block, the
/// files, the hunks and the test rows are recomputed and every reference is checked against the new diff); a slide that comes out
/// byte-for-byte as before is carried over (provenance and version history kept, marked carried from the old SHA). Over the input budget the
/// inputs are split: named inputs per slide and per file, then one call per touched slide group plus a merge call.
/// </summary>
public static class ReviewDeckIncremental
{
    /// <summary>Marks an incremental update call (it contains <see cref="ReviewDeckBuilder.RequestMarker"/>, so it counts as a deck call).</summary>
    public const string IncrementalRequestMarker = "Update a PR explainer deck";

    /// <summary>Marks the merge call of a split update (it contains <see cref="ReviewDeckBuilder.RequestMarker"/> too).</summary>
    public const string MergeRequestMarker = "Merge PR explainer deck updates";

    private const string ContractsTitle = "Contracts a person should check";

    private const string ChangesShape = """
        {"changes":[{"id":"change","change":"unchanged"},{"id":"flow1","change":"updated: <why>"},{"id":"flow2","change":"added"},{"id":"questions","change":"removed"}],
         "flows":[{"id":"flow1","title":"","nodes":[],"edges":[]},{"id":"flow2","title":"","nodes":[],"edges":[]}]}
        """;

    /// <summary>GitHub #220: the update prompt. A changed style guide is spliced in by <see cref="ReviewDeckPrompts.WithStyle"/>.</summary>
    internal static string UpdateInstructions => Instructions;

    private static readonly string Instructions = $"""
        {IncrementalRequestMarker}: the pull request moved on since its explainer deck was written. deck.previous holds that deck (each
        slide with its id, whether the interdiff touches it, and its content); deck.interdiff is the change since the deck's head SHA; the
        other deck.* inputs are the pack at the new head. MODIFY the deck, do not write it again: keep every slide whose code did not
        change, update only the slides, flows and questions the interdiff affects, add a flow only when the change needs one (a new file or
        call path), and remove a slide only when what it shows is gone. Code recomputes the PR block, the file list, the hunks and the test
        rows, and seeds the questions from the findings.
        {Rules}
        Answer with exactly one JSON object and nothing else. "changes" names every slide id of deck.previous with "unchanged",
        "updated: <why>" or "removed", and each slide you add with "added". Then give ONLY the fields of the slides you updated or added
        (summary for "change"; flows, each with its slide id, a new flow with a new id; asks and questions for "questions"; rollout and
        contracts for "rollout"), for example:
        {ChangesShape}
        Each field has the shape of the whole deck's answer:
        {AnswerShape}
        """;

    /// <summary>GitHub #220: the merge prompt of a split update.</summary>
    internal static string MergeText => MergeInstructions;

    private static readonly string MergeInstructions = $"""
        {MergeRequestMarker}: a deck update was split into several calls, one per group of slides the interdiff touched;
        deck.group-results holds what each call changed. Write the deck-wide slides: the change summary (slide id "change") and the rollout
        (slide id "rollout"), keeping either unchanged when nothing in deck.group-results or deck.interdiff affects it, so that the deck
        reads consistently.
        {Rules}
        Answer with exactly one JSON object and nothing else: "changes" with "change" and "rollout" ("unchanged" or "updated: <why>"), and
        summary, rollout and contracts only for the slides you updated, each with the shape of the whole deck's answer:
        {AnswerShape}
        """;

    /// <summary>Each slide's id: <c>change</c>, <c>flow1</c>, <c>flow2</c>, <c>read-first</c>, <c>questions</c>, <c>rollout</c>, <c>tests</c>.</summary>
    public static IReadOnlyList<string> Keys(DeckStory story)
    {
        var flows = 0;
        var keys = new List<string>();
        foreach (var slide in story.Slides)
        {
            var key = slide.Kicker switch
            {
                "The change" => "change",
                "Call path" => $"flow{++flows}",
                "Read first" => "read-first",
                "Questions" => "questions",
                "Rollout" => "rollout",
                "Test plan" => "tests",
                "Summary card" => "card",
                "Configuration" => "config",
                "Rollback" => "rollback",
                "Watch after release" => "watch",
                "Post-release tests" => "post-release",
                ReviewDeckOutline.StoryKicker => "story",
                var other => other.ToLowerInvariant().Replace(' ', '-'),
            };
            keys.Add(keys.Contains(key) ? $"{key}-{keys.Count + 1}" : key);
        }

        return keys;
    }

    internal static bool DeckWide(string key) => key is "change" or "rollout" or "rollback" or "watch" or "card" or "story";

    /// <summary>The changed files a slide shows or refers to (deck-wide slides list every file).</summary>
    internal static HashSet<string> PathsOf(DeckSlide slide, DeckHunks hunks)
    {
        var byId = hunks.Hunks.GroupBy(h => h.Id).ToDictionary(g => g.Key, g => g.First().Path, StringComparer.Ordinal);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        if (slide.Kicker == "Read first")
            paths.Add(slide.Title);
        foreach (var block in slide.Columns.SelectMany(c => c))
        {
            switch (block)
            {
                case DeckFlowBlock flow:
                    foreach (var node in flow.Nodes)
                    {
                        if (node.Ref is { } r)
                            paths.Add(r.Path);
                        foreach (var hunk in node.Hunks)
                            if (byId.TryGetValue(hunk, out var path))
                                paths.Add(path);
                    }

                    break;
                case DeckHunkBlock h when byId.TryGetValue(h.Hunk, out var hunkPath):
                    paths.Add(hunkPath);
                    break;
                case DeckQuestionBlock q:
                    paths.UnionWith(q.Refs.Select(r => r.Path));
                    break;
                case DeckTestsBlock t:
                    paths.UnionWith(t.Rows.Where(r => r.Ref is not null).Select(r => r.Ref!.Path));
                    break;
                case DeckFilesBlock f:
                    paths.UnionWith(f.Paths);
                    break;
            }
        }

        return paths;
    }

    /// <summary>The slide ids the interdiff touches: a slide referring to a file it changed, and the deck-wide slides whenever it changed anything.</summary>
    public static IReadOnlySet<string> Touched(ReviewDeckPrevious previous, ReviewDeckInterdiff interdiff)
    {
        var changed = interdiff.Sections.Keys.ToHashSet(StringComparer.Ordinal);
        var touched = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < previous.Story.Slides.Count; i++)
        {
            var key = previous.Keys[i];
            if (DeckWide(key) ? changed.Count > 0 : PathsOf(previous.Story.Slides[i], previous.Hunks).Overlaps(changed))
                touched.Add(key);
        }

        return touched;
    }

    /// <summary>The files the interdiff changes that the previous deck did not have.</summary>
    internal static IReadOnlyList<string> NewFiles(ReviewDeckPrevious previous, ReviewDeckInterdiff interdiff) =>
        interdiff.Sections.Keys.Where(p => previous.Hunks.Files.All(f => f.Path != p)).ToList();

    /// <summary>
    /// The update's calls against <paramref name="budget"/> characters of input: one call with the pack, the previous deck and the
    /// interdiff; over budget, one call with them as separate named inputs (the previous deck per slide, the interdiff per file, the whole
    /// diff left out of the pack); still over, one call per touched slide group (and one for new files) plus a merge call.
    /// </summary>
    public static ReviewDeckUpdatePlan Plan(ReviewDeckDraft draft, ReviewDeckPrevious previous, ReviewDeckInterdiff interdiff, int budget,
        string? instructions = null)
    {
        var text = instructions ?? Instructions;
        var touched = Touched(previous, interdiff);
        var pack = draft.Request.Inputs;
        var header = Header(interdiff);
        List<CompletionInput> single =
        [
            .. pack,
            .. KindInput(draft),
            new("deck.previous", PreviousJson(previous, touched)),
            new("deck.interdiff", interdiff.Diff is null ? $"{header}\n{ReviewPromptInputs.Unavailable}" : $"{header}\n{interdiff.Diff}"),
        ];
        var size = Size(text, single);
        if (size <= budget)
            return new(ReviewDeckUpdate.SingleCall, size, [new("update", new CompletionRequest(text, single, "text"), null, true)], false, touched);

        var lean = pack.Where(i => i.Name != "deck.diff").Concat(KindInput(draft)).ToList();
        List<CompletionInput> named =
        [
            .. lean,
            new("deck.previous", PreviousIndex(previous, touched)),
            .. previous.Keys.Select((key, i) => new CompletionInput($"deck.previous/{key}", Json(previous.Story.Slides[i]))),
            new("deck.interdiff", header),
            .. interdiff.Sections.Select(s => new CompletionInput($"deck.interdiff/{s.Key}", s.Value)),
        ];
        size = Size(text, named);
        if (size <= budget)
            return new(ReviewDeckUpdate.NamedInputs, size, [new("update", new CompletionRequest(text, named, "text"), null, true)], false, touched);

        // Several calls: one per touched slide that refers to files (flows, questions), one for files new since the previous deck; the
        // deck-wide slides (change, rollout) are written by the merge call from their results. An untouched slide is in no call.
        var calls = new List<ReviewDeckCallPlan>();
        var groups = previous.Keys.Select((key, i) => (Key: key, Slide: previous.Story.Slides[i]))
            .Where(g => touched.Contains(g.Key) && !DeckWide(g.Key) && SectionOf(g.Slide) is not null).ToList();
        foreach (var (key, slide) in groups)
        {
            var paths = PathsOf(slide, previous.Hunks);
            var chunks = interdiff.Sections.Where(s => paths.Contains(s.Key)).ToList();
            calls.Add(new($"group {key}", GroupRequest(lean, previous, touched, header, [key], chunks, budget,
                $"This call updates only slide {key}; name every other slide \"unchanged\" and add no slide.", text), new HashSet<string>([key]), false));
        }

        var fresh = NewFiles(previous, interdiff);
        if (fresh.Count > 0)
            calls.Add(new("group new-files", GroupRequest(lean, previous, touched, header, [], interdiff.Sections.Where(s => fresh.Contains(s.Key)).ToList(),
                budget, $"This call only adds flows for the files new since the previous deck ({string.Join(", ", fresh)}), when they need one; name every existing slide \"unchanged\".", text),
                new HashSet<string>(), true));
        return new(ReviewDeckUpdate.MultiCall, calls.Sum(c => Size(c.Request.Instructions, c.Request.Inputs)), calls, true, touched);
    }

    private static CompletionRequest GroupRequest(IReadOnlyList<CompletionInput> lean, ReviewDeckPrevious previous, IReadOnlySet<string> touched,
        string header, IReadOnlyList<string> keys, IReadOnlyList<KeyValuePair<string, string>> chunks, int budget, string scope, string instructions)
    {
        // Each file's interdiff is capped so the group stays near the budget; the files list in deck.interdiff names them all.
        var cap = Math.Max(400, budget / 2 / Math.Max(1, chunks.Count));
        return new CompletionRequest(instructions,
        [
            .. lean,
            new("deck.group", scope),
            new("deck.previous", PreviousIndex(previous, touched)),
            .. keys.Select(key => new CompletionInput($"deck.previous/{key}", Json(previous.Story.Slides[previous.Keys.ToList().IndexOf(key)]))),
            new("deck.interdiff", header),
            .. chunks.Select(c => new CompletionInput($"deck.interdiff/{c.Key}", ReviewPromptContext.CapLines(c.Value, cap))),
        ], "text");
    }

    /// <summary>The merge call of a split update: the deck-wide slides from the groups' results.</summary>
    public static CompletionRequest MergeRequest(ReviewDeckDraft draft, ReviewDeckPrevious previous, ReviewDeckInterdiff interdiff, ReviewDeckUpdateState state,
        string? instructions = null)
    {
        var lean = draft.Request.Inputs.Where(i => i.Name != "deck.diff").Concat(KindInput(draft)).ToList();
        var results = JsonSerializer.Serialize(new
        {
            changes = state.Notes.Select(n => new { id = n.Key, change = n.Value.Note.Length > 0 ? $"{n.Value.Status}: {n.Value.Note}" : n.Value.Status }),
            flows = state.Flows.Select(f => new { id = f.Key, title = f.Flow.Title }),
            questions = state.Questions.Select(q => q.Body),
        }, ReviewWalk.Json);
        List<CompletionInput> inputs =
        [
            .. lean,
            new("deck.group-results", results),
            .. previous.Keys.Select((key, i) => (key, i)).Where(x => DeckWide(x.key))
                .Select(x => new CompletionInput($"deck.previous/{x.key}", Json(previous.Story.Slides[x.i]))),
            new("deck.interdiff", Header(interdiff)),
        ];
        return new CompletionRequest(instructions ?? MergeInstructions, inputs, "text");
    }

    /// <summary>GitHub #219: a release deck or summary card names its kind, its slide ids and its fields; a reviewer deck sends nothing more.</summary>
    private static IEnumerable<CompletionInput> KindInput(ReviewDeckDraft draft) =>
        draft.Kind == ReviewDeckKinds.Reviewer ? [] : [new CompletionInput("deck.kind", ReviewDeckBuilder.KindHint(draft.Kind))];

    /// <summary>The characters a request sends: its instructions and every input's name and body.</summary>
    public static int RequestChars(CompletionRequest request) => Size(request.Instructions, request.Inputs);

    private static int Size(string instructions, IEnumerable<CompletionInput> inputs) => instructions.Length + inputs.Sum(i => i.Name.Length + i.Body.Length);

    private static string Header(ReviewDeckInterdiff interdiff)
    {
        var text = new StringBuilder($"changes since {Short(interdiff.Since)} to {Short(interdiff.Head)} ({interdiff.Method})");
        if (interdiff.Note is { Length: > 0 } note)
            text.Append('\n').Append(note);
        text.Append("\nfiles: ").Append(interdiff.Sections.Count == 0 ? "none" : string.Join(", ", interdiff.Sections.Keys));
        return text.ToString();
    }

    private static string PreviousJson(ReviewDeckPrevious previous, IReadOnlySet<string> touched) =>
        JsonSerializer.Serialize(new
        {
            head = previous.Deck.HeadSha,
            slides = previous.Story.Slides.Select((s, i) => new
            {
                id = previous.Keys[i], kicker = s.Kicker, title = s.Title, touched = touched.Contains(previous.Keys[i]), content = s.WithoutCoverage(),
            }),
        }, ReviewWalk.Json);

    private static string PreviousIndex(ReviewDeckPrevious previous, IReadOnlySet<string> touched) =>
        JsonSerializer.Serialize(new
        {
            head = previous.Deck.HeadSha,
            slides = previous.Story.Slides.Select((s, i) => new { id = previous.Keys[i], kicker = s.Kicker, title = s.Title, touched = touched.Contains(previous.Keys[i]) }),
        }, ReviewWalk.Json);

    private static string Json(DeckSlide slide) => JsonSerializer.Serialize(slide.WithoutCoverage(), ReviewWalk.Json);

    /// <summary>Null when <paramref name="text"/> is an update answer (or a whole deck answer); otherwise why not.</summary>
    public static string? RejectUpdate(string text) => TryParseUpdate(text, out _, out var reason) ? null : reason;

    internal static bool TryParseUpdate(string text, out UpdateAnswer answer, out string reason)
    {
        answer = null!;
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            reason = "The answer holds no JSON object.";
            return false;
        }

        try
        {
            answer = JsonSerializer.Deserialize<UpdateAnswer>(text[start..(end + 1)], AnswerJson)!;
        }
        catch (JsonException ex)
        {
            reason = $"The answer is not the deck update's JSON: {ex.Message}";
            return false;
        }

        if (answer is null)
        {
            reason = "The answer is empty.";
            return false;
        }

        if (answer.Changes is null && !TryParse(text, out _, out _, ReviewDeckKinds.Summary))
            reason = "changes is required (or the whole deck's answer).";
        else if (answer.Changes?.Any(c => string.IsNullOrWhiteSpace(c.Id) || string.IsNullOrWhiteSpace(c.Change)) == true)
            reason = "every change needs an id and a change.";
        else if (answer.Summary is { } s && (s.Headline is not { Length: > 0 } || s.Why is null || s.Risk?.Level is not { } level
                     || !ReviewDeckSchema.RiskLevels.Contains(level)))
            reason = "summary needs headline, why and risk.level low, medium or high.";
        else if (answer.Flows?.Any(f => (f.Nodes?.Count ?? 0) == 0) == true)
            reason = "every flow needs nodes.";
        else
            reason = "";
        return reason.Length == 0;
    }

    /// <summary>"unchanged", "updated: why", "added", "removed: why" as a status and a note.</summary>
    internal static (string Status, string Note) Note(string change)
    {
        var text = change.Trim();
        foreach (var status in new[] { ReviewDeckSlideChange.Unchanged, ReviewDeckSlideChange.Updated, ReviewDeckSlideChange.Added, ReviewDeckSlideChange.Removed })
            if (text.StartsWith(status, StringComparison.OrdinalIgnoreCase))
                return (status, text[status.Length..].TrimStart(':', ' ', '-'));
        return (ReviewDeckSlideChange.Updated, text);
    }

    /// <summary>Old hunk id to new hunk id, for the hunks whose path and lines are the same at both heads.</summary>
    internal static Dictionary<string, string> RemapHunks(DeckHunks before, DeckHunks after)
    {
        static string Sig(DeckHunk h) => h.Path + "\n" + string.Join("\n", h.Lines.Select(l => l.Kind + l.Text));
        var bySig = after.Hunks.GroupBy(Sig).ToDictionary(g => g.Key, g => g.First().Id, StringComparer.Ordinal);
        return before.Hunks.Where(h => bySig.ContainsKey(Sig(h))).GroupBy(h => h.Id).ToDictionary(g => g.Key, g => bySig[Sig(g.First())], StringComparer.Ordinal);
    }

    /// <summary>
    /// The previous deck as the model half of a deck answer (its prose, flows with hunk ids mapped to the new hunks, its own questions,
    /// the asks of the seeds that are still seeded, its rollout and contracts): the starting point the update's changes apply to.
    /// </summary>
    public static ReviewDeckUpdateState Start(ReviewDeckPrevious previous, ReviewDeckDraft draft)
    {
        var map = RemapHunks(previous.Hunks, draft.Hunks);
        var evidence = ReviewDeckEvidence.Compatibility(previous.Story, draft.Inputs.FindingEvidence);
        var state = new ReviewDeckUpdateState();
        for (var i = 0; i < previous.Story.Slides.Count; i++)
        {
            var key = previous.Keys[i];
            foreach (var block in previous.Story.Slides[i].Columns.SelectMany(c => c))
            {
                switch (block)
                {
                    case DeckSummaryBlock s:
                        // The old risk combined code and model evidence at another head. Only a
                        // fresh answer can raise the risk above what today's code establishes.
                        var summary = new AnswerSummary(s.Headline.Text, s.Why.Text, s.Why.Label, s.Points.Select(p => new AnswerText(p.Text, p.Label)).ToList(),
                            Risk: null);
                        if (key == ReviewDeckOutline.Story)
                            state.StorySummary = summary;
                        else
                            state.Summary = summary;
                        break;
                    case DeckFlowBlock f:
                        // The first model flow belongs to Story, wherever the layer displays it.
                        state.Flows.Insert(key == "story" ? 0 : state.Flows.Count, (key, key, new AnswerFlow(f.Title,
                            f.Nodes.Select(n => new AnswerNode(n.Id, n.Label, n.State, n.Symbol, n.Hunks.Select(h => map.GetValueOrDefault(h)).OfType<string>().ToList(),
                                n.Ref?.Path, n.Ref?.Line)).ToList(),
                            f.Edges.Select(e => new AnswerEdge(e.From, e.To, e.State)).ToList(), key)));
                        break;
                    case DeckQuestionBlock q when q.Source == "model":
                        state.Questions.Add(new AnswerQuestion(q.Level, q.Body.Text, q.Ask, q.Body.Label, q.Refs.Select(r => new AnswerRef(r.Path, r.Line)).ToList()));
                        break;
                    case DeckQuestionBlock q:
                        if (draft.Seeds.FirstOrDefault(s => s.Matches(q, evidence)) is { } seed)
                            state.Asks[seed.Id] = q.Ask;
                        break;
                    case DeckPlanBlock p:
                        var steps = p.Steps.Select(s => new AnswerText(s.Text, s.Label)).ToList();
                        if (key == "config")
                            state.Config = steps;
                        else if (key == "rollback")
                            state.Rollback = steps;
                        else if (key == "watch")
                            state.Watch = steps;
                        else
                            state.Rollout = steps;
                        break;
                    case DeckCardBlock c when c.Title == ContractsTitle:
                        state.Contracts = c.Body.Text.Split('\n').Where(l => l.Trim().Length > 0).Select(l => new AnswerContract(l, null)).ToList();
                        break;
                }
            }
        }

        return state;
    }

    /// <summary>
    /// Compares the assembled deck with the previous one slide by slide: a slide that is byte-for-byte the previous one is carried over
    /// (its previous JSON kept) as unchanged; any other is updated (with the model's note, or "recomputed by code" when the model gave
    /// none), added, or (a previous slide with no successor) removed.
    /// </summary>
    public static (DeckStory Story, IReadOnlyList<ReviewDeckSlideChange> Changes, IReadOnlyDictionary<int, int> Carried) Compare(
        ReviewDeckPrevious previous, DeckStory story, ReviewDeckUpdateState state)
    {
        var keys = Keys(story);
        var oldIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < previous.Keys.Count; i++)
            oldIndex.TryAdd(previous.Keys[i], i);
        var slides = story.Slides.ToList();
        var changes = new List<ReviewDeckSlideChange>();
        var carried = new Dictionary<int, int>();
        var used = new HashSet<int>();
        for (var i = 0; i < slides.Count; i++)
        {
            var key = keys[i];
            string? origin = key;
            var stateKey = key;
            // Match the output block to its origin in model order, independently of the slide key.
            if (slides[i].Kicker == "Call path"
                || (slides[i].Kicker == ReviewDeckOutline.StoryKicker && slides[i].Columns.Any(c => c.Any(b => b is DeckFlowBlock))))
            {
                var entry = state.Flows.ElementAtOrDefault(FlowIndex(story, i));
                (origin, stateKey) = (entry.Origin, entry.Key ?? key);
            }

            var note = state.Notes.TryGetValue(stateKey, out var n) ? n : ((string Status, string Note)?)null;
            if (origin is null || !oldIndex.TryGetValue(origin, out var old) || !used.Add(old))
            {
                changes.Add(new(i, key, slides[i].Kicker, slides[i].Title, ReviewDeckSlideChange.Added, note?.Note is { Length: > 0 } why ? why : "new slide"));
                continue;
            }

            var before = previous.Story.Slides[old];
            // A regenerated slide's diff coverage describes its source, independent of its content.
            if (Json(before) == Json(slides[i]))
            {
                slides[i] = before;
                carried[i] = old;
                changes.Add(new(i, key, before.Kicker, before.Title, ReviewDeckSlideChange.Unchanged,
                    $"carried from {Short(previous.Deck.HeadSha)} (no model output)", previous.Deck.HeadSha));
            }
            else if (note is { Status: ReviewDeckSlideChange.Updated or ReviewDeckSlideChange.Added } said)
            {
                changes.Add(new(i, key, slides[i].Kicker, slides[i].Title, ReviewDeckSlideChange.Updated, said.Note.Length > 0 ? said.Note : "updated by the model"));
            }
            else
            {
                changes.Add(new(i, key, slides[i].Kicker, slides[i].Title, ReviewDeckSlideChange.Updated,
                    "recomputed by code from the new diff (no model output)"));
            }
        }

        for (var old = 0; old < previous.Story.Slides.Count; old++)
        {
            if (used.Contains(old))
                continue;
            var key = previous.Keys[old];
            var why = state.Notes.TryGetValue(key, out var n) && n.Note.Length > 0 ? n.Note : "no longer in the deck";
            changes.Add(new(-1, key, previous.Story.Slides[old].Kicker, previous.Story.Slides[old].Title, ReviewDeckSlideChange.Removed, why));
        }

        return (story with { Slides = slides }, changes, carried);
    }

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;

    internal sealed record UpdateChange(string? Id, string? Change);

    internal sealed record UpdateAnswer(IReadOnlyList<UpdateChange>? Changes, AnswerSummary? Summary, IReadOnlyList<AnswerFlow>? Flows,
        IReadOnlyList<AnswerAsk>? Asks, IReadOnlyList<AnswerQuestion>? Questions, IReadOnlyList<AnswerText>? Rollout, IReadOnlyList<AnswerContract>? Contracts,
        IReadOnlyList<AnswerText>? Config = null, IReadOnlyList<AnswerText>? Rollback = null, IReadOnlyList<AnswerText>? Watch = null);
}

/// <summary>
/// GitHub #218 follow-up: the model half of an updated deck while the update's answers apply to it: it starts as the previous deck
/// (<see cref="ReviewDeckIncremental.Start"/>) and each call's answer changes only the slides in that call's scope.
/// </summary>
public sealed class ReviewDeckUpdateState
{
    internal AnswerSummary? Summary { get; set; }
    internal AnswerSummary? StorySummary { get; set; }

    /// <summary>The flows in order: the previous slide id each came from (null for an added one), its id now, and the flow.</summary>
    internal List<(string? Origin, string Key, AnswerFlow Flow)> Flows { get; } = [];

    internal Dictionary<string, string> Asks { get; } = new(StringComparer.Ordinal);
    internal List<AnswerQuestion> Questions { get; set; } = [];
    internal List<AnswerText> Rollout { get; set; } = [];
    internal List<AnswerContract> Contracts { get; set; } = [];

    /// <summary>GitHub #219: a release deck's configuration notes, rollback plan and what to watch.</summary>
    internal List<AnswerText> Config { get; set; } = [];
    internal List<AnswerText> Rollback { get; set; } = [];
    internal List<AnswerText> Watch { get; set; } = [];

    /// <summary>Per slide id, what the model said: a status and its note.</summary>
    public Dictionary<string, (string Status, string Note)> Notes { get; } = new(StringComparer.Ordinal);

    public List<string> Problems { get; } = [];

    /// <summary>Applies one answer: only slides in <paramref name="scope"/> (null: any) change; flows are added only when <paramref name="mayAdd"/>.</summary>
    public void Apply(string text, IReadOnlySet<string>? scope, bool mayAdd)
    {
        if (!ReviewDeckIncremental.TryParseUpdate(text, out var answer, out var reason))
            throw new FormatException(reason);
        bool InScope(string key) => scope is null || scope.Contains(key);
        var whole = answer.Changes is null;
        var said = new Dictionary<string, (string Status, string Note)>(StringComparer.Ordinal);
        foreach (var change in answer.Changes ?? [])
            said.TryAdd(change.Id!.Trim(), ReviewDeckIncremental.Note(change.Change!));
        foreach (var (id, note) in said)
            if (InScope(id) && (note.Status != ReviewDeckSlideChange.Unchanged || !Notes.ContainsKey(id)))
                Notes[id] = note;

        void Mark(string key, string status, string fallback)
        {
            if (Notes.TryGetValue(key, out var n) && n.Status is ReviewDeckSlideChange.Updated or ReviewDeckSlideChange.Added && n.Note.Length > 0)
                return;
            Notes[key] = (status, said.TryGetValue(key, out var s) && s.Note.Length > 0 ? s.Note : fallback);
        }

        if (answer.Summary is not null && InScope("change"))
        {
            Summary = answer.Summary;
            StorySummary = null;
            Mark("change", ReviewDeckSlideChange.Updated, whole ? "rewritten in full" : "");
        }

        // GitHub #219: a summary card is made from the summary alone; a release deck has config, rollback and watch slides.
        if (answer.Summary is not null && InScope("card"))
        {
            Summary = answer.Summary;
            Mark("card", ReviewDeckSlideChange.Updated, whole ? "rewritten in full" : "");
        }

        foreach (var (key, list, set) in new (string, IReadOnlyList<AnswerText>?, Action<List<AnswerText>>)[]
                 {
                     ("config", answer.Config, l => Config = l), ("rollback", answer.Rollback, l => Rollback = l), ("watch", answer.Watch, l => Watch = l),
                 })
        {
            if (list is null || !InScope(key))
                continue;
            set(list.ToList());
            Mark(key, ReviewDeckSlideChange.Updated, whole ? "rewritten in full" : "");
        }

        // Only standalone paths are numbered in the update prompt.
        string NextFlowKey() => $"flow{(Flows.FirstOrDefault().Key == "story" ? Flows.Count : Flows.Count + 1)}";

        if (whole && answer.Flows is not null && scope is null)
        {
            // A whole deck's answer: its flows replace the previous ones, position by position.
            var before = Flows.ToList();
            Flows.Clear();
            foreach (var (flow, i) in answer.Flows.Select((f, i) => (f, i)))
            {
                var key = i < before.Count ? before[i].Key : NextFlowKey();
                Flows.Add((i < before.Count ? before[i].Origin : null, key, flow));
                Mark(key, i < before.Count ? ReviewDeckSlideChange.Updated : ReviewDeckSlideChange.Added, "rewritten in full");
            }
        }
        else
        {
            foreach (var flow in answer.Flows ?? [])
            {
                var at = Flows.FindIndex(f => f.Key == flow.Id);
                if (at >= 0)
                {
                    if (!InScope(flow.Id!))
                        continue;
                    Flows[at] = (Flows[at].Origin, Flows[at].Key, flow);
                    Mark(Flows[at].Key, ReviewDeckSlideChange.Updated, "");
                }
                else if (mayAdd)
                {
                    if (Flows.Any(f => string.Equals(f.Flow.Title, flow.Title, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    var key = flow.Id is { Length: > 0 } id && Flows.All(f => f.Key != id) ? id : NextFlowKey();
                    if (Flows.Count >= 2)
                    {
                        Problems.Add($"flow {key} ({flow.Title}) was not added: a deck has at most two flows.");
                        continue;
                    }

                    Flows.Add((null, key, flow));
                    Mark(key, ReviewDeckSlideChange.Added, "");
                }
            }
        }

        foreach (var (id, note) in said.Where(s => s.Value.Status == ReviewDeckSlideChange.Removed && InScope(s.Key)))
        {
            if (Flows.RemoveAll(f => f.Key == id) > 0)
                continue;
            if (id == "questions")
                Questions = [];
            else
                Problems.Add($"slide {id} cannot be removed ({note.Note}); it is kept.");
        }

        if ((answer.Questions is not null || answer.Asks is not null) && InScope("questions"))
        {
            if (answer.Questions is not null)
                Questions = answer.Questions.ToList();
            foreach (var ask in answer.Asks ?? [])
                if (ask.Id is { Length: > 0 } askId && !string.IsNullOrWhiteSpace(ask.Ask))
                    Asks[askId] = ask.Ask;
            Mark("questions", ReviewDeckSlideChange.Updated, whole ? "rewritten in full" : "");
        }

        if ((answer.Rollout is not null || answer.Contracts is not null) && InScope("rollout"))
        {
            if (answer.Rollout is not null)
                Rollout = answer.Rollout.ToList();
            if (answer.Contracts is not null)
                Contracts = answer.Contracts.ToList();
            Mark("rollout", ReviewDeckSlideChange.Updated, whole ? "rewritten in full" : "");
        }
    }

    /// <summary>The model half to assemble: the previous deck with every applied change.</summary>
    internal DeckAnswer Answer() => new(Summary ?? StorySummary ?? new AnswerSummary("Changes", "", "inferred", [], new AnswerRisk("low", "")),
        Flows.Take(2).Select(f => f.Flow).ToList(), Asks.Select(a => new AnswerAsk(a.Key, a.Value)).ToList(), Questions, Rollout, Contracts, Config,
        Rollback, Watch) { StorySummary = Summary is null ? null : StorySummary };
}
