using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Endpoints;

public static class CardEndpoints
{
    /// <summary>
    /// Every route here takes <c>{id}</c> as a STRING, not <c>{id:guid}</c>, and resolves it
    /// through <see cref="CardService.ResolveCardIdAsync"/> first.
    /// </summary>
    /// <remarks>
    /// The precedent and the argument are <see cref="AgentTaskEndpoints"/>': the id a caller SEES
    /// must be the id the API TAKES. A card is called CARD-0051 in commit messages, docs, the UI
    /// and every conversation about it; its guid appears nowhere a human reads. A separate
    /// resolve-then-act endpoint would put back exactly the round trip this removes.
    ///
    /// <para>What the <c>:guid</c> constraint bought was an automatic 404 on garbage. The resolver
    /// answers 422 instead, naming the forms it accepts — the same protection with a message.</para>
    /// </remarks>
    public static void MapCardEndpoints(this WebApplication app)
    {
        var cards = app.MapGroup("/api/cards")
            .WithTags("Cards");

        // Registered before /{id} for readers, not for the router: a literal segment outranks a
        // route parameter regardless of order. If that ever stopped being true the resolver's 422
        // arm catches it — "limits" is not identifier-shaped — rather than reporting "no such card".
        cards.MapGet("/limits", () => Results.Ok(new CardLimitsDto(
            CardService.MaxTitleLength,
            CardService.MaxDescriptionLength,
            CardService.MaxReasonLength,
            CardService.MaxActorLength,
            Enum.GetNames<CardImportance>(),
            Enum.GetNames<CardUrgency>(),
            CardService.MaxAliasLength,
            CardService.MaxAliasWords)));

        cards.MapGet("/review-publications", async (Guid boardId, AttentionService service, CancellationToken ct) =>
            Results.Ok(await service.CardPublicationsAsync(boardId, ct)));

        cards.MapGet("/", async (
            DateTime? updatedSince,
            CardStatus? status,
            Guid? boardId,
            int? limit,
            string? pageToken,
            bool? includeArchived,
            CardService service,
            CancellationToken cancellationToken) =>
        {
            if (updatedSince is null && status is null && boardId is null)
            {
                throw new BadRequestException(
                    "At least one of updatedSince, status, or boardId is required.");
            }

            return Results.Ok(await service.GetSummaryAsync(updatedSince, status, boardId, cancellationToken,
                limit, pageToken, includeArchived ?? false));
        });

        cards.MapGet("/search", async (
            string? q,
            Guid? boardId,
            CardStatus? status,
            int? limit,
            string? pageToken,
            bool? includeArchived,
            CardService service,
            CancellationToken cancellationToken) =>
            Results.Ok(await service.SearchAsync(q, status, boardId, limit, pageToken,
                includeArchived ?? false, cancellationToken)));

        cards.MapGet("/{id}", async (
            string id,
            HttpContext http,
            CardService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, service, tasks, cancellationToken);
            return Results.Ok(await service.GetByIdAsync(cardId, cancellationToken));
        });

        // The whole of one piece of work: the card, its plans, its tasks and its commits. Read-only
        // and additive — no existing route's shape changes, and the assembly is a projection over
        // records that already exist rather than a new one (mobile-thread spec §D2).
        cards.MapGet("/{id}/thread", async (
            string id,
            HttpContext http,
            CardService cardService,
            CardThreadService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, cardService, tasks, cancellationToken);
            return Results.Ok(await service.GetAsync(cardId, cancellationToken));
        });

        // GitHub #235: the card's human owner (null or blank clears it).
        cards.MapPut("/{id}/owner", async (
            string id,
            SetCardOwnerRequest request,
            HttpContext http,
            CardService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, service, tasks, cancellationToken);
            return Results.Ok(await service.SetOwnerAsync(cardId, request.OwnerLogin, cancellationToken));
        });

        cards.MapPatch("/{id}", async (
            string id,
            MoveCardRequest request,
            HttpContext http,
            CardService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, service, tasks, cancellationToken);
            return Results.Ok(await service.MoveAsync(cardId, request, cancellationToken, PersonRequest.SignedInAs(http)));
        });

        // Separate from PATCH /{id}, which is move-only: one verb that both moves and rewrites
        // invites partial-intent bugs, and the two have different concurrency stories.
        cards.MapPatch("/{id}/content", async (
            string id,
            HttpContext http,
            CardService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var request = await CardFileRequestReader.ReadAsync<UpdateCardContentRequest>(http, cancellationToken);
            var cardId = await ResolveAsync(http, id, service, tasks, cancellationToken);
            return Results.Ok(await service.UpdateContentAsync(cardId, request, cancellationToken, PersonRequest.SignedInAs(http)));
        });

        // Relative placement inside the column (CARD-0098). Separate from PATCH /{id} (move) and
        // PATCH /{id}/content (text/axes): a drag is neither a column change nor a correction.
        cards.MapPatch("/{id}/position", async (
            string id,
            PlaceCardRequest request,
            HttpContext http,
            CardService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, service, tasks, cancellationToken);
            return Results.Ok(await service.PlaceAsync(cardId, request, cancellationToken, PersonRequest.SignedInAs(http)));
        });

        cards.MapGet("/{id}/private-notes", async (string id, HttpContext http, CardService service,
            AgentTaskService tasks, CancellationToken cancellationToken) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            http.Response.OnStarting(() => { http.Response.Headers.CacheControl = "no-store"; return Task.CompletedTask; });
            int? revision = null;
            if (http.Request.Query.TryGetValue("revisionNumber", out var values))
            {
                if (values.Count != 1 || string.IsNullOrEmpty(values[0])
                    || !System.Text.RegularExpressions.Regex.IsMatch(values[0]!, "^-?[0-9]+$")
                    || !int.TryParse(values[0], System.Globalization.NumberStyles.AllowLeadingSign,
                        System.Globalization.CultureInfo.InvariantCulture, out var number))
                    throw new BadRequestException("revisionNumber must be one base-10 integer.");
                revision = number;
            }
            var cardId = await ResolveAsync(http, id, service, tasks, cancellationToken);
            return Results.Ok(await service.GetPrivateNotesAsync(cardId, revision, cancellationToken));
        });

        cards.MapGet("/{id}/revisions", async (
            string id,
            HttpContext http,
            CardService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, service, tasks, cancellationToken);
            return Results.Ok(await service.GetRevisionsAsync(cardId, cancellationToken));
        });

        cards.MapPost("/{id}/spawn", async (
            string id,
            SpawnCardRequest request,
            HttpContext http,
            CardService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, service, tasks, cancellationToken);
            return Results.Accepted(
                $"/api/cards/{cardId}", await service.SpawnAsync(cardId, request, cancellationToken));
        });

        // POST, not DELETE-with-a-body: a body on DELETE is hostile to proxies and some clients,
        // and this is not a delete — hard delete deliberately does not exist for cards.
        cards.MapPost("/{id}/archive", async (
            string id,
            ArchiveCardRequest request,
            HttpContext http,
            CardService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, service, tasks, cancellationToken);
            return Results.Ok(await service.ArchiveAsync(cardId, request, cancellationToken, PersonRequest.SignedInAs(http)));
        });

        cards.MapPost("/{id}/unarchive", async (
            string id,
            UnarchiveCardRequest request,
            HttpContext http,
            CardService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, service, tasks, cancellationToken);
            return Results.Ok(await service.UnarchiveAsync(cardId, request, cancellationToken, PersonRequest.SignedInAs(http)));
        });

        // CARD-0100. Relationships of this card: blockedBy (rows it owns) and blocks (the inverse).
        cards.MapGet("/{id}/relationships", async (
            string id,
            HttpContext http,
            CardService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, service, tasks, cancellationToken);
            return Results.Ok(await service.GetRelationshipsAsync(cardId, cancellationToken));
        });

        cards.MapPost("/{id}/relationships", async (
            string id,
            AddCardRelationshipRequest request,
            HttpContext http,
            CardService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, service, tasks, cancellationToken);
            var created = await service.AddRelationshipAsync(cardId, request, cancellationToken, PersonRequest.SignedInAs(http));
            return Results.Created($"/api/cards/{cardId}/relationships", created);
        });

        // POST, not DELETE-with-a-body, for the archive route's reason above.
        cards.MapPost("/{id}/relationships/{relationshipId:guid}/remove", async (
            string id,
            Guid relationshipId,
            RemoveCardRelationshipRequest request,
            HttpContext http,
            CardService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, service, tasks, cancellationToken);
            return Results.Ok(await service.RemoveRelationshipAsync(cardId, relationshipId, request, cancellationToken, PersonRequest.SignedInAs(http)));
        });

        // Dedicated verb, not a move: Done/Canceled stay unreachable via PATCH /{id}.
        // Reopen never spawns — ApplyColumnMove has no spawn path.
        cards.MapPost("/{id}/reopen", async (
            string id,
            ReopenCardRequest request,
            HttpContext http,
            CardService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, service, tasks, cancellationToken);
            return Results.Ok(await service.ReopenAsync(cardId, request, cancellationToken, PersonRequest.SignedInAs(http)));
        });

        cards.MapGet("/{id}/diff", async (
            string id,
            HttpContext http,
            CardService cardService,
            CardReviewService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, cardService, tasks, cancellationToken);
            return Results.Ok(await service.GetDiffAsync(cardId, cancellationToken));
        });

        cards.MapPost("/{id}/comments", async (
            string id,
            CardCommentRequest request,
            HttpContext http,
            CardService cardService,
            CardReviewService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, cardService, tasks, cancellationToken);
            return Results.Accepted(
                $"/api/cards/{cardId}", await service.PostCommentAsync(cardId, request, cancellationToken));
        });

        // CARD-0166: stored discussion thread. Deliberately not /comments — that route injects
        // into a live session (CardReviewService) and must keep that meaning.
        cards.MapGet("/{id}/discussion", async (
            string id,
            HttpContext http,
            CardService cardService,
            CardCommentService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, cardService, tasks, cancellationToken);
            return Results.Ok(await service.ListAsync(cardId, cancellationToken));
        });

        cards.MapPost("/{id}/discussion", async (
            string id,
            CreateCardDiscussionRequest request,
            HttpContext http,
            CardService cardService,
            CardCommentService service,
            AgentTaskService tasks,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, cardService, tasks, cancellationToken);
            var created = await service.CreateAsync(cardId, request, cancellationToken);
            return Results.Created($"/api/cards/{cardId}/discussion", created);
        });

        cards.MapPost("/{id}/pr", async (
            string id,
            HttpContext http,
            CardService cardService,
            CardReviewService service,
            AgentTaskService tasks,
            ChangeService changes,
            CancellationToken cancellationToken) =>
        {
            var cardId = await ResolveAsync(http, id, cardService, tasks, cancellationToken);
            var pr = await service.OpenPullRequestAsync(cardId, cancellationToken);
            // GitHub #236: link the PR to the card's agent work, so its review run and My changes show who built it.
            await changes.RecordOpenedAsync($"{pr.Owner}/{pr.Repo}", pr.PrNumber, pr.Branch, pr.PrUrl, pr.CardId, cancellationToken);
            return Results.Ok(pr);
        });

        // On-demand re-judge (CARD-0352 S4). 202 queues a forced card request; 409 when the
        // seat is switched off. Resolve 404s unknown cards the same way as every other verb.
        cards.MapPost("/{id}/diagnose", async (
            string id,
            HttpContext http,
            CardService service,
            AgentTaskService tasks,
            DiagnoseQueue queue,
            IOptions<DelegationSettings> settings,
            CancellationToken cancellationToken) =>
        {
            if (!settings.Value.DiagnoseEnabled)
            {
                throw new ConflictException(
                    "Card diagnosis is disabled (Delegation:DiagnoseEnabled).",
                    "diagnose_disabled");
            }

            var cardId = await ResolveAsync(http, id, service, tasks, cancellationToken);
            queue.TryEnqueue(DiagnoseRequest.ForCard(cardId, force: true));
            return Results.Accepted($"/api/cards/{cardId}", new DiagnoseQueuedDto(true));
        });
    }

    /// <summary>
    /// Resolve a card route segment with the caller's scope. <c>cwd</c> is a disambiguation
    /// hint, never an authorisation — the only thing it can change is which of several cards
    /// the caller could already address by guid answers to a short name. It is read on writes
    /// as well as reads (<c>PATCH /api/cards/CARD-0011?boardId=…&amp;cwd=…</c>), because the
    /// script's writes are guid-addressed but a curl-by-hand move should have the same door.
    /// </summary>
    internal static async Task<Guid> ResolveAsync(
        HttpContext http, string id, CardService cards, AgentTaskService tasks, CancellationToken ct)
    {
        var query = http.Request.Query;
        Guid? boardId = null;
        var boardRaw = query["boardId"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(boardRaw))
        {
            if (!Guid.TryParse(boardRaw, out var parsedBoard))
            {
                throw new ValidationException(
                    "boardId",
                    $"'{boardRaw}' is not a board id. Pass a guid.");
            }

            boardId = parsedBoard;
        }

        var caller = await AgentTaskEndpoints.ResolvePollingCallerAsync(http, tasks, ct);
        var scope = new CardScopeContext(
            boardId,
            caller?.Task?.CardId,
            caller?.SessionId,
            query["cwd"].FirstOrDefault() is { Length: > 0 } cwd ? cwd : caller?.WorkingDirectory);
        return await cards.ResolveCardIdAsync(id, scope, ct);
    }
}
