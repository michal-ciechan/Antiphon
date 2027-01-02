using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Endpoints;

public static class SessionEndpoints
{
    public static void MapSessionEndpoints(this WebApplication app)
    {
        var sessions = app.MapGroup("/api/sessions")
            .WithTags("Sessions");

        sessions.MapPost("/", async (
            StartAgentSessionRequest request,
            AgentRegistry registry,
            AgentSessionService service,
            ApiKeyEnvResolver apiKeys,
            CancellationToken cancellationToken) =>
        {
            ValidateTerminalSize(request.Cols, request.Rows);
            var definitionName = string.IsNullOrWhiteSpace(request.DefinitionName)
                ? registry.Settings.DefaultDefinition
                : request.DefinitionName;
            var spec = registry.Resolve(definitionName, new AgentLaunchOptions(
                Cwd: null,
                Cols: request.Cols,
                Rows: request.Rows,
                ExtraArgs: request.ExtraArgs,
                ExtraEnv: request.ExtraEnv));
            // A third direct AgentRegistry.Resolve caller, and therefore a third place Env is
            // finalized (CARD-0106 S2). No agent and no card here, so GLOBAL keys only. Without
            // this the tripwire would refuse an otherwise-legitimate launch — the tripwire is the
            // backstop for a FORGOTTEN path, not a substitute for wiring a known one.
            spec = await apiKeys.ResolveSpecAsync(
                spec, projectId: null, $"session start on '{definitionName}'", cancellationToken);
            var result = await service.StartAsync(
                request with { DefinitionName = definitionName, AgentKind = spec.Kind },
                spec,
                cancellationToken);

            return Results.Created($"/api/sessions/{result.SessionId}", result);
        });

        sessions.MapGet("/{id:guid}/buffer", async (
            Guid id,
            AgentSessionService service,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await service.GetBufferAsync(id, cancellationToken));
        });

        sessions.MapGet("/{id:guid}/transcript", async (
            Guid id,
            long? since,
            AgentSessionService service,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await service.GetTranscriptAsync(id, since ?? 0, cancellationToken));
        });

        // GitHub #147: the same stored transcript as one OTLP/JSON (default) or JSONL trace; ?content=true adds its text.
        sessions.MapGet("/{id:guid}/transcript/trace", async (
            Guid id,
            string? format,
            bool? content,
            HttpContext http,
            SessionTranscriptTraceService traces,
            CancellationToken cancellationToken) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var document = await traces.ExportAsync(id, format, content ?? false, cancellationToken);
            return ReviewRunEndpoints.TraceDocument(http, document);
        });

        sessions.MapPost("/{id:guid}/input", async (
            Guid id,
            SendSessionInputRequest request,
            AgentSessionService service,
            CancellationToken cancellationToken) =>
        {
            return await ImmediateDeliveryAnswer.ForAsync(ImmediateDeliveryAnswer.NoRow, async () =>
            {
                await service.SendInputAsync(id, request.Input, cancellationToken);
                return Results.NoContent();
            }, escapeIsMessage: true);
        });

        sessions.MapGet("/{id:guid}/commands", async (
            Guid id,
            SlashCommandCatalogService catalog,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await catalog.GetCommandsAsync(id, cancellationToken));
        });

        sessions.MapGet("/{id:guid}/messages", async (
            Guid id,
            long? since,
            int? limit,
            SessionMessageQueueService queue,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await queue.GetQueueAsync(id, since ?? 0,
                limit ?? SessionMessageQueueService.PendingNotePageDefault, cancellationToken));
        });

        sessions.MapGet("/{id:guid}/pending-notes", async (
            Guid id,
            long? since,
            int? limit,
            SessionMessageQueueService queue,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await queue.ListPendingNotesAsync(
                id, since ?? 0, limit ?? SessionMessageQueueService.PendingNotePageDefault, cancellationToken));
        });

        sessions.MapPost("/{id:guid}/messages", async (
            Guid id,
            EnqueueMessageRequest request,
            SessionMessageQueueService queue,
            AgentTaskReplyService replies,
            CancellationToken cancellationToken) =>
        {
            // CARD-2932: a message from a job names its task and attempt; the server checks the session is still its worker.
            if (request.Attempt is not null && request.TaskId is null)
                throw new ValidationException(nameof(request.Attempt), "An attempt needs the task it belongs to.");
            var jobTarget = request.TaskId is { } taskId ? new JobMessageTarget(taskId, request.Attempt) : null;
            if (request.InterruptCurrentTurn)
            {
                if (jobTarget is not null)
                    await queue.RequireJobWorkerAsync(id, jobTarget, cancellationToken);
                return Results.Ok(await replies.InterruptStandingAsync(id, request, cancellationToken));
            }

            Task<SessionQueueDto> Enqueue() => queue.EnqueueAsync(id, request.Body, request.Mode, cancellationToken, jobTarget: jobTarget);
            return Results.Ok(await (request.Mode == MessageSendMode.Now
                ? ImmediateDeliveryAnswer.ForAsync(ImmediateDeliveryAnswer.NoRow,
                    async () => ImmediateDeliveryAnswer.RequireTyped(await Enqueue())) : Enqueue()));
        });

        sessions.MapDelete("/{id:guid}/messages/{messageId:guid}", async (
            Guid id,
            Guid messageId,
            SessionMessageQueueService queue,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await queue.CancelAsync(id, messageId, cancellationToken));
        });

        sessions.MapPost("/{id:guid}/messages/{messageId:guid}/send-now", async (
            Guid id,
            Guid messageId,
            SessionMessageQueueService queue,
            CancellationToken cancellationToken) =>
        {
            return Results.Ok(await ImmediateDeliveryAnswer.ForAsync(ImmediateDeliveryAnswer.HasRow,
                () => queue.RequireSendNowAsync(id, messageId, cancellationToken)));
        });

        sessions.MapQueuePrune();
        sessions.MapGet("/{id:guid}/messages/canceled", async (
            Guid id, long? since, int? limit, bool? unread, SessionMessageQueueService queue, CancellationToken cancellationToken) =>
            Results.Ok(await queue.ListCanceledNotesAsync(
                id, since ?? 0, limit ?? SessionMessageQueueService.PendingNotePageDefault, cancellationToken, unread ?? false)));

        sessions.MapExpectationHoldRelease();
        sessions.MapQueuedMessageAbandon();

        sessions.MapPost("/{id:guid}/resize", async (
            Guid id,
            ResizeSessionRequest request,
            AgentSessionService service,
            CancellationToken cancellationToken) =>
        {
            ValidateTerminalSize(request.Cols, request.Rows);
            await service.ResizeAsync(id, request.Cols, request.Rows, cancellationToken);
            return Results.NoContent();
        });

        sessions.MapPost("/{id:guid}/resume", async (
            Guid id,
            ResumeAgentSessionRequest request,
            AppDbContext db,
            AgentRegistry registry,
            AgentSessionService service,
            ApiKeyEnvResolver apiKeys,
            CancellationToken cancellationToken) =>
        {
            var session = await db.AgentSessions
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == id, cancellationToken)
                ?? throw new NotFoundException("AgentSession", id);
            var spec = registry.Resolve(session.DefinitionName, new AgentLaunchOptions(
                Cwd: session.Cwd,
                Cols: session.Cols,
                Rows: session.Rows));
            spec = await apiKeys.ResolveSpecAsync(
                spec, projectId: null, $"resume of session {id:D}", cancellationToken);

            return Results.Accepted($"/api/sessions/{id}", await service.ResumeAsync(id, spec, request.Mode, cancellationToken));
        });

        sessions.MapPost("/{id:guid}/kill", async (
            Guid id,
            AgentSessionService service,
            CancellationToken cancellationToken) =>
        {
            await service.KillAsync(id, SessionTerminationSource.OperatorRequest, cancellationToken);
            return Results.NoContent();
        });
    }

    /// <summary>
    /// CARD-0650: audited operator release of an expectation-watchdog composer hold. Types nothing.
    /// An operator surface (review 8adb4cd6): it needs the CARD-0658 operator token, compared in
    /// constant time, whatever the client address; the audit records the operator it authenticated.
    /// </summary>
    public static RouteHandlerBuilder MapExpectationHoldRelease(this IEndpointRouteBuilder sessions) =>
        sessions.MapPost("/{id:guid}/expectation-hold/release", async (
            HttpContext http,
            Guid id,
            ReleaseExpectationHoldRequest request,
            IOptions<PhoneHomeRunnerSettings> settings,
            ICurrentUser user,
            SessionMessageQueueService queue,
            CancellationToken cancellationToken) =>
        {
            OperatorCredential.Require(http, settings.Value,
                "Releasing an expectation-watchdog hold requires the operator token (X-Antiphon-Operator-Token).");
            var releasedBy = $"{user.UserName} (operator token)";
            return Results.Ok(await queue.ReleaseExpectationHoldAsync(id, request.Reason, releasedBy, cancellationToken));
        });

    public static RouteHandlerBuilder MapQueuedMessageAbandon(this IEndpointRouteBuilder sessions) =>
        sessions.MapPost("/{id:guid}/messages/{messageId:guid}/abandon", async (
            HttpContext http, Guid id, Guid messageId, AbandonQueuedMessageRequest request,
            IOptions<PhoneHomeRunnerSettings> settings, ICurrentUser user,
            SessionMessageQueueService queue, CancellationToken cancellationToken) =>
        {
            OperatorCredential.Require(http, settings.Value,
                "Abandoning unconfirmed input requires the operator token (X-Antiphon-Operator-Token).");
            return Results.Ok(await queue.AbandonAsync(id, messageId, request.Reason,
                $"{user.UserName} (operator token)", cancellationToken));
        });

    /// <summary>
    /// CARD-2878: the preview and the cancellation of a session's stale notes. For the session itself, by its own task
    /// token, or for the operator; nobody else empties a queue in one call.
    /// </summary>
    public static RouteHandlerBuilder MapQueuePrune(this IEndpointRouteBuilder sessions) =>
        sessions.MapPost("/{id:guid}/messages/prune", async (
            HttpContext http, Guid id, PruneQueueRequest? request, IOptions<PhoneHomeRunnerSettings> settings, ICurrentUser user,
            AgentTaskService tasks, SessionMessageQueueService queue, CancellationToken cancellationToken) =>
        {
            string by;
            if (http.Request.Headers[AgentTaskEndpoints.TokenHeader].FirstOrDefault() is { Length: > 0 } token
                && string.IsNullOrEmpty(http.Request.Headers[OperatorTokenFile.Header]))
            {
                if ((await tasks.AuthenticateAsync(token, cancellationToken)).SessionId != id)
                    throw new ForbiddenException("A task token prunes only its own session's notes. Another session needs the operator token (X-Antiphon-Operator-Token).");
                by = $"session {id:D}";
            }
            else
            {
                OperatorCredential.Require(http, settings.Value,
                    "Pruning a session's notes requires that session's own task token or the operator token (X-Antiphon-Operator-Token).");
                by = $"{user.UserName} (operator token)";
            }
            return Results.Ok(await queue.PruneAsync(id, request ?? new PruneQueueRequest(), by, cancellationToken));
        });

    private static void ValidateTerminalSize(int cols, int rows)
    {
        if (cols <= 0 || rows <= 0)
            throw new ValidationException("size", "Terminal cols and rows must be positive.");
    }
}
