using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class HostLoadIngestStore(AppDbContext db) : IHostLoadIngestStore
{
    public Task<HostLoadIngestCursor?> FindCursorAsync(string runnerId, CancellationToken ct) =>
        db.HostLoadIngestCursors.SingleOrDefaultAsync(c => c.RunnerId == runnerId, ct);

    public Task<List<HostLoadSampleIdentity>> FindIdentitiesAsync(
        IEnumerable<(Guid Store, Guid Boot, long Seq)> keys, CancellationToken ct) =>
        MatchingIdentities(db.HostLoadSampleIdentities, keys).ToListAsync(ct);

    public void AddIdentity(HostLoadSampleIdentity identity) => db.HostLoadSampleIdentities.Add(identity);
    public void AddSample(HostLoadSampleRecord sample) => db.HostLoadSamples.Add(sample);
    public void AddCursor(HostLoadIngestCursor cursor) => db.HostLoadIngestCursors.Add(cursor);

    /// <summary>
    /// One SQL shape for every key set. <c>unnest</c> parameters absorb length and values;
    /// <c>EXISTS</c> returns each stored identity once.
    /// </summary>
    internal static IQueryable<HostLoadSampleIdentity> MatchingIdentities(
        DbSet<HostLoadSampleIdentity> identities,
        IEnumerable<(Guid Store, Guid Boot, long Seq)> keys)
    {
        var rows = keys.ToArray();
        var stores = new Guid[rows.Length];
        var boots = new Guid[rows.Length];
        var seqs = new long[rows.Length];
        for (var i = 0; i < rows.Length; i++)
        {
            stores[i] = rows[i].Store;
            boots[i] = rows[i].Boot;
            seqs[i] = rows[i].Seq;
        }

        return identities.FromSqlInterpolated($"""
            SELECT i."RunnerStoreId", i."BootId", i."Sequence", i."PayloadHash", i."IngestedAt"
            FROM "HostLoadSampleIdentities" AS i
            WHERE EXISTS (
              SELECT 1 FROM unnest({stores}, {boots}, {seqs}) AS k(store, boot, seq)
              WHERE i."RunnerStoreId" = k.store AND i."BootId" = k.boot AND i."Sequence" = k.seq)
            """);
    }
}
