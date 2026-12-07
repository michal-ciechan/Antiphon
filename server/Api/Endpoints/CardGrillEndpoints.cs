using System.Text;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>
/// GitHub #182: grilling questionnaires on cards (docs/features/016-card-grill/design.md). Card routes take the card as
/// <see cref="CardEndpoints"/> does (CARD-0042, its alias or guid). The page routes host grill-with-ui's page.html,
/// unmodified, under <c>/api/cards/{id}/grill/{sessionId}/page</c>, so it sits behind Antiphon sign-in; its fetches of
/// <c>/state</c>, <c>/listener</c>, <c>/send</c>, <c>/theme</c> and <c>/visual</c> are mapped under that base by the adapter
/// script (GrillUpstream.RenderPage) and answered here in upstream's shapes.
/// </summary>
public static class CardGrillEndpoints
{
    private const int MaxBody = 1024 * 1024;

    public static void MapCardGrillEndpoints(this WebApplication app)
    {
        var cards = app.MapGroup("/api/cards").WithTags("Card grill");

        // ---- sessions ----
        cards.MapPost("/{id}/grill", async (string id, StartCardGrillRequest request, HttpContext http, CardGrillService grills, ReviewViewer viewer,
            CancellationToken ct) =>
        {
            var started = await grills.StartAsync(await CardAsync(http, id, ct), request, viewer.Login, ct);
            return Results.Created(started.StatusUrl, started);
        });
        cards.MapGet("/{id}/grill", async (string id, HttpContext http, CardGrillService grills, ReviewViewer viewer, CancellationToken ct) =>
            Results.Ok(await grills.ListAsync(await CardAsync(http, id, ct), viewer.Login, ct)));
        cards.MapGet("/{id}/grill/{sessionId:guid}", async (string id, Guid sessionId, HttpContext http, CardGrillService grills, ReviewViewer viewer,
            CancellationToken ct) =>
        {
            NoStore(http);
            return Results.Ok(await grills.StatusAsync(await CardAsync(http, id, ct), sessionId, viewer.Login, ct));
        });
        // The agent's only way to write the state: upstream's patch rules, one short line back.
        cards.MapPost("/{id}/grill/{sessionId:guid}/patch", async (string id, Guid sessionId, HttpContext http, CardGrillService grills, ReviewViewer viewer,
            CancellationToken ct) =>
        {
            var body = await ReadBodyAsync(http, ct);
            if (body is null)
                return TooLarge();
            return Results.Ok(await grills.PatchAsync(await CardAsync(http, id, ct), sessionId, body, viewer.Login, ct));
        });
        cards.MapGet("/{id}/grill/{sessionId:guid}/pending", async (string id, Guid sessionId, HttpContext http, CardGrillService grills, ReviewViewer viewer,
            CancellationToken ct) =>
        {
            NoStore(http);
            return Results.Ok(await grills.PendingAsync(await CardAsync(http, id, ct), sessionId, viewer.Login, ct));
        });
        cards.MapPost("/{id}/grill/{sessionId:guid}/resume", async (string id, Guid sessionId, HttpContext http, CardGrillService grills, ReviewViewer viewer,
            CancellationToken ct) =>
            Results.Ok(new { delivered = await grills.ResumeAsync(await CardAsync(http, id, ct), sessionId, viewer.Login, ct) }));
        cards.MapPost("/{id}/grill/{sessionId:guid}/answers", async (string id, Guid sessionId, CardGrillAnswerRequest request, HttpContext http,
            CardGrillService grills, ReviewViewer viewer, CancellationToken ct) =>
            Results.Ok(await grills.AnswerAsync(await CardAsync(http, id, ct), sessionId, viewer.Login, request, ct)));
        cards.MapPost("/{id}/grill/{sessionId:guid}/questions", async (string id, Guid sessionId, CardGrillQuestionRequest request, HttpContext http,
            CardGrillService grills, ReviewViewer viewer, CancellationToken ct) =>
            Results.Ok(await grills.AddQuestionAsync(await CardAsync(http, id, ct), sessionId, viewer.Login, request, ct)));
        cards.MapPost("/{id}/grill/{sessionId:guid}/questions/{questionId}/thread", async (string id, Guid sessionId, string questionId,
            CardGrillThreadRequest request, HttpContext http, CardGrillService grills, ReviewViewer viewer, CancellationToken ct) =>
            Results.Ok(await grills.ThreadAsync(await CardAsync(http, id, ct), sessionId, questionId, viewer.Login, request, ct)));
        cards.MapPost("/{id}/grill/{sessionId:guid}/questions/{questionId}/settle", async (string id, Guid sessionId, string questionId,
            CardGrillSettleRequest request, HttpContext http, CardGrillService grills, ReviewViewer viewer, CancellationToken ct) =>
            Results.Ok(await grills.SettleAsync(await CardAsync(http, id, ct), sessionId, questionId, viewer.Login, request, ct)));
        cards.MapPost("/{id}/grill/{sessionId:guid}/questions/{questionId}/options", async (string id, Guid sessionId, string questionId,
            CardGrillOptionRequest request, HttpContext http, CardGrillService grills, ReviewViewer viewer, CancellationToken ct) =>
            Results.Ok(await grills.AddOptionAsync(await CardAsync(http, id, ct), sessionId, questionId, viewer.Login, request, ct)));
        cards.MapPost("/{id}/grill/{sessionId:guid}/questions/{questionId}/reopen", async (string id, Guid sessionId, string questionId,
            HttpContext http, CardGrillService grills, ReviewViewer viewer, CancellationToken ct) =>
        {
            await grills.ReopenSkippedAsync(await CardAsync(http, id, ct), sessionId, questionId, viewer.Login, ct);
            return Results.Ok(new { ok = true });
        });
        cards.MapPost("/{id}/grill/{sessionId:guid}/propose", async (string id, Guid sessionId, HttpContext http, CardGrillService grills,
            ReviewViewer viewer, CancellationToken ct) =>
            Results.Ok(await grills.RequestProposalAsync(await CardAsync(http, id, ct), sessionId, viewer.Login, ct)));

        // ---- the hosted page (upstream page.html and the routes it calls) ----
        cards.MapGet("/{id}/grill/{sessionId:guid}/page", async (string id, Guid sessionId, HttpContext http, CardGrillService grills, ReviewViewer viewer,
            CancellationToken ct) =>
        {
            NoStore(http);
            return Results.Content(await grills.PageHtmlAsync(await CardAsync(http, id, ct), sessionId, viewer.Login, ct), "text/html; charset=utf-8");
        });
        cards.MapGet("/{id}/grill/{sessionId:guid}/page/state", async (string id, Guid sessionId, HttpContext http, CardGrillService grills,
            ReviewViewer viewer, CancellationToken ct) =>
        {
            NoStore(http);
            return Results.Content(await grills.PageStateAsync(await CardAsync(http, id, ct), sessionId, viewer.Login, ct), "application/json");
        });
        cards.MapGet("/{id}/grill/{sessionId:guid}/page/listener", async (string id, Guid sessionId, HttpContext http, CardGrillService grills,
            ReviewViewer viewer, CancellationToken ct) =>
        {
            NoStore(http);
            return Results.Ok(await grills.ListenerAsync(await CardAsync(http, id, ct), sessionId, viewer.Login, ct));
        });
        cards.MapPost("/{id}/grill/{sessionId:guid}/page/send", async (string id, Guid sessionId, HttpContext http, CardGrillService grills,
            ReviewViewer viewer, CancellationToken ct) =>
        {
            if (CrossOrigin(http))
                return Error(403, "cross-origin request rejected");
            var body = await ReadBodyAsync(http, ct);
            if (body is null)
                return TooLarge();
            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(body);
            }
            catch (System.Text.Json.JsonException)
            {
                return Error(400, "body must be JSON");
            }

            try
            {
                var sent = await grills.SendAsync(await CardAsync(http, id, ct), sessionId, viewer.Login, parsed, ct);
                return Results.Ok(new { ok = sent.Ok, seq = sent.Seq, delivered = sent.Delivered });
            }
            catch (GrillSendRefusedException e)
            {
                return Error(e.StatusCode, e.Message);
            }
        });
        cards.MapPost("/{id}/grill/{sessionId:guid}/page/theme", async (string id, Guid sessionId, HttpContext http, CardGrillService grills,
            ReviewViewer viewer, CancellationToken ct) =>
        {
            if (CrossOrigin(http))
                return Error(403, "cross-origin request rejected");
            await grills.ViewableAsync(await CardAsync(http, id, ct), sessionId, viewer.Login, ct);
            var body = await ReadBodyAsync(http, ct);
            try
            {
                grills.SetTheme(viewer.Login, body is null ? null : JsonNode.Parse(body));
                return Results.Ok(new { ok = true });
            }
            catch (Exception e) when (e is GrillSendRefusedException or System.Text.Json.JsonException)
            {
                return Error(400, "theme must be system, light or dark");
            }
        });
        // The visual (Visualize) is the session's newest agent page named "visual", sandboxed like upstream's /visual.
        cards.MapGet("/{id}/grill/{sessionId:guid}/page/visual", async (string id, Guid sessionId, HttpContext http, CardAgentPageService pages,
            ReviewViewer viewer, CancellationToken ct) =>
        {
            NoStore(http);
            var html = await pages.VisualAsync(await CardAsync(http, id, ct), sessionId, viewer.Login, ct);
            if (html is null)
                return Error(404, "no visual");
            Sandbox(http);
            return Results.Content(html, "text/html; charset=utf-8");
        });

        // ---- the card's Decisions section and proposed card changes ----
        cards.MapGet("/{id}/decisions", async (string id, HttpContext http, CardGrillService grills, CancellationToken ct) =>
            Results.Ok(await grills.DecisionsAsync(await CardAsync(http, id, ct), ct)));
        cards.MapGet("/{id}/proposals", async (string id, HttpContext http, CardGrillService grills, CancellationToken ct) =>
            Results.Ok(await grills.ProposalsAsync(await CardAsync(http, id, ct), ct)));
        cards.MapPost("/{id}/proposals", async (string id, CardChangeProposalRequest request, HttpContext http, CardGrillService grills, ReviewViewer viewer,
            CancellationToken ct) =>
        {
            var cardId = await CardAsync(http, id, ct);
            var proposal = await grills.ProposeAsync(cardId, viewer.Login, request, ct);
            return Results.Created($"/api/cards/{cardId}/proposals/{proposal.Id}", proposal);
        });
        cards.MapGet("/{id}/proposals/{proposalId:guid}", async (string id, Guid proposalId, HttpContext http, CardGrillService grills, CancellationToken ct) =>
            Results.Ok(await grills.ProposalAsync(await CardAsync(http, id, ct), proposalId, ct)));
        cards.MapPost("/{id}/proposals/{proposalId:guid}/accept", async (string id, Guid proposalId, CardChangeProposalDecisionRequest request,
            HttpContext http, CardGrillService grills, ReviewViewer viewer, CancellationToken ct) =>
            Results.Ok(await grills.AcceptAsync(await CardAsync(http, id, ct), proposalId, viewer.Login, request, ct)));
        cards.MapPost("/{id}/proposals/{proposalId:guid}/reject", async (string id, Guid proposalId, CardChangeProposalDecisionRequest request,
            HttpContext http, CardGrillService grills, ReviewViewer viewer, CancellationToken ct) =>
            Results.Ok(await grills.RejectAsync(await CardAsync(http, id, ct), proposalId, viewer.Login, request, ct)));

        // ---- the agent UI surface ----
        cards.MapGet("/{id}/agent-pages", async (string id, HttpContext http, CardAgentPageService pages, CancellationToken ct) =>
            Results.Ok(await pages.ListAsync(await CardAsync(http, id, ct), ct)));
        cards.MapPost("/{id}/agent-pages", async (string id, CardAgentPageRequest request, HttpContext http, CardAgentPageService pages, ReviewViewer viewer,
            CancellationToken ct) =>
        {
            var published = await pages.PublishAsync(await CardAsync(http, id, ct), viewer.Login, request, ct);
            return Results.Created(published.Url, published);
        });
        cards.MapGet("/{id}/agent-pages/{name}", async (string id, string name, int? v, HttpContext http, CardAgentPageService pages, CancellationToken ct) =>
        {
            NoStore(http);
            return Results.Content(await pages.HostAsync(await CardAsync(http, id, ct), name, v, ct), "text/html; charset=utf-8");
        });
        cards.MapGet("/{id}/agent-pages/{name}/content", async (string id, string name, int? v, HttpContext http, CardAgentPageService pages,
            CancellationToken ct) =>
        {
            NoStore(http);
            var html = await pages.ContentAsync(await CardAsync(http, id, ct), name, v, ct);
            Sandbox(http);
            return Results.Content(html, "text/html; charset=utf-8");
        });
        cards.MapPost("/{id}/agent-pages/{name}/bridge", async (string id, string name, CardAgentPageBridgeRequest request, HttpContext http,
            CardAgentPageService pages, ReviewViewer viewer, CancellationToken ct) =>
        {
            if (CrossOrigin(http))
                return Error(403, "cross-origin request rejected");
            return Results.Ok(await pages.BridgeAsync(await CardAsync(http, id, ct), name, viewer.Login, request, ct));
        });

        // ---- the skill and its upstream ----
        var grill = app.MapGroup("/api/card-grill").WithTags("Card grill");
        grill.MapGet("/skill", () => Results.Text(
            GrillAdapterNotes.Text + "\n\n---\n\n" + GrillUpstream.ReadText("SKILL.md") + "\n\n---\n\n" + GrillUpstream.ReadText("visual-brief.md"),
            "text/markdown; charset=utf-8"));
        grill.MapGet("/upstream", async (bool? check, HttpContext http, CardGrillUpstreamService upstream, CancellationToken ct) =>
        {
            NoStore(http);
            return Results.Ok(await upstream.StatusAsync(check ?? false, ct));
        });

        // ---- the inbox ----
        var inbox = app.MapGroup("/api/inbox").WithTags("Inbox");
        inbox.MapGet("/", async (bool? unread, int? limit, HttpContext http, CardGrillService grills, ReviewViewer viewer, CancellationToken ct) =>
        {
            NoStore(http);
            return Results.Ok(await grills.InboxAsync(viewer.Login, unread ?? false, limit, ct));
        });
        inbox.MapPost("/{itemId:guid}/read", async (Guid itemId, CardGrillService grills, ReviewViewer viewer, CancellationToken ct) =>
        {
            await grills.MarkReadAsync(itemId, viewer.Login, ct);
            return Results.Ok(new { ok = true });
        });
    }

    private static Task<Guid> CardAsync(HttpContext http, string id, CancellationToken ct) =>
        CardEndpoints.ResolveAsync(http, id, http.RequestServices.GetRequiredService<CardService>(),
            http.RequestServices.GetRequiredService<AgentTaskService>(), ct);

    private static void NoStore(HttpContext http) => http.Response.Headers.CacheControl = "no-store";

    // Upstream's /visual header plus a strict policy: the content never runs with Antiphon's origin, wherever it is opened.
    private static void Sandbox(HttpContext http)
    {
        http.Response.Headers.ContentSecurityPolicy = AgentPageRenderer.ContentSecurityPolicy;
        http.Response.Headers.XContentTypeOptions = "nosniff";
    }

    // Upstream refuses the sandboxed visual's opaque "null" origin on its POST routes; so does the adapter.
    private static bool CrossOrigin(HttpContext http) =>
        http.Request.Headers.Origin.FirstOrDefault() is { } origin && string.Equals(origin, "null", StringComparison.OrdinalIgnoreCase);

    private static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

    private static IResult TooLarge() => Error(413, "request body too large (limit 1 MB)");

    private static async Task<string?> ReadBodyAsync(HttpContext http, CancellationToken ct)
    {
        if (http.Request.ContentLength > MaxBody)
            return null;
        using var reader = new StreamReader(http.Request.Body, Encoding.UTF8);
        var buffer = new char[MaxBody + 1];
        var read = 0;
        while (read <= MaxBody)
        {
            var n = await reader.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct);
            if (n == 0)
                break;
            read += n;
        }

        return read > MaxBody ? null : new string(buffer, 0, read);
    }
}
