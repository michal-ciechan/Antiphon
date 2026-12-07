using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #182, Wanted 7: pages agents hand back for a card (a question schema, markdown or HTML), hosted at a link on the card,
/// versioned, behind sign-in. The content is served sandboxed (<see cref="AgentPageRenderer.ContentSecurityPolicy"/>) in a
/// sandboxed iframe and reaches Antiphon only through the bridge: an answer or a thread post (into the page's grill, recorded per
/// person) or a request for more information (to the card's agent). Visualize publishes the grill's visual here.
/// </summary>
public sealed partial class CardAgentPageService(ICardGrillStore store, CardGrillService grills, ICardAgentNotifier agent, CardService cards, TimeProvider time)
{
    public static string PageUrl(Guid cardId, string name) => $"/api/cards/{cardId}/agent-pages/{name}";

    public async Task<CardAgentPageDto> PublishAsync(Guid cardId, string viewer, CardAgentPageRequest request, CancellationToken ct)
    {
        var name = (request.Name ?? "").Trim().ToLowerInvariant();
        if (!NamePattern().IsMatch(name))
            throw new ValidationException(nameof(request.Name), "A page name is 1-100 characters of a-z, 0-9 and '-'.");
        var kind = (request.Kind ?? "").Trim().ToLowerInvariant();
        if (AgentPageRenderer.Problem(kind, request.Content ?? "") is { } problem)
            throw new ValidationException(nameof(request.Content), problem);
        await cards.GetByIdAsync(cardId, ct);
        if (request.SessionId is { } sessionId)
            await grills.ViewableAsync(cardId, sessionId, viewer, ct);
        var latest = await store.GetPageAsync(cardId, name, null, null, ct);
        var page = new CardAgentPage
        {
            Id = Guid.NewGuid(), CardId = cardId, SessionId = request.SessionId ?? latest?.SessionId, Name = name, Version = (latest?.Version ?? 0) + 1,
            Kind = kind, Title = string.IsNullOrWhiteSpace(request.Title) ? null : request.Title.Trim()[..Math.Min(300, request.Title.Trim().Length)],
            Content = request.Content!, CreatedBy = viewer, CreatedAt = time.GetUtcNow().UtcDateTime,
        };
        await store.AddPageAsync(page, ct);
        return Dtos(cardId, [page, .. await VersionsOfAsync(cardId, name, ct)]).Single();
    }

    public async Task<IReadOnlyList<CardAgentPageDto>> ListAsync(Guid cardId, CancellationToken ct)
    {
        await cards.GetByIdAsync(cardId, ct);
        return Dtos(cardId, await store.ListPagesAsync(cardId, ct));
    }

    /// <summary>The newest version per name, with the versions there are.</summary>
    public static IReadOnlyList<CardAgentPageDto> Dtos(Guid cardId, IEnumerable<CardAgentPage> pages) =>
        pages.GroupBy(p => p.Name).Select(g =>
        {
            var newest = g.OrderByDescending(p => p.Version).First();
            return new CardAgentPageDto(newest.Name, newest.Version, newest.Kind, newest.Title, newest.SessionId, newest.CreatedBy, newest.CreatedAt,
                PageUrl(cardId, newest.Name), g.Select(p => p.Version).Distinct().OrderByDescending(v => v).ToList());
        }).OrderBy(p => p.Name, StringComparer.Ordinal).ToList();

    /// <summary>The host page: title, version picker, the sandboxed frame and the bridge relay.</summary>
    public async Task<string> HostAsync(Guid cardId, string name, int? version, CancellationToken ct)
    {
        var page = await GetAsync(cardId, name, version, ct);
        var versions = (await VersionsOfAsync(cardId, page.Name, ct)).Select(p => p.Version).ToList();
        var url = PageUrl(cardId, page.Name);
        return AgentPageRenderer.Host(page.Title ?? page.Name, page.Version, $"{url}/content?v={page.Version}", $"{url}/bridge", versions);
    }

    /// <summary>The sandboxed content of one version (served with <see cref="AgentPageRenderer.ContentSecurityPolicy"/>).</summary>
    public async Task<string> ContentAsync(Guid cardId, string name, int? version, CancellationToken ct)
    {
        var page = await GetAsync(cardId, name, version, ct);
        return AgentPageRenderer.Content(page.Kind, page.Content, page.Title);
    }

    /// <summary>The grill's visual (upstream <c>/visual</c>): the newest <c>visual</c> page of the session, or null.</summary>
    public async Task<string?> VisualAsync(Guid cardId, Guid sessionId, string viewer, CancellationToken ct)
    {
        await grills.ViewableAsync(cardId, sessionId, viewer, ct);
        var page = await store.GetPageAsync(cardId, "visual", null, sessionId, ct);
        return page is null ? null : AgentPageRenderer.Content(page.Kind, page.Content, page.Title);
    }

    /// <summary>
    /// One bridge message from a sandboxed page: an answer or a thread post goes into the page's grill as that person's send; a
    /// request for more information goes to the card's agent (through the grill when the page has one, so it queues).
    /// </summary>
    public async Task<CardAgentPageBridgeResultDto> BridgeAsync(Guid cardId, string name, string viewer, CardAgentPageBridgeRequest request, CancellationToken ct)
    {
        if (!AgentPageRenderer.BridgeTypes.Contains(request.Type))
            throw new ValidationException(nameof(request.Type), $"The bridge takes {string.Join(", ", AgentPageRenderer.BridgeTypes)}.");
        if (request.Text is { Length: > CardGrillService.MaxTextLength })
            throw new ValidationException(nameof(request.Text), "The text is too long.");
        var page = await GetAsync(cardId, name, request.Version, ct);
        if (page.SessionId is { } sessionId)
        {
            var source = new JsonObject { ["page"] = page.Name, ["version"] = page.Version };
            CardGrillSendResultDto sent;
            if (request.Type == "answer")
            {
                if (string.IsNullOrWhiteSpace(request.Question) || request.Answer is null)
                    throw new ValidationException(nameof(request.Answer), "An answer names its question and carries the answer.");
                var answer = request.Answer;
                var ranking = answer["ranking"] as JsonArray;
                sent = await grills.AnswerAsync(cardId, sessionId, viewer, new CardGrillAnswerRequest(
                    request.Question,
                    ranking is null ? GrillPatch.Str(answer["kind"]) : null,
                    GrillPatch.Str(answer["option"]),
                    (answer["options"] as JsonArray)?.Select(GrillPatch.Str).OfType<string>().ToList(),
                    GrillPatch.Str(answer["text"]),
                    ranking?.Select(GrillPatch.Str).OfType<string>().ToList()), ct);
            }
            else if (request.Type == "thread" && !string.IsNullOrWhiteSpace(request.Question))
            {
                sent = await grills.ThreadAsync(cardId, sessionId, request.Question, viewer, new CardGrillThreadRequest(request.Text ?? "", AskAgent: false), ct);
            }
            else
            {
                if (string.IsNullOrWhiteSpace(request.Text))
                    throw new ValidationException(nameof(request.Text), "Say what you would like to know.");
                var info = new JsonObject { ["type"] = "info", ["text"] = request.Text.Trim(), ["source"] = source };
                if (!string.IsNullOrWhiteSpace(request.Question))
                    info["q"] = request.Question;
                await grills.ViewableAsync(cardId, sessionId, viewer, ct);
                sent = await grills.SendCoreAsync(cardId, sessionId, viewer, [info], ct);
            }

            return new CardAgentPageBridgeResultDto(sent.Ok, sent.Delivered, sent.Seq);
        }

        if (string.IsNullOrWhiteSpace(request.Text) && request.Answer is null)
            throw new ValidationException(nameof(request.Text), "The message is empty.");
        var card = await cards.GetByIdAsync(cardId, ct);
        var payload = new JsonObject
        {
            ["type"] = request.Type, ["by"] = viewer, ["question"] = request.Question, ["text"] = request.Text, ["answer"] = request.Answer?.DeepClone(),
        };
        var delivered = await agent.TryNotifyAsync(cardId,
            $"[agent page] {card.Identifier} page \"{page.Name}\" v{page.Version}: {GrillPatch.SerializeCompact(payload)}", ct);
        return new CardAgentPageBridgeResultDto(true, delivered is not null, null);
    }

    private async Task<CardAgentPage> GetAsync(Guid cardId, string name, int? version, CancellationToken ct) =>
        await store.GetPageAsync(cardId, name.Trim().ToLowerInvariant(), version, null, ct)
        ?? throw new NotFoundException("Agent page", version is null ? name : $"{name} v{version}");

    private async Task<IReadOnlyList<CardAgentPage>> VersionsOfAsync(Guid cardId, string name, CancellationToken ct) =>
        (await store.ListPagesAsync(cardId, ct)).Where(p => p.Name == name).ToList();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,99}$")]
    private static partial Regex NamePattern();
}
