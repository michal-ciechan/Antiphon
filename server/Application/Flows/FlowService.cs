using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Flows;

/// <summary>
/// GitHub #237: named flows (docs/features/017-team-home/design.md D5, D6, D7, D16). Classifies each change (a PR under review, or a
/// card being built) into a flow and pins the flow's revision; applies overrides (a <c>flow:</c> label, <c>/antiphon flow</c>, the
/// card's flow field); computes the strip every surface shows; records architecture reviews (a person's, or the agent's when no
/// <c>require-person</c> rule matches); and counts the team's changes per stage.
/// </summary>
public sealed partial class FlowService(
    FlowCatalog catalog,
    FlowClassifier classifier,
    IFlowStore store,
    IChangeStore changes,
    CodeHostRouter router,
    PlanIterationService plans,
    CompletionChain chains,
    IOptionsMonitor<TeamHomeSettings> settings,
    TimeProvider time,
    ILogger<FlowService> logger,
    IScreensStore screensStore,
    IAfterMergeStore afterMergeStore) : IReviewFlowCommands
{
    public const int MaxPlanContentChars = 100_000;
    public const int SweepDays = 14;
    public const string PrOpen = "open";
    public const string PrClosed = "closed";
    public const string PrMerged = "merged";

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const int MaxPathsKept = 3_000;
    private const int MaxPlanSentChars = 30_000;
    private static readonly TimeSpan AgentRetry = TimeSpan.FromMinutes(15);
    private static readonly ConcurrentDictionary<string, DateTime> AgentFailures = new(StringComparer.Ordinal);

    private DateTime Now => time.GetUtcNow().UtcDateTime;
    private FlowSettings Settings => settings.CurrentValue.Flows;

    // ------------------------------------------------------------------ classification

    /// <summary>Classifies a PR under review (once: a classified PR keeps its row and pinned revision).</summary>
    public async Task<ChangeFlow> ClassifyPrAsync(FlowRunCandidate run, CancellationToken ct)
    {
        if (await store.ForPrAsync(run.Repo, run.PrNumber, ct) is { } existing)
            return existing;
        var (facts, pr) = await PrFactsAsync(run.Host, run.Repo, run.PrNumber, run.Title, run.HeadRef, ct);
        var link = await changes.FindLinkAsync(run.Repo, run.PrNumber, ct);
        facts = await WithPlanAsync(facts, link?.CardId, ct);
        var set = await catalog.LoadAsync(new FlowCatalog.Scope(run.Host, run.Repo, pr?.BaseSha ?? Blank(run.BaseSha), run.RepositoryKey), ct);
        var pick = await PickAsync(set, facts, link?.CardId, null, ct);
        var now = Now;
        var row = new ChangeFlow
        {
            Id = Guid.NewGuid(), Host = run.Host, Repo = run.Repo, PrNumber = run.PrNumber, CardId = link?.CardId,
            Title = Cap(pr?.Title ?? run.Title, 500), Url = pr?.Url ?? run.Url,
            OwnerLogin = link?.OwnerLogin ?? Blank(pr?.AuthorLogin) ?? Blank(run.AuthorLogin),
            PrState = StateOf(pr), CheckedAt = pr is null ? null : now, CreatedAt = now, UpdatedAt = now,
        };
        Pin(row, set, pick, facts);
        await StripAsync(row, false, ct);
        row = await store.SaveAsync(row, ct);
        logger.LogInformation("{Repo}#{Pr} follows flow {Flow} ({Source}: {Reason})", row.Repo, row.PrNumber, row.FlowName, row.Source, row.Reason);
        return row;
    }

    /// <summary>The card's own flow (before it has a PR), classified on first use.</summary>
    public async Task<ChangeFlow> EnsureCardAsync(Guid cardId, CancellationToken ct)
    {
        if (await store.ForCardAsync(cardId, ct) is { } existing)
            return existing;
        var card = await store.CardAsync(cardId, ct) ?? throw new NotFoundException("Card", cardId);
        var facts = await CardFactsAsync(card, ct);
        var set = await catalog.LoadAsync(new FlowCatalog.Scope(ReviewHost.GitHub, card.Repo ?? "", null, null), ct);
        var pick = await PickAsync(set, facts, null, null, ct);
        var now = Now;
        var row = new ChangeFlow
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = card.Repo ?? "", CardId = card.Id, Title = Cap($"{card.Identifier} {card.Title}", 500),
            OwnerLogin = card.OwnerLogin, CreatedAt = now, UpdatedAt = now,
        };
        Pin(row, set, pick, facts);
        await StripAsync(row, false, ct);
        row = await store.SaveAsync(row, ct);
        logger.LogInformation("Card {Card} follows flow {Flow} ({Source}: {Reason})", card.Identifier, row.FlowName, row.Source, row.Reason);
        return row;
    }

    /// <summary>
    /// The pick, in order: a <c>flow:</c> label; a stored override (the PR command, the card field); the card's flow (inherited); the
    /// classifier (agent, then match hints, then the default flow, unsure).
    /// </summary>
    private async Task<FlowPick> PickAsync(FlowSet set, FlowFacts facts, Guid? cardId, (string Flow, string Source, string? By)? stored, CancellationToken ct)
    {
        if (FlowClassifier.LabelOverride(set, facts.Labels, []) is { } labelled)
            return labelled;
        if (stored is { } o && set.Find(o.Flow) is { } overridden)
            return new FlowPick(overridden.Name, o.Source,
                o.Source == FlowSources.Command ? $"/antiphon flow {overridden.Name} (by {o.By ?? "someone"})" : $"the card's flow field (set by {o.By ?? "someone"})", false);
        if (cardId is Guid card && await store.ForCardAsync(card, ct) is { } cardRow && set.Find(cardRow.FlowName) is { } inherited)
            return cardRow.OverrideFlow is not null
                ? new FlowPick(inherited.Name, FlowSources.Card, $"the card's flow field (set by {cardRow.OverrideBy ?? "someone"})", false)
                : new FlowPick(inherited.Name, FlowSources.Inherited, $"inherited from the card ({cardRow.Reason})", cardRow.Unsure);
        return await classifier.ClassifyAsync(set, facts, ct);
    }

    private static (string, string, string?)? StoredOverride(ChangeFlow row) =>
        row.OverrideFlow is { } flow ? (flow, row.PrNumber is null ? FlowSources.Card : FlowSources.Command, row.OverrideBy) : null;

    /// <summary>Pins the picked flow's current revision (its whole definition) and records why.</summary>
    private static void Pin(ChangeFlow row, FlowSet set, FlowPick pick, FlowFacts facts)
    {
        var flow = set.Find(pick.Flow) ?? set.Default;
        row.FlowName = flow.Name;
        row.Layer = flow.Layer;
        row.Location = Cap(flow.Location, 500);
        row.Revision = flow.Revision;
        row.Sha = flow.Sha;
        row.DefinitionJson = JsonSerializer.Serialize(flow, Json);
        row.Source = pick.Source;
        row.Reason = Cap(pick.Reason, 1000);
        row.Unsure = pick.Unsure;
        row.Problems = set.Problems.Count == 0 ? null : string.Join("\n", set.Problems.Take(50).Select(p => p.ToString()));
        row.FactsJson = JsonSerializer.Serialize(facts, Json);
    }

    /// <summary>The flow the change pinned (the built-in flow if the stored JSON cannot be read).</summary>
    public static FlowDefinition Definition(ChangeFlow row)
    {
        try
        {
            return JsonSerializer.Deserialize<FlowDefinition>(row.DefinitionJson, Json) ?? FlowCatalog.BuiltinFlow;
        }
        catch (JsonException)
        {
            return FlowCatalog.BuiltinFlow;
        }
    }

    public static FlowFacts Facts(ChangeFlow row)
    {
        if (string.IsNullOrWhiteSpace(row.FactsJson))
            return FlowFacts.Empty with { Title = row.Title };
        try
        {
            return JsonSerializer.Deserialize<FlowFacts>(row.FactsJson, Json) ?? FlowFacts.Empty with { Title = row.Title };
        }
        catch (JsonException)
        {
            return FlowFacts.Empty with { Title = row.Title };
        }
    }

    private static IReadOnlyList<string> Problems(ChangeFlow row) =>
        string.IsNullOrWhiteSpace(row.Problems) ? [] : row.Problems.Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private async Task<(FlowFacts Facts, CodeHostPullRequest? Pr)> PrFactsAsync(ReviewHost host, string repo, int number, string title, string? headRef,
        CancellationToken ct)
    {
        try
        {
            var binding = router.Resolve(host, repo, number, null, null);
            var pr = await binding.Host.GetPullRequestAsync(binding.Target, ct);
            IReadOnlyList<CodeHostChangedFile> files = [];
            try
            {
                files = await binding.Host.ListChangedFilesAsync(binding.Target, new CodeHostRange(pr.BaseSha, pr.HeadSha), ct);
            }
            catch (CodeHostException ex)
            {
                logger.LogDebug(ex, "The changed files of {Repo}#{Pr} could not be read for its flow", repo, number);
            }

            var facts = new FlowFacts(pr.Title, pr.Description, pr.Labels ?? [], pr.HeadRef, files.Select(f => f.Path).Take(MaxPathsKept).ToList(),
                files.Count == 0 ? null : files.Sum(f => f.Additions + f.Deletions));
            return (facts, pr);
        }
        catch (Exception ex) when (ex is CodeHostException or HttpException or InvalidOperationException)
        {
            logger.LogDebug(ex, "{Repo}#{Pr} could not be read for its flow; classifying from the run", repo, number);
            return (new FlowFacts(title, null, [], Blank(headRef), [], null), null);
        }
    }

    /// <summary>Adds the paths the card's plan names (D6: "a plan touching a path").</summary>
    private async Task<FlowFacts> WithPlanAsync(FlowFacts facts, Guid? cardId, CancellationToken ct)
    {
        if (cardId is not Guid id || await store.CardAsync(id, ct) is not { } card)
            return facts;
        var plan = await PlanTextAsync(card, ct);
        if (plan is null)
            return facts;
        var planned = FlowRules.PlannedPaths(plan.Value.Content);
        return planned.Count == 0 ? facts : facts with { Paths = facts.Paths.Concat(planned).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxPathsKept).ToList() };
    }

    private async Task<FlowFacts> CardFactsAsync(FlowCardFacts card, CancellationToken ct)
    {
        var plan = await PlanTextAsync(card, ct);
        return new FlowFacts($"{card.Title}", card.Description, card.Labels, null, FlowRules.PlannedPaths(plan?.Content ?? card.Description), null);
    }

    private async Task<(string Root, string File, string? Revision, string Content)?> PlanTextAsync(FlowCardFacts card, CancellationToken ct)
    {
        try
        {
            if (await plans.PlanForCardAsync(card.RepoPath, card.Identifier, ct) is not { } plan)
                return null;
            var revision = await plans.CurrentRevisionAsync(plan.Root, plan.File, ct);
            var content = await plans.ContentAsync(plan.Root, plan.File, null, ct);
            return content is null ? null : (plan.Root, plan.File, revision, content);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or HttpException)
        {
            logger.LogDebug(ex, "The plan of card {Card} could not be read", card.Identifier);
            return null;
        }
    }

    // ------------------------------------------------------------------ recheck, strips

    /// <summary>
    /// Re-reads a PR's labels, files and state. A <c>flow:</c> label added since re-pins to the named flow; a removed one that had
    /// picked the flow lets the other sources pick again. Otherwise the pinned revision stays.
    /// </summary>
    public async Task RecheckAsync(ChangeFlow row, CancellationToken ct)
    {
        if (row.PrNumber is not int number)
            return;
        var (facts, pr) = await PrFactsAsync(row.Host, row.Repo, number, row.Title, null, ct);
        row.CheckedAt = Now;
        if (pr is null)
            return;
        facts = await WithPlanAsync(facts, row.CardId, ct);
        row.Title = Cap(pr.Title, 500);
        row.Url = pr.Url ?? row.Url;
        row.PrState = StateOf(pr);
        row.FactsJson = JsonSerializer.Serialize(facts, Json);
        var named = facts.Labels.Where(l => l.StartsWith(FlowClassifier.LabelPrefix, StringComparison.OrdinalIgnoreCase))
            .Select(l => l[FlowClassifier.LabelPrefix.Length..].Trim()).ToList();
        var labelChanged = named.Count > 0 && !named.Contains(row.FlowName, StringComparer.OrdinalIgnoreCase);
        var labelGone = named.Count == 0 && row.Source == FlowSources.Label;
        if (labelChanged || labelGone)
        {
            var set = await catalog.LoadAsync(new FlowCatalog.Scope(row.Host, row.Repo, pr.BaseSha, pr.Repository?.Key), ct);
            var pick = await PickAsync(set, facts, row.CardId, StoredOverride(row), ct);
            if (pick.Flow != row.FlowName || labelGone)
                Pin(row, set, pick, facts);
        }
        else if (named.Count > 0 && row.Source != FlowSources.Label)
        {
            row.Source = FlowSources.Label;
            row.Reason = $"label {FlowClassifier.LabelPrefix}{row.FlowName} overrides the classifier";
            row.Unsure = false;
        }
    }

    /// <summary>Computes the change's strip from its pinned flow and its state now, and stores its position.</summary>
    public async Task<FlowStripDto> StripAsync(ChangeFlow row, bool save, CancellationToken ct)
    {
        var flow = Definition(row);
        var state = await StateAsync(row, ct);
        var strip = FlowStripBuilder.Build(flow, row.Source, row.Reason, row.Unsure, Facts(row), state, Problems(row));
        var json = JsonSerializer.Serialize(strip, Json);
        var current = strip.Stages.FirstOrDefault(s => s.Id == strip.Current);
        // GitHub #239: a merged change stays in flight while an environment stage is deploying, waiting on a promotion or failed.
        var active = !(state.Merged || state.Closed)
            || (state.Merged && !state.Closed && current is not null && flow.Stage(current.Id) is { } stage && EnvironmentSpecs.IsEnvironment(stage));
        if (row.PrNumber is null && row.CardId is Guid cardId)
            active &= state.CardStatus is not (CardStatus.Done or CardStatus.Canceled) && !await CardHasPrFlowAsync(cardId, ct)
                && (await store.CardAsync(cardId, ct))?.ArchivedAt is null;
        var changed = json != row.StripJson || active != row.Active;
        row.StripJson = json;
        row.CurrentStage = strip.Current;
        row.CurrentState = current?.State;
        row.WaitingOnPerson = strip.WaitingOnPerson;
        row.WaitingOn = Cap(current?.WaitingOn, 300);
        row.ArchitecturePending = strip.Stages.Any(s => s.Review == FlowReviewKinds.Architecture && s.State == FlowStageStates.Waiting);
        row.Active = active;
        if (changed)
            row.StripAt = Now;
        if (save)
        {
            row.UpdatedAt = Now;
            await store.SaveAsync(row, ct);
        }

        return strip;
    }

    private async Task<bool> CardHasPrFlowAsync(Guid cardId, CancellationToken ct)
    {
        foreach (var link in await changes.LinksAsync(null, null, cardId, 10, ct))
            if (await store.ForPrAsync(link.Repo, link.PrNumber, ct) is not null)
                return true;
        return false;
    }

    private async Task<FlowChangeState> StateAsync(ChangeFlow row, CancellationToken ct)
    {
        CardStatus? cardStatus = null;
        AgentTaskStatus? build = null;
        if (row.CardId is Guid cardId)
        {
            cardStatus = (await store.CardAsync(cardId, ct))?.Status;
            build = (await store.CardTaskAsync(cardId, ct))?.Status;
        }

        FlowRunState? run = null;
        if (row.PrNumber is int number)
        {
            run = await store.RunStateAsync(row.Repo, number, ct);
            if ((await changes.FindLinkAsync(row.Repo, number, ct))?.AgentTaskId is Guid taskId)
                build = await store.TaskStatusAsync(taskId, ct) ?? build;
        }

        var merged = row.PrState == PrMerged || run?.Status == ReviewRunStatus.Merged;
        var closed = !merged && (row.PrState == PrClosed || run?.Status == ReviewRunStatus.Closed);
        var reviews = await store.ArchitectureAsync(row.Repo, row.PrNumber, row.CardId, ct);
        var screens = row.PrNumber is int pr && row.Repo.Length > 0 ? await screensStore.LatestAsync(row.Repo, pr, ct) : null;
        // GitHub #239: once merged, each environment stage is where the change's reach (and any waiting promotion) puts it.
        var environments = merged && row.PrNumber is int mergedPr && row.Repo.Length > 0
            ? await AfterMerge.AfterMergeFacts.ForChangeAsync(afterMergeStore, row.Repo, mergedPr, Now, ct)
            : null;
        return new FlowChangeState(cardStatus, build, row.PrNumber is not null, merged, closed, run?.Status, run?.Stage, run?.OpenFindings ?? 0,
            run?.GateWaitingOn, reviews.Select(a => new FlowArchitectureFact(a.StageId, a.Reviewer, a.Decision, a.Actor, a.CreatedAt, a.PlanRevision, a.Summary)).ToList(),
            screens is null ? null : new FlowScreensFact(screens.Status, screens.Stories, screens.Changed, screens.Flagged, screens.Reason),
            environments);
    }

    /// <summary>
    /// The change a surface names: a review run, a PR, or a card (a card with a PR shows the PR's flow, so the card and the PR show the
    /// same strip). A card is classified on first view; a PR is classified by the sweep within a minute of its review starting.
    /// </summary>
    public async Task<ChangeFlow?> ResolveAsync(string? repo, int? prNumber, Guid? cardId, Guid? runId, bool classifyCard, CancellationToken ct)
    {
        if (runId is Guid run && await store.RunPrAsync(run, ct) is { } subject)
            (repo, prNumber) = subject;
        if (!string.IsNullOrWhiteSpace(repo) && prNumber is int number)
        {
            if (await store.ForPrAsync(repo.Trim(), number, ct) is { } pr)
                return pr;
            cardId ??= (await changes.FindLinkAsync(repo.Trim(), number, ct))?.CardId;
            if (cardId is null)
                return null;
        }

        if (cardId is not Guid card)
            return null;
        foreach (var link in await changes.LinksAsync(null, null, card, 10, ct))
            if (await store.ForPrAsync(link.Repo, link.PrNumber, ct) is { } linked)
                return linked;
        return classifyCard ? await EnsureCardAsync(card, ct) : await store.ForCardAsync(card, ct);
    }

    public async Task<FlowStripDto?> StripForAsync(string? repo, int? prNumber, Guid? cardId, Guid? runId, CancellationToken ct)
    {
        var row = await ResolveAsync(repo, prNumber, cardId, runId, classifyCard: cardId is not null, ct);
        return row is null ? null : await FreshStripAsync(row, ct);
    }

    /// <summary>The strip as it is now (what every surface shows), saved only when it moved.</summary>
    private async Task<FlowStripDto> FreshStripAsync(ChangeFlow row, CancellationToken ct)
    {
        var (before, wasActive) = (row.StripJson, row.Active);
        var strip = await StripAsync(row, false, ct);
        if (row.StripJson != before || row.Active != wasActive)
        {
            row.UpdatedAt = Now;
            await store.SaveAsync(row, ct);
        }

        return strip;
    }

    // ------------------------------------------------------------------ the change page

    public async Task<ChangeViewDto> ViewAsync(string? repo, int? prNumber, Guid? cardId, Guid? runId, ReviewViewer viewer, CancellationToken ct)
    {
        if (runId is Guid run && await store.RunPrAsync(run, ct) is { } subject)
            (repo, prNumber) = subject;
        var row = await ResolveAsync(repo, prNumber, cardId, null, classifyCard: true, ct);
        if (row is null && string.IsNullOrWhiteSpace(repo) && cardId is null)
            throw new ValidationException("change", "Name a change: repo and pr, card, or run.");
        var strip = row is null ? null : await FreshStripAsync(row, ct);
        var card = (row?.CardId ?? cardId) is Guid c ? await store.CardAsync(c, ct) : null;
        int? pr = row?.PrNumber ?? prNumber;
        var repoName = row?.Repo is { Length: > 0 } r ? r : repo?.Trim() ?? card?.Repo;
        var runState = pr is int n && !string.IsNullOrWhiteSpace(repoName) ? await store.RunStateAsync(repoName, n, ct) : null;
        var link = pr is int m && !string.IsNullOrWhiteSpace(repoName) ? await changes.FindLinkAsync(repoName, m, ct) : null;
        var reviews = row is null ? [] : await store.ArchitectureAsync(row.Repo, row.PrNumber, row.CardId, ct);
        var plan = card is null ? null : await PlanTextAsync(card, ct);
        return new ChangeViewDto(
            row?.Title ?? (card is null ? $"{repoName}#{pr}" : $"{card.Identifier} {card.Title}"),
            repoName, pr, row?.Url ?? link?.Url, card?.Id, card?.Identifier, runState?.RunId, link?.AgentTaskId, row?.OwnerLogin ?? card?.OwnerLogin,
            strip, row is null ? null : await FlowDtoAsync(row, ct), reviews.Select(ToDto).ToList(), row is null ? null : Gate(row, strip, viewer),
            plan?.File);
    }

    private async Task<ChangeFlowDto> FlowDtoAsync(ChangeFlow row, CancellationToken ct)
    {
        IReadOnlyList<string> flows;
        try
        {
            flows = (await catalog.LoadAsync(new FlowCatalog.Scope(row.Host, row.Repo, row.Sha, null), ct)).Flows.Select(f => f.Name).ToList();
        }
        catch (Exception ex) when (ex is CodeHostException or HttpException or InvalidOperationException)
        {
            flows = [row.FlowName];
        }

        return new ChangeFlowDto(row.Id, row.Repo, row.PrNumber, row.CardId, row.FlowName, row.Layer, row.Location, row.Revision, row.Source, row.Reason,
            row.Unsure, flows, Problems(row), row.CreatedAt);
    }

    private static ArchitectureGateDto? Gate(ChangeFlow row, FlowStripDto? strip, ReviewViewer viewer)
    {
        var flow = Definition(row);
        var stage = flow.Stages.FirstOrDefault(s => s.Review == FlowReviewKinds.Architecture
            && strip?.Stages.FirstOrDefault(x => x.Id == s.Id)?.State != FlowStageStates.Skipped);
        if (stage is null)
            return null;
        var (requirePerson, why) = FlowStripBuilder.RequirePerson(stage, Facts(row));
        var state = strip?.Stages.FirstOrDefault(s => s.Id == stage.Id)?.State ?? FlowStageStates.NotReached;
        return new ArchitectureGateDto(stage.Id, requirePerson, why, stage.Approvers?.Teams ?? [], stage.Approvers?.Users ?? [],
            CanApprove(stage, viewer, row.OwnerLogin), state);
    }

    /// <summary>
    /// Whether the viewer may decide the stage: a listed user, or a member of a listed team. A stage that lists nobody takes any
    /// signed-in person except the change's owner.
    /// </summary>
    internal static bool CanApprove(FlowStage stage, ReviewViewer viewer, string? owner)
    {
        if (string.IsNullOrWhiteSpace(viewer.Login))
            return false;
        var approvers = stage.Approvers;
        if (approvers is null || approvers.IsEmpty)
            return !string.Equals(viewer.Login, owner, StringComparison.OrdinalIgnoreCase);
        if (approvers.Users.Contains(viewer.Login, StringComparer.OrdinalIgnoreCase))
            return true;
        return approvers.Teams.Any(team => viewer.Teams.Any(mine => SameTeam(mine, team)));
    }

    internal static bool SameTeam(string a, string b)
    {
        static string Slug(string t) => t.Contains('/') ? t[(t.LastIndexOf('/') + 1)..] : t;
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase)
            || (!(a.Contains('/') && b.Contains('/')) && string.Equals(Slug(a), Slug(b), StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ overrides

    /// <summary>The card's flow field, or a PR's override from the change page. A null flow clears it and lets the classifier pick again.</summary>
    public async Task<ChangeFlowDto> SetFlowAsync(SetChangeFlowRequest request, string by, CancellationToken ct)
    {
        var row = await ResolveAsync(request.Repo, request.PrNumber, request.CardId, null, classifyCard: true, ct)
            ?? throw new NotFoundException("ChangeFlow", request.PrNumber is int n ? $"{request.Repo}#{n}" : request.CardId?.ToString() ?? "(none)");
        if (request.CardId is Guid card && request.PrNumber is null)
        {
            // The card field lives on the card's own row; a PR the card built inherits it (unless a label or the PR command overrides).
            var cardRow = row.PrNumber is null ? row : await EnsureCardAsync(card, ct);
            await OverrideAsync(cardRow, request.Flow, FlowSources.Card, by, ct);
            if (row.PrNumber is not null)
                await OverrideAsync(row, null, FlowSources.Inherited, by, ct, keepOverride: true);
            return await FlowDtoAsync(row, ct);
        }

        await OverrideAsync(row, request.Flow, FlowSources.Command, by, ct);
        return await FlowDtoAsync(row, ct);
    }

    /// <summary>
    /// GitHub #237: <c>/antiphon flow &lt;name&gt;</c> on a PR. Returns the reply: what the PR follows now, or the flows it could follow.
    /// </summary>
    public async Task<string> CommandAsync(ReviewHost host, string repo, int prNumber, string? name, string by, CancellationToken ct)
    {
        var row = await store.ForPrAsync(repo, prNumber, ct);
        var set = await catalog.LoadAsync(new FlowCatalog.Scope(host, repo, row?.Sha, null), ct);
        var list = string.Join(", ", set.Flows.Select(f => $"`{f.Name}`{(f.Name == set.DefaultFlow ? " (default)" : "")}"));
        if (string.IsNullOrWhiteSpace(name))
            return row is null
                ? $"This PR has no flow yet. Flows: {list}. Use `/antiphon flow <name>`."
                : $"This PR follows `{row.FlowName}` (revision {row.Revision}, {row.Source}: {row.Reason}). Flows: {list}.";
        if (set.Find(name.Trim()) is not { } flow)
            return $"There is no flow `{name.Trim()}`. Flows: {list}.";
        if (row is null)
        {
            var (facts, pr) = await PrFactsAsync(host, repo, prNumber, $"{repo}#{prNumber}", null, ct);
            var link = await changes.FindLinkAsync(repo, prNumber, ct);
            var now = Now;
            row = new ChangeFlow
            {
                Id = Guid.NewGuid(), Host = host, Repo = repo, PrNumber = prNumber, CardId = link?.CardId, Title = Cap(pr?.Title ?? $"{repo}#{prNumber}", 500),
                Url = pr?.Url, OwnerLogin = link?.OwnerLogin ?? Blank(pr?.AuthorLogin), PrState = StateOf(pr), CheckedAt = pr is null ? null : now,
                CreatedAt = now, UpdatedAt = now, OverrideFlow = flow.Name, OverrideBy = by,
            };
            Pin(row, set, new FlowPick(flow.Name, FlowSources.Command, $"/antiphon flow {flow.Name} (by {by})", false), facts);
            await StripAsync(row, false, ct);
            await store.SaveAsync(row, ct);
        }
        else
        {
            await OverrideAsync(row, flow.Name, FlowSources.Command, by, ct);
        }

        var labelled = Facts(row).Labels.FirstOrDefault(l => l.StartsWith(FlowClassifier.LabelPrefix, StringComparison.OrdinalIgnoreCase));
        return labelled is not null && row.FlowName != flow.Name
            ? $"Noted, but the label `{labelled}` wins: this PR follows `{row.FlowName}`. Remove the label to use `{flow.Name}`."
            : $"This PR now follows `{row.FlowName}` (revision {row.Revision}).";
    }

    private async Task OverrideAsync(ChangeFlow row, string? flowName, string source, string by, CancellationToken ct, bool keepOverride = false)
    {
        if (!keepOverride)
        {
            row.OverrideFlow = string.IsNullOrWhiteSpace(flowName) ? null : flowName.Trim();
            row.OverrideBy = row.OverrideFlow is null ? null : by;
        }

        var set = await catalog.LoadAsync(new FlowCatalog.Scope(row.Host, row.Repo, row.PrNumber is null ? null : row.Sha, null), ct);
        if (row.OverrideFlow is { } named && set.Find(named) is null)
            throw new ValidationException("flow", $"There is no flow '{named}'. Flows: {string.Join(", ", set.Flows.Select(f => f.Name))}.");
        var facts = Facts(row);
        var pick = await PickAsync(set, facts, row.PrNumber is null ? null : row.CardId, StoredOverride(row), ct);
        // A change keeps the revision it started on while its flow stays the same.
        if (pick.Flow != row.FlowName)
            Pin(row, set, pick, facts);
        else
        {
            row.Source = pick.Source;
            row.Reason = Cap(pick.Reason, 1000);
            row.Unsure = pick.Unsure;
        }

        await StripAsync(row, true, ct);
        logger.LogInformation("{By} set the flow of {Change} to {Flow} ({Source})", by, row.PrNumber is int n ? $"{row.Repo}#{n}" : $"card {row.CardId}", row.FlowName, source);
    }

    // ------------------------------------------------------------------ architecture (D6) and UI (D7) reviews

    public async Task<ArchitectureReviewDto> DecideAsync(ArchitectureDecisionRequest request, ReviewViewer viewer, CancellationToken ct)
    {
        var decision = request.Decision?.Trim().ToLowerInvariant() switch
        {
            "approve" or "approved" => ArchitectureDecisions.Approved,
            "changes-requested" or "request-changes" or "changes" => ArchitectureDecisions.ChangesRequested,
            _ => throw new ValidationException("decision", "decision must be approved or changes-requested."),
        };
        var row = await ResolveAsync(request.Repo, request.PrNumber, request.CardId, null, classifyCard: true, ct)
            ?? throw new NotFoundException("ChangeFlow", request.PrNumber is int n ? $"{request.Repo}#{n}" : request.CardId?.ToString() ?? "(none)");
        var flow = Definition(row);
        var stage = request.StageId is { Length: > 0 } id ? flow.Stage(id.Trim()) : flow.Stages.FirstOrDefault(s => s.Review == FlowReviewKinds.Architecture);
        if (stage is null || stage.Review is not (FlowReviewKinds.Architecture or FlowReviewKinds.Ui))
            throw new ValidationException("stageId", $"Flow '{flow.Name}' has no {(request.StageId is null ? "architecture stage" : $"architecture or UI stage '{request.StageId}'")}.");
        if (stage.Review == FlowReviewKinds.Architecture && !CanApprove(stage, viewer, row.OwnerLogin))
            throw new ForbiddenException(stage.Approvers is { IsEmpty: false }
                ? $"Only {FlowStripBuilder.Approvers(stage.Approvers)} may decide the {stage.Label} stage."
                : "The change's owner cannot decide its own architecture review.", "architecture_not_approver");
        var facts = Facts(row);
        var (requirePerson, why) = FlowStripBuilder.RequirePerson(stage, facts);
        var plan = await DecisionPlanAsync(request, row, ct);
        var review = new ArchitectureReview
        {
            Id = Guid.NewGuid(), Repo = row.Repo, PrNumber = row.PrNumber, CardId = row.CardId, StageId = stage.Id, Reviewer = ArchitectureReviewers.Person,
            Actor = viewer.Login, Decision = decision, RequirePerson = requirePerson,
            Reason = Cap(requirePerson ? $"require-person: {why}" : $"{viewer.Login} decided ({why})", 1000),
            Summary = Cap(request.Note?.Trim(), 4000), PlanPath = plan?.File, PlanRevision = plan?.Revision, PlanContent = Cap(plan?.Content, MaxPlanContentChars),
            CreatedAt = Now,
        };
        await store.AddArchitectureAsync(review, ct);
        await StripAsync(row, true, ct);
        logger.LogInformation("{Login} {Decision} the {Stage} stage of {Change} at plan revision {Revision}", viewer.Login, decision, stage.Id,
            row.PrNumber is int pr ? $"{row.Repo}#{pr}" : $"card {row.CardId}", review.PlanRevision ?? "(none)");
        return ToDto(review);
    }

    /// <summary>The plan the decision pins: the one the request names (at its revision), else the card's plan as committed now.</summary>
    private async Task<(string File, string? Revision, string? Content)?> DecisionPlanAsync(ArchitectureDecisionRequest request, ChangeFlow row, CancellationToken ct)
    {
        var card = row.CardId is Guid c ? await store.CardAsync(c, ct) : null;
        if (request.PlanPath is { Length: > 0 } path)
        {
            var root = plans.ResolveRoot(request.PlanRoot ?? card?.RepoPath);
            var revision = request.PlanRevision is { Length: > 0 } r ? r.Trim() : await plans.CurrentRevisionAsync(root, path, ct);
            var content = await plans.ContentAsync(root, path, revision, ct)
                ?? throw new NotFoundException("Plan", revision is null ? path : $"{path} at {revision}");
            return (path, revision, content);
        }

        return card is not null && await PlanTextAsync(card, ct) is { } plan ? (plan.File, plan.Revision, plan.Content) : null;
    }

    /// <summary>
    /// D6: for each architecture stage whose <c>when</c> matches and whose <c>require-person</c> does not, records the agent's review
    /// (the <c>TeamHome:Flows:ArchitectureChain</c> reads the plan and the change) once the change has started. With no chain configured
    /// the rule is recorded instead, saying no model read the plan. The agent's concerns hand the stage to a person.
    /// </summary>
    public async Task<int> RecordAgentReviewsAsync(ChangeFlow row, CancellationToken ct)
    {
        var flow = Definition(row);
        var stages = flow.Stages.Where(s => s.Review == FlowReviewKinds.Architecture).ToList();
        if (stages.Count == 0)
            return 0;
        var facts = Facts(row);
        var card = row.CardId is Guid c ? await store.CardAsync(c, ct) : null;
        var started = row.PrNumber is not null || card?.Status is not (null or CardStatus.Backlog);
        if (!started)
            return 0;
        var reviews = await store.ArchitectureAsync(row.Repo, row.PrNumber, row.CardId, ct);
        var recorded = 0;
        foreach (var stage in stages)
        {
            if (stage.When is { IsEmpty: false } when && !FlowRules.Evaluate(when, facts).Matched)
                continue;
            var (requirePerson, why) = FlowStripBuilder.RequirePerson(stage, facts);
            if (requirePerson || reviews.Any(a => a.StageId == stage.Id))
                continue;
            var key = $"{row.Id:N}:{stage.Id}";
            if (AgentFailures.TryGetValue(key, out var failedAt) && Now - failedAt < AgentRetry)
                continue;
            var plan = card is null ? null : await PlanTextAsync(card, ct);
            var chain = Settings.ArchitectureChain;
            string reviewer, decision, summary, actor;
            if (!string.IsNullOrWhiteSpace(chain) && chains.IsConfigured(chain))
            {
                var answer = await AskArchitectureAsync(chain, row, facts, plan?.Content, ct);
                if (answer is null)
                {
                    AgentFailures[key] = Now;
                    continue;
                }

                (reviewer, decision, summary, actor) = (ArchitectureReviewers.Agent, answer.Value.Decision, answer.Value.Summary, $"agent ({chain})");
            }
            else
            {
                (reviewer, decision, actor) = (ArchitectureReviewers.Rules, ArchitectureDecisions.Approved, "antiphon");
                summary = "no require-person rule matched; no completion chain is configured (TeamHome:Flows:ArchitectureChain), so no model read the plan";
            }

            await store.AddArchitectureAsync(new ArchitectureReview
            {
                Id = Guid.NewGuid(), Repo = row.Repo, PrNumber = row.PrNumber, CardId = row.CardId, StageId = stage.Id, Reviewer = reviewer, Actor = actor,
                Decision = decision, RequirePerson = false, Reason = Cap(why, 1000), Summary = Cap(summary, 4000), PlanPath = plan?.File,
                PlanRevision = plan?.Revision, PlanContent = Cap(plan?.Content, MaxPlanContentChars), CreatedAt = Now,
            }, ct);
            AgentFailures.TryRemove(key, out _);
            recorded++;
        }

        return recorded;
    }

    private async Task<(string Decision, string Summary)?> AskArchitectureAsync(string chain, ChangeFlow row, FlowFacts facts, string? plan, CancellationToken ct)
    {
        var change = $"Title: {facts.Title}\nLabels: {string.Join(", ", facts.Labels)}\nPaths ({facts.Paths.Count}):\n{string.Join("\n", facts.Paths.Take(200))}"
            + $"\nDescription:\n{Cap(facts.Description, 2_000) ?? "(none)"}";
        var inputs = new List<CompletionInput> { new("change", change, "The change") };
        if (plan is not null)
            inputs.Add(new CompletionInput("plan", Cap(plan, MaxPlanSentChars)!, "The plan"));
        var request = new CompletionRequest(
            "You are the architecture reviewer for this change. No person is required to approve it, so your review decides whether it proceeds. "
            + "Read the plan (if any) and the change. Approve unless the design has a concrete problem: a boundary crossed, a data or contract "
            + "change without a migration path, a duplicate of an existing mechanism. Answer with one JSON object only: "
            + "{\"decision\": \"approved\"|\"concerns\", \"summary\": \"<one or two sentences>\"}.",
            inputs, "text")
        { CorrelationId = $"flow-architecture:{row.Id:N}", TimeoutSeconds = 120 };
        try
        {
            var result = await chains.CompleteAsync(chain, request, ct);
            var json = JsonObjectText().Match(result.Text);
            if (!json.Success)
                return null;
            using var doc = JsonDocument.Parse(json.Value);
            var root = doc.RootElement;
            var said = root.TryGetProperty("decision", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()?.Trim().ToLowerInvariant() : null;
            var summary = root.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()?.Trim() : null;
            if (said is not ("approved" or "concerns"))
                return null;
            return (said == "approved" ? ArchitectureDecisions.Approved : ArchitectureDecisions.ChangesRequested, string.IsNullOrWhiteSpace(summary) ? "no summary given" : summary);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The architecture review chain {Chain} failed for {Repo}#{Pr}; it is retried later", chain, row.Repo, row.PrNumber);
            return null;
        }
    }

    /// <summary>
    /// The plan a person approved for this PR (or its card), with its text at the approved revision, for the reviewer pack; else the
    /// plan an agent review read. Null when no approval pinned a plan.
    /// </summary>
    public Task<ArchitectureReview?> ApprovedPlanAsync(string repo, int prNumber, CancellationToken ct) => store.ApprovedPlanAsync(repo, prNumber, ct);

    // ------------------------------------------------------------------ Needs me, Team flow, the catalog

    /// <summary>
    /// Architecture stages waiting on a person, for Needs me: listed for their approvers (me, or my team), and, when a stage lists
    /// nobody, for the Everyone lens and operators.
    /// </summary>
    public async Task<List<NeedsMeItemDto>> NeedsMeAsync(ReviewViewer viewer, string lens, bool isOperator, IReadOnlySet<string> teamMates, CancellationToken ct)
    {
        var items = new List<NeedsMeItemDto>();
        foreach (var row in (await store.ActiveAsync(2_000, ct)).Where(r => r.ArchitecturePending))
        {
            var flow = Definition(row);
            var strip = Strip(row);
            var waiting = strip?.Stages.FirstOrDefault(s => s.Review == FlowReviewKinds.Architecture && s.State == FlowStageStates.Waiting);
            if (waiting is null || flow.Stage(waiting.Id) is not { } stage)
                continue;
            var canApprove = CanApprove(stage, viewer, row.OwnerLogin);
            var listed = stage.Approvers is { IsEmpty: false };
            var byName = listed && stage.Approvers!.Users.Contains(viewer.Login, StringComparer.OrdinalIgnoreCase);
            // Approvers see it in every lens; a stage that lists nobody goes to operators (and the Everyone lens).
            string? audience = canApprove && listed ? (byName ? "me" : "team")
                : lens == NeedsMeService.LensTeam && row.OwnerLogin is { } owner && teamMates.Contains(owner) ? "team"
                : lens == NeedsMeService.LensEveryone ? "everyone"
                : !listed && isOperator && canApprove ? "unowned"
                : null;
            if (audience is null)
                continue;
            var link = ChangeUrl(row);
            var since = row.StripAt ?? row.UpdatedAt;
            var target = new Dictionary<string, object?> { ["repo"] = row.Repo, ["prNumber"] = row.PrNumber, ["cardId"] = row.CardId, ["stageId"] = stage.Id };
            var open = new NeedsMeActionDto("open", "Open change", null, link);
            var actions = new List<NeedsMeActionDto>();
            if (canApprove)
            {
                actions.Add(new NeedsMeActionDto("approve-architecture", "Approve", "POST", "/api/changes/architecture",
                    Body: new Dictionary<string, object?>(target) { ["decision"] = ArchitectureDecisions.Approved }));
                actions.Add(new NeedsMeActionDto("request-architecture-changes", "Request changes", "POST", "/api/changes/architecture", NeedsText: true,
                    Body: new Dictionary<string, object?>(target) { ["decision"] = ArchitectureDecisions.ChangesRequested }, TextField: "note"));
            }

            actions.Add(open);
            items.Add(new NeedsMeItemDto($"architecture:{row.Id:D}", "Architecture", NeedsMeKind.Architecture, row.Title,
                $"{stage.Label}: {waiting.Detail}", link, since, Sla(stage.Sla, since),
                row.PrNumber is int pr ? $"{row.Repo}#{pr}" : Blank(row.Repo), stage.Approvers?.Teams.FirstOrDefault(), row.OwnerLogin, audience, actions[0], actions));
        }

        return items;
    }

    private string? Sla(TimeSpan? sla, DateTime since)
    {
        if (sla is not { } limit || limit <= TimeSpan.Zero)
            return null;
        var waited = Now - since;
        return waited >= limit ? "Breached" : waited >= limit * 0.75 ? "Warn" : null;
    }

    public static string ChangeUrl(ChangeFlow row) => row.PrNumber is int pr
        ? $"/changes?repo={Uri.EscapeDataString(row.Repo)}&pr={pr}"
        : $"/changes?card={row.CardId:D}";

    public static FlowStripDto? Strip(ChangeFlow row)
    {
        if (string.IsNullOrWhiteSpace(row.StripJson))
            return null;
        try
        {
            return JsonSerializer.Deserialize<FlowStripDto>(row.StripJson, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The Team flow pane: active changes counted at the stage each one is at now, per flow, with those waiting on a person counted
    /// apart. The lens picks whose changes (mine, my teams' members', everyone's); <paramref name="team"/> and <paramref name="repo"/> filter.
    /// </summary>
    public async Task<TeamFlowDto> TeamFlowAsync(string? lens, string? team, string? repo, ReviewViewer viewer, CancellationToken ct)
    {
        var chosen = NeedsMeService.NormalizeLens(lens);
        var rows = await store.ActiveAsync(5_000, ct);
        var repos = rows.Select(r => r.Repo).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (!string.IsNullOrWhiteSpace(repo))
            rows = rows.Where(r => string.Equals(r.Repo, repo.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        HashSet<string>? owners = null;
        if (!string.IsNullOrWhiteSpace(team))
            owners = new HashSet<string>(await store.TeamMembersAsync([team.Trim()], ct), StringComparer.OrdinalIgnoreCase);
        else if (chosen == NeedsMeService.LensTeam)
            owners = new HashSet<string>(await store.TeamMembersAsync(viewer.Teams, ct), StringComparer.OrdinalIgnoreCase) { viewer.Login };
        else if (chosen == NeedsMeService.LensMe)
            owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { viewer.Login };
        if (owners is not null)
            rows = rows.Where(r => r.OwnerLogin is { } o && owners.Contains(o)).ToList();

        var flows = new List<TeamFlowFlowDto>();
        foreach (var group in rows.GroupBy(r => r.FlowName, StringComparer.Ordinal).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            var order = new List<(string Id, string Label, string? Review)>();
            foreach (var row in group)
                foreach (var stage in Strip(row)?.Stages ?? Definition(row).Stages.Select(s => new FlowStageDto(s.Id, s.Label, s.Review, "", s.Advisory, null, null)).ToList())
                    if (order.All(o => o.Id != stage.Id))
                        order.Add((stage.Id, stage.Label, stage.Review));
            var stages = order.Select(o =>
            {
                var at = group.Where(r => r.CurrentStage == o.Id).ToList();
                return new TeamFlowStageDto(o.Id, o.Label, o.Review, at.Count, at.Count(r => r.WaitingOnPerson), at.Count(r => r.CurrentState == FlowStageStates.Failed));
            }).ToList();
            flows.Add(new TeamFlowFlowDto(group.Key, group.Count(), stages));
        }

        return new TeamFlowDto(chosen, Blank(team), Blank(repo), flows, rows.Count, rows.Count(r => r.WaitingOnPerson), repos,
            await store.TeamKeysAsync(ct), Now);
    }

    /// <summary>The flows a repo has now (its default branch, or <paramref name="sha"/>), layer by layer, with every problem.</summary>
    public async Task<FlowCatalogDto> CatalogAsync(ReviewHost host, string repo, string? sha, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repo))
            throw new ValidationException("repo", "Name the repo (owner/name).");
        var set = await catalog.LoadAsync(new FlowCatalog.Scope(host, repo.Trim(), Blank(sha), null), ct);
        return new FlowCatalogDto(repo.Trim(), Blank(sha), set.DefaultFlow,
            set.Flows.Select(f => new FlowSummaryDto(f.Name, f.Name == set.DefaultFlow, f.Description, f.Layer, f.Location, f.Revision,
                f.Stages.Select(s => new FlowStageSummaryDto(s.Id, s.Label, s.Review, s.Advisory, Rule(s.When), Rule(s.RequirePerson),
                    FlowStripBuilder.Approvers(s.Approvers) is { } a && s.Approvers is { IsEmpty: false } ? a : null, s.Sla?.ToString())).ToList())).ToList(),
            set.Problems.Select(p => p.ToString()).ToList(), set.Layers.Select(l => new FlowLayerDto(l.Layer, l.Location, l.Sha, l.Files)).ToList());
    }

    private static string? Rule(FlowRule? rule)
    {
        if (rule is null || rule.IsEmpty)
            return null;
        var parts = new List<string>();
        if (rule.Paths.Count > 0)
            parts.Add($"paths {string.Join(", ", rule.Paths)}");
        if (rule.Labels.Count > 0)
            parts.Add($"labels {string.Join(", ", rule.Labels)}");
        if (rule.Branches.Count > 0)
            parts.Add($"branches {string.Join(", ", rule.Branches)}");
        if (rule.Size is { } size)
            parts.Add($"size {size}");
        return string.Join("; ", parts);
    }

    // ------------------------------------------------------------------ the sweep

    /// <summary>
    /// One pass: classifies PRs whose review started in the last <see cref="SweepDays"/> days and cards being built, re-reads PRs every
    /// <c>RecheckMinutes</c>, records agent architecture reviews and refreshes every active change's strip.
    /// </summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        if (!Settings.Enabled)
            return 0;
        var since = Now.AddDays(-SweepDays);
        var touched = 0;
        foreach (var run in await store.UnclassifiedRunsAsync(since, 25, ct))
            touched += await GuardAsync(() => ClassifyPrAsync(run, ct), $"{run.Repo}#{run.PrNumber}");
        foreach (var card in await store.UnclassifiedCardsAsync(since, 25, ct))
            touched += await GuardAsync(() => EnsureCardAsync(card, ct), $"card {card}");
        var recheck = TimeSpan.FromMinutes(Math.Max(1, Settings.RecheckMinutes));
        foreach (var row in await store.ActiveAsync(500, ct))
        {
            touched += await GuardAsync(async () =>
            {
                var reread = row.PrNumber is not null && (row.CheckedAt is null || Now - row.CheckedAt >= recheck);
                if (reread)
                    await RecheckAsync(row, ct);
                await RecordAgentReviewsAsync(row, ct);
                // CARD-2941: the pass runs every minute and hardly any change has moved. Only a PR just read again or a
                // strip that differs is written.
                return reread ? await StripAsync(row, true, ct) : await FreshStripAsync(row, ct);
            }, row.PrNumber is int pr ? $"{row.Repo}#{pr}" : $"card {row.CardId}");
        }

        return touched;
    }

    private async Task<int> GuardAsync<T>(Func<Task<T>> work, string what)
    {
        try
        {
            await work();
            return 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The flow sweep failed for {Change}", what);
            return 0;
        }
    }

    public static ArchitectureReviewDto ToDto(ArchitectureReview a) =>
        new(a.Id, a.StageId, a.Reviewer, a.Actor, a.Decision, a.RequirePerson, a.Reason, a.Summary, a.PlanPath, a.PlanRevision, a.CreatedAt);

    private static string? StateOf(CodeHostPullRequest? pr) => pr?.State switch
    {
        CodeHostPullRequestState.Open => PrOpen,
        CodeHostPullRequestState.Closed => PrClosed,
        CodeHostPullRequestState.Merged => PrMerged,
        _ => null,
    };

    private static string? Blank(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(text))]
    private static string? Cap(string? text, int max) => text is null ? null : text.Length <= max ? text : text[..(max - 1)] + "…";

    [GeneratedRegex(@"\{[\s\S]*\}")]
    private static partial Regex JsonObjectText();
}
