using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Tests.TestHelpers;

internal static class TaskEventCleanup
{
    // Call after the fixture's producers have settled. SourceEventId restricts event deletion.
    internal static async Task DeleteTaskEventsAsync(this AppDbContext db, IReadOnlyCollection<Guid> taskIds)
    {
        var events = db.AgentTaskEvents.Where(e => taskIds.Contains(e.AgentTaskId));
        await db.AgentTaskLandNotifications.Where(n => events.Any(e => e.Id == n.SourceEventId))
            .ExecuteDeleteAsync();
        await events.ExecuteDeleteAsync();
    }
}
