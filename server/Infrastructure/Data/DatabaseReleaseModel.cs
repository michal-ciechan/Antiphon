using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public partial class AppDbContext
{
    // Frozen schema shared by first startup and migration 20261226111427.
    public const string CreateReleaseStampTableSql = """
        CREATE TABLE IF NOT EXISTS "DatabaseReleaseStamps" (
            "Id" boolean NOT NULL,
            "Release" text NOT NULL,
            CONSTRAINT "PK_DatabaseReleaseStamps" PRIMARY KEY ("Id")
        );
        """;

    internal DbSet<DatabaseReleaseStamp> DatabaseReleaseStamps => Set<DatabaseReleaseStamp>();
}

// Id = true holds the first installation marker until startup conversions complete.
internal sealed class DatabaseReleaseStamp
{
    public bool Id { get; set; }
    public required string Release { get; set; }
}
