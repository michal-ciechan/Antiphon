using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>A send the page (or the API) could not take, answered as upstream's server answers it: <c>{"error":"..."}</c>.</summary>
public sealed class GrillSendRefusedException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

/// <summary>
/// GitHub #182: grill-with-ui hosted on a card (docs/features/016-card-grill/design.md). This is the adapter: upstream's page,
/// state schema, patch rules and interview method are used as they are; this class adds what several people and a card need.
/// The state lives on the card and is written only through <see cref="GrillPatch"/>. A Send is stored as upstream's
/// events.jsonl line, each action stamped with its author, and delivered to the card's agent session through Antiphon's
/// message queue (queued on the card while no agent is attached). Answers are kept per person; the question's own
/// <c>answer</c> is the settled decision (everyone agrees, or the owner or decider settled it). Branching conditions hide
/// out-of-scope questions per person. Settled questions feed the card's Decisions section and proposals change the card.
/// </summary>
public sealed class CardGrillService(
    ICardGrillStore store,
    IInboxStore inbox,
    ICardAgentNotifier agent,
    CardService cards,
    TimeProvider time,
    IOptions<CardGrillSettings> settings,
    ILogger<CardGrillService> logger,
    IAskService? asks = null,
    IOptions<AskSettings>? askSettings = null,
    CardCommentService? comments = null)
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Gates = new();
    private static readonly ConcurrentDictionary<string, string> Themes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] ThemeNames = ["system", "light", "dark"];

    public const int MaxTextLength = 20_000;

    public static string PageUrl(Guid cardId, Guid sessionId) => $"/api/cards/{cardId}/grill/{sessionId}/page";

    public static string StatusUrl(Guid cardId, Guid sessionId) => $"/api/cards/{cardId}/grill/{sessionId}";

    public const string SkillUrl = "/api/card-grill/skill";

    // ---- start, list, status ----

    public async Task<CardGrillStartedDto> StartAsync(Guid cardId, StartCardGrillRequest request, string viewer, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Topic))
            throw new ValidationException(nameof(request.Topic), "A grill needs a topic.");
        if (request.Topic.Length > 500)
            throw new ValidationException(nameof(request.Topic), "The topic is longer than 500 characters.");
        var card = await cards.GetByIdAsync(cardId, ct);
        var now = time.GetUtcNow();
        var iso = GrillPatch.Now(now);
        // upstream's `new` skeleton; the project is the card (the page keys its local drafts by project and created).
        var state = new JsonObject
        {
            ["topic"] = request.Topic.Trim(),
            ["intent"] = request.Intent?.Trim() ?? "",
            ["doc"] = request.Doc?.Trim() ?? $"docs/{Slug(request.Topic)}-design.md",
            ["project"] = card.Identifier,
            ["created"] = iso,
            ["agent"] = new JsonObject { ["status"] = "working", ["since"] = iso },
            ["terms"] = new JsonArray(),
            ["questions"] = new JsonArray(),
        };
        if (request.Patch is { } first)
            state = PatchOrRefuse(state, first, iso);
        var people = Logins(request.People);
        var session = new CardGrillSession
        {
            Id = Guid.NewGuid(),
            CardId = cardId,
            Topic = request.Topic.Trim(),
            StateJson = state.ToJsonString(),
            Version = 1,
            Owner = string.IsNullOrWhiteSpace(request.Owner) ? viewer : request.Owner.Trim(),
            Decider = string.IsNullOrWhiteSpace(request.Decider) ? null : request.Decider.Trim(),
            PeopleJson = JsonSerializer.Serialize(people),
            UpstreamCommit = GrillUpstream.Pin.Commit,
            CreatedBy = viewer,
            CreatedAt = now.UtcDateTime,
            UpdatedAt = now.UtcDateTime,
        };
        await store.AddSessionAsync(session, ct);

        var pageUrl = PageUrl(cardId, session.Id);
        await inbox.AddAsync(people.Where(p => !Same(p, viewer)).Select(p => Item(p, "grill-asked",
            $"{card.Identifier}: you are asked about \"{session.Topic}\"", request.Intent, pageUrl, cardId, session.Id)).ToList(), ct);
        await OpenQuestionAsksAsync(card.Identifier, session, state, QuestionIds(state), people.Where(p => !Same(p, viewer)).ToList(), viewer, ct);

        // Started by a person (no round 1 given): the card's agent drafts round 1 from the card. It is send #1, so it queues
        // like any send while no agent is attached.
        var notified = true;
        if ((state["questions"] as JsonArray ?? []).Count == 0)
        {
            notified = await WithGateAsync(session.Id, async () =>
            {
                var (_, delivered) = await AppendEventAsync(card.Identifier, cardId, session.Id, viewer,
                    [new JsonObject { ["type"] = "draft", ["note"] = "Draft round 1 from the card: its title, description, plan and linked material." }], ct);
                return delivered;
            });
        }

        return new CardGrillStartedDto(session.Id, cardId, card.Identifier, pageUrl, StatusUrl(cardId, session.Id), notified, GrillPatch.Summarize(state));
    }

    public async Task<IReadOnlyList<CardGrillSummaryDto>> ListAsync(Guid cardId, string viewer, CancellationToken ct)
    {
        var sessions = await store.ListSessionsAsync(cardId, ct);
        var result = new List<CardGrillSummaryDto>();
        foreach (var session in sessions.Where(s => CanView(s, viewer)))
            result.Add(Summary(session, State(session), await store.ListAnswersAsync(session.Id, ct), await store.ListEventsAsync(session.Id, ct)));
        return result;
    }

    public async Task<CardGrillStatusDto> StatusAsync(Guid cardId, Guid sessionId, string viewer, CancellationToken ct)
    {
        var session = await ViewableAsync(cardId, sessionId, viewer, ct);
        var state = State(session);
        var answers = await store.ListAnswersAsync(sessionId, ct);
        var events = await store.ListEventsAsync(sessionId, ct);
        var pages = (await store.ListPagesAsync(cardId, ct)).Where(p => p.SessionId == sessionId).ToList();
        var proposals = (await store.ListProposalsAsync(cardId, ct)).Where(p => p.SessionId == sessionId);
        var card = await cards.GetByIdAsync(cardId, ct);
        return new CardGrillStatusDto(
            Summary(session, state, answers, events),
            await agent.AttachedSessionAsync(cardId, ct) is not null,
            state,
            Questions(state, answers),
            events.Select(e => new CardGrillEventDto(e.Seq, e.By, e.At, e.DeliveredAt is not null, JsonNode.Parse(e.LineJson))).ToList(),
            CardAgentPageService.Dtos(cardId, pages),
            proposals.Select(p => ProposalDto(p, card.Description)).ToList(),
            SkillUrl);
    }

    /// <summary>Every send past <c>agent.handled</c> (upstream's <c>pending</c>), as the agent reads it on resume.</summary>
    public async Task<IReadOnlyList<JsonNode?>> PendingAsync(Guid cardId, Guid sessionId, string viewer, CancellationToken ct)
    {
        var session = await ViewableAsync(cardId, sessionId, viewer, ct);
        var handled = GrillPatch.Handled(State(session));
        return (await store.ListEventsAsync(sessionId, ct)).Where(e => e.Seq > handled).Select(e => JsonNode.Parse(e.LineJson)).ToList();
    }

    /// <summary>Delivers the queued sends to the card's agent now (they also go with the next send or patch).</summary>
    public async Task<int> ResumeAsync(Guid cardId, Guid sessionId, string viewer, CancellationToken ct)
    {
        var session = await ViewableAsync(cardId, sessionId, viewer, ct);
        var card = await cards.GetByIdAsync(cardId, ct);
        return await WithGateAsync(sessionId, () => FlushAsync(card.Identifier, cardId, session, ct));
    }

    // ---- the agent's patch ----

    public async Task<GrillPatchSummary> PatchAsync(Guid cardId, Guid sessionId, string body, string viewer, CancellationToken ct)
    {
        var session = await ViewableAsync(cardId, sessionId, viewer, ct);
        var card = await cards.GetByIdAsync(cardId, ct);
        JsonNode? patch;
        try
        {
            patch = GrillPatch.Parse(body);
        }
        catch (GrillPatchException e)
        {
            throw new BadRequestException("patch rejected (state unchanged): " + e.Message, "grill_patch_rejected");
        }

        return await WithGateAsync(sessionId, async () =>
        {
            var before = State(session);
            var (saved, next) = await MutateAsync(cardId, sessionId, (s, state) => Task.FromResult(PatchOrRefuse(state, patch!, Iso())), ct);
            var added = QuestionIds(next).Except(QuestionIds(before)).ToList();
            if (added.Count > 0)
            {
                var people = People(saved);
                await inbox.AddAsync(people.Select(p => Item(p, "grill-questions",
                    $"{card.Identifier}: {added.Count} new question{(added.Count == 1 ? "" : "s")} on \"{saved.Topic}\"", string.Join(", ", added),
                    PageUrl(cardId, sessionId), cardId, sessionId)).ToList(), ct);
                await OpenQuestionAsksAsync(card.Identifier, saved, next, added.ToHashSet(StringComparer.Ordinal), people, viewer, ct);
            }

            // A patch is a sign of life: anything queued for the agent goes now.
            await FlushAsync(card.Identifier, cardId, saved, ct);
            return GrillPatch.Summarize(next);
        });
    }

    // ---- the page (upstream page.html, served unmodified behind sign-in) ----

    public async Task<string> PageHtmlAsync(Guid cardId, Guid sessionId, string viewer, CancellationToken ct)
    {
        await ViewableAsync(cardId, sessionId, viewer, ct);
        var theme = Themes.TryGetValue(viewer, out var chosen) ? chosen : settings.Value.DefaultTheme;
        return GrillUpstream.RenderPage(PageUrl(cardId, sessionId), ThemeNames.Contains(theme) ? theme : "system");
    }

    /// <summary>The state one viewer's page polls: out-of-scope questions left out, their own answers shown, Antiphon's view added.</summary>
    public async Task<string> PageStateAsync(Guid cardId, Guid sessionId, string viewer, CancellationToken ct)
    {
        var session = await ViewableAsync(cardId, sessionId, viewer, ct);
        var state = State(session);
        var answers = await store.ListAnswersAsync(sessionId, ct);
        var mine = LatestByQuestion(answers.Where(a => a.Kind == CardGrillAnswer.AnswerKind && Same(a.By, viewer) && !StaleReviewAnswer(state, a)));
        var reopened = Reopened(session, viewer);
        var (view, skipped) = GrillBranching.ForViewer(state, id => mine.TryGetValue(id, out var a) ? Parse(a.AnswerJson) : null, reopened);
        var questions = Questions(state, answers);
        view["antiphon"] = new JsonObject
        {
            ["viewer"] = viewer,
            ["people"] = new JsonArray(People(session).Select(p => (JsonNode?)p).ToArray()),
            ["skipped"] = new JsonArray(skipped.Select(s => (JsonNode?)new JsonObject { ["id"] = s.Id, ["title"] = s.Title, ["reason"] = s.Reason }).ToArray()),
            ["disputed"] = new JsonArray(questions.Where(q => q.Disputed).Select(q => (JsonNode?)q.Id).ToArray()),
            ["answers"] = new JsonObject(questions.Where(q => q.Answers.Count > 0).Select(q => KeyValuePair.Create(q.Id,
                (JsonNode?)new JsonObject(q.Answers.Select(a => KeyValuePair.Create(a.By, (JsonNode?)a.Label)))))),
        };
        return view.ToJsonString();
    }

    /// <summary>Upstream's <c>/listener</c>: is an agent attached to the card (sends are delivered), or do they queue.</summary>
    public async Task<JsonObject> ListenerAsync(Guid cardId, Guid sessionId, string viewer, CancellationToken ct)
    {
        await ViewableAsync(cardId, sessionId, viewer, ct);
        var attached = await agent.AttachedSessionAsync(cardId, ct) is not null;
        return new JsonObject
        {
            ["listening"] = attached,
            ["via"] = attached ? "antiphon" : null,
            ["at"] = attached ? Iso() : null,
            ["session"] = sessionId.ToString(),
        };
    }

    public void SetTheme(string viewer, JsonNode? body)
    {
        var theme = GrillPatch.Str(body?["theme"]);
        if (theme is null || !ThemeNames.Contains(theme))
            throw new GrillSendRefusedException(400, "theme must be system, light or dark");
        Themes[viewer] = theme;
    }

    /// <summary>
    /// The page's Send (upstream <c>POST /send</c>): <c>{"actions":[...]}</c>, a non-empty array. Each action gets its author;
    /// answers and thread posts are recorded per person at once; every action, including one a newer page invented, is
    /// stored and forwarded to the agent, never refused.
    /// </summary>
    public async Task<CardGrillSendResultDto> SendAsync(Guid cardId, Guid sessionId, string viewer, JsonNode? body, CancellationToken ct)
    {
        await ViewableAsync(cardId, sessionId, viewer, ct);
        if (body?["actions"] is not JsonArray { Count: > 0 } actions)
            throw new GrillSendRefusedException(400, "actions must be a non-empty array");
        return await SendCoreAsync(cardId, sessionId, viewer, actions.Select(a => a?.DeepClone()).ToList(), ct);
    }

    // ---- people through the API (CLI, card panel, agent pages) ----

    public async Task<CardGrillSendResultDto> AnswerAsync(Guid cardId, Guid sessionId, string viewer, CardGrillAnswerRequest request, CancellationToken ct)
    {
        await ViewableAsync(cardId, sessionId, viewer, ct);
        var action = AnswerAction(request.Question, AnswerOf(request.Kind, request.Option, request.Options, request.Text, request.Ranking));
        if (!string.IsNullOrWhiteSpace(request.Note))
            action["note"] = request.Note.Trim();
        return await SendCoreAsync(cardId, sessionId, viewer, [action], ct, requireQuestion: request.Question);
    }

    public async Task<CardGrillSendResultDto> ThreadAsync(Guid cardId, Guid sessionId, string questionId, string viewer, CardGrillThreadRequest request,
        CancellationToken ct)
    {
        await ViewableAsync(cardId, sessionId, viewer, ct);
        var text = Text(request.Text, nameof(request.Text));
        var action = new JsonObject { ["q"] = questionId, ["type"] = "thread", ["text"] = text };
        if (!request.AskAgent)
            action["toAgent"] = false;
        return await SendCoreAsync(cardId, sessionId, viewer, [action], ct, requireQuestion: questionId);
    }

    /// <summary>The owner or the named decider settles a question (a disagreement, or any decision they want to fix).</summary>
    public async Task<CardGrillQuestionDto> SettleAsync(Guid cardId, Guid sessionId, string questionId, string viewer, CardGrillSettleRequest request,
        CancellationToken ct)
    {
        var session = await ViewableAsync(cardId, sessionId, viewer, ct);
        if (!CanSettle(session, viewer))
            throw new ForbiddenException($"Only the grill's owner ({session.Owner}) or decider{(session.Decider is null ? "" : $" ({session.Decider})")} settles a question.",
                "grill_settle_forbidden");
        var answer = AnswerOf(request.Kind, request.Option, request.Options, request.Text, request.Ranking);
        var action = new JsonObject { ["q"] = questionId, ["type"] = "settle", ["answer"] = answer };
        if (!string.IsNullOrWhiteSpace(request.Reason))
            action["reason"] = request.Reason.Trim();
        await SendCoreAsync(cardId, sessionId, viewer, [action], ct, requireQuestion: questionId);
        var status = await StatusAsync(cardId, sessionId, viewer, ct);
        return status.Questions.First(q => q.Id == questionId);
    }

    /// <summary>A person reopens a question branching skipped for them (Wanted 5: shown with why, so it can be reopened).</summary>
    public async Task ReopenSkippedAsync(Guid cardId, Guid sessionId, string questionId, string viewer, CancellationToken ct)
    {
        await ViewableAsync(cardId, sessionId, viewer, ct);
        await WithGateAsync(sessionId, async () =>
        {
            await MutateAsync(cardId, sessionId, (session, state) =>
            {
                if (!QuestionIds(state).Contains(questionId))
                    throw new NotFoundException("Grill question", questionId);
                var map = JsonNode.Parse(session.ReopenedJson) as JsonObject ?? new JsonObject();
                var key = viewer.ToLowerInvariant();
                var list = map[key] as JsonArray ?? new JsonArray();
                if (!list.Select(GrillPatch.Str).Contains(questionId))
                    list.Add(questionId);
                map[key] = list.DeepClone();
                session.ReopenedJson = map.ToJsonString();
                return Task.FromResult(state);
            }, ct);
            return 0;
        });
    }

    /// <summary>A person adds a follow-up question (Wanted 4); the agent is told so it can recommend and rate it.</summary>
    public async Task<GrillPatchSummary> AddQuestionAsync(Guid cardId, Guid sessionId, string viewer, CardGrillQuestionRequest request, CancellationToken ct)
    {
        await ViewableAsync(cardId, sessionId, viewer, ct);
        var title = Text(request.Title, nameof(request.Title));
        var card = await cards.GetByIdAsync(cardId, ct);
        return await WithGateAsync(sessionId, async () =>
        {
            string id = "";
            var (saved, next) = await MutateAsync(cardId, sessionId, (session, state) =>
            {
                var questions = state["questions"] as JsonArray ?? [];
                id = NextQuestionId(questions);
                var round = questions.OfType<JsonObject>().Select(q => q["round"] is JsonValue r && r.TryGetValue<double>(out var d) ? d : 0).DefaultIfEmpty(0).Max() + 1;
                var options = (request.Options ?? []).Where(o => !string.IsNullOrWhiteSpace(o)).Select((o, i) => (JsonNode?)new JsonObject
                {
                    ["k"] = ((char)('A' + i)).ToString(),
                    ["text"] = o.Trim(),
                }).ToArray();
                var question = new JsonObject
                {
                    ["id"] = id,
                    ["round"] = round,
                    ["title"] = title,
                    ["body"] = string.IsNullOrWhiteSpace(request.Body) ? $"Added by {viewer}." : request.Body.Trim(),
                    ["options"] = new JsonArray(options),
                    ["rec"] = new JsonObject { ["why"] = $"Added by {viewer}; the agent has not recommended an option yet." },
                };
                if (request.Multi == true)
                    question["multi"] = true;
                if (!string.IsNullOrWhiteSpace(request.FollowUpTo))
                    question["deps"] = new JsonArray(request.FollowUpTo.Trim());
                if (request.ShowIf is { } showIf)
                    question["showIf"] = showIf.DeepClone();
                return Task.FromResult(PatchOrRefuse(state, new JsonObject { ["questions"] = new JsonArray(question) }, Iso()));
            }, ct);
            await AppendEventAsync(card.Identifier, cardId, sessionId, viewer,
                [new JsonObject { ["q"] = id, ["type"] = "question-added", ["followUpTo"] = request.FollowUpTo, ["recorded"] = true }], ct);
            return GrillPatch.Summarize(next);
        });
    }

    /// <summary>A person adds an option to a question (Wanted 4).</summary>
    public async Task<GrillPatchSummary> AddOptionAsync(Guid cardId, Guid sessionId, string questionId, string viewer, CardGrillOptionRequest request,
        CancellationToken ct)
    {
        await ViewableAsync(cardId, sessionId, viewer, ct);
        var text = Text(request.Text, nameof(request.Text));
        var card = await cards.GetByIdAsync(cardId, ct);
        return await WithGateAsync(sessionId, async () =>
        {
            var key = "";
            var (_, next) = await MutateAsync(cardId, sessionId, (session, state) =>
            {
                var question = FindQuestion(state, questionId);
                var options = question["options"] as JsonArray ?? [];
                var used = options.OfType<JsonObject>().Select(o => GrillPatch.Str(o["k"]) ?? "").ToHashSet(StringComparer.Ordinal);
                key = Enumerable.Range(0, 26).Select(i => ((char)('A' + i)).ToString()).First(k => !used.Contains(k));
                var list = new JsonArray(options.Select(o => o?.DeepClone()).Append(new JsonObject { ["k"] = key, ["text"] = text }).ToArray());
                return Task.FromResult(PatchOrRefuse(state, new JsonObject { ["questions"] = new JsonArray(new JsonObject { ["id"] = questionId, ["options"] = list }) }, Iso()));
            }, ct);
            await AppendEventAsync(card.Identifier, cardId, sessionId, viewer,
                [new JsonObject { ["q"] = questionId, ["type"] = "option-added", ["k"] = key, ["text"] = text, ["recorded"] = true }], ct);
            return GrillPatch.Summarize(next);
        });
    }

    /// <summary>Asks the agent for a card change proposal now (Wanted 6: on request).</summary>
    public async Task<CardGrillSendResultDto> RequestProposalAsync(Guid cardId, Guid sessionId, string viewer, CancellationToken ct)
    {
        await ViewableAsync(cardId, sessionId, viewer, ct);
        return await SendCoreAsync(cardId, sessionId, viewer, [new JsonObject { ["type"] = "propose", ["checkpoint"] = "requested" }], ct);
    }

    // ---- the send core ----

    internal async Task<CardGrillSendResultDto> SendCoreAsync(Guid cardId, Guid sessionId, string viewer, IReadOnlyList<JsonNode?> actions,
        CancellationToken ct, string? requireQuestion = null)
    {
        var card = await cards.GetByIdAsync(cardId, ct);
        var reviews = new List<(Guid Proposal, ReviewIntent Intent, string? Text, string? Note)>();
        var result = await WithGateAsync(sessionId, async () =>
        {
            var session = await LoadAsync(cardId, sessionId, ct);
            var state = State(session);
            if (requireQuestion is not null && !QuestionIds(state).Contains(requireQuestion))
                throw new NotFoundException("Grill question", requireQuestion);
            // Review questions (a proposal on the page): the owner's or decider's answer decides the proposal once the send is stored.
            var reviewQuestions = (state["questions"] as JsonArray ?? []).OfType<JsonObject>()
                .Where(x => ReviewProposalId(x) is not null).ToDictionary(x => GrillPatch.Str(x["id"])!, x => ReviewProposalId(x)!.Value, StringComparer.Ordinal);
            var now = time.GetUtcNow();
            var iso = GrillPatch.Now(now);
            var ids = QuestionIds(state);
            var threadPosts = new Dictionary<string, JsonArray>(StringComparer.Ordinal);
            var touched = new HashSet<string>(StringComparer.Ordinal);
            var stamped = new List<JsonNode?>();
            var added = new HashSet<Guid>();
            var revisions = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            var reviseActions = new List<JsonObject>();

            void Post(string q, JsonObject message)
            {
                if (!threadPosts.TryGetValue(q, out var posts))
                    threadPosts[q] = posts = [];
                posts.Add(message);
            }

            // #182 follow-up: the owner's or decider's answer on a review question. Accept / Reject / Edit (with the edited text)
            // decide the proposal after the send is stored; "Other" text is an instruction to revise: the proposal stays pending,
            // the thread shows the request and the agent gets a `revise` action; Edit without text puts the proposed text in the
            // thread to copy and change.
            async Task ReviewAnswerAsync(string q, Guid proposalId, JsonObject answer, string? note)
            {
                var (intent, text) = ReviewIntentOf(answer);
                if (intent is ReviewIntent.Accept or ReviewIntent.Reject or ReviewIntent.Edit)
                {
                    reviews.Add((proposalId, intent, text, note));
                    return;
                }

                if (intent == ReviewIntent.None || await store.GetProposalAsync(cardId, proposalId, ct) is not { Status: CardChangeProposal.Proposed } pending)
                    return;
                if (intent == ReviewIntent.Revise)
                {
                    var instruction = Trim(text, MaxTextLength)!;
                    Post(q, new JsonObject { ["who"] = "user", ["text"] = $"revision requested: {instruction}", ["at"] = iso, ["by"] = viewer });
                    revisions[q] = new JsonObject { ["instruction"] = instruction, ["by"] = viewer, ["at"] = iso };
                    reviseActions.Add(new JsonObject
                    {
                        ["type"] = "revise", ["q"] = q, ["proposal"] = proposalId.ToString(), ["instruction"] = instruction, ["by"] = viewer,
                    });
                }
                else
                    Post(q, new JsonObject
                    {
                        ["who"] = "agent", ["by"] = "antiphon", ["at"] = iso,
                        ["text"] = "To edit it: copy the proposed description below, change it, and answer Other starting with `Edit:` followed by the "
                            + "whole text (accepted as written, an edited accept).\n\n````\n" + pending.ProposedDescription + "\n````",
                    });
            }

            foreach (var node in actions)
            {
                if (node is not JsonObject action)
                {
                    stamped.Add(node);
                    continue;
                }

                action["by"] = viewer;
                var type = GrillPatch.Str(action["type"]);
                var q = GrillPatch.Str(action["q"]);
                if (type == "answer" && q is not null && ids.Contains(q))
                {
                    var rowId = Guid.NewGuid();
                    added.Add(rowId);
                    await store.AddAnswerAsync(new CardGrillAnswer
                    {
                        Id = rowId, SessionId = sessionId, QuestionId = q, By = viewer, Kind = CardGrillAnswer.AnswerKind,
                        AnswerJson = AnswerFromAction(action).ToJsonString(), Note = Trim(GrillPatch.Str(action["note"]), 4000), At = now.UtcDateTime,
                    }, ct);
                    if (reviewQuestions.TryGetValue(q, out var proposalId))
                    {
                        if (CanSettle(session, viewer))
                            await ReviewAnswerAsync(q, proposalId, AnswerFromAction(action), GrillPatch.Str(action["note"]));
                    }
                    else
                        touched.Add(q);
                    action["recorded"] = true;
                }
                else if (type == "settle" && q is not null && ids.Contains(q) && action["answer"] is JsonObject decided)
                {
                    var rowId = Guid.NewGuid();
                    added.Add(rowId);
                    await store.AddAnswerAsync(new CardGrillAnswer
                    {
                        Id = rowId, SessionId = sessionId, QuestionId = q, By = viewer, Kind = CardGrillAnswer.SettleKind,
                        AnswerJson = decided.ToJsonString(), Note = Trim(GrillPatch.Str(action["reason"]), 4000), At = now.UtcDateTime,
                    }, ct);
                    if (reviewQuestions.TryGetValue(q, out var proposalId))
                        await ReviewAnswerAsync(q, proposalId, (JsonObject)decided.DeepClone(), GrillPatch.Str(action["reason"]));
                    else
                        touched.Add(q);
                    action["recorded"] = true;
                }
                else if (type == "thread" && q is not null && ids.Contains(q) && GrillPatch.Str(action["text"]) is { Length: > 0 } text)
                {
                    if (!threadPosts.TryGetValue(q, out var posts))
                        threadPosts[q] = posts = [];
                    posts.Add(new JsonObject { ["who"] = "user", ["text"] = text, ["at"] = iso, ["by"] = viewer });
                    action["recorded"] = true;
                }

                stamped.Add(action);
            }

            stamped.AddRange(reviseActions);
            var disputedNow = new List<string>();
            var events = new List<CardGrillEvent>();
            int seq = 0;
            await MutateAsync(cardId, sessionId, async (s, current) =>
            {
                disputedNow.Clear();
                events.Clear();
                var answers = await store.ListAnswersAsync(sessionId, ct);
                // The disputes before this send: every row but the ones it just added (compared by id: the database keeps microseconds).
                var before = Questions(current, answers.Where(a => !added.Contains(a.Id)).ToList()).Where(x => x.Disputed).Select(x => x.Id).ToHashSet();
                var patchQuestions = new JsonArray();
                foreach (var (q, posts) in threadPosts)
                    patchQuestions.Add(new JsonObject { ["id"] = q, ["thread"] = posts.DeepClone() });
                foreach (var (q, revision) in revisions)
                {
                    // The review question records the outstanding request; its proposal stays pending until the revised one comes back.
                    var review = (FindQuestion(current, q)["review"] as JsonObject)?.DeepClone().AsObject() ?? new JsonObject();
                    review["revision"] = revision.DeepClone();
                    var entry = patchQuestions.OfType<JsonObject>().FirstOrDefault(e => GrillPatch.Str(e["id"]) == q);
                    if (entry is null)
                        patchQuestions.Add(entry = new JsonObject { ["id"] = q });
                    entry["review"] = review;
                }

                foreach (var q in touched)
                {
                    var question = FindQuestion(current, q);
                    var decision = Decide(question, answers.Where(a => a.QuestionId == q).ToList());
                    var entry = DecisionPatch(question, decision);
                    if (entry is not null)
                        patchQuestions.Add(entry);
                    if (decision.Disputed && !before.Contains(q))
                        disputedNow.Add(q);
                }

                var next = patchQuestions.Count == 0 ? current : PatchOrRefuse(current, new JsonObject { ["questions"] = patchQuestions }, iso);
                seq = s.LastSeq + 1;
                s.LastSeq = seq;
                events.Add(new CardGrillEvent
                {
                    Id = Guid.NewGuid(), SessionId = sessionId, Seq = seq, By = viewer, At = now.UtcDateTime,
                    LineJson = SendLine(card.Identifier, sessionId, seq, iso, stamped).ToJsonString(),
                });
                if (Checkpoint(card.Identifier, s, next) is { } checkpoint)
                    events.Add(checkpoint);
                return next;
            }, ct);
            foreach (var e in events)
                await store.AddEventAsync(e, ct);

            if (disputedNow.Count > 0)
            {
                var deciders = new[] { session.Owner, session.Decider }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                await inbox.AddAsync(deciders.Select(d => Item(d, "grill-disagreement",
                    $"{card.Identifier}: answers differ on {string.Join(", ", disputedNow)} (\"{session.Topic}\")",
                    "Settle it on the card's Grill tab.", PageUrl(cardId, sessionId), cardId, sessionId)).ToList(), ct);
            }

            var reloaded = await LoadAsync(cardId, sessionId, ct);
            var delivered = await FlushAsync(card.Identifier, cardId, reloaded, ct) > 0
                || (await store.ListEventsAsync(sessionId, ct)).All(e => e.DeliveredAt is not null);
            return new CardGrillSendResultDto(true, seq, delivered);
        });
        // Outside the session gate: deciding a proposal tells the agent and updates the review question, which take the gate.
        foreach (var (proposalId, intent, text, note) in reviews)
            await DecideReviewAsync(cardId, proposalId, viewer, intent, text, note, ct);
        return result;
    }

    // Checkpoints the agent set: when that many questions are settled, the agent is asked to propose card changes (once each).
    private CardGrillEvent? Checkpoint(string identifier, CardGrillSession session, JsonObject state)
    {
        if (state["checkpoints"] is not JsonArray checkpoints)
            return null;
        var settled = (state["questions"] as JsonArray ?? []).OfType<JsonObject>().Count(q => GrillPatch.Str(q["status"]) == "answered");
        var fired = (JsonNode.Parse(session.FiredCheckpointsJson) as JsonArray ?? [])
            .Select(n => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0).ToHashSet();
        var due = checkpoints.Select(c => c is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0).Where(n => n > 0 && n <= settled && !fired.Contains(n)).ToList();
        if (due.Count == 0)
            return null;
        fired.UnionWith(due);
        session.FiredCheckpointsJson = JsonSerializer.Serialize(fired.Order().ToList());
        session.LastSeq++;
        return new CardGrillEvent
        {
            Id = Guid.NewGuid(), SessionId = session.Id, Seq = session.LastSeq, By = "antiphon", At = time.GetUtcNow().UtcDateTime,
            LineJson = SendLine(identifier, session.Id, session.LastSeq, Iso(),
                [new JsonObject { ["type"] = "checkpoint", ["settled"] = settled, ["checkpoint"] = due.Max(), ["by"] = "antiphon" }]).ToJsonString(),
        };
    }

    // An adapter event outside a page send (draft, question-added, option-added): stored and delivered like a send.
    private async Task<(int Seq, bool Delivered)> AppendEventAsync(string identifier, Guid cardId, Guid sessionId, string viewer, IReadOnlyList<JsonObject> actions,
        CancellationToken ct)
    {
        var seq = 0;
        foreach (var action in actions)
            action["by"] = viewer;
        await MutateAsync(cardId, sessionId, (s, state) =>
        {
            seq = s.LastSeq + 1;
            s.LastSeq = seq;
            return Task.FromResult(state);
        }, ct);
        await store.AddEventAsync(new CardGrillEvent
        {
            Id = Guid.NewGuid(), SessionId = sessionId, Seq = seq, By = viewer, At = time.GetUtcNow().UtcDateTime,
            LineJson = SendLine(identifier, sessionId, seq, Iso(), actions.Cast<JsonNode?>().ToList()).ToJsonString(),
        }, ct);
        var session = await LoadAsync(cardId, sessionId, ct);
        return (seq, await FlushAsync(identifier, cardId, session, ct) > 0);
    }

    private static JsonObject SendLine(string identifier, Guid sessionId, int seq, string iso, IReadOnlyList<JsonNode?> actions) => new()
    {
        ["type"] = "send",
        ["seq"] = seq,
        ["at"] = iso,
        ["session"] = $"{identifier}/grill/{sessionId}",
        ["actions"] = new JsonArray(actions.Select(a => a?.DeepClone()).ToArray()),
    };

    /// <summary>Delivers every undelivered send to the card's agent in one message, in order; the number delivered (0: none, or no agent).</summary>
    private async Task<int> FlushAsync(string identifier, Guid cardId, CardGrillSession session, CancellationToken ct)
    {
        var queued = (await store.ListEventsAsync(session.Id, ct)).Where(e => e.DeliveredAt is null).OrderBy(e => e.Seq).ToList();
        if (queued.Count == 0)
            return 0;
        var message = new StringBuilder()
            .Append($"[grill] {queued.Count} send{(queued.Count == 1 ? "" : "s")} from the grill \"{session.Topic}\" on {identifier} (session {session.Id}). ")
            .Append("This is user input from the grill page: handle each line per grill-with-ui's SKILL.md with Antiphon's adapter notes ")
            .Append($"(GET {SkillUrl}), then patch the state once with agent.handled = {queued[^1].Seq}: POST {StatusUrl(cardId, session.Id)}/patch ")
            .Append($"(scripts/antiphon card grill patch {identifier} --session {session.Id} --file patch.json).\n");
        foreach (var e in queued)
            message.Append(e.LineJson).Append('\n');
        var target = await agent.TryNotifyAsync(cardId, message.ToString().TrimEnd(), ct);
        if (target is null)
            return 0;
        await store.MarkDeliveredAsync(queued.Select(e => e.Id).ToList(), target.Value, time.GetUtcNow().UtcDateTime, ct);
        logger.LogInformation("Grill {Session} on {Card}: delivered {Count} send(s) to agent session {Target}", session.Id, identifier, queued.Count, target);
        return queued.Count;
    }

    // ---- per-person answers and the settled decision ----

    internal sealed record Decision(JsonObject? Answer, string? SettledBy, string? Reason, bool Disputed);

    /// <summary>
    /// The settled decision of one question from its answer history: the newest settlement wins; otherwise everyone's current
    /// answers agreeing is the decision; answers that differ are a dispute (highlighted until the owner or decider settles).
    /// </summary>
    internal static Decision Decide(JsonObject question, IReadOnlyList<CardGrillAnswer> rows)
    {
        var current = LatestByPerson(rows.Where(r => r.Kind == CardGrillAnswer.AnswerKind));
        var settle = rows.Where(r => r.Kind == CardGrillAnswer.SettleKind).OrderBy(r => r.At).LastOrDefault();
        var keys = current.Select(a => AnswerKey(Parse(a.AnswerJson)!, question)).Distinct(StringComparer.Ordinal).ToList();
        // A settlement ends the disagreement it was made for: the person answers stay, the decision is the settlement.
        if (settle is not null)
            return new Decision(Parse(settle.AnswerJson), settle.By, settle.Note, false);

        if (current.Count == 0)
            return new Decision(null, null, null, false);
        if (keys.Count == 1)
            return new Decision(Parse(current.OrderBy(a => a.At).Last().AnswerJson), null, null, false);
        return new Decision(null, null, null, true);
    }

    private static JsonObject? DecisionPatch(JsonObject question, Decision decision)
    {
        var id = GrillPatch.Str(question["id"])!;
        if (decision.Answer is { } answer)
        {
            if (GrillPatch.Str(question["status"]) == "answered" && question["answer"] is JsonObject existing && JsonNode.DeepEquals(existing, answer))
                return null;
            return new JsonObject { ["id"] = id, ["status"] = "answered", ["answer"] = answer.DeepClone(), ["updated"] = false };
        }

        if (decision.Disputed && (GrillPatch.Str(question["status"]) != "reopened" || question.ContainsKey("answer")))
            return new JsonObject { ["id"] = id, ["status"] = "reopened", ["answer"] = null };
        return null;
    }

    private static string AnswerKey(JsonObject answer, JsonObject question)
    {
        if (answer["ranking"] is JsonValue r && r.TryGetValue<bool>(out var ranked) && ranked)
            return "rank:" + string.Join(">", GrillBranching.Keys(answer, question));
        if (GrillPatch.Str(answer["kind"]) == "text")
            return "text:" + (GrillPatch.Str(answer["text"]) ?? "").Trim().ToLowerInvariant();
        return "keys:" + string.Join(",", GrillBranching.Keys(answer, question).Order(StringComparer.Ordinal));
    }

    /// <summary>One person's newest row per question.</summary>
    internal static Dictionary<string, CardGrillAnswer> LatestByQuestion(IEnumerable<CardGrillAnswer> rows) =>
        rows.GroupBy(r => r.QuestionId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.OrderBy(r => r.At).Last(), StringComparer.Ordinal);

    /// <summary>One question's newest row per person (logins compared case-insensitively).</summary>
    internal static List<CardGrillAnswer> LatestByPerson(IEnumerable<CardGrillAnswer> rows) =>
        rows.GroupBy(r => r.By.ToLowerInvariant()).Select(g => g.OrderBy(r => r.At).Last()).OrderBy(r => r.At).ToList();

    private IReadOnlyList<CardGrillQuestionDto> Questions(JsonObject state, IReadOnlyList<CardGrillAnswer> answers)
    {
        var result = new List<CardGrillQuestionDto>();
        foreach (var q in (state["questions"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var id = GrillPatch.Str(q["id"]) ?? "";
            var rows = answers.Where(a => a.QuestionId == id).ToList();
            var latest = LatestByPerson(rows.Where(r => r.Kind == CardGrillAnswer.AnswerKind));
            var decision = Decide(q, rows);
            var stateAnswer = GrillPatch.Str(q["status"]) == "answered" ? q["answer"] as JsonObject : null;
            var settledBy = decision.SettledBy ?? (stateAnswer is not null && latest.Count > 0 && !decision.Disputed ? string.Join(", ", latest.Select(l => l.By)) : null);
            result.Add(new CardGrillQuestionDto(
                id,
                GrillPatch.Str(q["title"]) ?? id,
                GrillPatch.Str(q["status"]) ?? "open",
                q["round"] is JsonValue r && r.TryGetValue<double>(out var round) ? round : 0,
                GrillPatch.Str(q["kind"]),
                stateAnswer?.DeepClone() as JsonObject,
                stateAnswer is null ? null : Label(stateAnswer, q),
                stateAnswer is null ? null : settledBy ?? "agent",
                decision.Disputed,
                GrillPatch.Str(q["removed"]),
                q["showIf"]?.DeepClone(),
                q["skipIf"]?.DeepClone(),
                latest.Select(a => PersonAnswer(a, q)).ToList(),
                rows.Select(a => PersonAnswer(a, q)).ToList(),
                (q["thread"] as JsonArray ?? []).OfType<JsonObject>().Select(m => new CardGrillThreadMessageDto(
                    GrillPatch.Str(m["who"]) ?? "", GrillPatch.Str(m["by"]), GrillPatch.Str(m["text"]) ?? "", GrillPatch.Str(m["at"]))).ToList()));
        }

        return result;
    }

    private static CardGrillPersonAnswerDto PersonAnswer(CardGrillAnswer row, JsonObject question)
    {
        var answer = Parse(row.AnswerJson) ?? new JsonObject();
        return new CardGrillPersonAnswerDto(row.By, row.At, answer, Label(answer, question), row.Note, row.Kind);
    }

    /// <summary>An answer as a person reads it: the picked options with their text, the ranking in order, or the free text.</summary>
    public static string Label(JsonObject answer, JsonObject question)
    {
        var options = (question["options"] as JsonArray ?? []).OfType<JsonObject>()
            .ToDictionary(o => GrillPatch.Str(o["k"]) ?? "", o => GrillPatch.Str(o["text"]) ?? "", StringComparer.Ordinal);
        string Named(string k) => options.TryGetValue(k, out var text) && text.Length > 0 ? $"{k}: {text}" : k;
        var keys = GrillBranching.Keys(answer, question);
        var ranked = answer["ranking"] is JsonValue r && r.TryGetValue<bool>(out var isRanking) && isRanking;
        if (ranked)
            return "ranked " + string.Join(" > ", keys.Select(Named));
        if (GrillPatch.Str(answer["kind"]) == "text" || keys.Count == 0)
            return GrillPatch.Str(answer["text"]) ?? "";
        var label = string.Join(" + ", keys.Select(Named));
        return GrillPatch.Str(answer["text"]) is { Length: > 0 } note ? $"{label} ({note})" : label;
    }

    // ---- decisions and card proposals ----

    /// <summary>The card's Decisions section (Wanted 6): every settled question of its grills with its answer and reasons.</summary>
    public async Task<CardDecisionsDto> DecisionsAsync(Guid cardId, CancellationToken ct)
    {
        var items = new List<CardDecisionDto>();
        foreach (var session in (await store.ListSessionsAsync(cardId, ct)).OrderBy(s => s.CreatedAt))
        {
            var state = State(session);
            var answers = await store.ListAnswersAsync(session.Id, ct);
            foreach (var q in Questions(state, answers).Where(q => q.Status == "answered" && q.Decision is not null))
            {
                var question = FindQuestion(state, q.Id);
                var settle = answers.Where(a => a.QuestionId == q.Id && a.Kind == CardGrillAnswer.SettleKind).OrderBy(a => a.At).LastOrDefault();
                var rec = question["rec"] as JsonObject;
                var reason = settle?.Note
                    ?? (rec is not null && GrillBranching.Keys(q.Decision!, question).SequenceEqual(GrillBranching.Keys(new JsonObject { ["kind"] = "accept" }, question))
                        ? GrillPatch.Str(rec["why"]) : null)
                    ?? string.Join("; ", q.Answers.Where(a => !string.IsNullOrWhiteSpace(a.Note)).Select(a => $"{a.By}: {a.Note}")).NullIfEmpty();
                items.Add(new CardDecisionDto(session.Id, session.Topic, q.Id, q.Title, q.DecisionLabel ?? "", reason, q.SettledBy,
                    question["durable"] is JsonValue d && d.TryGetValue<bool>(out var durable) && durable));
            }
        }

        var markdown = new StringBuilder("## Decisions\n");
        foreach (var group in items.GroupBy(i => (i.SessionId, i.Topic)))
        {
            markdown.Append($"\n### {group.Key.Topic}\n\n");
            foreach (var item in group)
                markdown.Append($"- **{item.QuestionId} {item.Title}**: {item.Answer}.{(item.Reason is null ? "" : $" Why: {item.Reason}")}{(item.DecidedBy is null ? "" : $" (decided by {item.DecidedBy})")}\n");
        }

        if (items.Count == 0)
            markdown.Append("\nNo settled questions yet.\n");
        return new CardDecisionsDto(markdown.ToString(), items);
    }

    public async Task<CardChangeProposalDto> ProposeAsync(Guid cardId, string viewer, CardChangeProposalRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Description))
            throw new ValidationException(nameof(request.Description), "A proposal carries the card's whole new description.");
        if (request.Description.Length > CardService.MaxDescriptionLength)
            throw new ValidationException(nameof(request.Description), $"The description is longer than {CardService.MaxDescriptionLength} characters.");
        var checkpoint = string.IsNullOrWhiteSpace(request.Checkpoint) ? request.Final == true ? "final" : "midway" : request.Checkpoint.Trim();
        if (checkpoint is not ("midway" or "checkpoint" or "requested" or "final"))
            throw new ValidationException(nameof(request.Checkpoint), "checkpoint is midway, checkpoint, requested or final.");
        var card = await cards.GetByIdAsync(cardId, ct);
        CardGrillSession? session = null;
        if (request.SessionId is { } sessionId)
            session = await store.GetSessionAsync(cardId, sessionId, ct) ?? throw new NotFoundException("Grill session", sessionId);
        else if (request.Final == true)
            throw new ValidationException(nameof(request.SessionId), "A final proposal names the grill it finishes (sessionId).");

        // #182 follow-up: a revised proposal (an answer to a `revise`) replaces the pending one it revises: named with `revises`,
        // or, when not named, the grill's pending proposal whose review question asked for a revision.
        CardChangeProposal? old = null;
        if (request.Revises is { } revisesId)
        {
            old = await store.GetProposalAsync(cardId, revisesId, ct) ?? throw new NotFoundException("Card proposal", revisesId);
            if (old.Status != CardChangeProposal.Proposed)
                throw new ConflictException($"The proposal it revises is already {old.Status}.", "card_proposal_resolved");
            if (session is null || old.SessionId != session.Id)
                throw new ValidationException(nameof(request.Revises), "A revised proposal names the grill (sessionId) of the proposal it revises.");
        }
        else if (session is not null && RevisionRequested(session) is { } requested
                 && await store.GetProposalAsync(cardId, requested, ct) is { Status: CardChangeProposal.Proposed } pending)
            old = pending;

        var (diff, _, _) = CardTextDiff.Lines(card.Description, request.Description);
        var proposal = new CardChangeProposal
        {
            Id = Guid.NewGuid(), CardId = cardId, SessionId = session?.Id, Status = CardChangeProposal.Proposed, Checkpoint = checkpoint,
            ProposedTitle = string.IsNullOrWhiteSpace(request.Title) ? null : Trim(request.Title.Trim(), CardService.MaxTitleLength),
            BaseDescription = card.Description, ProposedDescription = request.Description, Diff = diff, Reason = Trim(request.Reason, 4000),
            DesignDoc = request.DesignDoc, ProposedBy = viewer, CreatedAt = time.GetUtcNow().UtcDateTime,
        };
        await store.AddProposalAsync(proposal, ct);
        List<string> owners = session is null ? [] : new[] { session.Owner, session.Decider }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var onPage = false;
        if (old is not null && session is not null)
        {
            old.Status = CardChangeProposal.Superseded;
            old.ResolvedBy = viewer;
            old.ResolvedAt = time.GetUtcNow().UtcDateTime;
            old.ResolutionNote = $"superseded by the revised proposal {proposal.Id}";
            await store.SaveProposalAsync(old, ct);
            onPage = await ReplaceReviewQuestionAsync(session, old, proposal, ct);
        }

        // #182 follow-up: Finish applies it. A proposal tied to a finished grill (a Finish was pressed, the state is finished, or
        // the agent marks it final) is accepted at once when the person who pressed Finish is the owner or decider.
        if (session is not null)
        {
            var finisher = await FinisherAsync(session.Id, ct);
            var final = request.Final == true || checkpoint == "final" || finisher is not null || State(session)["finished"] is JsonObject;
            if (final && finisher is not null && CanSettle(session, finisher) && settings.Value.AutoAcceptOnFinishFor(card.BoardId))
            {
                var accepted = await AcceptCoreAsync(card, proposal, session, finisher, null, null, atFinish: true, ct);
                await inbox.AddAsync(owners.Select(o => Item(o, "card-proposal", $"{card.Identifier}: the grill's proposal was accepted automatically at Finish by {finisher}",
                    proposal.Reason, $"/api/cards/{cardId}/proposals/{proposal.Id}", cardId, proposal.Id)).ToList(), ct);
                return accepted;
            }

            // Review on the grill page: the proposal is a question there, answered in the same Send flow.
            if (!onPage)
                await AddReviewQuestionAsync(card.Identifier, session, proposal, ct);
        }

        await inbox.AddAsync(owners.Select(o => Item(o, "card-proposal",
            $"{card.Identifier}: {(old is null ? "proposed changes to the card" : "revised the proposed changes to the card")} ({checkpoint})",
            proposal.Reason, session is null ? $"/api/cards/{cardId}/proposals/{proposal.Id}" : PageUrl(cardId, session.Id), cardId, proposal.Id)).ToList(), ct);
        return ProposalDto(proposal, card.Description);
    }

    /// <summary>Who pressed Finish on the grill (the newest <c>finish</c> action's author), or null when nobody has.</summary>
    private async Task<string?> FinisherAsync(Guid sessionId, CancellationToken ct)
    {
        foreach (var e in (await store.ListEventsAsync(sessionId, ct)).OrderByDescending(e => e.Seq))
        {
            var finish = (JsonNode.Parse(e.LineJson)?["actions"] as JsonArray ?? []).OfType<JsonObject>()
                .LastOrDefault(a => GrillPatch.Str(a["type"]) == "finish");
            if (finish is not null)
                return GrillPatch.Str(finish["by"]) ?? e.By;
        }

        return null;
    }

    public const string ReviewKind = "review";

    /// <summary>
    /// A pending proposal shown on the grill page as a question of kind <c>review</c>: the diff (and the design doc's size) in
    /// the body, Accept / Reject options, "Other" text = accept with that text as the description, and a thread to discuss.
    /// The owner's or decider's answer decides the proposal; anyone else's is an opinion the agent reads.
    /// </summary>
    private async Task AddReviewQuestionAsync(string identifier, CardGrillSession session, CardChangeProposal proposal, CancellationToken ct)
    {
        await WithGateAsync(session.Id, async () =>
        {
            await MutateAsync(session.CardId, session.Id, (s, state) =>
            {
                var questions = state["questions"] as JsonArray ?? [];
                var n = questions.OfType<JsonObject>().Select(q => GrillPatch.Str(q["id"]) ?? "")
                    .Select(id => id.StartsWith("review-", StringComparison.Ordinal) && int.TryParse(id[7..], out var i) ? i : 0).DefaultIfEmpty(0).Max() + 1;
                var round = questions.OfType<JsonObject>().Select(q => q["round"] is JsonValue r && r.TryGetValue<double>(out var d) ? d : 0).DefaultIfEmpty(1).Max();
                var question = ReviewQuestionFields(proposal, revised: false);
                question["id"] = $"review-{n}";
                question["round"] = Math.Max(round, 1);
                question["review"] = new JsonObject
                {
                    ["proposal"] = proposal.Id.ToString(), ["target"] = "card-description", ["status"] = CardChangeProposal.Proposed, ["since"] = Iso(),
                };
                return Task.FromResult(PatchOrRefuse(state, new JsonObject { ["questions"] = new JsonArray(question) }, Iso()));
            }, ct);
            return 0;
        });
        logger.LogInformation("Grill {Session} on {Card}: proposal {Proposal} is on the grill page for review", session.Id, identifier, proposal.Id);
    }

    // The parts of a review question that follow its proposal: title, body (with the diff), options, recommendation, preview.
    private static JsonObject ReviewQuestionFields(CardChangeProposal proposal, bool revised)
    {
        var diff = proposal.Diff.Length <= 12_000 ? proposal.Diff : proposal.Diff[..12_000] + "\n... (the rest is on the card's Grill tab)";
        var body = new StringBuilder()
            .Append($"{proposal.ProposedBy} {(revised ? "revised the proposal for" : "proposes")} the card's new description ({proposal.Checkpoint}).")
            .Append(proposal.Reason is null ? "" : $" Why: {proposal.Reason}")
            .Append(proposal.ProposedTitle is null ? "" : $"\nNew title: {proposal.ProposedTitle}")
            .Append(proposal.DesignDoc is null ? "" : $"\nThe design doc ({proposal.DesignDoc.Length} characters) rides along; read it on the card's Grill tab.")
            .Append("\n\nPick Accept to apply it as the card's next revision or Reject to keep the card as it is. Answer Other with what to change"
                + " and the agent revises it here (the proposal stays pending). To change the text yourself, pick Edit for the text to copy, then"
                + " answer Other starting with `Edit:` followed by the whole description you want (accepted as written).")
            .Append("\n\nChanges (+ added, - removed):\n").Append(diff);
        return new JsonObject
        {
            ["title"] = $"Review: the {(revised ? "revised" : "proposed")} card description ({proposal.Checkpoint})",
            ["body"] = body.ToString(),
            ["kind"] = ReviewKind,
            ["options"] = new JsonArray(
                new JsonObject { ["k"] = "A", ["text"] = "Accept: apply it as the card's next revision" },
                new JsonObject { ["k"] = "B", ["text"] = "Reject: keep the card as it is" },
                new JsonObject { ["k"] = "C", ["text"] = "Edit: change the text yourself and accept your edited version" }),
            ["rec"] = new JsonObject { ["option"] = "A", ["why"] = "The agent drafted it from the grill's answers so far." },
            ["preview"] = new JsonObject { ["code"] = diff, ["lang"] = "diff" },
        };
    }

    /// <summary>
    /// #182 follow-up: the agent's revised proposal replaces the pending one on the same review question: the question shows
    /// the new diff, is open again, and its <c>review.history</c> keeps the superseded proposal and the instruction it answered.
    /// Returns false when the old proposal has no question on the page (the caller adds one).
    /// </summary>
    private async Task<bool> ReplaceReviewQuestionAsync(CardGrillSession session, CardChangeProposal old, CardChangeProposal revised, CancellationToken ct)
    {
        var replaced = false;
        await WithGateAsync(session.Id, async () =>
        {
            await MutateAsync(session.CardId, session.Id, (s, state) =>
            {
                var question = ReviewQuestion(state, old.Id);
                if (question is null)
                    return Task.FromResult(state);
                replaced = true;
                var iso = Iso();
                var previous = question["review"] as JsonObject ?? new JsonObject();
                var history = previous["history"] is JsonArray h ?(JsonArray)h.DeepClone() : new JsonArray();
                var entry = new JsonObject { ["proposal"] = old.Id.ToString(), ["status"] = CardChangeProposal.Superseded, ["at"] = iso };
                if (previous["revision"] is JsonObject revision)
                    entry["revision"] = revision.DeepClone();
                history.Add(entry);
                var patch = ReviewQuestionFields(revised, revised: true);
                patch["id"] = GrillPatch.Str(question["id"]);
                patch["status"] = "open";
                patch["answer"] = null;
                patch["updated"] = true;
                patch["review"] = new JsonObject
                {
                    ["proposal"] = revised.Id.ToString(), ["target"] = GrillPatch.Str(previous["target"]) ?? "card-description",
                    ["status"] = CardChangeProposal.Proposed, ["since"] = iso, ["history"] = history,
                };
                patch["thread"] = new JsonArray(new JsonObject
                {
                    ["who"] = "agent", ["by"] = revised.ProposedBy, ["at"] = iso,
                    ["text"] = $"Revised proposal posted; it replaces the previous one (now superseded).{(revised.Reason is null ? "" : $" {revised.Reason}")}",
                });
                return Task.FromResult(PatchOrRefuse(state, new JsonObject { ["questions"] = new JsonArray(patch) }, iso));
            }, ct);
            return 0;
        });
        return replaced;
    }

    // The pending proposal on this grill whose review question has an outstanding revision request (the one a new proposal answers).
    private static Guid? RevisionRequested(CardGrillSession session) =>
        (State(session)["questions"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(q => q["review"] is JsonObject r && GrillPatch.Str(r["status"]) == CardChangeProposal.Proposed && r["revision"] is JsonObject)
            .Select(ReviewProposalId).LastOrDefault(id => id is not null);

    /// <summary>A review question on the page follows its proposal's decision, wherever it was made (the page or the card's Grill tab).</summary>
    private async Task MarkReviewQuestionAsync(CardGrillSession session, CardChangeProposal proposal, CancellationToken ct)
    {
        await WithGateAsync(session.Id, async () =>
        {
            await MutateAsync(session.CardId, session.Id, (s, state) =>
            {
                var question = ReviewQuestion(state, proposal.Id);
                if (question is null)
                    return Task.FromResult(state);
                var accepted = proposal.Status == CardChangeProposal.Accepted;
                var review = (question["review"] as JsonObject)!.DeepClone().AsObject();
                review["status"] = proposal.Status;
                review["by"] = proposal.ResolvedBy;
                review["note"] = proposal.ResolutionNote;
                var answer = new JsonObject { ["kind"] = "option", ["option"] = !accepted ? "B" : proposal.ResolutionNote == "accepted with edits" ? "C" : "A" };
                if (proposal.ResolutionNote is { Length: > 0 } note)
                    answer["text"] = note;
                return Task.FromResult(PatchOrRefuse(state, new JsonObject
                {
                    ["questions"] = new JsonArray(new JsonObject
                    {
                        ["id"] = GrillPatch.Str(question["id"]), ["status"] = "answered", ["answer"] = answer, ["review"] = review, ["updated"] = false,
                    }),
                }, Iso()));
            }, ct);
            return 0;
        });
    }

    private static JsonObject? ReviewQuestion(JsonObject state, Guid proposalId) =>
        (state["questions"] as JsonArray ?? []).OfType<JsonObject>()
            .FirstOrDefault(q => q["review"] is JsonObject r && GrillPatch.Str(r["proposal"]) is { } id && Guid.TryParse(id, out var g) && g == proposalId);

    /// <summary>
    /// A person's own answer the page should not show on a pending review question: a revise instruction ("Other" text; the
    /// proposal is still pending) or an answer to a proposal the revised one replaced (given before <c>review.since</c>).
    /// </summary>
    private static bool StaleReviewAnswer(JsonObject state, CardGrillAnswer answer)
    {
        var question = (state["questions"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(q => GrillPatch.Str(q["id"]) == answer.QuestionId);
        if (question?["review"] is not JsonObject review || ReviewProposalId(question) is null || GrillPatch.Str(review["status"]) != CardChangeProposal.Proposed)
            return false;
        if (GrillPatch.Str(review["since"]) is { } since && DateTimeOffset.TryParse(since, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            && answer.At < at.UtcDateTime)
            return true;
        return Parse(answer.AnswerJson) is { } parsed && ReviewIntentOf(parsed).Intent is ReviewIntent.Revise or ReviewIntent.EditRequested;
    }

    private static Guid? ReviewProposalId(JsonObject question) =>
        question["review"] is JsonObject r && GrillPatch.Str(r["proposal"]) is { } id && Guid.TryParse(id, out var g) ? g : null;

    /// <summary>What an owner's or decider's answer to a review question asks for.</summary>
    internal enum ReviewIntent { None, Accept, Reject, Edit, EditRequested, Revise }

    /// <summary>
    /// #182 follow-up: A (or accepting the recommendation) accepts, B rejects, C Edit with text is an edited accept (C without
    /// text asks for the text to edit), and "Other" text is an instruction to revise, except text starting with <c>Edit:</c>,
    /// which is the edited description (the page sends an option or text, never both).
    /// </summary>
    internal static (ReviewIntent Intent, string? Text) ReviewIntentOf(JsonObject answer)
    {
        var kind = GrillPatch.Str(answer["kind"]);
        var text = GrillPatch.Str(answer["text"])?.Trim();
        List<string> keys = kind == "accept"
            ? ["A"]
            : answer["options"] is JsonArray list
                ? list.Select(GrillPatch.Str).OfType<string>().ToList()
                : GrillPatch.Str(answer["option"]) is { } k ? [k] : [];
        if (kind == "text" || keys.Count == 0)
        {
            if (string.IsNullOrEmpty(text))
                return (ReviewIntent.None, null);
            if (EditedText(text) is { } edited)
                return edited.Length > 0 ? (ReviewIntent.Edit, edited) : (ReviewIntent.EditRequested, null);
            return (ReviewIntent.Revise, text);
        }

        if (keys.Contains("C"))
            return string.IsNullOrEmpty(text) ? (ReviewIntent.EditRequested, null) : (ReviewIntent.Edit, EditedText(text) ?? text);
        if (keys.Contains("A"))
            return (ReviewIntent.Accept, string.IsNullOrEmpty(text) ? null : text);
        return keys.Contains("B") ? (ReviewIntent.Reject, string.IsNullOrEmpty(text) ? null : text) : (ReviewIntent.None, null);
    }

    // "Edit:" (any case) then the whole edited description; null when the text does not start with it.
    private static string? EditedText(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.StartsWith("edit:", StringComparison.OrdinalIgnoreCase) ? trimmed[5..].Trim() : null;
    }

    /// <summary>The owner's or decider's answer to a review question on the page decides its proposal (after the send is stored).</summary>
    private async Task DecideReviewAsync(Guid cardId, Guid proposalId, string viewer, ReviewIntent intent, string? text, string? note, CancellationToken ct)
    {
        try
        {
            var proposal = await store.GetProposalAsync(cardId, proposalId, ct);
            if (proposal is null || proposal.Status != CardChangeProposal.Proposed)
                return;
            if (intent == ReviewIntent.Edit)
                await AcceptAsync(cardId, proposalId, viewer, new CardChangeProposalDecisionRequest(text, note), ct);
            else if (intent == ReviewIntent.Accept)
                await AcceptAsync(cardId, proposalId, viewer, new CardChangeProposalDecisionRequest(null, note), ct);
            else if (intent == ReviewIntent.Reject)
                await RejectAsync(cardId, proposalId, viewer, new CardChangeProposalDecisionRequest(null, note ?? text), ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "Could not apply {Viewer}'s review answer to proposal {Proposal} on card {Card}", viewer, proposalId, cardId);
        }
    }

    public async Task<IReadOnlyList<CardChangeProposalDto>> ProposalsAsync(Guid cardId, CancellationToken ct)
    {
        var card = await cards.GetByIdAsync(cardId, ct);
        return (await store.ListProposalsAsync(cardId, ct)).Select(p => ProposalDto(p, card.Description)).ToList();
    }

    public async Task<CardChangeProposalDto> ProposalAsync(Guid cardId, Guid proposalId, CancellationToken ct)
    {
        var card = await cards.GetByIdAsync(cardId, ct);
        var proposal = await store.GetProposalAsync(cardId, proposalId, ct) ?? throw new NotFoundException("Card proposal", proposalId);
        return ProposalDto(proposal, card.Description);
    }

    /// <summary>The owner accepts a proposal as is, or edited (<see cref="CardChangeProposalDecisionRequest.Description"/>): a card revision.</summary>
    public async Task<CardChangeProposalDto> AcceptAsync(Guid cardId, Guid proposalId, string viewer, CardChangeProposalDecisionRequest request, CancellationToken ct)
    {
        var (proposal, session) = await OpenProposalAsync(cardId, proposalId, viewer, ct);
        var card = await cards.GetByIdAsync(cardId, ct);
        return await AcceptCoreAsync(card, proposal, session, viewer, request.Description, request.Reason, atFinish: false, ct);
    }

    // Accepting is a card revision (CardService.UpdateContentAsync keeps the superseded text); the agent is told, the page's
    // review question follows, and an acceptance at Finish is recorded on the card's thread with the diff.
    private async Task<CardChangeProposalDto> AcceptCoreAsync(CardDto card, CardChangeProposal proposal, CardGrillSession? session, string viewer,
        string? editedDescription, string? requestReason, bool atFinish, CancellationToken ct)
    {
        var description = string.IsNullOrWhiteSpace(editedDescription) ? proposal.ProposedDescription : editedDescription;
        var edited = description != proposal.ProposedDescription;
        var reason = Trim(string.IsNullOrWhiteSpace(requestReason)
            ? atFinish
                ? $"Accepted automatically at Finish by {viewer} ({proposal.Checkpoint}): {proposal.Reason ?? "requirements and plan from the answers"}"
                : $"Accepted the grill's proposed change ({proposal.Checkpoint}{(edited ? ", edited" : "")}): {proposal.Reason ?? "requirements and plan from the answers"}"
            : requestReason.Trim(), CardService.MaxReasonLength)!;
        var updated = await cards.UpdateContentAsync(card.Id, new UpdateCardContentRequest(card.ConcurrencyToken, reason,
            Title: proposal.ProposedTitle, Description: description, EditedBy: viewer), ct);
        proposal.Status = CardChangeProposal.Accepted;
        proposal.ResolvedBy = viewer;
        proposal.ResolvedAt = time.GetUtcNow().UtcDateTime;
        proposal.ResolutionNote = atFinish ? $"accepted automatically at Finish by {viewer}" : edited ? "accepted with edits" : "accepted";
        proposal.RevisionNumber = updated.RevisionCount;
        await store.SaveProposalAsync(proposal, ct);
        if (atFinish && comments is not null)
        {
            var diff = proposal.Diff.Length <= 12_000 ? proposal.Diff : proposal.Diff[..12_000] + "\n... (truncated; the whole proposal is on the card's Grill tab)";
            await comments.CreateAsync(card.Id, new CreateCardDiscussionRequest(
                $"Grill \"{session?.Topic}\": the final proposal was accepted automatically at Finish by {viewer} (revision {updated.RevisionCount}).\n\n```diff\n{diff}\n```",
                "antiphon"), ct);
        }

        var told = new JsonObject
        {
            ["type"] = "proposal", ["proposal"] = proposal.Id.ToString(), ["status"] = "accepted", ["edited"] = edited, ["revision"] = updated.RevisionCount,
        };
        if (atFinish)
        {
            told["atFinish"] = true;
            told["note"] = proposal.ResolutionNote;
        }

        await TellAgentAsync(card.Id, session, viewer, told, ct);
        if (session is not null)
            await MarkReviewQuestionAsync(session, proposal, ct);
        return ProposalDto(proposal, updated.Description);
    }

    public async Task<CardChangeProposalDto> RejectAsync(Guid cardId, Guid proposalId, string viewer, CardChangeProposalDecisionRequest request, CancellationToken ct)
    {
        var (proposal, session) = await OpenProposalAsync(cardId, proposalId, viewer, ct);
        var card = await cards.GetByIdAsync(cardId, ct);
        proposal.Status = CardChangeProposal.Rejected;
        proposal.ResolvedBy = viewer;
        proposal.ResolvedAt = time.GetUtcNow().UtcDateTime;
        proposal.ResolutionNote = Trim(request.Reason, 4000);
        await store.SaveProposalAsync(proposal, ct);
        await TellAgentAsync(cardId, session, viewer, new JsonObject
        {
            ["type"] = "proposal", ["proposal"] = proposal.Id.ToString(), ["status"] = "rejected", ["reason"] = proposal.ResolutionNote,
        }, ct);
        if (session is not null)
            await MarkReviewQuestionAsync(session, proposal, ct);
        return ProposalDto(proposal, card.Description);
    }

    private async Task<(CardChangeProposal, CardGrillSession?)> OpenProposalAsync(Guid cardId, Guid proposalId, string viewer, CancellationToken ct)
    {
        var proposal = await store.GetProposalAsync(cardId, proposalId, ct) ?? throw new NotFoundException("Card proposal", proposalId);
        if (proposal.Status != CardChangeProposal.Proposed)
            throw new ConflictException($"The proposal is already {proposal.Status}.", "card_proposal_resolved");
        CardGrillSession? session = null;
        if (proposal.SessionId is { } sessionId)
        {
            session = await store.GetSessionAsync(cardId, sessionId, ct);
            if (session is not null && !CanSettle(session, viewer))
                throw new ForbiddenException($"Only the grill's owner ({session.Owner}) or decider accepts or rejects its proposals.", "card_proposal_forbidden");
        }

        return (proposal, session);
    }

    // A change the agent must hear about: through the session's queue when there is one (replayed if no agent is attached).
    private async Task TellAgentAsync(Guid cardId, CardGrillSession? session, string viewer, JsonObject action, CancellationToken ct)
    {
        if (session is not null)
        {
            await SendCoreAsync(cardId, session.Id, viewer, [action], ct);
            return;
        }

        var card = await cards.GetByIdAsync(cardId, ct);
        await agent.TryNotifyAsync(cardId, $"[card] {card.Identifier}: {GrillPatch.SerializeCompact(action)}", ct);
    }

    private static CardChangeProposalDto ProposalDto(CardChangeProposal p, string currentDescription)
    {
        var (_, added, removed) = CardTextDiff.Lines(p.BaseDescription, p.ProposedDescription);
        return new CardChangeProposalDto(p.Id, p.CardId, p.SessionId, p.Status, p.Checkpoint, p.ProposedTitle, p.BaseDescription, p.ProposedDescription,
            p.Diff, added, removed, p.Status == CardChangeProposal.Proposed && p.BaseDescription != currentDescription, p.Reason, p.DesignDoc, p.ProposedBy,
            p.CreatedAt, p.ResolvedBy, p.ResolvedAt, p.ResolutionNote, p.RevisionNumber);
    }

    // ---- asks (GitHub #183) ----

    /// <summary>
    /// GitHub #183: one ask per newly added round of questions for each named person, through the ask port: each option is an
    /// action, and answering it records that person's answer here. A failure is logged; the grill goes on without the ask.
    /// </summary>
    private async Task OpenQuestionAsksAsync(string cardIdentifier, CardGrillSession session, JsonObject state, IReadOnlySet<string> ids,
        IReadOnlyList<string> people, string viewer, CancellationToken ct)
    {
        if (asks is null || askSettings?.Value.Enabled != true || ids.Count == 0 || people.Count == 0)
            return;
        var questions = (state["questions"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(q => GrillPatch.Str(q["id"]) is { } id && ids.Contains(id))
            .Select(q => new AskQuestion(GrillPatch.Str(q["id"])!, GrillPatch.Str(q["title"]) ?? "",
                (q["options"] as JsonArray ?? []).OfType<JsonObject>()
                    .Select(o => new AskQuestionOption(GrillPatch.Str(o["k"]) ?? "", GrillPatch.Str(o["text"]) ?? ""))
                    .Where(o => o.Key.Length > 0).ToList()))
            .ToList();
        if (questions.Count == 0)
            return;
        var body = new StringBuilder();
        foreach (var q in questions)
        {
            body.Append("- **").Append(q.Id).Append("** ").Append(q.Title).Append('\n');
            foreach (var o in q.Options)
                body.Append("  - ").Append(o.Key).Append(": ").Append(o.Text).Append('\n');
        }

        body.Append("\n[Open the grill](").Append(PageUrl(session.CardId, session.Id)).Append(')');
        var round = string.Join(",", questions.Select(q => q.Id));
        var roundKey = round.Length <= 200 ? round : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(round)))[..32];
        foreach (var person in people)
        {
            try
            {
                await asks.OpenAsync(new OpenAskRequest(
                    AskKinds.CardQuestion, "card-grill", session.Id.ToString("D"), PageUrl(session.CardId, session.Id),
                    $"{cardIdentifier}: {questions.Count} question{(questions.Count == 1 ? "" : "s")} on \"{session.Topic}\"", body.ToString(),
                    AskActions.CardQuestions(questions), [new AskRecipientDto(person, "named on the grill")],
                    $"card-question:{session.Id:D}:{roundKey}:{person.ToLowerInvariant()}", viewer, AllowsPrompt: true,
                    new Dictionary<string, string?>
                    {
                        ["cardId"] = session.CardId.ToString("D"), ["sessionId"] = session.Id.ToString("D"), ["questions"] = round,
                    }), ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning(e, "Could not open the ask for {Person} on grill {Session}", person, session.Id);
            }
        }
    }

    // ---- inbox ----

    public async Task<IReadOnlyList<InboxItemDto>> InboxAsync(string viewer, bool unreadOnly, int? limit, CancellationToken ct) =>
        (await inbox.ListAsync(viewer, unreadOnly, Math.Clamp(limit ?? 100, 1, 500), ct))
            .Select(i => new InboxItemDto(i.Id, i.Kind, i.Title, i.Body, i.Link, i.CardId, i.SourceId, i.CreatedAt, i.ReadAt)).ToList();

    public async Task MarkReadAsync(Guid id, string viewer, CancellationToken ct)
    {
        if (!await inbox.MarkReadAsync(id, viewer, time.GetUtcNow().UtcDateTime, ct))
            throw new NotFoundException("Inbox item", id);
    }

    private InboxItem Item(string recipient, string kind, string title, string? body, string? link, Guid cardId, Guid sourceId) => new()
    {
        Id = Guid.NewGuid(), Recipient = recipient, Kind = kind, Title = Trim(title, 500)!, Body = Trim(body, 4000), Link = link, CardId = cardId,
        SourceId = sourceId, CreatedAt = time.GetUtcNow().UtcDateTime,
    };

    // ---- helpers ----

    internal async Task<CardGrillSession> ViewableAsync(Guid cardId, Guid sessionId, string viewer, CancellationToken ct)
    {
        var session = await LoadAsync(cardId, sessionId, ct);
        if (!CanView(session, viewer))
            throw new NotFoundException("Grill session", sessionId);
        return session;
    }

    private async Task<CardGrillSession> LoadAsync(Guid cardId, Guid sessionId, CancellationToken ct) =>
        await store.GetSessionAsync(cardId, sessionId, ct) ?? throw new NotFoundException("Grill session", sessionId);

    private static bool CanView(CardGrillSession session, string viewer)
    {
        var people = People(session);
        return people.Count == 0 || people.Any(p => Same(p, viewer)) || Same(session.Owner, viewer)
            || (session.Decider is { } d && Same(d, viewer)) || Same(session.CreatedBy, viewer);
    }

    private static bool CanSettle(CardGrillSession session, string viewer) =>
        Same(session.Owner, viewer) || (session.Decider is { } d && Same(d, viewer));

    private static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> People(CardGrillSession session) =>
        (JsonNode.Parse(session.PeopleJson) as JsonArray ?? []).Select(GrillPatch.Str).OfType<string>().ToList();

    private static IReadOnlySet<string> Reopened(CardGrillSession session, string viewer) =>
        ((JsonNode.Parse(session.ReopenedJson) as JsonObject)?[viewer.ToLowerInvariant()] as JsonArray ?? [])
        .Select(GrillPatch.Str).OfType<string>().ToHashSet(StringComparer.Ordinal);

    private static List<string> Logins(IReadOnlyList<string>? people) =>
        (people ?? []).SelectMany(p => p.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        .Select(p => p.TrimStart('@')).Where(p => p.Length is > 0 and <= 200).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static JsonObject State(CardGrillSession session) => JsonNode.Parse(session.StateJson) as JsonObject ?? new JsonObject();

    private static JsonObject? Parse(string json) => JsonNode.Parse(json) as JsonObject;

    private static HashSet<string> QuestionIds(JsonObject state) =>
        (state["questions"] as JsonArray ?? []).OfType<JsonObject>().Select(q => GrillPatch.Str(q["id"])).OfType<string>().ToHashSet(StringComparer.Ordinal);

    private static JsonObject FindQuestion(JsonObject state, string id) =>
        (state["questions"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(q => GrillPatch.Str(q["id"]) == id)
        ?? throw new NotFoundException("Grill question", id);

    private static string NextQuestionId(JsonArray questions)
    {
        var max = questions.OfType<JsonObject>().Select(q => GrillPatch.Str(q["id"]) ?? "")
            .Select(id => id.StartsWith('q') && int.TryParse(id[1..], out var n) ? n : 0).DefaultIfEmpty(0).Max();
        return "q" + (max + 1);
    }

    private static JsonObject PatchOrRefuse(JsonObject state, JsonNode patch, string iso)
    {
        try
        {
            return GrillPatch.Patch(state, patch, iso);
        }
        catch (GrillPatchException e)
        {
            throw new BadRequestException("patch rejected (state unchanged): " + e.Message, "grill_patch_rejected");
        }
    }

    private static JsonObject AnswerAction(string question, JsonObject answer)
    {
        var action = new JsonObject { ["q"] = question, ["type"] = "answer" };
        foreach (var (k, v) in answer)
            action[k] = v?.DeepClone();
        return action;
    }

    /// <summary>The answer an action carries, in upstream's shape (kind, option, options, text) plus Antiphon's ranking.</summary>
    private static JsonObject AnswerFromAction(JsonObject action)
    {
        var answer = new JsonObject { ["kind"] = GrillPatch.Str(action["kind"]) ?? "option" };
        foreach (var key in new[] { "option", "options", "text", "ranking" })
            if (action[key] is { } value)
                answer[key] = value.DeepClone();
        return answer;
    }

    private static JsonObject AnswerOf(string? kind, string? option, IReadOnlyList<string>? options, string? text, IReadOnlyList<string>? ranking)
    {
        if (ranking is { Count: > 0 })
            return new JsonObject
            {
                ["kind"] = "text", ["text"] = string.Join(" > ", ranking), ["options"] = new JsonArray(ranking.Select(k => (JsonNode?)k).ToArray()),
                ["ranking"] = true,
            };
        var resolved = string.IsNullOrWhiteSpace(kind)
            ? options is { Count: > 0 } || !string.IsNullOrWhiteSpace(option) ? "option" : !string.IsNullOrWhiteSpace(text) ? "text" : null
            : kind.Trim();
        if (resolved is not ("accept" or "option" or "text"))
            throw new ValidationException("kind", "An answer is accept, option (with option or options), text, or a ranking.");
        var answer = new JsonObject { ["kind"] = resolved };
        if (options is { Count: > 0 })
            answer["options"] = new JsonArray(options.Select(k => (JsonNode?)k).ToArray());
        else if (!string.IsNullOrWhiteSpace(option))
            answer["option"] = option.Trim();
        if (!string.IsNullOrWhiteSpace(text))
            answer["text"] = text.Trim();
        if (resolved == "option" && answer["options"] is null && answer["option"] is null)
            throw new ValidationException("option", "An option answer names the option (or options).");
        if (resolved == "text" && answer["text"] is null)
            throw new ValidationException("text", "A text answer needs its text.");
        return answer;
    }

    private static string Text(string? text, string field)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ValidationException(field, "The text must not be empty.");
        if (text.Length > MaxTextLength)
            throw new ValidationException(field, $"The text is longer than {MaxTextLength} characters.");
        return text.Trim();
    }

    private static string? Trim(string? text, int max) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Length <= max ? text : text[..max];

    private static string Slug(string topic)
    {
        var slug = new string(topic.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray());
        while (slug.Contains("--", StringComparison.Ordinal))
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        slug = slug.Trim('-');
        return slug.Length == 0 ? "grill" : slug.Length > 60 ? slug[..60].TrimEnd('-') : slug;
    }

    private string Iso() => GrillPatch.Now(time.GetUtcNow());

    private CardGrillSummaryDto Summary(CardGrillSession session, JsonObject state, IReadOnlyList<CardGrillAnswer> answers, IReadOnlyList<CardGrillEvent> events)
    {
        var questions = (state["questions"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var handled = GrillPatch.Handled(state);
        var disputed = questions.Count(q => Decide(q, answers.Where(a => a.QuestionId == GrillPatch.Str(q["id"])).ToList()).Disputed);
        return new CardGrillSummaryDto(session.Id, session.CardId, session.Topic, session.Owner, session.Decider, People(session), questions.Count,
            questions.Count(GrillPatch.IsOpen), questions.Count(q => GrillPatch.Str(q["status"]) == "answered"), disputed, handled, session.LastSeq,
            events.Count(e => e.DeliveredAt is null), state["finished"] is JsonObject, session.UpstreamCommit, session.CreatedAt,
            PageUrl(session.CardId, session.Id));
    }

    // ---- concurrency: one writer per session in this process, and a version check across processes ----

    private static async Task<T> WithGateAsync<T>(Guid sessionId, Func<Task<T>> work)
    {
        var gate = Gates.GetOrAdd(sessionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            return await work();
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(CardGrillSession Session, JsonObject State)> MutateAsync(Guid cardId, Guid sessionId,
        Func<CardGrillSession, JsonObject, Task<JsonObject>> change, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var session = await LoadAsync(cardId, sessionId, ct);
            var expected = session.Version;
            var next = await change(session, State(session));
            session.StateJson = next.ToJsonString();
            session.Version = expected + 1;
            session.UpdatedAt = time.GetUtcNow().UtcDateTime;
            if (await store.TryUpdateSessionAsync(session, expected, ct))
                return (session, next);
            if (attempt >= 4)
                throw new ConflictException("The grill changed while this write was applied; send it again.", "grill_session_busy");
        }
    }
}

internal static class GrillStringExtensions
{
    public static string? NullIfEmpty(this string text) => text.Length == 0 ? null : text;
}
