using System.Globalization;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Antiphon.Server.Domain;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Api.Endpoints;

public static class AgentTaskEndpoints
{
    /// <summary>
    /// CARD-1794 (4). The one-shot runner retention execute: operator credential only (403 operator_token_required for
    /// anyone else, a task token included), then one Execute tick for one allow-listed runner. CARD-1796: the tick runs in
    /// the background, never on the request; the reply names its run (409 tick_in_progress while another tick runs).
    /// CARD-1812: this request's abort token is how the service notices a client already gone before the 202. The run
    /// save itself does not observe it. That abort finishes the run <c>tick_cancelled</c> and does not start the tick.
    /// </summary>
    public static Task<RunnerWorktreeRetentionTicks.ExecuteStarted> ExecuteRunnerRetention(string runnerId,
        HttpContext http, PhoneHomeRunnerSettings operatorSettings, RunnerWorktreeRetentionTicks ticks)
    {
        OperatorCredential.Require(http, operatorSettings, "The one-shot runner retention execute requires the operator credential.");
        return ticks.StartExecuteAsync(runnerId, http.RequestAborted);
    }

    /// <summary>Header the delegate script sends; matches ANTIPHON_TASK_TOKEN in the agent's env.</summary>
    public const string TokenHeader = "X-Antiphon-Task-Token";

    internal static async Task<IResult> ReadCurrentAssignmentAsync(
        HttpContext http, AgentTaskService service, CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(await service.ReadCurrentAssignmentAsync(http.Request.Headers[TokenHeader].FirstOrDefault(), ct));
    }

    public static async Task<IResult> ReadPipelineAsync(
        string? projectId,
        string? unscoped,
        AgentTaskPipelineStatusService pipeline,
        CancellationToken ct)
    {
        var scope = AgentTaskPipelineStatusService.ParseScope(projectId, unscoped);
        return Results.Ok(await pipeline.GetAsync(scope, ct));
    }

    public static void MapAgentTaskEndpoints(this WebApplication app)
    {
        var tasks = app.MapGroup("/api/agent-tasks").WithTags("AgentTasks");

        tasks.MapGet("/current-assignment", ReadCurrentAssignmentAsync)
            .WithMetadata(new CurrentTaskAssignmentEndpoint(), new RepositoryReviewEndpoint());

        // CARD-2719: a live session collects its OWN held notes, nothing typed. The session is the
        // one the delegation token names; there is no session parameter, so no other queue is reachable.
        tasks.MapPost("/caller-notes/collect", async (
            CollectCallerNotesRequest? request, HttpContext http, AgentTaskService service,
            SessionMessageQueueService queue, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var session = await CallerSessionAsync(http, service, ct);
            return Results.Ok(await queue.CollectCallerNotesAsync(
                session, request?.Limit ?? SessionMessageQueueService.CallerNotePageDefault, ct));
        });

        tasks.MapPost("/caller-notes/ack", async (
            AcknowledgeCallerNotesRequest request, HttpContext http, AgentTaskService service,
            SessionMessageQueueService queue, CancellationToken ct) =>
        {
            var session = await CallerSessionAsync(http, service, ct);
            var ids = request.Ids ?? [];
            if (ids.Count == 0 || ids.Count > SessionMessageQueueService.CallerNotePageMax)
                throw new ValidationException("ids", $"Pass 1 to {SessionMessageQueueService.CallerNotePageMax} collected note ids.");
            if (request.LeaseUntil is not DateTime lease)
                throw new ValidationException("leaseUntil", "Pass the leaseUntil of the collected page these ids came from.");
            return Results.Ok(await queue.AcknowledgeCallerNotesAsync(session, ids, lease.ToUniversalTime(), ct));
        });

        // Exact caller input is private even though ordinary task status is publicly readable.
        tasks.MapGet("/{id:guid}/inputs/{eventId:guid}", async (
            Guid id, Guid eventId, HttpContext http, AgentTaskService tasksService,
            AgentTaskInputService inputs, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var caller = await tasksService.AuthenticateAsync(
                http.Request.Headers[TokenHeader].FirstOrDefault(), ct);
            var body = await inputs.ReadAsync(id, eventId, caller, ct);
            return body is null ? Results.NotFound() : Results.Text(body, "text/plain; charset=utf-8");
        });

        // Agent-invoked AND manual creation land here. The caller is resolved from the token, never
        // from the body — a delegate cannot claim to be someone else's parent.
        tasks.MapPost("/", async (
            CreateAgentTaskRequest request,
            HttpContext http,
            AgentTaskService service,
            SessionMessageQueueService queue,
            ICurrentUser user,
            CancellationToken ct) =>
        {
            var caller = await ResolveCallerAsync(http, service, ct);
            // GitHub #235: a person creating a task directly (no delegation token) is its owner.
            if (caller.Task is null && caller.SessionId is null && !string.IsNullOrWhiteSpace(user.UserName))
                caller = caller with { OwnerLogin = user.UserName };
            var created = await service.CreateAsync(request, caller, ct, admissionWait: WorkspaceAdmissionWaitPolicy.Interactive);
            // CARD-2719 item 1: the report goes to the caller's session; say now if notes to it are withheld.
            if (!created.NoReplyRouting && caller.SessionId is Guid callerSession)
                created = created with { CallerNotesWithheld = await queue.ReadNotesWithheldAsync(callerSession, ct) };
            return Results.Created($"/api/agent-tasks/{created.Id}", created);
        });

        // includeChecks defaults false: specialist rows (Check, Distill, Diagnose) are
        // machinery, not delegated work, and the board is for the latter.
        tasks.MapGet("/", async (
            HttpContext http,
            Guid? rootId,
            DateTime? since,
            string? status,
            bool? includeChecks,
            bool? landPending,
            Guid? projectId,
            Guid? boardId,
            string? unscoped,
            AgentTaskService service,
            CancellationToken ct) =>
        {
            RejectUnknownListQueryKeys(http.Request.Query);
            return Results.Ok(await service.ListAsync(
                rootId,
                ParseStatuses(status),
                includeChecks ?? false,
                since,
                AgentTaskScope.Parse(projectId, boardId, unscoped),
                landPending ?? false,
                ct));
        });

        // These are deliberately calculated over the whole fleet, not the board's current history
        // window. The headline must not imply an old blocked task stopped existing. CARD-0515:
        // the same boardId/projectId/unscoped predicate as the list, so a scoped header cannot
        // disagree with its rows. Pipeline and attention stay fleet-wide.
        tasks.MapGet("/summary", async (
            Guid? projectId,
            Guid? boardId,
            string? unscoped,
            AgentTaskService service,
            CancellationToken ct) =>
            Results.Ok(await service.GetListSummaryAsync(
                AgentTaskScope.Parse(projectId, boardId, unscoped), ct)));

        // CARD-0304. Declared BEFORE /{id} so "pipeline" is never read as a task id. Read-only
        // fleet projection; advisory recommendations never refuse dispatch from here.
        tasks.MapGet("/pipeline", ReadPipelineAsync);

        // The repo's named areas (CARD-0063). Declared BEFORE /{id} so "areas" is never read as a
        // task id. A read-only listing: the caller needs it to write a -Scope, so a missing or
        // stale token must not stop it — a token-less caller passes ?directory= instead.
        tasks.MapGet("/areas", async (
            string? directory,
            HttpContext http,
            AgentTaskService service,
            CancellationToken ct) =>
        {
            var caller = await ResolvePollingCallerAsync(http, service, ct)
                ?? new AgentTaskService.Caller(null, null, string.Empty);
            return Results.Ok(await service.ListAreasAsync(directory, caller, ct));
        });

        // CARD-0147 S3. Declared BEFORE /{id} so "worktree-health" is never read as a task id.
        // Detection only: upserts WorktreeHealthFinding rows and returns them. Never prune.
        tasks.MapPost("/worktree-health", async (
            WorktreeHealthService health,
            CancellationToken ct) => Results.Ok(await health.SweepAsync(ct)));

        // CARD-0738. Before /{id}. apply defaults to false: a bare POST lists and writes nothing.
        tasks.MapPost("/closed-card-sweep", async (
            ClosedCardSweepRequest? request,
            CardTaskSettlement settlement,
            CancellationToken ct) =>
            Results.Ok(await settlement.SweepAsync(request?.Apply ?? false, ct)));

        // CARD-0747. Before /{id}. A bare POST is a dry run that writes nothing and stays open. Apply settles only
        // open terminal notes at least olderThanDays old (default and minimum 7). D-1: apply needs the operator
        // credential (403 operator_token_required for anyone else, a task token included) and is refused 409
        // land_note_expiry_disabled while LandNoteReceiptExpiryDays is 0, the reconcile's own off switch.
        tasks.MapPost("/land-notifications/expire", async (
            LandNoteExpirySweepRequest? request,
            HttpContext http,
            IOptions<PhoneHomeRunnerSettings> operatorSettings,
            IOptions<SupervisionSettings> supervision,
            LandNoteExpirySweepService sweep,
            CancellationToken ct) =>
        {
            var apply = request?.Apply ?? false;
            if (apply)
            {
                OperatorCredential.Require(http, operatorSettings.Value, "Applying the land-note expiry sweep requires the operator credential.");
                if (supervision.Value.DeliveryVerification.LandNoteReceiptExpiryDays <= 0)
                    throw new ConflictException("Land-note expiry is off (LandNoteReceiptExpiryDays is 0); apply settles nothing.",
                        "land_note_expiry_disabled");
            }
            return Results.Ok(await sweep.SweepAsync(apply, request?.OlderThanDays, ct));
        });

        // CARD-0459. Static residue routes before /{id}.
        tasks.MapPost("/worktree-residue/preview", async (
            WorktreeResiduePreviewRequest request,
            HttpContext http,
            AgentTaskService service,
            WorktreeResidueSweepService sweep,
            CancellationToken ct) =>
        {
            var caller = await ResolveCallerAsync(http, service, ct);
            if (caller.Task is not null)
                throw new ForbiddenException("A child task token cannot inventory arbitrary worktrees.", "caller_scope");
            return Results.Ok(await sweep.PreviewAsync(request.ProjectId, request.BoardId, ct));
        });

        // CARD-1677 S1. One DryRun tick for one allow-listed runner (RunnerWorktreeRetention:Enabled and
        // Runners must already name it). It never executes, whatever Execute says; rows land in a residue run.
        tasks.MapPost("/worktree-residue/runner-retention/{runnerId}/preview", async (
            string runnerId,
            HttpContext http,
            AgentTaskService service,
            RunnerWorktreeRetentionService retention,
            CancellationToken ct) =>
        {
            var caller = await ResolveCallerAsync(http, service, ct);
            if (caller.Task is not null)
                throw new ForbiddenException("A child task token cannot preview runner retention.", "caller_scope");
            return Results.Ok(await retention.RunPreviewAsync(runnerId, ct));
        });

        // CARD-1794 (4). The sanctioned one-shot reclaim: one Execute tick for one allow-listed runner, operator only.
        // Enabled must be on and Runners must name it; it executes even while the scheduled job is DryRun. CARD-1796:
        // 202 with the run id at once; the tick runs in the background and the run page shows it (FinishedAt when done).
        tasks.MapPost("/worktree-residue/runner-retention/{runnerId}/execute", async (
            string runnerId,
            HttpContext http,
            IOptions<PhoneHomeRunnerSettings> operatorSettings,
            RunnerWorktreeRetentionTicks ticks) =>
        {
            var started = await ExecuteRunnerRetention(runnerId, http, operatorSettings.Value, ticks);
            return Results.Accepted($"/api/agent-tasks/worktree-residue/runs/{started.RunId}", started);
        });

        // CARD-0824 S4a T-D-8. One dry-run desktop legacy release tick (it runs even while disabled, so the operator
        // can preview before switching it back on). It files nothing and runs no mutating git; rows land in a run.
        tasks.MapPost("/worktree-residue/desktop-legacy-release/preview", async (
            HttpContext http,
            AgentTaskService service,
            DesktopLegacyReleasePolicyService legacy,
            CancellationToken ct) =>
        {
            var caller = await ResolveCallerAsync(http, service, ct);
            if (caller.Task is not null)
                throw new ForbiddenException("A child task token cannot preview desktop legacy release.", "caller_scope");
            return Results.Ok(await legacy.RunTickAsync(ct, preview: true));
        });

        tasks.MapGet("/worktree-residue/runs/{runId:guid}", async (
            Guid runId,
            int? page,
            HttpContext http,
            AgentTaskService service,
            TaskWorktreeRetirementService retirement,
            CancellationToken ct) =>
        {
            var caller = await ResolveCallerAsync(http, service, ct);
            return Results.Ok(await retirement.GetRunAsync(runId, page ?? 0, caller, ct));
        });

        tasks.MapPost("/{id}/worktree-retirement", async (
            string id,
            ReleaseWorktreeRetirementRequest request,
            HttpContext http,
            AgentTaskService service,
            TaskWorktreeRetirementService retirement,
            CancellationToken ct) =>
        {
            var taskId = await service.ResolveTaskIdAsync(id, ct);
            var caller = await ResolveCallerAsync(http, service, ct);
            return Results.Ok(await retirement.ReleaseAsync(taskId, request, caller, ct));
        });

        tasks.MapDelete("/{id}/worktree-retirement/{retirementId:guid}", async (
            string id,
            Guid retirementId,
            HttpContext http,
            AgentTaskService service,
            TaskWorktreeRetirementService retirement,
            CancellationToken ct) =>
        {
            var taskId = await service.ResolveTaskIdAsync(id, ct);
            var caller = await ResolveCallerAsync(http, service, ct);
            await retirement.RevokeAsync(taskId, retirementId, caller, ct);
            return Results.NoContent();
        });

        tasks.MapGet("/retention-owner/{id}", async (
            string id, string runnerId, AgentTaskService service, RunnerWorktreeRetentionService retention,
            CancellationToken ct) =>
        {
            var taskId = await service.ResolveTaskIdAsync(id, ct);
            return Results.Ok(await retention.GetEvidenceOwnerAsync(runnerId, taskId, ct));
        });

        // {id} is a string, not :guid — a delegate only ever SEES 8-char short ids (the completion
        // note, the board chip), so -Status and -Reply must accept them or they are unusable.
        tasks.MapGet("/{id}", async (
            string id,
            HttpContext http,
            AgentTaskService service,
            AgentTaskGetPollMetrics polls,
            ReviewReadScope reads,
            ReviewViewer viewer,
            CancellationToken ct) =>
        {
            if (!reads.HasInstanceScope(viewer))
            {
                http.Response.Headers.CacheControl = "no-store";
                var reviewerTaskId = await reads.ResolveReviewerTaskIdAsync(id, viewer, ct);
                return Results.Ok(await service.GetAsync(reviewerTaskId, ct));
            }
            var taskId = await service.ResolveTaskIdAsync(id, ct);
            var caller = await ResolvePollingCallerAsync(http, service, ct);
            // CARD-1972. The caller was already resolved; Record does not query.
            polls.Record(http.Request.Headers[AgentTaskGetPollMetrics.CallerHeader].FirstOrDefault(), caller);
            return Results.Ok(await service.GetAsync(taskId, ct, caller?.SessionId));
        }).WithMetadata(new RepositoryReviewEndpoint());

        tasks.MapGet("/{id}/watch", async (
            string id, HttpContext http, AgentTaskService service, ReviewReadScope reads,
            ReviewViewer viewer, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            var token = http.Request.Headers[TokenHeader].FirstOrDefault();
            var caller = !string.IsNullOrWhiteSpace(token) || http.User.Identity?.IsAuthenticated != true
                ? await service.AuthenticateAsync(token, ct)
                : null;
            if (!reads.HasInstanceScope(viewer))
                id = (await reads.ResolveReviewerTaskIdAsync(id, viewer, ct)).ToString("D");
            return Results.Ok(await service.GetWatchStatusAsync(id, caller, ct));
        }).WithMetadata(new RepositoryReviewEndpoint());

        tasks.MapPost("/{id}/read", async (
            string id,
            AgentTaskService service,
            CancellationToken ct) =>
        {
            var taskId = await service.ResolveTaskIdAsync(id, ct);
            return Results.Ok(await service.MarkReadAsync(taskId, ct));
        });

        tasks.MapPost("/{id:guid}/cancel", async (
            Guid id,
            AgentTaskService service,
            CancellationToken ct) => Results.Ok(await service.CancelAsync(id, ct)));

        tasks.MapPost("/{id:guid}/retry", async (
            Guid id,
            RetryAgentTaskRequest? request,
            AgentTaskService service,
            HttpContext http,
            IOptions<PhoneHomeRunnerSettings> runners,
            CancellationToken ct) =>
        {
            AgentEndpoints.RequireOperatorToAccept(request?.AcceptUnverifiedRunner ?? false, http, runners.Value);
            return Results.Ok(await service.RetryAsync(id, ct, request?.AbandonCommitRecovery ?? false,
                admissionWait: WorkspaceAdmissionWaitPolicy.Interactive,
                acceptUnverifiedRunner: request?.AcceptUnverifiedRunner ?? false));
        });

        tasks.MapPost("/{id:guid}/reroute", async (
            Guid id,
            RerouteAgentTaskRequest request,
            AgentTaskService service,
            CancellationToken ct) =>
            Results.Ok(await service.RerouteAsync(id, request.AgentKind, request.ModelLevel, ct, admissionWait: WorkspaceAdmissionWaitPolicy.Interactive)));

        tasks.MapPost("/{id:guid}/escalate", async (
            Guid id,
            EscalateAgentTaskRequest? request,
            AgentTaskService service,
            HttpContext http,
            IOptions<PhoneHomeRunnerSettings> runners,
            CancellationToken ct) =>
        {
            AgentEndpoints.RequireOperatorToAccept(request?.AcceptUnverifiedRunner ?? false, http, runners.Value);
            return Results.Ok(await service.EscalateAsync(id, request?.ModelLevel, ct,
                admissionWait: WorkspaceAdmissionWaitPolicy.Interactive,
                acceptUnverifiedRunner: request?.AcceptUnverifiedRunner ?? false));
        });

        tasks.MapPost("/{id}/reply", async (
            string id,
            ReplyToAgentTaskRequest request,
            AgentTaskService service,
            AgentTaskReplyService replies,
            HttpContext http,
            IOptions<PhoneHomeRunnerSettings> operatorSettings,
            CancellationToken ct) =>
        {
            var taskId = await service.ResolveTaskIdAsync(id, ct);
            if (request.CeilingAction is not null || request.EpisodeId is not null || request.ExtendMinutes is not null
                || request.OperatorExtend || request.CeilingReason is not null)
            {
                CeilingOperatorAuthorization? authority = null;
                if (request.OperatorExtend)
                {
                    OperatorCredential.Require(http, operatorSettings.Value, "Operator Extend requires the operator credential.");
                    authority = new("operator");
                }
                return Results.Ok(await replies.AnswerCeilingAsync(taskId, request, authority, ct));
            }
            // An open question of a working agent is answered at once.
            return Results.Ok(await ImmediateDeliveryAnswer.ForAsync(ImmediateDeliveryAnswer.MayHaveRow, () => replies.AnswerAsync(
                taskId,
                request.Message ?? "",
                request.Origin ?? AnswerOrigin.Web,
                request.Round,
                ct, admissionWait: WorkspaceAdmissionWaitPolicy.Interactive)));
        });

        // CARD-0294 S1: replay the standing authority given at dispatch as the answer.
        // Body is optional — omitted origin is Web, matching /reply.
        tasks.MapPost("/{id}/continue", async (
            string id,
            ContinueAgentTaskRequest? request,
            AgentTaskService service,
            AgentTaskReplyService replies,
            CancellationToken ct) =>
        {
            var taskId = await service.ResolveTaskIdAsync(id, ct);
            return Results.Ok(await replies.ContinueWithAuthorityAsync(
                taskId, request?.Origin ?? AnswerOrigin.Web, ct, admissionWait: WorkspaceAdmissionWaitPolicy.Interactive));
        });

        // CARD-0407. A worker asks before opening a human question. Only its own live task or
        // exact current session credential may use this route; a manual/capability caller cannot.
        tasks.MapPost("/{id}/decision-questions", async (
            string id,
            HttpContext http,
            AgentTaskService tasksService,
            AgentTaskDecisionQuestionService questions,
            CancellationToken ct) =>
        {
            var caller = await tasksService.AuthenticateAsync(http.Request.Headers[TokenHeader].FirstOrDefault(), ct);
            var taskId = await tasksService.ResolveTaskIdAsync(id, ct);
            var request = await ReadDecisionQuestionAsync(http.Request, ct);
            return Results.Ok(await questions.CheckAsync(taskId, request, caller, ct));
        });

        // Steer a RUNNING delegate without cancelling it (CARD-0062). Same body shape as reply;
        // unlike reply it never changes status — a Queued task's brief is amended in place, a
        // running one gets a marked row (optionally promoted now), and a settled one is refused.
        tasks.MapPost("/{id}/refine", async (
            string id,
            ReplyToAgentTaskRequest request,
            AgentTaskService service,
            AgentTaskReplyService replies,
            CancellationToken ct) =>
        {
            var taskId = await service.ResolveTaskIdAsync(id, ct);
            Task<AgentTaskSummaryDto> Refine() => replies.RefineAsync(
                taskId, request.Message, ct, request.InterruptCurrentTurn, request.RequestId,
                admissionWait: WorkspaceAdmissionWaitPolicy.Interactive, sendNow: request.Now);
            return Results.Ok(await (request.Now
                ? ImmediateDeliveryAnswer.ForAsync(ImmediateDeliveryAnswer.MayHaveRow, Refine) : Refine()));
        });

        // CARD-0330 S4. Explicit flag on a distillation. 409 if the task has no ledger row.
        tasks.MapPost("/{id}/distillation/feedback", async (
            string id,
            DistillationFeedbackRequest request,
            AgentTaskService service,
            OutputDistillationService distiller,
            CancellationToken ct) =>
        {
            var taskId = await service.ResolveTaskIdAsync(id, ct);
            var verdict = ParseDistillationFeedback(request.Verdict);
            await distiller.RecordFeedbackAsync(taskId, verdict, request.Note, by: "api", ct);
            return Results.NoContent();
        });

        // CARD-0272 S3. Orchestrator override of a stage finding. Declared before /{id}/land
        // only for grouping; {id}/finding cannot collide with {id}.
        tasks.MapPost("/{id}/finding", async (
            string id,
            RecordStageFindingRequest request,
            AgentTaskService service,
            StageOutcomeService outcomes,
            CancellationToken ct) =>
        {
            var taskId = await service.ResolveTaskIdAsync(id, ct);
            return Results.Ok(await outcomes.RecordFindingAsync(taskId, request, ct));
        });

        tasks.MapPost("/{id:guid}/sync-debts/{debtId:guid}/abandon", async (
            Guid id, Guid debtId, AbandonSyncDebtRequest? request, HttpContext http,
            IOptions<PhoneHomeRunnerSettings> settings, SettlementSyncRecoveryService recovery,
            [Microsoft.AspNetCore.Mvc.FromServices] IAgentTaskStore store, CancellationToken ct) =>
        {
            OperatorCredential.Require(http, settings.Value, "Abandoning a sync debt requires the operator credential.",
                readExistingOnly: true);
            if (request?.ExpectedAttempt is not > 0)
                throw new ValidationException("expectedAttempt", "Give the positive attempt number from the debt.");
            if (!GitObjectId.IsFull(request.ExpectedSourceSha))
                throw new ValidationException("expectedSourceSha", "Give the full source SHA from the debt.");
            var reason = request.Reason?.Trim();
            if (reason is not { Length: >= 1 and <= 200 }
                || request.Reason!.EnumerateRunes().Any(r => Rune.GetUnicodeCategory(r) is UnicodeCategory.Control
                    or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                || reason.Contains(http.Request.Headers[OperatorTokenFile.Header].ToString(), StringComparison.OrdinalIgnoreCase))
                throw new ValidationException("reason", "Give 1 to 200 printable characters without credentials.");

            return Results.Ok(await recovery.AbandonAsync(id, debtId, request.ExpectedAttempt.Value,
                request.ExpectedSourceSha!, reason, store, ct));
        });

        tasks.MapPost("/{id}/review-evidence/rebind", async (
            string id, ReviewEvidenceRecoveryRequest request, HttpContext http,
            AgentTaskService service, ReviewEvidenceRecoveryService recovery, AppDbContext db,
            IOptions<PhoneHomeRunnerSettings> settings, CancellationToken ct) =>
        {
            var taskId = await service.ResolveTaskIdAsync(id, ct);
            string actor;
            if (OperatorCredential.HeaderMatches(http, settings.Value)) actor = "operator";
            else
            {
                // Authenticate directly: ResolveCallerAsync's anonymous UI fallback has no authority here.
                var caller = await service.AuthenticateAsync(http.Request.Headers[TokenHeader].FirstOrDefault(), ct);
                if (!caller.MayDelegate) throw new ForbiddenException("Recovery requires an orchestrator credential.", "review_recovery_principal_denied");
                var review = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId, ct);
                var project = caller.Task?.ProjectId ?? await service.DeriveCallerProjectAsync(caller, ct);
                if (review.ProjectId is null || project != review.ProjectId)
                    throw new ForbiddenException("Recovery requires the Review's project scope.", "review_recovery_project_denied");
                var roots = new[] { caller.Task?.RepoPath ?? caller.WorkingDirectory }
                    .Concat(caller.ExtraAllowedRoots ?? []);
                if (review.RepoPath is null || !roots.Any(root => !string.IsNullOrWhiteSpace(root)
                    && DelegationWorkspaceResolver.IsWithinRoot(review.RepoPath, root)))
                    throw new ForbiddenException("Recovery requires the Review's repository scope.", "review_recovery_repository_denied");
                actor = caller.Task is { } task ? $"task:{task.Id:D}"
                    : caller.CapabilityId is { } cap ? $"capability:{cap:D}" : $"session:{caller.SessionId:D}";
            }
            return Results.Ok(await recovery.RebindAsync(taskId, request, actor, ct));
        });

        // Explicit and ordered: a succeeded Worktree task is left for review until the caller
        // chooses to land it. The request only queues deterministic git work; it never waits for it.
        tasks.MapPost("/{id}/cleanup-verification", async (
            string id, AgentTaskService service, VerificationCleanupService cleanup, CancellationToken ct) =>
            Results.Ok(await cleanup.CleanupAsync(await service.ResolveTaskIdAsync(id, ct), ct)));

        tasks.MapGet("/{id}/commit/{operationId:guid}", async (
            string id, Guid operationId, HttpContext http, AgentTaskService service,
            GatedCommitService gated, CancellationToken ct) =>
        {
            var caller = await ResolveCallerAsync(http, service, ct);
            if (caller.Task is null || caller.Task.Id != await service.ResolveTaskIdAsync(id, ct))
                throw new ForbiddenException("This task token is required to recover its commit.", "delegation_token_required");
            var result = await gated.RecoverAsync(caller.Task.RepoPath ?? caller.Task.WorkingDirectory,
                caller.Task.Id, operationId, ct);
            return Results.Ok(new CommitAgentTaskResponse(result.Sha!, result.Files));
        });

        tasks.MapPost("/{id}/commit", async (
            string id,
            CommitAgentTaskRequest request,
            HttpContext http,
            AgentTaskService service,
            GatedCommitService gated,
            CancellationToken ct) =>
        {
            var caller = await ResolveCallerAsync(http, service, ct);
            if (caller.Task is null)
                throw new ForbiddenException("A delegation token is required.", "delegation_token_required");
            var taskId = await service.ResolveTaskIdAsync(id, ct);
            if (caller.Task.Id != taskId)
                throw new ForbiddenException("This token cannot commit that task.", "delegation_token_required");
            if (caller.Task.CommitOnSettle == CommitOnSettlePolicy.Never
                && caller.Task.Role != AgentTaskRole.Commit)
            {
                throw new ForbiddenException(
                    "This task asked not to commit (--no-commit).", "commit_on_settle_never");
            }

            // Null is the internal Worktree sweep's whole-tree mode, never an HTTP default.
            // Validate the complete selection before taking a lease or changing the index.
            if (request.Paths is not { Count: > 0 } || request.Paths.Any(p => !IsExplicitCommitPath(p)))
                throw new ValidationException(nameof(request.Paths),
                    "Paths must contain explicit repository-relative file paths.");

            var repo = caller.Task.RepoPath ?? caller.Task.WorkingDirectory;
            var trailers = new (string Key, string Value)[]
            {
                ("antiphon", "true"),
                ("antiphon-task", caller.Task.Id.ToString("D")),
                ("antiphon-commit", "gated"),
            };
            var result = await gated.CommitAsync(
                repo, request.Paths, request.Message, trailers, ct);
            return result.Outcome switch
            {
                GatedCommitOutcome.Committed when result.Sha is { } sha =>
                    Results.Ok(new CommitAgentTaskResponse(sha, result.Files)),
                GatedCommitOutcome.IgnoredPathStaged => throw new ConflictException(
                    "An ignored path would be staged.", "ignored_path_staged",
                    new Dictionary<string, object?> { ["refusals"] = result.Refusals }),
                GatedCommitOutcome.IgnoreRulesChanged => throw new ConflictException(
                    "Ignore rules changed.", "ignore_rules_changed",
                    new Dictionary<string, object?> { ["refusals"] = result.Refusals }),
                GatedCommitOutcome.NothingToCommit => throw new ConflictException(
                    "Nothing to commit.", "nothing_to_commit"),
                GatedCommitOutcome.RepositoryBusy => throw new ConflictException(
                    "Repository is busy.", "repository_busy"),
                GatedCommitOutcome.CommitFailed => throw new ConflictException(
                    "Commit failed.", "commit_failed",
                    new Dictionary<string, object?> { ["stderr"] = result.Stderr }),
                _ => throw new ConflictException("Commit refused.", "commit_failed"),
            };
        });

        // CARD-0495: /land/v2 is the same handler; an old process has no v2 route at all.
        tasks.MapPost("/{id}/land", QueueLandAsync);
        tasks.MapPost("/{id}/land/v2", QueueLandAsync);
    }

    private static async Task<IResult> QueueLandAsync(
        string id,
        LandAgentTaskRequest? request,
        AgentTaskService service,
        AgentTaskLandService lands,
        CancellationToken ct)
    {
        var taskId = await service.ResolveTaskIdAsync(id, ct);
        return Results.Accepted($"/api/agent-tasks/{taskId}",
            await lands.RequestAsync(taskId, request ?? new LandAgentTaskRequest(), ct, admissionWait: WorkspaceAdmissionWaitPolicy.Interactive));
    }

    private static bool IsExplicitCommitPath(string? path)
    {
        // This validates file names, not Git patterns. The Git adapter applies literal
        // pathspec semantics, including for legal bracket characters accepted here.
        if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path)
            || path.Any(c => char.IsControl(c) || "<>\"|?*:".Contains(c)))
            return false;
        return path.Replace('\\', '/').Split('/').All(segment => segment is not ("" or "." or ".."));
    }

    private static async Task<InternalDecisionQuestionRequest> ReadDecisionQuestionAsync(
        HttpRequest request, CancellationToken ct)
    {
        // Read a bounded UTF-8 document ourselves so malformed enum/GUID/JSON and unknown
        // fields use the same 422 contract as semantic validation, rather than binder 400.
        const int maxUtf8Bytes = InternalDecisionQuestionPolicy.MaxRequestChars * 4;
        await using var buffer = new MemoryStream();
        var chunk = new byte[4096];
        while (true)
        {
            var read = await request.Body.ReadAsync(chunk, ct);
            if (read == 0)
                break;
            if (buffer.Length + read > maxUtf8Bytes)
                throw new ValidationException("DecisionQuestion", "Decision question JSON is too large.",
                    "decision_question_invalid");
            buffer.Write(chunk, 0, read);
        }
        string json;
        try
        {
            json = new UTF8Encoding(false, true).GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (DecoderFallbackException)
        {
            throw new ValidationException("DecisionQuestion", "Decision question JSON is not UTF-8.",
                "decision_question_invalid");
        }
        if (json.Length > InternalDecisionQuestionPolicy.MaxRequestChars)
            throw new ValidationException("DecisionQuestion", "Decision question JSON is too large.",
                "decision_question_invalid");
        try
        {
            return JsonSerializer.Deserialize<InternalDecisionQuestionRequest>(
                json, InternalDecisionPolicy.JsonOptions)
                ?? throw new JsonException("A question object is required.");
        }
        catch (JsonException)
        {
            throw new ValidationException("DecisionQuestion", "Decision question JSON is invalid.",
                "decision_question_invalid");
        }
    }

    private static DistillationFeedback ParseDistillationFeedback(string? verdict)
    {
        if (string.IsNullOrWhiteSpace(verdict))
            throw new ValidationException(nameof(verdict), "Verdict is required (Good, Lost, or Noisy).");
        return verdict.Trim().ToLowerInvariant() switch
        {
            "good" => DistillationFeedback.Good,
            "lost" or "lostinformation" or "lost_information" => DistillationFeedback.LostInformation,
            "noisy" => DistillationFeedback.Noisy,
            _ => throw new ValidationException(
                nameof(verdict), "Verdict must be Good, Lost, or Noisy."),
        };
    }

    /// <summary>
    /// A request with no token is the MANUAL path (the UI, already authenticated by the app's own
    /// auth): no parent, no reply routing, result lands on the board. A request WITH one is an
    /// agent delegating, and the token decides whether it is allowed to.
    ///
    /// <para><b>A token-less caller inherits NOTHING</b> (CARD-0020 S1). This used to hand back
    /// <c>Directory.GetCurrentDirectory()</c> — the SERVER PROCESS's own cwd, which on this
    /// deployment is <c>&lt;repo&gt;\server</c>. That is not the caller's directory in any sense,
    /// and it silently became the one implicit permission
    /// <see cref="DelegationWorkspaceResolver"/> grants ("the parent's OWN tree"), so a shell
    /// <c>curl</c> with no token either authorised the server's own folder without anyone asking
    /// for it, or — for the repo root, which is that folder's PARENT — was refused as "outside the
    /// allowed roots" and told to edit config it did not need to edit (reproduced live twice,
    /// 2026-08-20). An empty directory makes <c>workingDirectory</c> effectively mandatory on this
    /// path and turns both silences into one explicit refusal.</para>
    ///
    /// <para>Internal rather than private so <c>AgentTaskCallerResolutionTests</c> can pin the
    /// no-token shape directly; there is nothing else to assert it through short of an HTTP round
    /// trip against a configured server.</para>
    /// </summary>
    internal static async Task<AgentTaskService.Caller> ResolveCallerAsync(
        HttpContext http, AgentTaskService service, CancellationToken ct)
    {
        var token = http.Request.Headers[TokenHeader].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(token))
            return new AgentTaskService.Caller(null, null, string.Empty);

        return await service.AuthenticateAsync(token, ct);
    }

    /// <summary>CARD-2719: the session a delegation token speaks for. A capability names no session.</summary>
    private static async Task<(Guid SessionId, DateTime? StandingGeneration)> CallerSessionAsync(
        HttpContext http, AgentTaskService service, CancellationToken ct)
    {
        var caller = await service.AuthenticateAsync(http.Request.Headers[TokenHeader].FirstOrDefault(), ct);
        if (caller.SessionId is not Guid sessionId || caller.Task is { } task && AgentTaskService.IsSettled(task.Status))
            throw new ForbiddenException("Held notes require a live session's own token (ANTIPHON_TASK_TOKEN).");
        return (sessionId, caller.AuthenticatedSessionGeneration);
    }

    /// <summary>
    /// GET remains a public status read. A stale or settled caller cannot acknowledge a report.
    /// </summary>
    internal static async Task<AgentTaskService.Caller?> ResolvePollingCallerAsync(
        HttpContext http, AgentTaskService service, CancellationToken ct)
    {
        try
        {
            var caller = await ResolveCallerAsync(http, service, ct);
            return caller.Task is { } task && AgentTaskService.IsSettled(task.Status) ? null : caller;
        }
        catch (ForbiddenException)
        {
            return null;
        }
    }

    private static void RejectUnknownListQueryKeys(IQueryCollection query)
    {
        foreach (var key in query.Keys)
        {
            if (AgentTaskScope.SupportedListQueryKeys.Any(supported =>
                    supported.Equals(key, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            throw new UnknownQueryParameterException(key, AgentTaskScope.SupportedListQueryKeys);
        }
    }

    private static IReadOnlyCollection<AgentTaskStatus>? ParseStatuses(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var statuses = new List<AgentTaskStatus>();
        foreach (var name in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Enum.TryParse<AgentTaskStatus>(name, ignoreCase: true, out var status)
                || !Enum.IsDefined(status))
            {
                throw new ValidationException("status", $"'{name}' is not a valid agent task status.");
            }

            statuses.Add(status);
        }

        return statuses.Distinct().ToArray();
    }
}
