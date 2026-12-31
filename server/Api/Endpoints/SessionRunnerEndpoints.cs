using System.Net.WebSockets;
using System.Text.Json;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Mvc;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.HostLoad;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Endpoints;

public sealed record RunnerDrainRequest(string? Reason, string? RedirectTo = null, bool RetireWhenIdle = false);

public sealed record RunnerDrainClearRequest(string? Reason);
/// <summary>
/// CARD-2436 D-3: an operator runner reset. <c>dryRun</c> previews the census and returns a one-time <c>operationId</c>;
/// an apply presents that id. A body with neither is refused <c>runner_reset_preview_required</c>. <c>allowYounger</c> is a
/// preview choice; <c>admission</c> is <c>stale</c> (default), <c>expendable</c> or <c>operator-expendable</c>.
/// </summary>
public sealed record RunnerRetireOperatorRequest(
    string? Reason,
    string? ConfirmRunnerId,
    bool DryRun = false,
    string? OperationId = null,
    bool AllowYounger = false,
    string? Admission = null,
    string? Requester = null);
public sealed record RunnerCapacityRequest(int Capacity, string? Reason);

public static class SessionRunnerEndpoints
{
    public static void MapSessionRunnerEndpoints(this WebApplication app)
    {
        app.MapPost("/api/session-runners/{runnerId}/temp-sweep-authority", async (
            string runnerId, TempSweepAuthorityCheck request, HttpContext http,
            PhoneHomeRunnerDirectory directory, [FromServices] RunnerWorktreeRetentionService retention, CancellationToken ct) =>
        {
            var secret = http.Request.Headers[PhoneHomeProtocol.SecretHeader].ToString();
            if (!directory.AuthenticateSecret(runnerId, secret))
                throw new ForbiddenException("Runner authentication failed.");
            return Results.Ok(await retention.CheckTempExecutionAsync(runnerId, request, ct));
        }).WithTags("SessionRunners");

        app.MapPost("/api/session-runners/{runnerId}/temp-sweep-disposition", async (
            string runnerId, TempSweepDisposition disposition, HttpContext http,
            PhoneHomeRunnerDirectory directory, [FromServices] RunnerWorktreeRetentionService retention, CancellationToken ct) =>
        {
            var secret = http.Request.Headers[PhoneHomeProtocol.SecretHeader].ToString();
            if (!directory.AuthenticateSecret(runnerId, secret))
                throw new ForbiddenException("Runner authentication failed.");
            return await retention.ReconcileTempDispositionAsync(runnerId, disposition, ct)
                ? Results.NoContent() : Results.Conflict();
        }).WithTags("SessionRunners");

        app.MapGet("/api/session-runners", async (
            HttpContext http,
            PhoneHomeRunnerDirectory directory,
            CancellationToken ct) =>
        {
            // A phone-home host can map this route without the database: no store, no occupancy.
            var store = http.RequestServices.GetService<AppDbContext>() is { } db ? new SessionRunnerCatalogueStore(db) : null;
            var delegation = http.RequestServices.GetService<IOptions<DelegationSettings>>()?.Value
                ?? new DelegationSettings();
            var prep = http.RequestServices.GetService<RemoteWorkspacePreparer>();
            var rows = await SessionRunnerCatalogue.ListAsync(directory, store, delegation, prep, ct);
            var load = http.RequestServices.GetService<HostLoadShadowCache>();
            // A phone-home host maps this route without the host-load graph. The default key is desktop.
            var keys = http.RequestServices.GetService<HostLoadRunnerKeys>() ?? HostLoadRunnerKeys.Default;
            return Results.Ok(rows.Select(r => r with { Load = load?.Get(keys.Canonical(r.RunnerId)) }));
        }).WithTags("SessionRunners");

        app.MapPost(PhoneHomeProtocol.RegisterPath, (
            HttpContext http,
            PhoneHomeRegistrationRequest request,
            PhoneHomeRunnerDirectory directory,
            IOptions<PhoneHomeRunnerSettings> settings) =>
        {
            if (!settings.Value.Enabled)
                throw new ConflictException("Phone-home runner is disabled.", "phone_home_disabled");
            var secret = http.Request.Headers[PhoneHomeProtocol.SecretHeader].ToString();
            if (!directory.AuthenticateSecret(request.RunnerId, secret))
                throw new ForbiddenException("Runner authentication failed.");
            try
            {
                return Results.Ok(directory.Register(request));
            }
            catch (ServiceUnavailableException ex) when (ex.Code == PhoneHomeRunnerDirectory.RegistrationBusy)
            {
                http.Response.Headers.RetryAfter = "1";
                throw;
            }
        }).WithTags("SessionRunners");

        app.MapGet("/api/session-runners/{runnerId}/status", (
            string runnerId,
            PhoneHomeRunnerDirectory directory, HttpContext http) =>
        {
            // Same optional graph as the catalogue: an unregistered key stays on the default desktop fold.
            var keys = http.RequestServices.GetService<HostLoadRunnerKeys>() ?? HostLoadRunnerKeys.Default;
            var load = http.RequestServices.GetService<HostLoadShadowCache>()?.Status(keys.Canonical(runnerId));
            return Results.Ok(directory.Status(runnerId) with { Load = load });
        }).WithTags("SessionRunners");

        app.MapGet("/api/session-runners/{runnerId}/capacity", async (
            string runnerId, PhoneHomeRunnerDirectory directory, [FromServices] HostBudgetService budgets,
            [FromServices] AppDbContext db, CancellationToken ct) =>
            Results.Ok(await CapacityAsync(runnerId, directory, budgets, db, ct)))
            .WithTags("SessionRunners");

        app.MapPut("/api/session-runners/{runnerId}/capacity", async (
            string runnerId, RunnerCapacityRequest body, PhoneHomeRunnerDirectory directory,
            [FromServices] HostBudgetService budgets,
            [FromServices] AppDbContext db, TimeProvider clock, CancellationToken ct) =>
        {
            var reason = body.Reason?.Trim() ?? "";
            if (reason.Length is < 1 or > 400)
                throw new ValidationException("reason", "A reason of 1 to 400 characters is required.");
            var old = directory.DeclaredCapacity(runnerId);
            PhoneHomeSetCapacityResponse applied;
            try
            {
                applied = await directory.SetDeclaredCapacityAsync(runnerId, body.Capacity, reason, ct);
            }
            catch (ConflictException ex)
            {
                db.AgentIncidents.Add(new AgentIncident
                {
                    Id = Guid.NewGuid(), Kind = AgentIncidentKind.RunnerCapacityChanged,
                    Severity = AlertSeverity.Warning, CreatedAt = clock.GetUtcNow().UtcDateTime,
                    Message = $"Runner '{runnerId}' capacity {old?.ToString() ?? "unknown"} -> {body.Capacity} refused: {reason}",
                    FailureReason = ex.Code,
                });
                await db.SaveChangesAsync(ct);
                throw;
            }
            db.AgentIncidents.Add(new AgentIncident
            {
                Id = Guid.NewGuid(), Kind = AgentIncidentKind.RunnerCapacityChanged,
                Severity = AlertSeverity.Info, CreatedAt = clock.GetUtcNow().UtcDateTime,
                Message = $"Runner '{runnerId}' capacity {old?.ToString() ?? "unknown"} -> {applied.Capacity} " +
                    $"(runner persisted at {applied.Path}): {reason}",
            });
            await db.SaveChangesAsync(ct);
            return Results.Ok(await CapacityAsync(runnerId, directory, budgets, db, ct));
        }).WithTags("SessionRunners");

        app.MapPost("/api/session-runners/{runnerId}/drain", async (
            HttpContext http,
            string runnerId,
            RunnerDrainRequest body,
            RunnerStateService drains,
            IOptions<PhoneHomeRunnerSettings> settings,
            CancellationToken ct) =>
        {
            OperatorCredential.Require(http, settings.Value, "Draining a runner requires the operator token.");
            await drains.DrainAsync(runnerId, body.Reason, body.RedirectTo, body.RetireWhenIdle, ct);
            return Results.Ok();
        }).WithTags("SessionRunners");

        app.MapPost("/api/session-runners/{runnerId}/drain/clear", async (
            HttpContext http,
            string runnerId,
            RunnerDrainClearRequest body,
            RunnerStateService drains,
            IOptions<PhoneHomeRunnerSettings> settings,
            CancellationToken ct) =>
        {
            OperatorCredential.Require(http, settings.Value, "Clearing a drain requires the operator token.");
            // Resolved from the request, not a handler parameter: a phone-home host that does not
            // register the task service still has to build this route, and an unregistered
            // parameter makes every route on the host fail.
            Guid? updatedByTaskId = null;
            var db = http.RequestServices.GetService<AppDbContext>();
            var token = http.Request.Headers[AgentTaskEndpoints.TokenHeader].FirstOrDefault();
            if (db is not null && !string.IsNullOrWhiteSpace(token))
            {
                var hash = AgentTaskService.HashToken(token);
                updatedByTaskId = await db.AgentTasks.AsNoTracking()
                    .Where(t => t.TokenHash == hash)
                    .Select(t => (Guid?)t.Id)
                    .FirstOrDefaultAsync(ct);
            }

            await drains.ClearAsync(runnerId, body.Reason, updatedByTaskId, ct);
            return Results.Ok();
        }).WithTags("SessionRunners");

        // CARD-2140 S3b-2. The operator read of runner desktop's slot ledger (slots, generations, holders, open quarantines).
        // A phone-home runner's pool is read from its heartbeat in GET /api/session-runners.
        app.MapGet("/api/session-runners/{runnerId}/workspace-slots", async (
            HttpContext http, string runnerId, IOptions<PhoneHomeRunnerSettings> settings, CancellationToken ct) =>
        {
            OperatorCredential.Require(http, settings.Value, "Reading a workspace slot ledger requires the operator token.");
            if (runnerId != RunnerPlatformWire.DesktopId)
                return Results.Conflict(new { error = "workspace_slot_ledger_desktop_only", detail = "The slot ledger is read from runner desktop; read a phone-home runner's pool in GET /api/session-runners." });
            return Results.Ok(await DirectWorkspaceSlotOperations.ReadAsync(http.RequestServices.GetService<IDirectWorkspaceSlotClient>(), ct));
        }).WithTags("SessionRunners");

        // CARD-0824 S1 D-C. Operator cold reset of one named workspace slot of one runner. Anything else is refused
        // here and by the runner. The runner runs it at once on a Free slot and only records it as pending on a leased
        // one (it then runs inside that slot's release).
        app.MapPost("/api/session-runners/{runnerId}/workspace-slots/cold-reset", async (
            HttpContext http,
            string runnerId,
            WorkspaceSlotColdResetRouteRequest body,
            IOptions<PhoneHomeRunnerSettings> settings,
            ILoggerFactory loggers,
            CancellationToken ct) =>
        {
            OperatorCredential.Require(http, settings.Value, "A workspace slot cold reset requires the operator token.");
            if (body.All || body.Slots is not { Count: 1 } slots || string.IsNullOrWhiteSpace(slots[0]))
                return Results.BadRequest(new { error = WorkspaceSlotCodes.ColdResetNeedsOneSlot, detail = "A cold reset names exactly one slot (slots: [\"ws-01\"], or --slot ws-01). For one task use delegate create --cold-workspace." });
            if (string.IsNullOrWhiteSpace(body.Reason))
                return Results.BadRequest(new { error = "workspace_slot_cold_reset_invalid", detail = "Give a reason." });
            var requester = string.IsNullOrWhiteSpace(body.Requester) ? "operator" : body.Requester.Trim();
            var request = new PhoneHomeWorkspaceSlotColdResetRequest(
                Guid.NewGuid(), slots, false, requester, body.Reason.Trim());
            loggers.CreateLogger("WorkspaceSlotColdReset").LogInformation(
                "Workspace slot cold reset {RequestId} on runner {RunnerId} by {Requester}: {Slot} ({Reason})",
                request.RequestId, runnerId, requester, slots[0], request.Reason);
            // CARD-2140 S3b-2: runner desktop is the direct runner; its targets come from one ledger read.
            if (runnerId == RunnerPlatformWire.DesktopId)
                return Results.Ok(await DirectWorkspaceSlotOperations.ColdResetAsync(http.RequestServices.GetService<IDirectWorkspaceSlotClient>(),
                    slots[0], requester, request.Reason, http.Request.Headers[OperatorTokenFile.Header].ToString(), ct));
            var directory = http.RequestServices.GetRequiredService<ISessionRunnerDirectory>();
            if (directory.Resolve(runnerId) is not PhoneHomeRunnerClient runner)
                return Results.Conflict(new { error = "workspace_slot_runner_not_phone_home", detail = "Workspace slots are a phone-home runner feature." });
            return Results.Ok(await runner.ColdResetWorkspaceSlotsAsync(request, ct));
        }).WithTags("SessionRunners");

        // CARD-1960. The operator's exit from an open quarantined slot directory: forwards the runner's
        // WorkspaceSlotQuarantineRelease (CARD-0824 S1 D-D). Everything the runner would refuse is refused here, before
        // anything is sent; the runner's answer (removed, refused, removal_failed) is returned as 200. The runner request
        // has no requester, so the requester is folded into the reason it records.
        app.MapPost("/api/session-runners/{runnerId}/workspace-slots/quarantine/{dirId}/release", async (
            HttpContext http,
            string runnerId,
            string dirId,
            WorkspaceSlotQuarantineReleaseRouteRequest body,
            IOptions<PhoneHomeRunnerSettings> settings,
            ILoggerFactory loggers,
            CancellationToken ct) =>
        {
            OperatorCredential.Require(http, settings.Value, "Releasing a quarantined workspace slot directory requires the operator token.");
            var reason = body.Reason?.Trim() ?? "";
            var requester = string.IsNullOrWhiteSpace(body.Requester) ? "operator" : body.Requester.Trim();
            var presented = http.Request.Headers[OperatorTokenFile.Header].ToString();
            if (QuarantineReleaseRefusal(dirId, body.Disposition, reason, requester, presented) is { } refusal)
                return Results.BadRequest(new { error = "workspace_slot_quarantine_release_invalid", detail = refusal });
            var request = new PhoneHomeWorkspaceSlotQuarantineReleaseRequest(dirId, body.Disposition, RecordedReason(reason, requester));
            PhoneHomeWorkspaceSlotQuarantineReleaseResponse answer;
            // CARD-2140 S3b-2: runner desktop is the direct runner; the directory generation comes from one ledger read.
            if (runnerId == RunnerPlatformWire.DesktopId)
                answer = await DirectWorkspaceSlotOperations.ReleaseQuarantineAsync(http.RequestServices.GetService<IDirectWorkspaceSlotClient>(),
                    dirId, request.Disposition, request.Reason, presented, ct);
            else if (http.RequestServices.GetRequiredService<ISessionRunnerDirectory>().Resolve(runnerId) is PhoneHomeRunnerClient runner)
                answer = await runner.ReleaseWorkspaceSlotQuarantineAsync(request, ct);
            else
                return Results.Conflict(new { error = "workspace_slot_runner_not_phone_home", detail = "Workspace slots are a phone-home runner feature." });
            loggers.CreateLogger("WorkspaceSlotQuarantineRelease").LogWarning(
                "Workspace slot quarantine {DirId} on runner {RunnerId} release {Disposition} by {Requester} ({Reason}) outcome={Outcome}",
                dirId, runnerId, request.Disposition, requester, reason, answer.Outcome);
            return Results.Ok(answer);
        }).WithTags("SessionRunners");

        app.MapPost("/api/session-runners/{runnerId}/workspace-slots/{slotId}/release-terminal", async (
            HttpContext http, string runnerId, string slotId, TerminalSlotReleaseRequest body,
            IOptions<PhoneHomeRunnerSettings> settings, CancellationToken ct) =>
        {
            OperatorCredential.Require(http, settings.Value, "Terminal workspace release requires the operator token.");
            var presented = http.Request.Headers[OperatorTokenFile.Header].ToString();
            var requester = body.Requester ?? "operator";
            if (body.TaskId == Guid.Empty || body.Revision == Guid.Empty || body.Generation <= 0
                || !TerminalSlotRelease.IsSlotId(slotId) || string.IsNullOrWhiteSpace(body.Reason)
                || string.IsNullOrWhiteSpace(requester) || !WorkspaceSlotReleaseService.IsAcceptableRequester(runnerId, presented))
                throw new BadRequestException("Give one runner, slot, task, generation, revision and reason.");
            if (ReleaseTextRefusal(body.Reason, requester, presented) is { } refusal)
                throw new BadRequestException(refusal);

            var services = http.RequestServices;
            var outcome = await services.GetRequiredService<WorkspaceSlotReleaseService>().ReleaseTerminalAsync(
                runnerId, slotId, body, requester, services.GetRequiredService<ISetBasedWriter>(), SendAsync, ct);
            return Results.Ok(new { runnerId, slotId, body.TaskId, body.Generation, body.Revision, outcome });

            Task<string> SendAsync(TerminalSlotRelease lease, CancellationToken token)
            {
                if (services.GetRequiredService<ISessionRunnerDirectory>().Resolve(runnerId) is not PhoneHomeRunnerClient runner)
                    throw new ConflictException("A phone-home runner is required.", "workspace_slot_runner_not_phone_home");
                return runner.ReleaseTerminalAsync(lease, token);
            }
        }).WithTags("SessionRunners");

        app.MapPost("/api/session-runners/{runnerId}/workspace-slots/release-authority", async (
            string runnerId, SlotReleaseAuthorityCheck check, HttpContext http,
            PhoneHomeRunnerDirectory directory, CancellationToken ct) =>
        {
            if (!directory.AuthenticateSecret(runnerId, http.Request.Headers[PhoneHomeProtocol.SecretHeader].ToString()))
                throw new ForbiddenException("Runner authentication failed.");
            var denied = new SlotReleaseAuthority(check.RequestId, false, WorkspaceSlotReleaseService.ChangedCode);
            if (check.RequestId == Guid.Empty || check.Lease?.RunnerId != runnerId)
                return Results.Ok(denied);
            var decision = await http.RequestServices.GetRequiredService<WorkspaceSlotReleaseService>().CheckTerminalAsync(check, ct);
            var live = directory.SnapshotLive(runnerId);
            return Results.Ok(live is { SocketOpen: true, DispatchEligible: true } && live.Epoch == check.Epoch
                && live.RunnerStoreId == check.Lease.RunnerStoreId ? decision : denied);
        }).WithTags("SessionRunners");

        // CARD-0824 review f4c293bc D-1. The operator's way out of workspace_slot_release_stuck: records the release
        // of the task's slot and generation on the runner it is bound to once the bounded slot_unknown attempts are
        // spent, so a held drain rebind (or the reconciler) can move on. Nothing is sent to the runner. CARD-1649: only the
        // stuck task attempt, never a Dispatched, Working or Blocked task, and the audit names the requester. Services come
        // from the request: a phone-home host without the database still has to build this route.
        app.MapPost("/api/session-runners/{runnerId}/workspace-slots/{slotId}/record-release", async (
            HttpContext http,
            string runnerId,
            string slotId,
            WorkspaceSlotRecordReleaseRouteRequest body,
            IOptions<PhoneHomeRunnerSettings> settings,
            ILoggerFactory loggers,
            CancellationToken ct) =>
        {
            OperatorCredential.Require(http, settings.Value, "Recording a workspace slot release requires the operator token.");
            var reason = body.Reason?.Trim() ?? "";
            if (reason.Length is < 1 or > RunnerStateService.MaxReasonLength)
                throw new BadRequestException("Give a reason of 1 to 200 characters.");
            // CARD-1649 A-2. The audit names who recorded the release: bounded, printable and never the operator token
            // (CARD-1656 A-3, A-4: no format or separator characters, and the token in no letter case).
            var requester = string.IsNullOrWhiteSpace(body.Requester) ? "operator" : body.Requester.Trim();
            var presented = http.Request.Headers[OperatorTokenFile.Header].ToString();
            if (!WorkspaceSlotReleaseService.IsAcceptableRequester(requester, presented))
                throw new BadRequestException(
                    $"Give a requester of at most {WorkspaceSlotReleaseService.MaxRequesterLength} UTF-16 code units of printable characters that is not a credential.");
            // Review 90496e19 N-2: on runner desktop the record also asks the runner to free the lease; its answer is returned.
            var runnerRelease = await WorkspaceSlotReleaseService.RecordOperatorReleaseAsync(
                http.RequestServices.GetRequiredService<IWorkspaceSlotReleaseStore>(),
                http.RequestServices.GetRequiredService<IUnitOfWork>(),
                http.RequestServices.GetRequiredService<ISetBasedWriter>(),
                http.RequestServices.GetRequiredService<TimeProvider>(), runnerId, slotId, body.TaskId, body.Generation, reason, requester, ct,
                http.RequestServices.GetService<IDirectWorkspaceSlotClient>());
            loggers.CreateLogger("WorkspaceSlotRecordRelease").LogWarning(
                "Workspace slot {Slot} generation {Generation} of task {Task} on runner {RunnerId} recorded released by the operator {Requester} ({Reason}) runnerRelease={RunnerRelease}",
                slotId, body.Generation, body.TaskId, runnerId, requester, reason, runnerRelease ?? "not_sent");
            return runnerRelease is null ? Results.Ok() : Results.Ok(new { runnerRelease });
        }).WithTags("SessionRunners");

        app.MapPost("/api/session-runners/{runnerId}/retire", async (
            HttpContext http,
            string runnerId,
            RunnerRetireOperatorRequest body,
            PhoneHomeRunnerDirectory directory,
            IOptions<PhoneHomeRunnerSettings> settings,
            TimeProvider clock,
            CancellationToken ct) =>
        {
            OperatorCredential.Require(http, settings.Value, "Retiring a runner requires the operator token.");
            var reason = body.Reason?.Trim() ?? "";
            if (body.ConfirmRunnerId != runnerId || reason.Length is < 1 or > RunnerStateService.MaxReasonLength)
                throw new BadRequestException("Confirm the runner id and provide a reason of 1 to 200 characters.");
            var requester = string.IsNullOrWhiteSpace(body.Requester) ? "operator" : body.Requester.Trim();
            if (!WorkspaceSlotReleaseService.IsAcceptableRequester(requester, http.Request.Headers[OperatorTokenFile.Header].ToString()))
                throw new BadRequestException(
                    $"Give a requester of at most {WorkspaceSlotReleaseService.MaxRequesterLength} UTF-16 code units of printable characters that is not a credential.");
            var admission = (body.Admission?.Trim().ToLowerInvariant() ?? "stale") switch
            {
                "" or "stale" => RunnerResetAdmission.Stale,
                "expendable" => RunnerResetAdmission.Expendable,
                "operator-expendable" => RunnerResetAdmission.OperatorExpendable,
                _ => throw new BadRequestException("admission is stale, expendable or operator-expendable."),
            };
            var db = http.RequestServices.GetRequiredService<AppDbContext>();
            var logger = http.RequestServices.GetRequiredService<ILogger<RunnerRetireService>>();
            var service = new RunnerRetireService(new RunnerRetireStore(db), new EfUnitOfWork(db), directory, settings.Value, clock, logger,
                previews: http.RequestServices.GetRequiredService<RunnerResetPreviewStore>());
            if (body.DryRun)
                return Results.Ok(await service.PreviewAsync(runnerId, admission, body.AllowYounger, reason, requester, ct));
            return Results.Ok(await service.ApplyAsync(runnerId, body.OperationId, body.AllowYounger, ct));
        }).WithTags("SessionRunners");

        app.MapGet("/api/session-runners/{runnerId}/slots", async (
            string runnerId,
            PhoneHomeRunnerDirectory directory,
            [FromServices] AppDbContext db,
            CancellationToken ct) =>
            Results.Ok(await RunnerSlotService.ListAsync(directory, new RunnerSlotStore(db), runnerId, ct)))
            .WithTags("SessionRunners");

        const string releaseIntentsPath = "/api/session-runners/slots/release-intents";
        app.MapGet(releaseIntentsPath, async (
            HttpContext http, string? runnerId, Guid? sessionId, Guid? after, int? limit,
            IOptions<PhoneHomeRunnerSettings> settings, [FromServices] AppDbContext db, CancellationToken ct) =>
        {
            OperatorCredential.Require(http, settings.Value, "Listing pending release intents requires the operator token.");
            if (limit is < 1 or > 200)
                throw new ValidationException("limit", "Give a page limit between 1 and 200.");
            return Results.Ok(await RunnerSlotService.ListPendingIntentsAsync(
                new RunnerSlotStore(db), runnerId, sessionId, after, limit ?? 100, ct));
        }).WithTags("SessionRunners");

        const string releaseIntentPath = releaseIntentsPath + "/{intentId:guid}";
        app.MapGet(releaseIntentPath, async (
            HttpContext http, Guid intentId, IOptions<PhoneHomeRunnerSettings> settings,
            [FromServices] AppDbContext db, CancellationToken ct) =>
        {
            OperatorCredential.Require(http, settings.Value, "Reading release intent history requires the operator token.");
            return Results.Ok(await RunnerSlotService.GetIntentAsync(new RunnerSlotStore(db), intentId, ct));
        }).WithTags("SessionRunners");

        app.MapPost(releaseIntentPath + "/close", async (
            HttpContext http, Guid intentId, RunnerSlotIntentCloseRequest body,
            IOptions<PhoneHomeRunnerSettings> settings, [FromServices] AppDbContext db,
            TimeProvider clock, CancellationToken ct) =>
        {
            OperatorCredential.Require(http, settings.Value, "Closing a release intent requires the operator token.");
            var requester = body.Requester?.Trim() ?? "";
            var evidence = body.Evidence?.Trim() ?? "";
            var presented = http.Request.Headers[OperatorTokenFile.Header].ToString();
            if (requester.Length == 0 || !WorkspaceSlotReleaseService.IsAcceptableRequester(requester, presented))
                throw new ValidationException("requester",
                    $"Give a requester of 1 to {WorkspaceSlotReleaseService.MaxRequesterLength} printable characters that holds no credential.");
            if (evidence.Length is < 1 or > 2000 || evidence.Contains('\0')
                || evidence.Contains(presented, StringComparison.OrdinalIgnoreCase))
                throw new ValidationException("evidence", "Give 1 to 2000 characters of closure evidence that holds no credential.");
            return Results.Ok(await RunnerSlotService.CloseIntentAsync(new RunnerSlotStore(db), intentId, requester, evidence, clock, ct));
        }).WithTags("SessionRunners");

        app.MapPost("/api/session-runners/{runnerId}/slots/{sessionId:guid}/release", async (
            HttpContext http,
            string runnerId,
            Guid sessionId,
            RunnerSlotReleaseRequest body,
            PhoneHomeRunnerDirectory directory,
            IOptions<PhoneHomeRunnerSettings> settings,
            [FromServices] AppDbContext db,
            CancellationToken ct) =>
        {
            RequireOperator(http, settings.Value);
            var store = new RunnerSlotStore(db);
            var work = new EfUnitOfWork(db);
            return await ReleaseOrReconcileAsync(
                intents => RunnerSlotService.ReleaseAsync(directory, store, work, runnerId, sessionId, body.Reason, ct, intents),
                directory, store, work, ct);
        }).WithTags("SessionRunners");

        app.MapPost("/api/session-runners/{runnerId}/slots/release-orphans", async (
            HttpContext http,
            string runnerId,
            RunnerSlotReleaseRequest body,
            PhoneHomeRunnerDirectory directory,
            IOptions<PhoneHomeRunnerSettings> settings,
            [FromServices] AppDbContext db,
            [FromServices] IServiceProvider services,
            CancellationToken ct) =>
        {
            RequireOperator(http, settings.Value);
            return await ReleaseOrReconcileAsync(
                _ => RunnerSlotService.ReleaseOrphansAsync(runnerId, body.Reason, ct,
                    services.GetService<TerminalRunnerSeatReleaseService>()),
                directory, new RunnerSlotStore(db), new EfUnitOfWork(db), ct);
        }).WithTags("SessionRunners");

        app.MapGet("/api/session-runners/{runnerId}/provider-auth/{provider}", async (
            string runnerId,
            string provider,
            PhoneHomeRunnerDirectory directory,
            CancellationToken ct) =>
            Results.Ok(await directory.RequestProviderAuthAsync(runnerId, provider, ct)))
            .WithTags("SessionRunners");

        app.MapGet("/api/session-runners/{runnerId}/connect", async (
            string runnerId,
            HttpContext http,
            PhoneHomeRunnerDirectory directory,
            IOptions<PhoneHomeRunnerSettings> settings,
            ILogger<PhoneHomeLiveConnection> logger,
            IHostApplicationLifetime lifetime,
            CancellationToken ct) =>
        {
            if (!settings.Value.Enabled)
                throw new ConflictException("Phone-home runner is disabled.", "phone_home_disabled");
            if (!http.WebSockets.IsWebSocketRequest)
                throw new ConflictException("WebSocket upgrade is required.", "phone_home_websocket_required");
            var ticket = http.Request.Headers[PhoneHomeProtocol.TicketHeader].ToString();
            if (string.IsNullOrWhiteSpace(ticket))
                throw new ForbiddenException("Connection ticket is required.");
            directory.PeekTicket(runnerId, ticket);
            var batches = http.WebSockets.WebSocketRequestedProtocols.Contains(PhoneHomeEventPayload.TranscriptProtocol);
            var socket = await http.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
            {
                SubProtocol = batches ? PhoneHomeEventPayload.TranscriptProtocol : null,
                DangerousEnableCompression = batches,
                DisableServerContextTakeover = true,
            });
            PhoneHomeLiveConnection connection;
            try
            {
                connection = await directory.AcceptConnectAsync(runnerId, ticket, socket);
            }
            catch
            {
                socket.Dispose();
                throw;
            }

            var connectionId = http.Connection.Id;
            var remoteIp = http.Connection.RemoteIpAddress?.ToString();
            var remotePort = http.Connection.RemotePort;
            logger.LogInformation(
                "Phone-home connection {RunnerId} epoch {Epoch} accepted: capacity {Capacity}, platform {Platform}, build {BuildVersion} connection {ConnectionId} peer {RemoteIp}:{RemotePort}",
                connection.RunnerId, connection.Epoch, connection.Capacity, connection.Platform,
                connection.Capabilities?.Version, connectionId, remoteIp, remotePort);

            // CARD-0679 D-1: every end is classified once, recorded once and logged once. A runner
            // dropping its socket is a transport event, not an unhandled request error; only a
            // receive fault nobody classified still reaches the exception middleware.
            // CARD-0716 D-1: the receive loop also ends when this host is stopping, so the close
            // frame goes out before Kestrel's shutdown timeout aborts the upgraded connection.
            // ReceiveAsync treats cancellation as Abort(), which would tear the socket down before
            // DisposeAsync can send 1001. Watch the host stop beside the receive instead, and leave
            // the socket open so the close frame is a send concurrent with that receive.
            string reason;
            Exception? fault = null;
            WebSocketException? transportFault = null;
            var receive = connection.ReceiveLoopAsync(ct, logger);
            var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using (lifetime.ApplicationStopping.UnsafeRegister(
                static state => ((TaskCompletionSource)state!).TrySetResult(), stopping))
            {
                var winner = await Task.WhenAny(receive, stopping.Task);
                if (winner == stopping.Task && !receive.IsCompleted)
                {
                    reason = "request_aborted";
                    _ = receive.ContinueWith(
                        static completed => { _ = completed.Exception; },
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
                else
                {
                    try
                    {
                        await receive;
                        reason = ct.IsCancellationRequested ? AbortReason(lifetime) : "close_received";
                    }
                    catch (PhoneHomeTransportException ex) when (ex.Code == PhoneHomeProblemTypes.EventOverflow
                        || ex.Code == PhoneHomeProblemTypes.MessageTooLarge)
                    {
                        reason = ex.Code;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        reason = AbortReason(lifetime);
                    }
                    catch (WebSocketException ex)
                    {
                        reason = "transport_abort";
                        transportFault = ex;
                    }
                    catch (Exception) when (connection.LastDisconnectReason is { } recorded)
                    {
                        // Superseded by a newer connection, whose accept disposed this socket under the read.
                        reason = recorded;
                    }
                    catch (Exception ex)
                    {
                        reason = $"receive_fault:{ex.GetType().Name}";
                        fault = ex;
                    }
                }
            }

            try
            {
                directory.Disconnect(connection, reason);
                var lifetimeSeconds = (connection.Clock.GetUtcNow() - connection.StartedAtUtc).TotalSeconds;
                var recordedReason = connection.LastDisconnectReason ?? reason;
                string? wsError = null;
                string? socketError = null;
                if (transportFault is not null)
                    (wsError, socketError) = PhoneHomeTransportFault.Describe(transportFault);
                LogEnded(
                    logger, connection, recordedReason, lifetimeSeconds, connectionId, wsError, socketError);
            }
            finally
            {
                // CARD-0679 D-5: every waiter fails with phone_home_connection_closed_in_flight naming this reason.
                await connection.DisposeAsync(connection.LastDisconnectReason ?? reason);
            }

            if (fault is not null)
                ExceptionDispatchInfo.Capture(fault).Throw();
        }).WithTags("SessionRunners");
    }

    /// <summary>
    /// CARD-0679 D-1 / CARD-0716 D-6: one ended warning. The state is an explicit list because the
    /// framework formatter drops a named hole once the line carries the connection id and both
    /// transport codes, and the tests read those names off the structured state.
    /// </summary>
    private static void LogEnded(
        ILogger logger,
        PhoneHomeLiveConnection connection,
        string reason,
        double lifetimeSeconds,
        string? connectionId,
        string? wsError,
        string? socketError)
    {
        var snapshot = connection.AccountingSnapshot();
        var socketState = connection.SocketState;
        var inFlight = connection.InFlight;
        var waiters = connection.PendingWaiters;
        var diagnostics = JsonSerializer.Serialize(connection.Diagnostics.Snapshot(), PhoneHomeFraming.Json);
        var overflow = JsonSerializer.Serialize(connection.OverflowAt, PhoneHomeFraming.Json);
        var mode = connection.EventWindow is null ? "legacy" : "window-v1";
        var pressure = JsonSerializer.Serialize(connection.ProducerPressure, PhoneHomeFraming.Json);
        var message =
            $"Phone-home connection {connection.RunnerId} epoch {connection.Epoch} ended: {reason} after {lifetimeSeconds:0.0}s; "
            + $"socket {socketState}; pending {snapshot.PendingEvents} events / {snapshot.PendingEventBytes} bytes; "
            + $"received total {snapshot.ReceivedEvents} events / {snapshot.ReceivedPayloadBytes} payload UTF-8 bytes; in flight {inFlight}; failing {waiters} waiters; "
            + $"mode {mode}; producerPressure {pressure}; oldestMs {snapshot.OldestPendingMs}; overflowAt {overflow}; diagnostics {diagnostics}; connection {connectionId}";
        if (wsError is not null)
            message += $" wsError {wsError} socketError {socketError}";

        var state = new List<KeyValuePair<string, object?>>
        {
            new("RunnerId", connection.RunnerId),
            new("Epoch", connection.Epoch),
            new("Reason", reason),
            new("LifetimeSeconds", lifetimeSeconds),
            new("SocketState", socketState),
            new("PendingEvents", snapshot.PendingEvents),
            new("PendingEventBytes", snapshot.PendingEventBytes),
            new("ReceivedEvents", snapshot.ReceivedEvents),
            new("ReceivedPayloadBytes", snapshot.ReceivedPayloadBytes),
            new("OldestPendingMs", snapshot.OldestPendingMs),
            new("OverflowAt", overflow),
            new("Diagnostics", diagnostics),
            new("EventMode", mode),
            new("ProducerPressure", pressure),
            new("InFlight", inFlight),
            new("Waiters", waiters),
            new("ConnectionId", connectionId),
        };
        if (wsError is not null)
        {
            state.Add(new("WsError", wsError));
            state.Add(new("SocketError", socketError));
        }

        state.Add(new("{OriginalFormat}", message));
        logger.Log(LogLevel.Warning, new EventId(0), state, exception: null, static (values, _) =>
            values.LastOrDefault(pair => pair.Key == "{OriginalFormat}").Value as string ?? "");
    }

    /// <summary>
    /// CARD-0679 D-1: Kestrel cancels RequestAborted both when the runner's connection drops under
    /// the read and when this host stops. Only the second is the server aborting the request.
    /// </summary>
    private static string AbortReason(IHostApplicationLifetime lifetime) =>
        lifetime.ApplicationStopping.IsCancellationRequested ? "request_aborted" : "transport_abort";

    private static async Task<RunnerCapacityDto> CapacityAsync(
        string runnerId, PhoneHomeRunnerDirectory directory, HostBudgetService budgets,
        AppDbContext db, CancellationToken ct)
    {
        if (runnerId == PhoneHomeProtocol.LocalRunnerId
            || !directory.KnownRunnerIds.Contains(runnerId, StringComparer.Ordinal))
            throw new NotFoundException("SessionRunner", runnerId);
        var status = directory.Status(runnerId);
        var limit = await budgets.EffectiveAsync(runnerId, ct);
        var sessions = await db.AgentSessions.AsNoTracking().CountAsync(s => s.RunnerId == runnerId
            && (s.Status == SessionStatus.Created || s.Status == SessionStatus.Starting
                || s.Status == SessionStatus.Running || s.Status == SessionStatus.Stopping), ct);
        var pending = await db.AgentTasks.AsNoTracking().CountAsync(t => t.RunnerId == runnerId
            && t.Status == AgentTaskStatus.Queued && t.AgentSessionId == null
            && t.RemoteWorktreePath != null, ct);
        return new RunnerCapacityDto(runnerId, limit.Declared, directory.MaxCapacity(runnerId),
            limit.Configured, limit.Effective, sessions + pending,
            status.Available, status.DispatchEligible);
    }

    /// <summary>
    /// CARD-0653: force-release needs the operator credential. The client address proves nothing:
    /// the public vhost arrives through Caddy and Vite as a loopback connection.
    /// </summary>
    private static void RequireOperator(HttpContext http, PhoneHomeRunnerSettings settings) =>
        OperatorCredential.Require(
            http, settings, "Force-release requires the operator token (scripts/antiphon runner-slots sends it).");

    /// <summary>
    /// A save that fails after the runner has released leaves a pending intent. Finish that
    /// audit before answering. The answer is about this request's own intents only: finishing an
    /// earlier request's intent says nothing about this one, and a failure that recorded no
    /// intent, or any intent of this request that is not released, is still a failure.
    /// </summary>
    private static async Task<IResult> ReleaseOrReconcileAsync(
        Func<ICollection<Guid>, Task<RunnerSlotReleaseDto>> release,
        PhoneHomeRunnerDirectory directory,
        IRunnerSlotStore store,
        IUnitOfWork work,
        CancellationToken ct)
    {
        var intents = new List<Guid>();
        Exception? failed = null;
        try
        {
            return Results.Ok(await release(intents));
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ValidationException)
        {
            failed = ex;
        }

        work.Discard();
        await RunnerSlotService.ReconcilePendingReleasesAsync(directory, store, work, ct);
        var outcomes = await RunnerSlotService.IntentOutcomesAsync(store, intents, ct);
        if (outcomes.Count == 0 || outcomes.Count != intents.Count
            || outcomes.Any(outcome => outcome.Outcome != "released"))
            ExceptionDispatchInfo.Capture(failed!).Throw();
        var released = outcomes.Select(outcome => outcome.SessionId).ToArray();
        return Results.Ok(new RunnerSlotReleaseDto(released.Length, released, outcomes));
    }
    private static readonly string[] QuarantineDispositions = ["Pushed", "AcceptLoss", "Removed"];

    /// <summary>
    /// CARD-1960 D-2. Why a quarantine release is refused before anything is sent, or null. The dirId is the runner's
    /// 12 lower-case hex digits; the disposition is one of the runner's three, compared ordinally; the reason is 1 to 200
    /// characters and the requester passes the record-release rule. Neither may hold the presented operator token in any
    /// letter case, and the reason has no control, format or separator character: both are logged and recorded.
    /// </summary>
    private static string? QuarantineReleaseRefusal(string dirId, string? disposition, string reason, string requester, string presented)
    {
        if (dirId.Length != 12 || !dirId.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            return "The dirId is the 12 lower-case hex digits of the ledger's quarantinedDirectories entry.";
        if (disposition is null || !QuarantineDispositions.Contains(disposition, StringComparer.Ordinal))
            return "The disposition must be Pushed, AcceptLoss or Removed.";
        return ReleaseTextRefusal(reason, requester, presented);
    }

    private static string? ReleaseTextRefusal(string reason, string requester, string presented)
    {
        if (reason.Length is < 1 or > RunnerStateService.MaxReasonLength
            || reason.EnumerateRunes().Any(rune => System.Text.Rune.GetUnicodeCategory(rune) is System.Globalization.UnicodeCategory.Control
                or System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
                or System.Globalization.UnicodeCategory.ParagraphSeparator)
            || (presented.Length > 0 && reason.Contains(presented, StringComparison.OrdinalIgnoreCase)))
            return "Give a reason of 1 to 200 printable characters that holds no credential.";
        if (!WorkspaceSlotReleaseService.IsAcceptableRequester(requester, presented))
            return $"Give a requester of at most {WorkspaceSlotReleaseService.MaxRequesterLength} UTF-16 code units of printable characters that is not a credential.";
        return null;
    }

    /// <summary>CARD-1960 D-1. The reason the runner records: the operator's reason, then who asked, within 200 characters.</summary>
    private static string RecordedReason(string reason, string requester)
    {
        var suffix = " (by " + requester + ")";
        var room = RunnerStateService.MaxReasonLength - suffix.Length;
        if (reason.Length > room)
            reason = reason[..(char.IsHighSurrogate(reason[room - 1]) ? room - 1 : room)].TrimEnd();
        return reason + suffix;
    }
}
