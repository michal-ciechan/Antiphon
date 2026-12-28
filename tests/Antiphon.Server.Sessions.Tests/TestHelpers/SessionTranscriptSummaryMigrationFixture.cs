using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Tests.TestHelpers;

/// <summary>Toggles transcript summary maintenance on an owned test database.</summary>
internal static class SessionTranscriptSummaryMigrationFixture
{
    public static Task SetMaintenanceAsync(AppDbContext db, bool enabled) =>
        db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"SessionTranscriptSummaryMaintenance\" SET \"Enabled\"={enabled} WHERE \"Id\"");

}
