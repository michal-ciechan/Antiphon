using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Api.Endpoints;

public static class BoardEndpoints
{
    public static void MapBoardEndpoints(this WebApplication app)
    {
        var boards = app.MapGroup("/api/boards")
            .WithTags("Boards");

        boards.MapGet("/", async (
            BoardService service,
            CancellationToken cancellationToken,
            bool includeArchived = false) =>
        {
            return Results.Ok(await service.GetAllAsync(includeArchived, cancellationToken));
        });

        // Archived cards are hidden by default and shown on request — archive is not deletion, so
        // the rows are always there to ask for.
        boards.MapGet("/{id:guid}", async (
            Guid id,
            BoardService service,
            CancellationToken cancellationToken,
            bool includeArchived = false,
            string view = "full") =>
        {
            var summary = string.Equals(view, "summary", StringComparison.OrdinalIgnoreCase);
            return Results.Ok(await service.GetByIdAsync(id, includeArchived, summary, cancellationToken));
        });

        // The board's shape without its contents: what a scripted move needs to turn a column NAME
        // into a column id, at a fraction of the full board payload.
        boards.MapGet("/{id:guid}/columns", async (
            Guid id,
            BoardService service,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await service.GetColumnsAsync(id, cancellationToken));
        });

        // The board page's "Show older": one column's cards newest first, a page at a time, after the summary view sent a
        // terminal column's newest Cards:SummaryTerminalCards.
        boards.MapGet("/{id:guid}/columns/{columnId:guid}/cards", async (
            Guid id,
            Guid columnId,
            BoardService service,
            CancellationToken cancellationToken,
            string? before = null,
            int? take = null,
            bool includeArchived = false) =>
            Results.Ok(await service.GetColumnCardsAsync(id, columnId, before, take, includeArchived, cancellationToken)));

        boards.MapPost("/", async (
            HttpContext http,
            BoardService service,
            CancellationToken cancellationToken) =>
        {
            var request = await CardFileRequestReader.ReadAsync<CreateBoardRequest>(http, cancellationToken);
            var board = await service.CreateAsync(request, cancellationToken);
            return Results.Created($"/api/boards/{board.Id}", board);
        });

        // Returns the result rather than 204: the caller needs to know whether the project went
        // with it, so the UI can navigate somewhere that still exists.
        boards.MapDelete("/{id:guid}", async (
            Guid id,
            BoardService service,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await service.DeleteAsync(id, cancellationToken));
        });

        boards.MapPost("/{id:guid}/cards", async (
            Guid id,
            HttpContext http,
            CardService service,
            AgentTaskService tasks,
            Antiphon.Server.Application.Interfaces.ICurrentUser user,
            CancellationToken cancellationToken) =>
        {
            var request = await CardFileRequestReader.ReadAsync<CreateCardRequest>(http, cancellationToken);
            // GitHub #235: the creating person owns the card unless the request names an owner.
            var createdBy = await PersonRequest.LoginAsync(http, user, tasks, cancellationToken);
            var card = await service.CreateAsync(id, request, cancellationToken, createdBy);
            return Results.Created($"/api/cards/{card.Id}", card);
        });

        boards.MapPost("/{id:guid}/card-order", async (
            Guid id,
            ReorderBoardCardsRequest request,
            HttpContext http,
            CardService service,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await service.ReorderBoardCardsAsync(id, request, cancellationToken, PersonRequest.SignedInAs(http)));
        });

        boards.MapGet("/{id:guid}/workflow", async (
            Guid id,
            WorkflowDefinitionLoader loader,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await loader.GetAsync(id, cancellationToken));
        });

        boards.MapPut("/{id:guid}/workflow", async (
            Guid id,
            UpdateBoardWorkflowRequest request,
            WorkflowDefinitionLoader loader,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await loader.UpdateAsync(id, request, cancellationToken));
        });

        boards.MapPut("/{id:guid}/pipeline", async (Guid id,
            PipelineDefinitionPointerRequest request, BoardService service, CancellationToken ct) =>
            Results.Ok(await service.SetPipelineAsync(id, request.PipelineDefinitionId, ct)));

        // POST, not DELETE-with-a-body: a body on DELETE is hostile to proxies and some clients,
        // and this is not a delete — hard delete remains the existing DELETE /{id}.
        boards.MapPost("/{id:guid}/archive", async (
            Guid id,
            ArchiveBoardRequest request,
            BoardService service,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await service.ArchiveAsync(id, request, cancellationToken));
        });

        boards.MapPost("/{id:guid}/unarchive", async (
            Guid id,
            UnarchiveBoardRequest request,
            BoardService service,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await service.UnarchiveAsync(id, request, cancellationToken));
        });
    }
}
