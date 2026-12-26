using System.Text.Json;
using Antiphon.Nightly;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.Data;

internal sealed record DatabaseRelease(string? Running, string? Minimum)
{
    // Set this to the previous major's final tag alongside the new major's release note.
    // Major 1 admits every installation, including databases predating release stamps.
    private const string? MinimumVersion = null;
    private const string Installing = "installing ";

    internal static DatabaseRelease FromBuild(string informational)
    {
        var version = informational.Split('+', 2)[0];
        var tag = ReleaseGateTag.Parse(version.StartsWith('v') ? version : "v" + version);
        if (!tag.Ok || tag.Legacy)
            return new(null, null);

        using var stream = typeof(DatabaseRelease).Assembly.GetManifestResourceStream("Antiphon.Server.version.json")!;
        using var document = JsonDocument.Parse(stream);
        return tag.Major == document.RootElement.GetProperty("major").GetInt32()
            ? new(tag.Tag, MinimumVersion)
            : new(null, null);
    }

    internal static string? ReadStamp(AppDbContext db)
    {
        // This runs before EF can create the stamp table on a pre-semver installation.
        var hasStamps = db.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('"DatabaseReleaseStamps"') IS NOT NULL AS "Value"
            """).Single();
        return hasStamps
            ? db.DatabaseReleaseStamps.Where(s => s.Id).Select(s => s.Release).SingleOrDefault()
            : null;
    }

    internal void EnsureCompatible(Func<string?> readStamp)
    {
        if (Minimum is null)
            return;

        var stored = readStamp();
        if (stored?.StartsWith(Installing, StringComparison.Ordinal) == true)
        {
            var started = stored[Installing.Length..];
            if (started == Running)
                return;
            throw new InvalidOperationException(
                $"database-release-incomplete: Finish installing {started} before starting {Running}.");
        }

        var previous = ReleaseGateTag.Parse(stored);
        if (previous.Ok && ReleaseGateTag.Compare(previous, ReleaseGateTag.Parse(Minimum)) >= 0)
            return;

        throw new InvalidOperationException(
            $"database-release-too-old: last release {stored ?? "unstamped (major 0)"}. Start {Minimum} first, then start {Running}.");
    }

    internal void BeginInstallation(AppDbContext db)
    {
        db.Database.ExecuteSqlRaw(AppDbContext.CreateReleaseStampTableSql);
        db.Database.ExecuteSqlInterpolated($"""
            INSERT INTO "DatabaseReleaseStamps" ("Id", "Release") VALUES (TRUE, {Installing + Running})
            """);
    }

    internal void TryRecord(AppDbContext db, ILogger logger)
    {
        if (Running is null)
            return;

        try
        {
            db.Database.ExecuteSqlInterpolated($"""
                INSERT INTO "DatabaseReleaseStamps" ("Id", "Release") VALUES (TRUE, {Running})
                ON CONFLICT ("Id") DO UPDATE SET "Release" = EXCLUDED."Release"
                """);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "database-release-write-failed: could not record {Release}", Running);
        }
    }
}
