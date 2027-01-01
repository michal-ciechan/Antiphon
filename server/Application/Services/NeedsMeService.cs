using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #235: one list of what needs a person (docs/features/017-team-home/design.md, "Needs me"). It reads the places that
/// already wait on a human and keeps the ones addressed to the person or their teams:
/// review gates (the queue: assigned, or unassigned from my teams), asks (recipient), NeedsDecision cards and agent tasks
/// blocked on a question (owner; unowned ones go to operators), and (GitHub #236) my own changes waiting for fixes, with "Send
/// agent to fix". Operators also get Attention's items as a Fleet group. Each item names its primary inline action as an existing
/// endpoint.
/// </summary>
public sealed class NeedsMeService(
    ReviewService reviews,
    AskService asks,
    AttentionService attention,
    CardService cards,
    ITeamHomeStore store,
    IChangeStore changes,
    PersonDirectory directory,
    ReviewViewer viewer,
    TimeProvider time,
    Flows.FlowService flows,
    Screens.ScreensService screens,
    AfterMerge.AfterMergeService afterMerge,
    ServerHostMode? hostMode = null,
    ScheduleService? schedules = null)
{
    public const string LensMe = "me";
    public const string LensTeam = "team";
    public const string LensEveryone = "everyone";

    private static readonly AttentionKind[] PersonalKinds = [AttentionKind.BlockedQuestion, AttentionKind.CardNeedsDecision];

    public async Task<NeedsMeDto> GetAsync(string? lens, CancellationToken ct)
    {
        var chosen = NormalizeLens(lens);
        var isOperator = await directory.IsOperatorAsync(viewer.Login, ct);
        var (items, fleet) = await CollectAsync(chosen, isOperator, includeFleet: isOperator, counting: false, ct);
        var count = chosen == LensMe ? items.Count : (await CollectAsync(LensMe, isOperator, includeFleet: false, counting: true, ct)).Items.Count;
        return new NeedsMeDto(viewer.Login, viewer.DisplayName, isOperator, viewer.Teams, chosen, items,
            isOperator && HasFleetAccess(viewer) ? fleet : null, count, time.GetUtcNow().UtcDateTime);
    }

    /// <summary>
    /// The header's count: the Me lens's item ids in its order and the newest five. CARD-2933: review gates and my changes come
    /// from <see cref="ReviewService.MineQueueFactsAsync"/> and <see cref="ReviewService.AwaitingFixesFactsAsync"/>, so the count
    /// skips the queue's and the runs list's enrichment and permission probes; every other source is read as the page reads it.
    /// A failing read fails the count rather than dropping items, so the header never announces a false change.
    /// </summary>
    public async Task<NeedsMeCountDto> CountAsync(CancellationToken ct)
    {
        var isOperator = await directory.IsOperatorAsync(viewer.Login, ct);
        var (items, _) = await CollectAsync(LensMe, isOperator, includeFleet: false, counting: true, ct);
        return new NeedsMeCountDto(items.Count, items.Select(i => i.Id).ToList(),
            items.OrderByDescending(i => i.Since).Take(5).Select(i => new NeedsMeHeadlineDto(i.Id, i.Title, i.Link, i.Since)).ToList());
    }

    /// <summary>
    /// Decide a NeedsDecision card: it returns to the column it was in before (or <paramref name="request"/>'s column) with
    /// the answer as the move's reason, so the agent or the next person sees what was decided and by whom.
    /// </summary>
    public async Task<CardDto> DecideCardAsync(Guid cardId, DecideCardRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Answer))
            throw new ValidationException(nameof(request.Answer), "Say what was decided.");
        var card = await cards.GetByIdAsync(cardId, ct);
        if (card.Status != CardStatus.NeedsDecision)
            throw new ConflictException($"Card '{card.Identifier}' is not waiting for a decision.", "card_not_needs_decision");
        var column = request.BoardColumnId ?? await store.ColumnBeforeNeedsDecisionAsync(cardId, ct)
            ?? throw new ValidationException(nameof(request.BoardColumnId), "The card's previous column is not recorded; pick the column it moves to.");
        var answer = request.Answer.Trim();
        var result = await cards.MoveAsync(cardId,
            new MoveCardRequest(column, card.ConcurrencyToken, $"Decided by {viewer.Login}: {answer}", MovedBy: viewer.Login), ct,
            viewer.SignedInActor);
        return result.Card;
    }

    internal static string NormalizeLens(string? lens) => (lens ?? LensMe).Trim().ToLowerInvariant() switch
    {
        "" or LensMe => LensMe,
        LensTeam or "my-team" or "teams" => LensTeam,
        LensEveryone or "all" => LensEveryone,
        _ => throw new ValidationException("lens", "lens must be me, team or everyone."),
    };

    /// <param name="counting">CARD-2933: only ids, titles, links and times are read (the count); the Me lens only.</param>
    private async Task<(List<NeedsMeItemDto> Items, List<AttentionItemDto> Fleet)> CollectAsync(string lens, bool isOperator,
        bool includeFleet, bool counting, CancellationToken ct)
    {
        var me = viewer.Login;
        var items = new List<NeedsMeItemDto>();
        var teamMates = lens == LensTeam ? await TeamMatesAsync(ct) : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. Review gates: the queue already knows "assigned to me or unassigned from my teams", within the viewer's repos.
        var gateIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (counting && lens == LensMe)
        {
            foreach (var fact in await reviews.MineQueueFactsAsync(ct))
            {
                gateIds.Add(fact.GateId.ToString("D"));
                items.Add(CountedGateItem(fact));
            }
        }
        else
        {
            var queue = await reviews.GetQueueAsync(lens switch { LensTeam => "Teams", LensEveryone => "All", _ => "Mine" }, null, ct);
            foreach (var entry in queue.Items)
            {
                gateIds.Add(entry.Gate.Id.ToString("D"));
                items.Add(GateItem(entry, me));
            }
        }

        // A repository-scoped sign-in reaches only review routes (ReviewSignInGateMiddleware): asks, cards, agent tasks and
        // the fleet are instance-wide data, and their actions would be refused, so such a viewer gets its review gates only.
        if (!HasFleetAccess(viewer))
            return (items.OrderBy(i => SlaRank(i.SlaState)).ThenBy(i => i.Since).ToList(), []);

        // 2. Asks addressed to me (a gate's own ask is the gate above).
        foreach (var ask in await asks.ListAsync(me, "open", 100, ct))
        {
            if (ask.Kind == AskKinds.ReviewGate && gateIds.Contains(ask.Subject.Id))
                continue;
            items.Add(AskItem(ask));
        }

        // GitHub #252: a review-only host has no agents, cards or session runner, so Needs me answers from review data only
        // (gates, asks, changes, stages) and has no fleet group; Attention would only add a runner sweep.
        var reviewOnly = (hostMode ?? ServerHostMode.Full).ReviewOnly;

        // 3 and 4. NeedsDecision cards and blocked questions, from Attention, filtered by owner.
        IReadOnlyList<AttentionItemDto> feed = reviewOnly ? [] : includeFleet
            ? (await attention.GetAsync(ct, includeProgressProbe: false, lookAtParked: true)).Items
            : await attention.GetPersonalItemsAsync(ct);
        var personal = feed.Where(i => PersonalKinds.Contains(i.Kind)).ToList();
        var taskOwners = (await store.TaskOwnersAsync(personal.Where(i => i.Kind == AttentionKind.BlockedQuestion)
                .Select(i => i.TaskId).OfType<Guid>().Distinct().ToList(), ct))
            .ToDictionary(r => r.Id, r => r.OwnerLogin);
        var cardOwners = (await store.CardOwnersAsync(personal.Select(i => i.CardId).OfType<Guid>().Distinct().ToList(), ct))
            .ToDictionary(r => r.Id, r => r.OwnerLogin);
        foreach (var row in personal)
        {
            var owner = row.Kind == AttentionKind.BlockedQuestion && row.TaskId is Guid taskId && taskOwners.TryGetValue(taskId, out var t)
                ? t ?? (row.CardId is Guid c1 && cardOwners.TryGetValue(c1, out var co1) ? co1 : null)
                : row.CardId is Guid c2 && cardOwners.TryGetValue(c2, out var co2) ? co2 : null;
            var audience = AudienceOf(owner, me, teamMates, lens, isOperator);
            if (audience is null)
                continue;
            items.Add(row.Kind == AttentionKind.CardNeedsDecision ? DecisionItem(row, owner, audience) : QuestionItem(row, owner, audience));
        }

        // 5. GitHub #236: my changes waiting for fixes (open findings), unless an agent is already fixing them.
        await AddMyChangesAsync(items, me, counting, ct);

        // 6. GitHub #237: architecture stages waiting on a person (D6), for their approvers.
        items.AddRange(await flows.NeedsMeAsync(viewer, lens, isOperator, teamMates, ct));

        // 7. GitHub #238: changed screens (advisory UI items), for whoever opted in and the UI stage's approvers.
        items.AddRange(await screens.NeedsMeAsync(viewer, ct));

        // 8. GitHub #239 (D13): promotions for their approvers, proposed rollbacks for the shipped changes' authors and approvers, "my
        // change reached production" and "a check failed on my merged change".
        items.AddRange(await afterMerge.NeedsMeAsync(viewer, isOperator, ct));
        // 9. GitHub #257: scheduled commands that reported a change or failed, for their creator (operators when it has none).
        if (schedules is not null)
            items.AddRange(await schedules.CommandNeedsMeAsync(viewer.Login, isOperator, ct));

        var fleet = includeFleet ? feed.Where(i => !PersonalKinds.Contains(i.Kind)).ToList() : [];
        return (items.OrderBy(i => SlaRank(i.SlaState)).ThenBy(i => i.Since).ToList(), fleet);
    }

    private async Task AddMyChangesAsync(List<NeedsMeItemDto> items, string me, bool counting, CancellationToken ct)
    {
        // PRs my agents built (linked to my tasks or cards), whoever opened them.
        var linkRuns = await changes.LatestRunsAsync(await changes.LinksAsync(me, null, null, 100, ct), ct);
        if (counting)
        {
            var facts = (await reviews.AwaitingFixesFactsAsync(me, linkRuns.Select(r => r.RunId).ToList(), ct))
                .Where(r => r.OpenFindings > 0 && r.PrNumber is not null).ToList();
            foreach (var run in await NotBeingFixedAsync(facts, r => r.RunId, ct))
                items.Add(CountedChangeItem(run, me));
            return;
        }

        var authored = (await reviews.ListRunsAsync([ReviewRunStatus.AwaitingFixes], null, null, null, null, activeOnly: true, ct, author: me)).Items;
        var authoredIds = authored.Select(r => r.Id).ToHashSet();
        var built = await reviews.RunSummariesAsync(linkRuns.Select(r => r.RunId).Where(id => !authoredIds.Contains(id)).ToList(), ct);
        var waiting = authored.Concat(built.Where(r => r.Status == ReviewRunStatus.AwaitingFixes))
            .Where(r => r.OpenFindings > 0 && r.Subject.PrNumber is not null).ToList();
        foreach (var run in await NotBeingFixedAsync(waiting, r => r.Id, ct))
            items.Add(ChangeItem(run, me));
    }

    /// <summary>The runs no agent is already fixing (their latest fix's task is still queued, dispatched, working or blocked).</summary>
    private async Task<List<T>> NotBeingFixedAsync<T>(List<T> waiting, Func<T, Guid> runId, CancellationToken ct)
    {
        if (waiting.Count == 0)
            return [];
        var latest = await changes.LatestFixesAsync(waiting.Select(runId).ToList(), ct);
        var fixing = await changes.TasksAsync(latest.Values.Select(f => f.AgentTaskId).OfType<Guid>().ToList(), ct);
        return waiting.Where(run => !(latest.TryGetValue(runId(run), out var fix) && fix.AgentTaskId is Guid taskId
                && fixing.TryGetValue(taskId, out var task)
                && task.Status is AgentTaskStatus.Queued or AgentTaskStatus.Dispatched or AgentTaskStatus.Working or AgentTaskStatus.Blocked))
            .ToList();
    }

    /// <summary>CARD-2933: a counted change: the id, title, link and time <see cref="ChangeItem"/> gives it.</summary>
    private static NeedsMeItemDto CountedChangeItem(ReviewService.ChangeFact run, string me)
    {
        var link = $"/reviews/{run.RunId:D}";
        var open = new NeedsMeActionDto("open", "Open run", null, link);
        return new NeedsMeItemDto($"change:{run.RunId:D}", "MyChange", NeedsMeKind.Code, run.Title, null, link, run.UpdatedAt, null,
            null, null, me, "me", open, [open]);
    }

    /// <summary>CARD-2933: a counted gate: the id, title, link, time and SLA state <see cref="GateItem"/> gives it.</summary>
    private static NeedsMeItemDto CountedGateItem(ReviewService.QueueFact gate)
    {
        var link = $"/reviews/{gate.RunId:D}";
        var open = new NeedsMeActionDto("open", "Open gate", null, link);
        return new NeedsMeItemDto($"gate:{gate.GateId:D}", "ReviewGate", NeedsMeKind.Code, gate.Title, null, link, gate.OpenedAt,
            gate.SlaState, null, null, null, "me", open, [open]);
    }

    private static NeedsMeItemDto ChangeItem(ReviewRunSummaryDto run, string me)
    {
        var subject = run.Subject;
        var link = $"/reviews/{run.Id:D}";
        var fix = new NeedsMeActionDto("send-to-fix", "Send agent to fix", "POST", $"/api/review-runs/{run.Id:D}/fix",
            Body: new Dictionary<string, object?>());
        var blockers = run.OpenBlockers > 0 ? $", {run.OpenBlockers} blocker(s)" : "";
        return new NeedsMeItemDto($"change:{run.Id:D}", "MyChange", NeedsMeKind.Code, subject.Title,
            $"{run.OpenFindings} open finding(s){blockers} on your change, round {run.Round}", link, run.UpdatedAt, null,
            $"{subject.Repo}#{subject.PrNumber}", null, me, "me", fix, [fix, new NeedsMeActionDto("open", "Open run", null, link)]);
    }

    /// <summary>Instance-wide viewers (no repository list: proxy header, allow-listed or unchecked sign-in, the admin).</summary>
    internal static bool HasFleetAccess(ReviewViewer viewer) => viewer.RepositoryKeys is null;

    /// <summary>Why an owned item is listed for this lens, or null when it is not.</summary>
    internal static string? AudienceOf(string? owner, string me, HashSet<string> teamMates, string lens, bool isOperator)
    {
        if (owner is not null && string.Equals(owner, me, StringComparison.OrdinalIgnoreCase))
            return "me";
        if (owner is null)
            return isOperator || lens == LensEveryone ? "unowned" : null;
        if (lens == LensTeam && teamMates.Contains(owner))
            return "team";
        return lens == LensEveryone ? "everyone" : null;
    }

    private async Task<HashSet<string>> TeamMatesAsync(CancellationToken ct)
    {
        var mates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var teams = await store.ListTeamsAsync(ct);
        foreach (var key in viewer.Teams.Select(t => t.Contains('/') ? t[(t.LastIndexOf('/') + 1)..] : t).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var membership in await store.ListMembershipsAsync(key, null, ct))
                if (PersonDirectory.EffectiveTeamKeys(teams, [membership]).Count > 0)
                    mates.Add(membership.Login);
        }

        return mates;
    }

    private static int SlaRank(string? sla) => sla switch { "Breached" => 0, "Warn" => 1, _ => 2 };

    private NeedsMeItemDto GateItem(QueueItemDto entry, string me)
    {
        var gate = entry.Gate;
        var run = entry.Run;
        var link = $"/reviews/{run.Id:D}";
        var open = new NeedsMeActionDto("open", "Open gate", null, link);
        var actions = new List<NeedsMeActionDto>();
        if (gate.ViewerCanDecide && gate.AllowedDecisions.Contains(ReviewGateDecision.Approve))
            actions.Add(new NeedsMeActionDto("approve-gate", "Approve", "POST", $"/api/review-gates/{gate.Id:D}/decision",
                Body: new Dictionary<string, object?> { ["decision"] = nameof(ReviewGateDecision.Approve) }));
        if (gate.AssigneeLogin is null)
            actions.Add(new NeedsMeActionDto("take-gate", "Take", "POST", $"/api/review-gates/{gate.Id:D}/assign",
                Body: new Dictionary<string, object?> { ["login"] = me }));
        actions.Add(open);
        var assignedToMe = string.Equals(gate.AssigneeLogin, me, StringComparison.OrdinalIgnoreCase);
        var subject = run.Subject;
        return new NeedsMeItemDto(
            $"gate:{gate.Id:D}", "ReviewGate", GateKind(gate), subject.Title,
            string.Join(" · ", gate.Reasons.Take(3)), link, gate.OpenedAt, entry.SlaState,
            subject.PrNumber is int pr ? $"{subject.Repo}#{pr}" : subject.Repo, gate.TeamKey, subject.AuthorLogin,
            assignedToMe ? "me" : gate.TeamKey is not null && viewer.Teams.Contains(gate.TeamKey, StringComparer.OrdinalIgnoreCase) ? "team" : "everyone",
            actions[0], actions);
    }

    /// <summary>
    /// GitHub #237: the review engine's gates are the code review (Code); disputes and learn proposals are decisions. Architecture
    /// items come from flows (a stage waiting on a person), not from a gate's wording; UI review is advisory and never waits.
    /// </summary>
    internal static NeedsMeKind GateKind(ReviewGateDto gate) =>
        gate.Kind is ReviewGateKind.DisputedFindings or ReviewGateKind.LearnProposal ? NeedsMeKind.Decision : NeedsMeKind.Code;

    private static NeedsMeItemDto AskItem(AskDto ask)
    {
        var choices = ask.Actions.Select(a => new NeedsMeChoiceDto(a.Id, a.Label, a.NeedsReason)).ToList();
        var answer = new NeedsMeActionDto("answer-ask", choices.Count > 0 ? "Answer" : "Reply", "POST", $"/api/asks/{ask.Id:D}/act",
            NeedsText: choices.Count == 0 || ask.AllowsPrompt,
            Body: new Dictionary<string, object?> { ["version"] = ask.Version, ["channel"] = "inbox" },
            TextField: choices.Count == 0 ? "text" : "reason", ChoiceField: "actionId", Choices: choices);
        var link = ask.Subject.Link is { Length: > 0 } subjectLink ? subjectLink : $"/inbox?ask={ask.Id:D}";
        var kind = ask.Kind switch
        {
            AskKinds.ReviewGate or AskKinds.ReviewFinding => NeedsMeKind.Code,
            AskKinds.CardQuestion => NeedsMeKind.Decision,
            _ => NeedsMeKind.Question,
        };
        return new NeedsMeItemDto($"ask:{ask.Id:D}", "Ask", kind, ask.Title, FirstLine(ask.Body), link, ask.CreatedAt,
            ask.ExpiresAt is { } expires && expires - DateTime.UtcNow < TimeSpan.FromHours(4) ? "Warn" : null,
            null, null, null, "me", answer, [answer, new NeedsMeActionDto("open", "Open", null, link)], WholeText(ask.Body));
    }

    private static NeedsMeItemDto DecisionItem(AttentionItemDto row, string? owner, string audience)
    {
        var link = row.BoardId is Guid board && row.CardId is Guid card ? $"/boards/{board:D}?card={card:D}" : "/orchestrator?tab=decisions";
        var decide = new NeedsMeActionDto("decide-card", "Decide", "POST", $"/api/needs-me/cards/{row.CardId:D}/decide",
            NeedsText: true, TextField: "answer");
        return new NeedsMeItemDto($"card:{row.CardId:D}", "CardDecision", NeedsMeKind.Decision, row.Title,
            FirstLine(row.Evidence) ?? row.Headline, link, row.SinceUtc ?? DateTime.UtcNow, null, null, null, owner, audience,
            decide, [decide, new NeedsMeActionDto("open", "Open card", null, link)], WholeText(row.Evidence));
    }

    private static NeedsMeItemDto QuestionItem(AttentionItemDto row, string? owner, string audience)
    {
        var link = row.CardId is Guid card ? $"/thread/{card:D}" : $"/orchestrator?task={row.TaskId:D}";
        var reply = new NeedsMeActionDto("reply-task", "Answer", "POST", $"/api/agent-tasks/{row.TaskId:D}/reply",
            NeedsText: true, Body: new Dictionary<string, object?> { ["origin"] = "Web" }, TextField: "message");
        return new NeedsMeItemDto($"task:{row.TaskId:D}", "AgentQuestion", NeedsMeKind.Question, row.Title,
            FirstLine(row.Evidence) ?? row.Headline, link, row.SinceUtc ?? DateTime.UtcNow, null, null, null, owner, audience,
            reply, [reply, new NeedsMeActionDto("open", "Open", null, link)], WholeText(row.Evidence));
    }

    /// <summary>What was asked, in full; null when <see cref="FirstLine"/> already says all of it.</summary>
    internal static string? WholeText(string? text)
    {
        var whole = text?.ReplaceLineEndings("\n").Trim();
        if (string.IsNullOrEmpty(whole) || whole == FirstLine(whole))
            return null;
        return whole.Length > MaxQuestionChars ? whole[..MaxQuestionChars] + "…" : whole;
    }

    private const int MaxQuestionChars = 4_000;

    private static string? FirstLine(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var line = text.Trim().Split('\n')[0].Trim();
        return line.Length > 300 ? line[..300] + "…" : line;
    }
}
