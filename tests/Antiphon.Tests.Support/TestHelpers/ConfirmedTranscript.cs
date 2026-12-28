using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Tests.TestHelpers;

internal static class ConfirmedTranscript
{
    internal static void AddIngestion(IServiceCollection services)
    {
        services.AddOptions<SessionStateSettings>();
        services.AddSingleton<ISessionStateLoader, SessionStateLoader>();
        services.AddSingleton<SessionStateStore>();
        services.AddSingleton<SessionRuntimeActionCoordinator>();
    }

    // Freeze the seeded conversation before the sweep. Changing the runner copy does not
    // change the database until the real runtime pulls and persists it.
    internal static async Task<SessionRunnerTranscriptDto> SnapshotAsync(AppDbContext db, Guid id)
    {
        var generation = await db.AgentSessions.Where(s => s.Id == id).Select(s => s.StartedAt).SingleAsync();
        var stored = await db.TranscriptEntries.AsNoTracking().Where(e => e.AgentSessionId == id)
            .OrderBy(e => e.Sequence).ToListAsync();
        var entries = stored.Select(e => new SessionRunnerTranscriptEvent(id, e.Sequence, e.Kind,
            e.Uuid, e.ParentUuid, e.Timestamp, e.Role, e.Text, e.ToolName, e.ToolInput, e.ToolUseId,
            e.ToolIsError, e.StopReason)).ToArray();
        return new(id, entries, entries[^1].Sequence, AcceptedStartedAt: generation,
            Readiness: new("Ready", "file", entries.Length, entries.Length));
    }
}
