using System.Text.Json;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2896 S3. Runs the task retention passes the way a test of a protection needs them: a mark pass with no wait, then the delete
/// pass, at the same clock and window.
/// </summary>
internal static class TaskRetentionPasses
{
    /// <summary>
    /// Deletes what the passes delete and returns the deleted task count. <paramref name="cleanUp"/>: a test on the shared database
    /// removes the marks and archives the passes wrote, as it removes its own rows.
    /// </summary>
    public static async Task<int> PruneAsync(AppDbContext db, RetentionSettings settings, TimeProvider clock,
        bool cleanUp = false, CancellationToken ct = default)
    {
        var started = clock.GetUtcNow().UtcDateTime;
        await Service(db, With(settings, TaskRetentionMode.Mark), clock).RunTaskMarkPassAsync(ct);
        var report = await Service(db, With(settings, TaskRetentionMode.Delete), clock).RunTaskDeletePassAsync(ct);
        if (cleanUp)
        {
            await db.TaskRetentionArchives.Where(a => a.ArchivedAt >= started).ExecuteDeleteAsync(ct);
            await db.TaskRetentionMarks.Where(m => m.MarkedAt >= started).ExecuteDeleteAsync(ct);
        }
        return report.DeletedTasks;
    }

    /// <summary>The trees and tasks the passes would delete now, writing nothing (a dry run).</summary>
    public static async Task<(int Trees, int Tasks)> PreviewAsync(AppDbContext db, RetentionSettings settings,
        TimeProvider clock, CancellationToken ct = default)
    {
        var report = await Service(db, With(settings, TaskRetentionMode.DryRun), clock).RunTaskMarkPassAsync(ct);
        return (report.MarkableTrees, report.MarkableTasks);
    }

    public static DataRetentionService Service(AppDbContext db, RetentionSettings settings, TimeProvider clock)
    {
        var work = new EfUnitOfWork(db);
        var audit = Options.Create(new AuditSettings());
        return new DataRetentionService(new DataRetentionStore(db, work), work, Options.Create(settings), audit, clock,
            NullLogger<DataRetentionService>.Instance, new AuditService(new AuditStore(db), work, new EfSetBasedWriter(db), audit));
    }

    /// <summary>A copy in <paramref name="mode"/>; the new pass waits no grace days, so one call marks and deletes.</summary>
    public static RetentionSettings With(RetentionSettings settings, TaskRetentionMode mode)
    {
        var copy = JsonSerializer.Deserialize<RetentionSettings>(JsonSerializer.Serialize(settings))!;
        copy.TaskRetentionMode = mode;
        copy.TaskRetentionGraceDays = 0;
        return copy;
    }
}
