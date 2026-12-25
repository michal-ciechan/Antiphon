using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #159: <see cref="IReviewStoredCredentialStore"/> over the scoped <see cref="AppDbContext"/>.</summary>
public sealed class ReviewStoredCredentialStore(AppDbContext db) : IReviewStoredCredentialStore
{
    public async Task<IReadOnlyList<ReviewStoredCredential>> ListAsync(CancellationToken ct) =>
        await db.ReviewStoredCredentials.AsNoTracking().OrderByDescending(c => c.CreatedAt).ToListAsync(ct);

    public Task<ReviewStoredCredential?> FindAsync(Guid id, bool tracked, CancellationToken ct) =>
        (tracked ? db.ReviewStoredCredentials : db.ReviewStoredCredentials.AsNoTracking()).FirstOrDefaultAsync(c => c.Id == id, ct);

    public void Add(ReviewStoredCredential credential) => db.ReviewStoredCredentials.Add(credential);

    public void AddEvent(ReviewStoredCredentialEvent entry) => db.ReviewStoredCredentialEvents.Add(entry);

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    public async Task<IReadOnlyList<ReviewStoredCredentialEvent>> EventsAsync(Guid id, int limit, CancellationToken ct) =>
        await db.ReviewStoredCredentialEvents.AsNoTracking().Where(e => e.CredentialId == id)
            .OrderByDescending(e => e.CreatedAt).Take(Math.Clamp(limit, 1, 500)).ToListAsync(ct);

    public async Task<IReadOnlyDictionary<string, ReviewStoredCredentialUsage>> UsageAsync(IReadOnlyCollection<string> profiles, CancellationToken ct)
    {
        if (profiles.Count == 0)
            return new Dictionary<string, ReviewStoredCredentialUsage>();
        var names = profiles.ToList();
        var rows = await db.ReviewNodeExecutions.AsNoTracking()
            .Where(n => n.CredentialProfile != null && names.Contains(n.CredentialProfile))
            .GroupBy(n => n.CredentialProfile!)
            .Select(g => new { Profile = g.Key, Cost = g.Sum(n => n.CostUsd), Count = g.Count(), Input = g.Sum(n => n.InputTokens), Output = g.Sum(n => n.OutputTokens) })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.Profile, r => new ReviewStoredCredentialUsage(r.Cost, r.Count, r.Input, r.Output), StringComparer.Ordinal);
    }

    public Task<decimal> SpentAsync(string profile, int? days, DateTime now, CancellationToken ct) =>
        ReviewCredentialSpendQuery.SpentAsync(db, profile, days, now, ct);

    public async Task RecordUseAsync(Guid id, Guid runId, string actor, DateTime at, CancellationToken ct)
    {
        // Set-based writes, so whatever else the caller's context is tracking (the workflow step) is not saved early.
        await db.ReviewStoredCredentials.Where(c => c.Id == id).ExecuteUpdateAsync(s => s.SetProperty(c => c.LastUsedAt, at), ct);
        if (await db.ReviewStoredCredentialEvents.AnyAsync(e => e.CredentialId == id && e.RunId == runId && e.Action == ReviewStoredCredentialActions.Used, ct))
            return;
        var who = actor.Length > 200 ? actor[..200] : actor;
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ReviewStoredCredentialEvents" ("Id", "CredentialId", "Action", "Actor", "RunId", "CreatedAt")
            VALUES ({Guid.NewGuid()}, {id}, {ReviewStoredCredentialActions.Used}, {who}, {runId}, {at})
            """, ct);
    }
}
