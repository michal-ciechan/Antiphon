using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public partial class AppDbContext
{
    internal DbSet<DatabaseReleaseStamp> DatabaseReleaseStamps => Set<DatabaseReleaseStamp>();
}

// A single row (Id = true) records the last release to finish startup conversions.
internal sealed class DatabaseReleaseStamp
{
    public bool Id { get; set; }
    public required string Release { get; set; }
}
