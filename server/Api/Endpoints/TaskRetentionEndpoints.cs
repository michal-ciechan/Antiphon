using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Security;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Api.Endpoints;

/// <summary>CARD-2896 S4. The body of a restore: which tree, which archive (else the newest not yet restored), and how.</summary>
public sealed record TaskRetentionRestoreBody(Guid RootTaskId, Guid? ArchiveId = null, bool DryRun = true, bool Again = false,
    string? RestoredBy = null);

/// <summary>CARD-2896 S4. The body of an archive retention run: false (the default) lists what would go.</summary>
public sealed record TaskRetentionArchivePruneBody(bool Execute = false);

/// <summary>
/// CARD-2896 S4. The operator side of task retention: list the archives of deleted task trees, put a tree back from its archive
/// (a dry run unless asked), and run the archives' own retention. Operator credential only (<c>scripts/antiphon task-retention</c>
/// sends it); every answer holds ids, times, counts and step names, never row content.
/// </summary>
public static class TaskRetentionEndpoints
{
    public const string ArchivesPath = "/api/operator/task-retention/archives";
    public const string RestorePath = "/api/operator/task-retention/restore";
    public const string PrunePath = "/api/operator/task-retention/archives/prune";

    public static void MapTaskRetentionEndpoints(this WebApplication app)
    {
        app.MapPost("/api/operator/worker-archive/{id:guid}/restore", async (HttpContext http, Guid id, AgentService agents,
            IOptions<PhoneHomeRunnerSettings> settings, CancellationToken ct, bool execute = false) =>
        {
            OperatorCredential.Require(http, settings.Value, "Restoring a worker requires the operator token.");
            var restore = await agents.RestoreWorkerAsync(id, execute, ct);
            return Results.Ok(new { id, dryRun = !execute, wouldRestore = !execute && restore, restored = execute && restore });
        }).WithTags("Operator");

        app.MapGet(ArchivesPath, async (HttpContext http, Guid? root, int? limit, DataRetentionService retention,
            IOptions<PhoneHomeRunnerSettings> settings, CancellationToken ct) =>
        {
            OperatorCredential.Require(http, settings.Value,
                "Listing task archives requires the operator token (scripts/antiphon task-retention list sends it).");
            return Results.Ok(await retention.ListTaskArchivesAsync(root, limit ?? 100, ct));
        }).WithTags("Operator");

        app.MapPost(RestorePath, async (HttpContext http, TaskRetentionRestoreBody? body, DataRetentionService retention,
            IOptions<PhoneHomeRunnerSettings> settings, CancellationToken ct) =>
        {
            OperatorCredential.Require(http, settings.Value,
                "Restoring a task tree requires the operator token (scripts/antiphon task-retention restore sends it).");
            if (body is null || body.RootTaskId == Guid.Empty)
                throw new ValidationException("rootTaskId", "The id of the tree's root task is required.");
            if (body.RestoredBy is { Length: > 200 })
                throw new ValidationException("restoredBy", "restoredBy must be at most 200 characters.");
            return Results.Ok(await retention.RestoreTaskTreeAsync(body.RootTaskId, body.ArchiveId, body.DryRun, body.Again,
                body.RestoredBy ?? "", ct));
        }).WithTags("Operator");

        app.MapPost(PrunePath, async (HttpContext http, TaskRetentionArchivePruneBody? body, DataRetentionService retention,
            IOptions<PhoneHomeRunnerSettings> settings, CancellationToken ct) =>
        {
            OperatorCredential.Require(http, settings.Value,
                "Running task archive retention requires the operator token (scripts/antiphon task-retention prune-archives sends it).");
            return Results.Ok(await retention.RunTaskArchivePassAsync(body?.Execute ?? false, ct));
        }).WithTags("Operator");
    }
}
