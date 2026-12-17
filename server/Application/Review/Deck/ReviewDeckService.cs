using System.Collections.Concurrent;
using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #217: a deck as the Deck tab and the standalone page list it. <see cref="StandalonePath"/> is the stable web page of this deck
/// (add <c>#/3</c> for slide 3); <see cref="DownloadPath"/> is the single-file HTML; <see cref="CurrentRun"/> is false for a deck of
/// another run of the same PR. GitHub #218: the call's tokens and cost, the regenerations' cost and the total; <see cref="Stale"/> when the
/// deck describes another head SHA, an older prompt version or the current review inputs are pending (it stays readable).
/// </summary>
public sealed record ReviewDeckSummaryDto(Guid Id, Guid RunId, string Repo, int? PrNumber, string HeadSha, int Iteration, string Kind, string Title,
    string? FocusFile, string Source, string? CreatedBy, int Slides, string? Model, decimal CostUsd, DateTime CreatedAt, bool CurrentRun,
    string StandalonePath, string DownloadPath, string PromptVersion = "", long InputTokens = 0, long OutputTokens = 0,
    decimal RegenerationCostUsd = 0, decimal TotalCostUsd = 0, bool Stale = false, string? StaleReason = null, Guid? PreviousDeckId = null,
    string? PreviousHeadSha = null, string? UpdateMode = null, string? KindLabel = null, IReadOnlyList<ReviewDeckMemberDto>? Members = null);

/// <summary>
/// GitHub #219: one pull request of a deck over several: the head SHA the deck pinned, its head now (the newest review run's latest
/// iteration; null when Antiphon has no run of it) and whether it moved (a push since the deck was written).
/// </summary>
public sealed record ReviewDeckMemberDto(string Repo, int PrNumber, string Title, Guid? RunId, string HeadSha, string? CurrentHeadSha, bool Moved,
    string? Url = null);

/// <summary>
/// GitHub #219: one deck kind on the run page: its outline, its generation setting for this viewer, whether a deck of it is ready (at
/// the run's head and the kind's prompt version), stale or none, the ready deck, and the URL that opens it lazily (per-PR kinds).
/// </summary>
public sealed record ReviewDeckKindStateDto(string Kind, string Label, string Scope, IReadOnlyList<string> Outline, string Description, string State,
    Guid? CurrentDeckId, ReviewDeckGenerationSetting Generation, string PromptVersion, string? OpenPath);

/// <summary>
/// GitHub #219: <c>POST /api/review-runs/{id}/decks/multi</c>: a deck over several pull requests. <see cref="Kind"/> is <c>linked</c> (the
/// run's PR plus <see cref="Prs"/>: <c>owner/name#12</c>, a PR URL or <c>#12</c>; with <see cref="Discover"/>, also every PR the run's PR
/// body cross-links and every review run whose title or branch has the same ticket key) or <c>release-range</c> (every PR merged between
/// <see cref="FromRef"/> and <see cref="ToRef"/> in the run's repo). <see cref="Rebuild"/> ignores the previous deck of the same PRs.
/// </summary>
public sealed record ReviewDeckMultiRequest(string? Kind, IReadOnlyList<string>? Prs = null, bool? Discover = null, string? FromRef = null,
    string? ToRef = null, bool Rebuild = false);

/// <summary>
/// GitHub #217: a run's decks and every readable deck of its PR. <see cref="DeckNode"/> is the run's workflow deck node, or null when its
/// graph has none (the default). GitHub #218: <see cref="Generation"/> is the deck setting in force for this viewer and who set it;
/// <see cref="State"/> is <c>ready</c> (a deck exists at the run's head and prompt version), <c>stale</c> (only older ones exist),
/// <c>none</c> (never generated) or <c>disabled</c> (<c>never</c>); <see cref="CurrentDeckId"/> is the ready deck;
/// <see cref="EstimatedCostUsd"/> is what a generation is likely to cost (the repo's recent decks), or null with no history.
/// </summary>
public sealed record ReviewDeckListDto(Guid RunId, IReadOnlyList<ReviewDeckSummaryDto> Decks, string? DeckNode,
    ReviewDeckGenerationSetting? Generation = null, string? HeadSha = null, string? PromptVersion = null, string State = "none",
    Guid? CurrentDeckId = null, decimal? EstimatedCostUsd = null, bool Incremental = true, int BudgetChars = 0,
    IReadOnlyList<ReviewDeckKindStateDto>? Kinds = null, bool PerSlide = true, bool PrefetchNext = false);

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
public sealed record ReviewDeckGenerateRequest(string? Focus, bool Rebuild = false, string? Kind = null);

/// <summary>
/// GitHub #218: what opening the deck gave: the deck at the run's head and prompt version, whether it came from the cache (no model call)
/// and how many model calls opening it made (0 from the cache, else the one generation call and any fallbacks of its chain).
/// </summary>
public sealed record ReviewDeckOpenDto(ReviewDeckSummaryDto Deck, bool Cached, int ModelCalls)
{
    /// <summary>GitHub #218 (reopened): the 1-based slides of an outline-first deck not written yet (each is written when opened).</summary>
    public IReadOnlyList<int> PendingSlides { get; init; } = [];
}

/// <summary>
/// GitHub #218 (reopened): what opening one slide gave: the deck after it, whether the slide was already written (no call) and how many
/// model calls writing it made.
/// </summary>
public sealed record ReviewDeckSlideOpenedDto(ReviewDeckDto Deck, int Slide, bool Cached, int ModelCalls);

/// <summary>GitHub #218: a regenerated slide: the deck after it and the new version with its model, tokens and cost.</summary>
public sealed record ReviewDeckSlideRegeneratedDto(ReviewDeckDto Deck, ReviewDeckSlideVersion Version);

/// <summary>
/// GitHub #217: the deck routes behind the run's read scope. A viewer who cannot read the run gets 403 (the run exists, but not for
/// them) and an unknown run is 404; any user who can read the run can list, open, download and generate its decks. GitHub #218: the
/// deck is lazy by default: <see cref="OpenAsync"/> serves the deck cached under repo, PR, head SHA, kind and prompt version, or makes the
/// one generation call the first time; <c>deck.generation: never</c> (a layer, or the viewer's own preference) refuses generation and the
/// download.
/// </summary>
public sealed partial class ReviewDeckService(IReviewStore store, IReviewDeckStore decks, ReviewReadScope reads, ReviewViewer viewer,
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
        var headers = new List<ReviewDeckHeader>();
        foreach (var header in await decks.ListAsync(runId, run.Subject.Repo, run.Subject.PrNumber, ct))
        {
            if (!visible.TryGetValue(header.RunId, out var ok))
                visible[header.RunId] = ok = await store.RunVisibleAsync(scope, header.RunId, ct);
            if (ok)
                headers.Add(header);
        }

        var workflow = await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
        var members = await MembersAsync(run, headers, ct);
        var versions = await PromptVersionsAsync(run, workflow, ct);
        var latest = run.Iterations.MaxBy(i => i.Iteration);
        var walk = latest is null ? null : new ReviewWalk(services, walkStore, work, run, latest, workflow, time);
        if (walk is not null && ReviewDeckReadiness.MissingInputs(walk).Count > 0)
            walk = null;
        var rows = new List<ReviewDeckSummaryDto>();
        var readyKinds = new HashSet<string>();
        ReviewDeckEvidence? evidence = null;
        foreach (var h in headers)
        {
            var group = members.GetValueOrDefault(h.Id);
            var row = Summary(h, runId, head, group?.Members, versions.GetValueOrDefault(h.Kind));
            if (!row.Stale && ReviewDeckKinds.IsMulti(row.Kind))
            {
                if (await ReviewDeckReadiness.CompatibleAsync(decks, h, group?.Key, ct) is null)
                    row = row with { Stale = true, StaleReason = ReviewDeckPresentation.Warning };
            }
            else if (!row.Stale && ReviewDeckKinds.IsFinding(row.Kind))
            {
                if (walk is not null && h.RunId == runId)
                    evidence ??= await ReviewDeckSteps.EvidenceAsync(walk, ct);
                if (h.RunId != runId || await ReviewDeckReadiness.CompatibleAsync(decks, h, evidence?.Key, ct) is null)
                    row = row with { Stale = true, StaleReason = ReviewDeckPresentation.Warning };
            }
            else if (!row.Stale && ReviewDeckKinds.IsPerPr(row.Kind))
            {
                if (walk is null)
                    row = row with { Stale = true, StaleReason = "Waiting for the current review results. Refresh the run and retry." };
                // Newest first. Once a current deck is found, older versions are history.
                else if (readyKinds.Contains(row.Kind))
                    row = row with { Stale = true, StaleReason = "A newer deck is current." };
                else
                {
                    evidence ??= await ReviewDeckSteps.EvidenceAsync(walk, ct);
                    if (await ReusableAsync(walk, h, evidence, ct) is not null)
                        readyKinds.Add(row.Kind);
                    else
                        row = row with { Stale = true, StaleReason = ReviewDeckPresentation.Warning };
                }
            }
            rows.Add(row);
        }

        var node = workflow.Nodes.FirstOrDefault(n => n.Run == ReviewDeckSteps.Step)?.Id;
        var current = rows.FirstOrDefault(r => !r.Stale && r.Kind == ReviewDeckSteps.ReviewerKind);
        var state = setting.Disabled ? "disabled" : current is not null ? "ready" : rows.Any(r => r.Kind == ReviewDeckSteps.ReviewerKind) ? "stale" : "none";
        var incremental = ReviewDeckIncrementalSettings.Of(RunPolicy(run).ForRepo(run.Subject.Repo).Policy);

        // GitHub #219: every deck kind with its own outline, setting and state; the reviewer row repeats the list's own state.
        var kinds = new List<ReviewDeckKindStateDto>();
        foreach (var kind in ReviewDeckKinds.All)
        {
            var kindSetting = kind.Id == ReviewDeckKinds.Reviewer ? setting : await SettingAsync(run, ct, kind.Id);
            var ofKind = rows.Where(r => r.Kind == kind.Id).ToList();
            var ready = ofKind.FirstOrDefault(r => !r.Stale);
            kinds.Add(new ReviewDeckKindStateDto(kind.Id, kind.Label, kind.Scope, kind.Outline, kind.Description,
                kindSetting.Disabled ? "disabled" : ready is not null ? "ready" : ofKind.Count > 0 ? "stale" : "none", ready?.Id, kindSetting,
                versions.GetValueOrDefault(kind.Id) ?? ReviewDeckKinds.PromptVersionOf(kind.Id),
                kind.Scope == ReviewDeckKinds.PrScope ? $"/reviews/{runId:D}/decks/current?kind={kind.Id}" : null));
        }

        var deckPolicy = RunPolicy(run).ForRepo(run.Subject.Repo).Policy;
        return new ReviewDeckListDto(runId, rows, node, setting, head,
            versions.GetValueOrDefault(ReviewDeckKinds.Reviewer) ?? ReviewDeckBuilder.PromptVersion, state, current?.Id,
            await decks.RecentCostAsync(run.Subject.Repo, ct), incremental.Enabled, incremental.BudgetChars, kinds,
            deckPolicy.Deck?.PerSlide != false, deckPolicy.Deck?.PrefetchNext == true);
    }

    public async Task<ReviewDeckDto> GetAsync(Guid runId, Guid deckId, CancellationToken ct)
    {
        var (run, deck) = await DeckAsync(runId, deckId, ct);
        return await DetailAsync(run, deck, ct);
    }

    private sealed record MemberGroup(IReadOnlyList<ReviewDeckMemberDto> Members, string? Key);

    private static ReviewDeckMemberDto MemberDto(ReviewDeckMember pin, ReviewDeckPrRun? selected)
    {
        var current = selected?.HeadSha;
        return new(pin.Repo, pin.PrNumber, pin.Title, pin.RunId, pin.HeadSha, current,
            pin.HeadSha.Length > 0 && current is { Length: > 0 } && !string.Equals(current, pin.HeadSha, StringComparison.OrdinalIgnoreCase),
            selected?.Url);
    }

    // A pin identifies the repository, never the winning run. A name alone is ambiguous if the
    // provider has assigned it to two repositories. Legacy runs have only the spelling to compare.
    private static IReadOnlyList<ReviewDeckPrRun> Candidates(IReadOnlyList<ReviewDeckPrRun> runs, ReviewSubject subject,
        string repo, int number, Guid? pin = null)
    {
        bool SameName(string name) => string.Equals(name, repo, StringComparison.OrdinalIgnoreCase);
        var possible = runs.Where(r => r.Host == subject.Host && r.PrNumber == number).ToList();
        var key = possible.FirstOrDefault(r => r.RunId == pin)?.ProviderRepositoryKey
            ?? (SameName(subject.Repo) ? subject.ProviderRepositoryKey : null);
        if (key is null)
        {
            var keys = possible.Where(r => SameName(r.Repo)).Select(r => r.ProviderRepositoryKey).OfType<string>().Distinct().ToList();
            if (keys.Count > 1)
                return [];
            key = keys.SingleOrDefault();
        }
        return possible.Where(r => key is not null && r.ProviderRepositoryKey is not null
            ? r.ProviderRepositoryKey == key : SameName(r.Repo)).ToList();
    }

    // Only a unique newest readable run can establish current evidence.
    private async Task<ReviewDeckPrRun?> MemberRunAsync(IEnumerable<ReviewDeckPrRun> candidates,
        Dictionary<Guid, bool> visible, CancellationToken ct)
    {
        ReviewDeckPrRun? newest = null;
        foreach (var candidate in candidates.OrderByDescending(r => r.StartedAt))
        {
            if (newest is not null && candidate.StartedAt < newest.StartedAt)
                break;
            if (!visible.TryGetValue(candidate.RunId, out var allowed))
                visible[candidate.RunId] = allowed = await store.RunVisibleAsync(reads.ScopeFor(viewer), candidate.RunId, ct);
            if (!allowed)
                continue;
            if (newest is not null)
                return null;
            newest = candidate;
        }
        return newest;
    }

    // Read only persisted decisions and findings. Multiple decks can share members, so resolve a run's
    // eligibility once per listing, never across requests or subsequent publications at the same head.
    private async Task<Dictionary<Guid, MemberGroup>> MembersAsync(ReviewRun run, IReadOnlyList<ReviewDeckHeader> headers, CancellationToken ct)
    {
        var multi = headers.Where(h => ReviewDeckKinds.IsMulti(h.Kind)).ToDictionary(h => h.Id);
        if (multi.Count == 0)
            return [];
        var rows = await decks.ListMembersAsync(multi.Keys, ct);
        var runs = await decks.FindPrRunsAsync(rows.Select(m => (m.Repo, m.PrNumber)).Distinct().ToList(), ct);
        var visible = new Dictionary<Guid, bool> { [run.Id] = true };
        var keys = new Dictionary<Guid, string?>();
        var result = new Dictionary<Guid, MemberGroup>();
        foreach (var group in rows.GroupBy(m => m.DeckId))
        {
            var header = multi[group.Key];
            var members = new List<ReviewDeckMemberDto>();
            var available = header.Kind != ReviewDeckKinds.Linked || group.Any(m => m.RunId == header.RunId);
            foreach (var m in group.OrderBy(m => m.Ordinal))
            {
                var candidates = Candidates(runs, run.Subject, m.Repo, m.PrNumber, m.RunId);
                var chosen = await MemberRunAsync(candidates, visible, ct);
                members.Add(MemberDto(m, chosen));
                // A release range can deliberately include a PR with no review (and unknown risk).
                if (chosen is null && m.RunId is null && header.Kind == ReviewDeckKinds.ReleaseRange)
                    continue;
                if (chosen is null || chosen.RunId != m.RunId || string.IsNullOrEmpty(chosen.HeadSha)
                    || !string.Equals(chosen.HeadSha, m.HeadSha, StringComparison.OrdinalIgnoreCase))
                {
                    available = false;
                    continue;
                }
                if (!keys.TryGetValue(chosen.RunId, out var key))
                {
                    var member = chosen.RunId == run.Id ? run
                        : await store.FindRunAsync(reads.ScopeFor(viewer), chosen.RunId, ReviewRunGraph.Walk, tracked: false, ct);
                    keys[chosen.RunId] = key = member is { Iterations.Count: > 0 }
                        && string.Equals(HeadOf(member), chosen.HeadSha, StringComparison.OrdinalIgnoreCase)
                        ? (await ReviewDeckSteps.EvidenceAsync(await WalkForAsync(member, ct), ct)).Key : null;
                }
                available &= key is not null;
            }
            result[group.Key] = new(members, available ? ReviewDeckEvidence.MemberKey(members.Select(m =>
                (m.Repo, m.PrNumber, m.RunId, m.RunId is Guid id ? keys[id] : null))) : null);
        }
        return result;
    }

    /// <summary>The single-file HTML and its download name; refused while deck generation is <c>never</c> for this viewer.</summary>
    public async Task<(string Html, string FileName)> DownloadAsync(Guid runId, Guid deckId, CancellationToken ct)
    {
        var (run, deck) = await DeckAsync(runId, deckId, ct);
        RequireEnabled(await SettingAsync(run, ct, deck.Kind));
        var name = $"{deck.Repo.Replace('/', '-')}{(deck.PrNumber is { } n ? $"-pr{n}" : "")}-{deck.HeadSha[..Math.Min(7, deck.HeadSha.Length)]}-deck.html";
        var (view, _) = await PresentationAsync(run, deck, ct);
        return (ReviewDeckHtml.Render(deck, view, await InlineImagesAsync(run, deck, ct)), name);
    }

    /// <summary>
    /// GitHub #315: one screenshot of a deck, read through the code host with the run's credentials from the PR's own repository (the
    /// block's address is only mapped to a commit and path, never fetched as such). PNG, JPEG, GIF or WebP of at most
    /// <see cref="ReviewDeckImages.MaxBytes"/>; 404 when the deck has no such image or it cannot be read.
    /// </summary>
    public async Task<(byte[] Bytes, string ContentType)> ImageAsync(Guid runId, Guid deckId, string imageId, CancellationToken ct)
    {
        var (run, deck) = await DeckAsync(runId, deckId, ct);
        RequireEnabled(await SettingAsync(run, ct, deck.Kind));
        var story = DeckStory.Read(deck.StoryJson);
        var image = ImagesOf(story).FirstOrDefault(i => i.Id == imageId) ?? throw new NotFoundException("Deck image", imageId);
        var walk = await WalkForAsync(run, ct);
        return await ReviewDeckImages.ReadAsync(image, deck.Repo, story!.Pr.Url, deck.HeadSha,
                   (sha, path, token) => walk.ReadReviewFileBytesAsync(sha, path, ReviewDeckImages.MaxBytes, token), ct)
               ?? throw new NotFoundException("Deck image", imageId);
    }

    private static IEnumerable<DeckImageBlock> ImagesOf(DeckStory? story) =>
        (story?.Slides ?? []).Where(s => s?.Columns is not null).SelectMany(s => s.Columns.Where(c => c is not null).SelectMany(c => c))
        .OfType<DeckImageBlock>();

    /// <summary>GitHub #315: the deck's screenshots as <c>data:</c> URIs for the download, at most <see cref="ReviewDeckImages.MaxDownloadBytes"/> in all.</summary>
    private async Task<Dictionary<string, string>> InlineImagesAsync(ReviewRun run, ReviewDeck deck, CancellationToken ct)
    {
        var inlined = new Dictionary<string, string>(StringComparer.Ordinal);
        var story = DeckStory.Read(deck.StoryJson);
        var images = ImagesOf(story).ToList();
        if (images.Count == 0 || run.Iterations.Count == 0)
            return inlined;
        var walk = await WalkForAsync(run, ct);
        var total = 0;
        foreach (var image in images)
        {
            try
            {
                if (await ReviewDeckImages.ReadAsync(image, deck.Repo, story!.Pr.Url, deck.HeadSha,
                        (sha, path, token) => walk.ReadReviewFileBytesAsync(sha, path, ReviewDeckImages.MaxBytes, token), ct) is not { } read
                    || total + read.Bytes.Length > ReviewDeckImages.MaxDownloadBytes)
                    continue;
                total += read.Bytes.Length;
                inlined[image.Id] = $"data:{read.ContentType};base64,{Convert.ToBase64String(read.Bytes)}";
            }
            catch (CodeHostException)
            {
                // An image the code host cannot serve now shows its caption and address in the download.
            }
        }

        return inlined;
    }

    private async Task<ReviewWalk> WalkForAsync(ReviewRun run, CancellationToken ct)
    {
        var iteration = run.Iterations.MaxBy(i => i.Iteration)
            ?? throw new ConflictException("The run has no iteration to explain yet.", "review_deck_no_iteration");
        var workflow = await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
        return new ReviewWalk(services, walkStore, work, run, iteration, workflow, time);
    }

    /// <summary>
    /// GitHub #218: the first open of a deck (the Deck tab, the standalone link or the download). A deck already stored for the run's head
    /// SHA, kind and prompt version (this run's, or another readable run's of the same PR) is served with no model call; otherwise one
    /// generation call writes every slide. A new head, prompt, publication or set of eligible findings misses the cache.
    /// </summary>
    public async Task<ReviewDeckOpenDto> OpenAsync(Guid runId, CancellationToken ct, string? kind = null)
    {
        var deckKind = PerPrKind(kind);
        var run = await ReadableRunAsync(runId, ReviewRunGraph.Walk, ct);
        RequireEnabled(await SettingAsync(run, ct, deckKind));
        var walk = await ReadyWalkAsync(run, ct);
        var head = walk.WholeRange.HeadSha;
        var promptVersion = await PromptVersionAsync(run, deckKind, walk.Workflow, ct);
        var key = $"{run.Subject.Repo}|{run.Subject.PrNumber?.ToString() ?? run.Id.ToString("N")}|{head}|{deckKind}|{promptVersion}";
        var gate = Generating.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (await CachedAsync(walk, head, deckKind, promptVersion, ct) is { } cached)
                return new ReviewDeckOpenDto(Summary(Header(cached), runId, head, currentPrompt: promptVersion), true, 0)
                {
                    PendingSlides = PendingOf(cached.StoryJson),
                };
            // GitHub #218 (reopened): outline first (deck.perSlide, on by default): one small call, each slide written when it is opened.
            var outline = ReviewDeckSteps.PerSlide(RunPolicy(run).ForRepo(run.Subject.Repo).Policy, deckKind);
            var made = await GenerateForAsync(walk, null, ReviewDeckSteps.LazySource, false, deckKind, outline, ct);
            return new ReviewDeckOpenDto(Summary(Header(made.Deck), runId, head, currentPrompt: made.Deck.PromptVersion), false, made.Usage.Calls.Count)
            {
                PendingSlides = PendingOf(made.Deck.StoryJson),
            };
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>GitHub #219: a per-PR deck kind from a request (reviewer when none is named); 400 for an unknown or multi-PR kind.</summary>
    private static string PerPrKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
            return ReviewDeckKinds.Reviewer;
        return ReviewDeckKinds.Find(kind) switch
        {
            { Scope: ReviewDeckKinds.PrScope } found => found.Id,
            { } multi => throw new BadRequestException($"A {multi.Label} deck spans several pull requests: POST /api/review-runs/{{id}}/decks/multi makes one."),
            _ => throw new BadRequestException($"kind must be one of {string.Join(", ", ReviewDeckKinds.PerPr.Select(k => k.Id))}."),
        };
    }

    /// <summary>
    /// Generates a deck now, from what the run holds, at its latest iteration's pinned head: one model call on the run's deck node chain
    /// (else the default completion chain). Once the iteration's decisions are ready it ignores the cache, whether or not the workflow
    /// has a deck node.
    /// </summary>
    public async Task<ReviewDeckSummaryDto> GenerateAsync(Guid runId, ReviewDeckGenerateRequest? request, CancellationToken ct)
    {
        var kind = PerPrKind(request?.Kind);
        var run = await ReadableRunAsync(runId, ReviewRunGraph.Walk, ct);
        RequireEnabled(await SettingAsync(run, ct, kind));
        var walk = await ReadyWalkAsync(run, ct);
        var focus = request?.Focus is { Length: > 0 and <= 1024 } asked ? asked : null;
        var made = await GenerateForAsync(walk, focus, ReviewDeckSteps.OnDemandSource, request?.Rebuild == true, kind, outline: false, ct);
        return Summary(Header(made.Deck), runId, HeadOf(run), currentPrompt: made.Deck.PromptVersion);
    }

    /// <summary>
    /// GitHub #218: regenerates one slide (1-based <paramref name="slide"/>) with one call that sends the deck as context; the other slides
    /// are unchanged and the slide's earlier versions are kept. 409 for a slide code writes alone (read first, test plan).
    /// </summary>
    public async Task<ReviewDeckSlideRegeneratedDto> RegenerateSlideAsync(Guid runId, Guid deckId, int slide, CancellationToken ct)
    {
        var (walkRun, deck) = await DeckAsync(runId, deckId, ct);
        RequireEnabled(await SettingAsync(walkRun, ct, deck.Kind));
        var (iteration, workflow) = await SlideSourceAsync(walkRun, deck, ct);
        var walk = new ReviewWalk(services, walkStore, work, walkRun, iteration, workflow, time);
        try
        {
            RequireReady(walk);
            var (updated, version) = await ReviewDeckSteps.RegenerateSlideAsync(walk, deck, slide - 1, ChainOf(walk, workflow), viewer.Login, ct);
            var detail = await DetailAsync(walkRun, updated, ct);
            return new ReviewDeckSlideRegeneratedDto(detail, detail.SlideVersions!.Single(v => v.Slide == version.Slide && v.Version == version.Version));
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

    private async Task<ReviewWalk> ReadyWalkAsync(ReviewRun run, CancellationToken ct)
    {
        var iteration = run.Iterations.MaxBy(i => i.Iteration)
            ?? throw new ConflictException("The run has no iteration to explain yet. Refresh the run and retry after intake starts.",
                "review_deck_no_iteration", new Dictionary<string, object?>
                {
                    ["headSha"] = run.Subject.HeadSha, ["stage"] = run.Stage.ToString(),
                });
        var workflow = await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
        var walk = new ReviewWalk(services, walkStore, work, run, iteration, workflow, time);
        RequireReady(walk);
        return walk;
    }

    private async Task<(ReviewIteration, WorkflowDefinition)> SlideSourceAsync(ReviewRun run, ReviewDeck deck, CancellationToken ct)
    {
        if (ReviewDeckKinds.IsMulti(deck.Kind))
            throw new ConflictException("A deck over several pull requests is regenerated whole (Update deck), not slide by slide.",
                "review_deck_slide_code_written");
        // GitHub #317: a finding deck is written whole from its one finding.
        if (ReviewDeckKinds.IsFinding(deck.Kind))
            throw new ConflictException("A finding deck is written whole from its finding, not slide by slide: open it again from the finding.",
                "review_deck_slide_code_written");
        if (run.Iterations.MaxBy(i => i.Iteration) is { } latest && latest.Iteration == deck.Iteration)
            return (latest, await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct));

        // The current graph guards the write. Only the original graph can interpret its inputs.
        await ReadyWalkAsync(run, ct);
        if (run.Iterations.FirstOrDefault(i => i.Iteration == deck.Iteration) is not { } original ||
            await ReviewDeckReadiness.OriginalWorkflowAsync(store, deck, ct) is not { } workflow)
            throw new ConflictException("The deck's original iteration or workflow is unavailable. Open a new deck.",
                "review_deck_no_iteration");
        return (original, workflow);
    }

    private static void RequireReady(ReviewWalk walk)
    {
        var missing = ReviewDeckReadiness.MissingInputs(walk);
        if (missing.Count == 0)
            return;

        var head = walk.WholeRange.HeadSha;
        throw new ConflictException(
            $"The deck for {Short(head)} is waiting for {string.Join(" and ", missing)}. Refresh the run and retry once those results are available.",
            "review_deck_inputs_pending", new Dictionary<string, object?>
            {
                ["headSha"] = head, ["iteration"] = walk.Iteration.Iteration, ["stage"] = walk.Run.Stage.ToString(), ["missingInputs"] = missing,
            });
    }

    private async Task<ReviewDeckGenerated> GenerateForAsync(ReviewWalk walk, string? focus, string source, bool rebuild, string kind, bool outline,
        CancellationToken ct)
    {
        var chain = ChainOf(walk, walk.Workflow);
        try
        {
            var scope = reads.ScopeFor(viewer);
            var inputs = await ReviewDeckSteps.InputsAsync(walk, focus, ct);
            return await ReviewDeckSteps.GenerateAsync(walk, chain, inputs, source, null, viewer.Login, kind,
                id => store.RunVisibleAsync(scope, id, ct), rebuild, outline, ct);
        }
        catch (DecisionChainException ex)
        {
            throw new ServiceUnavailableException($"The deck chain '{chain}' gave no usable answer: {DecisionChainException.SummarizeCalls(ex.Calls)}",
                "review_deck_model_failed");
        }
        catch (FormatException ex)
        {
            throw new ServiceUnavailableException($"The deck chain '{chain}' gave no usable answer: {ex.Message}", "review_deck_model_failed");
        }
    }

    /// <summary>GitHub #218 (reopened): the deck node's chain, else <c>deck.chain</c>, else the default completion chain.</summary>
    private static string ChainOf(ReviewWalk walk, Workflows.WorkflowDefinition workflow) => ReviewDeckSteps.ChainFor(walk, workflow);

    /// <summary>GitHub #218 (reopened): the 1-based pending slides of a deck's story.</summary>
    private static IReadOnlyList<int> PendingOf(string? storyJson)
    {
        if (string.IsNullOrWhiteSpace(storyJson))
            return [];
        try
        {
            return JsonSerializer.Deserialize<DeckStory>(storyJson, ReviewWalk.Json)?.Pending?.Select(i => i + 1).ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    // GitHub #218 (reopened): one write of a slide at a time per deck and slide (two viewers opening it make one call), and one story save
    // at a time per deck (two slides written at once both land).
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> WritingSlide = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> SavingStory = new();

    /// <summary>
    /// GitHub #218 (reopened): opens slide <paramref name="slide"/> (1-based) of a deck. A written slide is served with no call; a pending
    /// slide of an outline-first deck is written now with one call (that slide only), stored in the deck for every later viewer, and its
    /// cost added to the deck's.
    /// </summary>
    public async Task<ReviewDeckSlideOpenedDto> OpenSlideAsync(Guid runId, Guid deckId, int slide, CancellationToken ct)
    {
        var (run, deck) = await DeckAsync(runId, deckId, ct);
        RequireEnabled(await SettingAsync(run, ct, deck.Kind));
        var index = slide - 1;
        if (index < 0 || index >= deck.Slides)
            throw new BadRequestException($"The deck has {deck.Slides} slides.");
        async Task<ReviewDeckSlideOpenedDto> OpenedAsync(ReviewDeck current, bool cached, int calls) =>
            new(await DetailAsync(run, current, ct), slide, cached, calls);

        if (!PendingOf(deck.StoryJson).Contains(slide))
            return await OpenedAsync(deck, true, 0);

        var gate = WritingSlide.GetOrAdd($"{deckId:N}|{slide}", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // Another viewer may have written it while this one waited.
            deck = await decks.FindAsync(deckId, ct) ?? throw new NotFoundException("Review deck", deckId);
            if (!PendingOf(deck.StoryJson).Contains(slide))
                return await OpenedAsync(deck, true, 0);

            var (iteration, workflow) = await SlideSourceAsync(run, deck, ct);
            var walk = new ReviewWalk(services, walkStore, work, run, iteration, workflow, time);
            RequireReady(walk);
            var chain = ChainOf(walk, workflow);
            DeckSlide written;
            CompletionChainResult answered;
            ReviewDeckDraft draft;
            try
            {
                (written, answered, draft) = await ReviewDeckSteps.WriteSlideAsync(walk, deck, index, chain, ct);
            }
            catch (DecisionChainException ex)
            {
                throw new ServiceUnavailableException($"The deck chain '{chain}' gave no usable slide: {DecisionChainException.SummarizeCalls(ex.Calls)}",
                    "review_deck_model_failed");
            }
            catch (FormatException ex)
            {
                throw new ServiceUnavailableException($"The deck chain gave no usable slide: {ex.Message}", "review_deck_model_failed");
            }

            var save = SavingStory.GetOrAdd(deckId, _ => new SemaphoreSlim(1, 1));
            await save.WaitAsync(ct);
            try
            {
                // The story as stored now (another slide may have been written meanwhile), with this slide in place.
                var current = await decks.FindAsync(deckId, ct) ?? throw new NotFoundException("Review deck", deckId);
                var story = JsonSerializer.Deserialize<DeckStory>(current.StoryJson, ReviewWalk.Json)
                    ?? throw new ConflictException("The deck's story cannot be read.", "review_deck_unreadable");
                var json = JsonSerializer.Serialize(ReviewDeckSteps.ReplaceSlide(story, index, written, draft), ReviewWalk.Json);
                var (input, output) = (answered.Calls.Sum(c => c.InputTokens), answered.Calls.Sum(c => c.OutputTokens));
                await decks.UpdateOpenedSlideAsync(deckId, json, answered.CostUsd, input, output, answered.ServedBy.ResolvedModel, ct);
                current.StoryJson = json;
                current.CostUsd += answered.CostUsd;
                current.InputTokens += input;
                current.OutputTokens += output;
                current.Model ??= answered.ServedBy.ResolvedModel;
                return await OpenedAsync(current, false, answered.Calls.Count);
            }
            finally
            {
                save.Release();
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The newest readable deck under the run's cache key for <paramref name="kind"/>, or null.</summary>
    private async Task<ReviewDeck?> CachedAsync(ReviewWalk walk, string head, string kind, string promptVersion, CancellationToken ct)
    {
        var run = walk.Run;
        ReviewDeckEvidence? evidence = null;
        foreach (var header in await decks.FindCachedAsync(run.Id, run.Subject.Repo, run.Subject.PrNumber, head, kind, promptVersion, ct))
        {
            evidence ??= await ReviewDeckSteps.EvidenceAsync(walk, ct);
            if (await ReusableAsync(walk, header, evidence, ct) is { } deck)
                return deck;
        }

        return null;
    }

    private async Task<ReviewDeck?> ReusableAsync(ReviewWalk walk, ReviewDeckHeader header, ReviewDeckEvidence evidence, CancellationToken ct)
    {
        // A successful publication belongs to exactly one run and iteration.
        if (evidence.PublicationId is not null && (header.RunId != walk.Run.Id || header.Iteration != walk.Iteration.Iteration))
            return null;
        // A deck of another readable run opens its slides through that run's own routes.
        if (header.RunId != walk.Run.Id)
        {
            var owner = await store.FindRunAsync(reads.ScopeFor(viewer), header.RunId, ReviewRunGraph.Walk, tracked: false, ct);
            if (owner?.Iterations.MaxBy(i => i.Iteration) is not { } latest)
                return null;
            var workflow = await workflows.LoadPinnedAsync(store, owner.WorkflowRevisionId, ct);
            walk = new ReviewWalk(services, walkStore, work, owner, latest, workflow, time);
            if (ReviewDeckReadiness.MissingInputs(walk).Count > 0 || (await ReviewDeckSteps.EvidenceAsync(walk, ct)).Key != evidence.Key)
                return null;
        }
        return await ReviewDeckReadiness.ReusableAsync(walk, decks, header, evidence, ct);
    }

    /// <summary>GitHub #218: the deck setting for this run, <paramref name="kind"/> and this viewer (their preference may only lower it).</summary>
    private async Task<ReviewDeckGenerationSetting> SettingAsync(ReviewRun run, CancellationToken ct, string kind = ReviewDeckKinds.Reviewer)
    {
        var runPolicy = RunPolicy(run);
        var preference = string.IsNullOrEmpty(viewer.Login) ? null : (await preferences.FindAsync(viewer.Login, ct))?.DeckGeneration;
        return ReviewDeckGeneration.Resolve(runPolicy.ForRepo(run.Subject.Repo).Policy, run.EffectivePolicy, kind, preference);
    }

    /// <summary>
    /// GitHub #219: a deck over several pull requests, asked from this run's page: a <c>linked</c> change (this run's PR plus the named
    /// ones and, with discovery, the PRs its body cross-links and the review runs sharing its ticket key) or a <c>release-range</c> deck
    /// (every PR merged between two refs of this run's repo). Every PR with a readable review run is read from that run at its head now
    /// and pinned there. The deck already stored for the same PRs at the same heads and prompt version is served with no call; a deck of
    /// the same PRs at older heads (a push since) is updated: the previous deck and which PRs moved go to the model, unchanged slides are
    /// carried. Lazy like every kind: nothing is generated until someone asks; <c>never</c> refuses.
    /// </summary>
    public async Task<ReviewDeckOpenDto> MultiAsync(Guid runId, ReviewDeckMultiRequest request, CancellationToken ct)
    {
        var kind = ReviewDeckKinds.Find(request.Kind) is { Scope: ReviewDeckKinds.MultiScope } found
            ? found.Id
            : throw new BadRequestException($"kind must be {ReviewDeckKinds.Linked} or {ReviewDeckKinds.ReleaseRange}.");
        var run = await ReadableRunAsync(runId, ReviewRunGraph.Walk, ct);
        RequireEnabled(await SettingAsync(run, ct, kind));
        var iteration = run.Iterations.MaxBy(i => i.Iteration)
            ?? throw new ConflictException("The run has no iteration to explain yet.", "review_deck_no_iteration");
        var workflow = await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
        var walk = new ReviewWalk(services, walkStore, work, run, iteration, workflow, time);
        var scope = reads.ScopeFor(viewer);
        var repo = run.Subject.Repo;
        var range = kind == ReviewDeckKinds.ReleaseRange;
        string? from = null, to = null;
        var wanted = new List<(string Repo, int Number, bool Named)>();
        var commitTitles = new Dictionary<int, string>();

        void Want(string r, int n, bool named)
        {
            if (!wanted.Any(w => string.Equals(w.Repo, r, StringComparison.OrdinalIgnoreCase) && w.Number == n))
                wanted.Add((r, n, named));
        }

        if (range)
        {
            from = request.FromRef?.Trim();
            to = request.ToRef?.Trim();
            if (from is not { Length: > 0 and <= 64 } || to is not { Length: > 0 and <= 64 })
                throw new BadRequestException("A release deck needs fromRef and toRef (a tag, branch or SHA of at most 64 characters).");
            IReadOnlyList<CodeHostCommit>? commits;
            try
            {
                commits = await walk.Host.ListCommitsAsync(walk.Binding.Target with { PrNumber = null }, from, to, ct);
            }
            catch (CodeHostException ex)
            {
                throw new ConflictException($"The code host cannot list the commits between {from} and {to}: {ex.Message}", "review_deck_range_unreadable");
            }

            if (commits is null)
                throw new ConflictException($"The code host cannot list the commits between {from} and {to}.", "review_deck_range_unreadable");
            foreach (var commit in commits)
                if (ReviewDeckMulti.MergedPullRequests([commit]) is [var merged])
                    commitTitles.TryAdd(merged, commit.Message.Split('\n', 2)[0].Trim());
            foreach (var n in ReviewDeckMulti.MergedPullRequests(commits).Take(ReviewDeckMulti.MaxOf(kind)))
                Want(repo, n, true);
            if (wanted.Count == 0)
                throw new ConflictException($"No pull request was merged between {from} and {to}.", "review_deck_range_empty");
        }
        else
        {
            if (run.Subject.PrNumber is not { } ownNumber)
                throw new ConflictException("A linked change starts from a pull request's review run.", "review_deck_no_pr");
            Want(repo, ownNumber, true);
            foreach (var named in request.Prs ?? [])
            {
                var refs = ReviewDeckMulti.References(named, repo);
                if (refs.Count == 0)
                    throw new BadRequestException($"'{named}' names no pull request (owner/name#12, a pull request URL or #12).");
                foreach (var (r, n) in refs)
                    Want(r, n, true);
            }

            if (request.Discover ?? (request.Prs is null || request.Prs.Count == 0))
            {
                string? body = null;
                try
                {
                    body = await walk.PullRequestDescriptionAsync(ct);
                }
                catch (CodeHostException)
                {
                }

                foreach (var (r, n) in ReviewDeckMulti.References(body, repo))
                    Want(r, n, false);
                var pattern = RunPolicy(run).ForRepo(repo).Policy.Facts?.ChangeTicketPattern;
                foreach (var ticket in ReviewDeckMulti.Tickets(pattern, run.Subject.Title, body, run.Subject.HeadRef).Take(3))
                    foreach (var other in await decks.FindRunsMentioningAsync(ticket, 20, ct))
                        if (other.Host == run.Subject.Host && await store.RunVisibleAsync(scope, other.RunId, ct))
                            Want(other.Repo, other.PrNumber, false);
            }

            if (wanted.Count > ReviewDeckMulti.MaxOf(kind))
                wanted = wanted.Take(ReviewDeckMulti.MaxOf(kind)).ToList();
        }

        // The same current members as listing and historical presentation, even for the requesting PR.
        var runs = await decks.FindPrRunsAsync(wanted.Select(w => (w.Repo, w.Number)).ToList(), ct);
        var members = new List<ReviewDeckMemberSource>();
        var visible = new Dictionary<Guid, bool> { [run.Id] = true };
        var classifier = services.GetRequiredService<ReviewFileClassifier>();
        foreach (var (r, n, named) in wanted)
        {
            var candidates = Candidates(runs, run.Subject, r, n);
            var chosen = await MemberRunAsync(candidates, visible, ct);
            if (!range && r == repo && n == run.Subject.PrNumber && chosen?.RunId != run.Id)
                throw new ConflictException("Open the linked deck from the current review run of this pull request.", "review_deck_stale_owner");
            if (chosen is null)
            {
                if (range)
                    members.Add(new ReviewDeckMemberSource(r, n, commitTitles.GetValueOrDefault(n) ?? $"#{n}", null, "", "", null, null, null));
                else if (named && candidates.Count > 0)
                    throw new ForbiddenException($"You cannot read the review run of {r}#{n}, so it cannot be in your deck.", "review_deck_forbidden");
                else if (named)
                    throw new BadRequestException($"Antiphon has no review run of {r}#{n}; review it first so the deck can read its diff.");
                continue;
            }

            var memberRun = chosen.RunId == run.Id ? run : await store.FindRunAsync(scope, chosen.RunId, ReviewRunGraph.Walk, tracked: false, ct);
            if (memberRun?.Iterations.MaxBy(i => i.Iteration) is not { } memberIteration || string.IsNullOrEmpty(chosen.HeadSha)
                || !string.Equals(HeadOf(memberRun), chosen.HeadSha, StringComparison.OrdinalIgnoreCase))
                throw new ConflictException($"The current review of {r}#{n} has no stable head yet.", "review_deck_no_iteration");
            var memberWorkflow = memberRun.Id == run.Id ? workflow : await workflows.LoadPinnedAsync(store, memberRun.WorkflowRevisionId, ct);
            var memberWalk = memberRun.Id == run.Id ? walk : new ReviewWalk(services, walkStore, work, memberRun, memberIteration, memberWorkflow, time);
            var inputs = await ReviewDeckSteps.InputsAsync(memberWalk, null, ct);
            var head = inputs.HeadSha;
            members.Add(new ReviewDeckMemberSource(memberRun.Subject.Repo, n, inputs.Title, memberRun.Id, head, inputs.BaseSha,
                inputs.Url ?? memberRun.Subject.Url, ReviewDeckBuilder.Prepare(inputs, classifier),
                (path, token) => memberWalk.ReadReviewFileAsync(head, path, token)));
        }

        if (!range && members.Count < 2)
            throw new BadRequestException("A linked change needs at least two pull requests with a review run: name them, or share a ticket key or cross-link them in the PR bodies.");

        // The cache: this run's deck of the kind over the same PRs (and refs) at the same heads and prompt version; else the newest one
        // over the same PRs is the previous deck an update starts from.
        var prompt = await ReviewDeckPrompts.ForWalkAsync(walk, kind, ct);
        var promptVersion = prompt.Version;
        var anchorHead = HeadOf(run) ?? "";
        var pins = members.Select(m => $"{m.Repo.ToLowerInvariant()}#{m.Number}").OrderBy(p => p, StringComparer.Ordinal).ToList();
        var findingEvidence = ReviewDeckEvidence.MemberKey(members.Select(m => (m.Repo, m.Number, m.RunId, m.Draft?.Inputs.FindingEvidence)));
        ReviewDeckHeader? previous = null;
        IReadOnlyList<ReviewDeckMember> previousMembers = [];
        var own = (await decks.ListAsync(run.Id, repo, run.Subject.PrNumber, ct)).Where(h => h.RunId == run.Id && h.Kind == kind).ToList();
        var stored = (await decks.ListMembersAsync(own.Select(h => h.Id).ToList(), ct)).GroupBy(m => m.DeckId).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var header in own)
        {
            var theirs = stored.GetValueOrDefault(header.Id) ?? [];
            if (!theirs.Select(m => $"{m.Repo.ToLowerInvariant()}#{m.PrNumber}").OrderBy(p => p, StringComparer.Ordinal).SequenceEqual(pins)
                || range && (header.BaseSha != from || header.HeadSha != to))
                continue;
            var sameHeads = theirs.All(t => members.Any(m => string.Equals(m.Repo, t.Repo, StringComparison.OrdinalIgnoreCase) && m.Number == t.PrNumber
                && m.RunId == t.RunId && string.Equals(m.HeadSha, t.HeadSha, StringComparison.OrdinalIgnoreCase)));
            if (sameHeads && header.PromptVersion == promptVersion && !request.Rebuild
                && await ReviewDeckReadiness.CompatibleAsync(decks, header, findingEvidence, ct) is not null)
            {
                var pinsNow = theirs.OrderBy(t => t.Ordinal).Select(t => MemberDto(t, runs.FirstOrDefault(r => r.RunId == t.RunId))).ToList();
                var dto = Summary(header, runId, anchorHead, pinsNow, promptVersion);
                return new ReviewDeckOpenDto(dto, true, 0);
            }

            if (previous is null && !request.Rebuild)
                (previous, previousMembers) = (header, theirs);
        }

        var incremental = ReviewDeckIncrementalSettings.Of(RunPolicy(run).ForRepo(repo).Policy).Enabled;
        var previousDeck = previous is not null && incremental ? await ReviewDeckReadiness.CompatibleAsync(decks, previous, findingEvidence, ct) : null;
        var previousStory = previousDeck is null ? null : DeckStory.Read(previousDeck.StoryJson);

        var moved = previousStory is null ? null : previousMembers
            .Select(p => (p, now: members.FirstOrDefault(m => string.Equals(m.Repo, p.Repo, StringComparison.OrdinalIgnoreCase) && m.Number == p.PrNumber)))
            .Where(x => x.now is not null && !string.Equals(x.now.HeadSha, x.p.HeadSha, StringComparison.OrdinalIgnoreCase))
            .Select(x => $"{x.p.Repo}#{x.p.PrNumber}: {Short(x.p.HeadSha)} -> {Short(x.now!.HeadSha)}").ToList();
        var draft = ReviewDeckMulti.Prepare(kind, run.Subject.Host.ToString(), repo, from, to, members,
            previousDeck?.StoryJson, moved, prompt);
        var chain = ChainOf(walk, workflow);
        CompletionChainResult answered;
        try
        {
            answered = await services.GetRequiredService<CompletionChain>().CompleteAsync(chain,
                ReviewDeckSteps.Timed(walk, draft.Request) with { CorrelationId = $"deck-{kind}-{run.Id:N}-{iteration.Iteration}" },
                ReviewDeckMulti.RejectAnswer(kind), 0, ct);
        }
        catch (DecisionChainException ex)
        {
            throw new ServiceUnavailableException($"The deck chain '{chain}' gave no usable answer: {DecisionChainException.SummarizeCalls(ex.Calls)}",
                "review_deck_model_failed");
        }

        ReviewDeckResult result;
        try
        {
            result = await ReviewDeckMulti.AssembleAsync(draft, answered.Text, ct);
        }
        catch (FormatException ex)
        {
            throw new ServiceUnavailableException($"The deck chain gave no usable answer: {ex.Message}", "review_deck_model_failed");
        }

        var story = result.Story with { Prompts = prompt.Stamp, FindingEvidence = findingEvidence };
        prompt.Record(walk);
        ReviewDeckUpdate? update = null;
        if (previousStory is not null)
        {
            (story, var changes) = ReviewDeckMulti.Carry(previousStory, story, previousDeck!.HeadSha);
            story = story with { Prompts = prompt.Stamp };
            var chars = ReviewDeckIncremental.RequestChars(draft.Request);
            update = new ReviewDeckUpdate(ReviewDeckUpdate.Incremental, previousDeck.Id, previousDeck.HeadSha, null,
                moved is { Count: > 0 } ? $"Pull requests that moved: {string.Join("; ", moved)}." : "The prompt or review evidence changed.", [],
                0, chars, ReviewDeckUpdate.SingleCall, [ReviewDeckSteps.Usage("update", answered, chars)], changes);
        }

        var labels = members.Select(m => $"{m.Repo}#{m.Number}").ToList();
        var title = range ? $"Release {from}..{to}: {members.Count} pull requests" : $"Linked change: {string.Join(", ", labels)}";
        var deck = new ReviewDeck
        {
            Id = Guid.NewGuid(), RunId = run.Id, Repo = repo, PrNumber = run.Subject.PrNumber, HeadSha = range ? to! : anchorHead,
            BaseSha = range ? from! : iteration.BaseSha ?? run.Subject.BaseSha, Iteration = iteration.Iteration, Kind = kind, PromptVersion = promptVersion,
            InputTokens = answered.Calls.Sum(c => c.InputTokens), OutputTokens = answered.Calls.Sum(c => c.OutputTokens),
            Title = title.Length > 500 ? title[..497] + "..." : title, Source = ReviewDeckSteps.OnDemandSource, CreatedBy = viewer.Login,
            Slides = story.Slides.Count, StoryJson = JsonSerializer.Serialize(story, ReviewWalk.Json),
            HunksJson = JsonSerializer.Serialize(result.Hunks, ReviewWalk.Json), ProblemsJson = JsonSerializer.Serialize(result.Problems, ReviewWalk.Json),
            Model = answered.ServedBy.ResolvedModel, CostUsd = answered.CostUsd, CreatedAt = time.GetUtcNow().UtcDateTime,
            PreviousDeckId = update is null ? null : previousDeck!.Id, PreviousHeadSha = update is null ? null : previousDeck!.HeadSha,
            UpdateMode = update?.Mode, UpdateJson = update is null ? null : JsonSerializer.Serialize(update, ReviewWalk.Json),
        };
        var rows = members.Select((m, i) => new ReviewDeckMember
        {
            DeckId = deck.Id, Ordinal = i, Repo = m.Repo, PrNumber = m.Number, RunId = m.RunId, HeadSha = m.HeadSha,
            Title = m.Title.Length > 500 ? m.Title[..497] + "..." : m.Title,
        }).ToList();

        // A scope of its own, like the deck steps: the walks share this request's unit of work.
        await using (var saving = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope())
        {
            var target = saving.ServiceProvider.GetRequiredService<IReviewDeckStore>();
            await target.AddAsync(deck, ct);
            await target.AddMembersAsync(rows, ct);
        }

        var memberDtos = rows.Select(m => new ReviewDeckMemberDto(m.Repo, m.PrNumber, m.Title, m.RunId, m.HeadSha, m.HeadSha.Length > 0 ? m.HeadSha : null, false))
            .ToList();
        return new ReviewDeckOpenDto(Summary(Header(deck), runId, anchorHead, memberDtos, promptVersion), false, answered.Calls.Count);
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

    private async Task<(ReviewDeckPresentation View, IReadOnlyList<ReviewDeckMemberDto>? Members)> PresentationAsync(
        ReviewRun run, ReviewDeck deck, CancellationToken ct)
    {
        var group = (await MembersAsync(run, [Header(deck)], ct)).GetValueOrDefault(deck.Id);
        var currentKey = group?.Key;
        if ((ReviewDeckKinds.IsPerPr(deck.Kind) || ReviewDeckKinds.IsFinding(deck.Kind)) && run.Iterations.Count > 0)
        {
            var walk = await WalkForAsync(run, ct);
            if (ReviewDeckReadiness.MissingInputs(walk).Count == 0)
            {
                // History at a different head retains that head's decisions. Still check live finding eligibility.
                var sameHead = string.Equals(deck.HeadSha, HeadOf(run), StringComparison.OrdinalIgnoreCase);
                currentKey = (await ReviewDeckSteps.EvidenceAsync(walk, sameHead ? null : deck.Iteration, ct)).Key;
            }
        }
        return (ReviewDeckPresentation.Read(deck, currentKey), group?.Members);
    }

    private async Task<ReviewDeckDto> DetailAsync(ReviewRun run, ReviewDeck deck, CancellationToken ct)
    {
        var (view, members) = await PresentationAsync(run, deck, ct);
        var summary = Summary(Header(deck), run.Id, HeadOf(run), members, await PromptVersionAsync(run, deck.Kind, ct));
        if (view.Evidence != DeckEvidenceCompatibility.Compatible)
            summary = summary with { Stale = true, StaleReason = summary.StaleReason ?? ReviewDeckPresentation.Warning };
        using var hunks = JsonDocument.Parse(deck.HunksJson);
        return new ReviewDeckDto(summary, view.Story, hunks.RootElement.Clone(),
            JsonSerializer.Deserialize<List<string>>(deck.ProblemsJson) ?? [], ReviewDeckSlideVersion.Read(deck.SlideVersionsJson).Select(view.Version).ToList(),
            ReviewDeckUpdate.Read(deck.UpdateJson));
    }

    private static ReviewDeckHeader Header(ReviewDeck d) => new(d.Id, d.RunId, d.Repo, d.PrNumber, d.HeadSha, d.Iteration, d.Kind, d.Title,
        d.FocusFile, d.Source, d.CreatedBy, d.Slides, d.Model, d.CostUsd, d.CreatedAt, d.PromptVersion, d.InputTokens, d.OutputTokens,
        d.RegenerationCostUsd, d.PreviousDeckId, d.PreviousHeadSha, d.UpdateMode, d.BaseSha, d.Finding);

    /// <summary>
    /// GitHub #220: each kind's prompt version for this run. With no instance folder and no config bundles this is the built-in version,
    /// and a host failure while reading bundles falls back to it so a list stays readable.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, string>> PromptVersionsAsync(ReviewRun run, Workflows.WorkflowDefinition? workflow, CancellationToken ct)
    {
        var deck = RunPolicy(run).ForRepo(run.Subject.Repo).Policy.Deck;
        Dictionary<string, string> Fallback() => ReviewDeckKinds.All.ToDictionary(k => k.Id,
            k => ReviewDeckPrompts.Resolve(k.Id, diffChars: deck?.DiffChars, deck: deck).Version);
        try
        {
            var path = services.GetService<IOptions<ReviewSettings>>()?.Value.Layers.DeckPromptsPath;
            if (string.IsNullOrWhiteSpace(path) && string.IsNullOrWhiteSpace(run.ConfigBundles))
                return Fallback();
            var iteration = run.Iterations.MaxBy(i => i.Iteration);
            if (iteration is null)
                return Fallback();
            workflow ??= await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct);
            var walk = new ReviewWalk(services, walkStore, work, run, iteration, workflow, time);
            if (string.IsNullOrWhiteSpace(path) && (await walk.BundlesAsync(ct)).Count == 0)
                return Fallback();
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kind in ReviewDeckKinds.All)
                map[kind.Id] = (await ReviewDeckPrompts.ForWalkAsync(walk, kind.Id, ct)).Version;
            return map;
        }
        catch (Exception ex) when (ex is CodeHostException or InvalidOperationException)
        {
            return Fallback();
        }
    }

    private Task<string> PromptVersionAsync(ReviewRun run, string kind, CancellationToken ct) =>
        PromptVersionAsync(run, kind, null, ct);

    private async Task<string> PromptVersionAsync(ReviewRun run, string kind, WorkflowDefinition? workflow, CancellationToken ct)
    {
        var versions = await PromptVersionsAsync(run, workflow, ct);
        return versions.TryGetValue(kind, out var version) ? version : ReviewDeckKinds.PromptVersionOf(kind);
    }

    /// <summary>
    /// A deck's listing row. A per-PR deck is stale when it describes another head than the run's, or its kind's prompt changed; GitHub
    /// #219: a deck over several pull requests is stale when any member PR moved since it was pinned (its own run's head does not matter).
    /// </summary>
    private static ReviewDeckSummaryDto Summary(ReviewDeckHeader h, Guid runId, string? head, IReadOnlyList<ReviewDeckMemberDto>? members = null,
        string? currentPrompt = null)
    {
        var expected = currentPrompt ?? ReviewDeckKinds.PromptVersionOf(h.Kind);
        string? reason;
        if (ReviewDeckKinds.IsMulti(h.Kind))
        {
            var moved = (members ?? []).Where(m => m.Moved).ToList();
            reason = moved.Count > 0
                ? string.Join(" ", moved.Select(m => $"{m.Repo}#{m.PrNumber} moved from {Short(m.HeadSha)} to {Short(m.CurrentHeadSha!)}.")) + " Update the deck to pin the new heads."
                : h.PromptVersion != expected ? "Written by an older deck prompt." : null;
        }
        else
        {
            reason = head is not null && !string.Equals(h.HeadSha, head, StringComparison.OrdinalIgnoreCase)
                ? $"Describes {Short(h.HeadSha)}; the pull request's head is now {Short(head)}."
                : h.PromptVersion != expected
                    ? "Written by an older deck prompt."
                    : null;
        }

        return new(h.Id, h.RunId, h.Repo, h.PrNumber, h.HeadSha, h.Iteration, h.Kind, h.Title, h.FocusFile, h.Source, h.CreatedBy, h.Slides, h.Model,
            h.CostUsd, h.CreatedAt, h.RunId == runId, $"/reviews/{h.RunId:D}/decks/{h.Id:D}", $"/api/review-runs/{h.RunId:D}/decks/{h.Id:D}/download",
            h.PromptVersion, h.InputTokens, h.OutputTokens, h.RegenerationCostUsd, h.CostUsd + h.RegenerationCostUsd, reason is not null, reason,
            h.PreviousDeckId, h.PreviousHeadSha, h.UpdateMode, ReviewDeckKinds.LabelOf(h.Kind), members);
    }

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;
}

/// <summary>GitHub #218: a review viewer's own preferences: <see cref="DeckGeneration"/> is <c>never</c>, <c>lazy</c> or null (follow the policy).</summary>
public sealed record ReviewPreferencesDto(string Login, string? DeckGeneration, DateTime? UpdatedAt, string? SummaryLayout = null)
{
    /// <summary>GitHub #329: the viewer's own people display (<c>avatar</c>, <c>letters</c>, <c>full</c>, <c>auto</c>); null follows the instance.</summary>
    public string? PeopleDisplay { get; init; }
}

/// <summary>GitHub #329: <c>PUT /api/review-preferences/people-display</c>; null or blank follows the instance's <c>People:Avatars:Display</c>.</summary>
public sealed record ReviewPeopleDisplayPreferenceUpdate(string? PeopleDisplay);

/// <summary>GitHub #218: the body of <c>PUT /api/review-preferences</c>.</summary>
public sealed record ReviewPreferencesUpdate(string? DeckGeneration);

/// <summary>GitHub #278 follow-up: <c>PUT /api/review-preferences/summary-layout</c>; a null or blank layout clears it.</summary>
public sealed record ReviewSummaryLayoutPreferenceUpdate(string? SummaryLayout);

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
        return Dto(row) ?? new(Login(), null, null);
    }

    /// <summary>GitHub #329: saves how the viewer sees people; an unknown value is refused (400), null or blank follows the instance.</summary>
    public async Task<ReviewPreferencesDto> SetPeopleDisplayAsync(ReviewPeopleDisplayPreferenceUpdate update, CancellationToken ct)
    {
        string? value = null;
        if (!string.IsNullOrWhiteSpace(update.PeopleDisplay))
            value = PeopleAvatarSettings.Displays.FirstOrDefault(d => d == update.PeopleDisplay.Trim())
                ?? throw new BadRequestException($"peopleDisplay must be {string.Join(", ", PeopleAvatarSettings.Displays)} or null.", "invalid_people_display");
        return Dto(await preferences.SetPeopleDisplayAsync(Login(), value, time.GetUtcNow().UtcDateTime, ct))!;
    }

    private static ReviewPreferencesDto? Dto(ReviewUserPreference? row) =>
        row is null ? null : new(row.Login, row.DeckGeneration, row.UpdatedAt, row.SummaryLayout) { PeopleDisplay = row.PeopleDisplay };

    /// <summary>
    /// GitHub #278 follow-up: saves the viewer's own summary layout, refused (400) when it would not parse as a layout; it only changes what
    /// the Antiphon UI previews, never what is posted.
    /// </summary>
    public async Task<ReviewPreferencesDto> SetSummaryLayoutAsync(ReviewSummaryLayoutPreferenceUpdate update, CancellationToken ct)
    {
        var text = string.IsNullOrWhiteSpace(update.SummaryLayout) ? null : update.SummaryLayout.ReplaceLineEndings("\n").Trim();
        if (text is not null)
        {
            if (text.Length > 8192)
                throw new BadRequestException("A summary layout is at most 8192 characters.");
            try
            {
                Execution.ReviewSummaryLayout.Parse(text);
            }
            catch (FormatException ex)
            {
                throw new BadRequestException(ex.Message, "invalid_summary_layout");
            }
        }
        return Dto(await preferences.SetSummaryLayoutAsync(Login(), text, time.GetUtcNow().UtcDateTime, ct))!;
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

        return Dto(await preferences.SetDeckGenerationAsync(Login(), value, time.GetUtcNow().UtcDateTime, ct))!;
    }

    private string Login() => string.IsNullOrWhiteSpace(viewer.Login)
        ? throw new BadRequestException("Preferences need a signed-in review viewer.")
        : viewer.Login.Length > 200 ? viewer.Login[..200] : viewer.Login;
}
