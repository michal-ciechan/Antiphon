using Antiphon.Resilience;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Resilience;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #264: <see cref="ISettingOverrideStore"/> over the scoped <see cref="AppDbContext"/>.</summary>
public sealed class SettingOverrideStore(AppDbContext db, DatabaseResilienceExecutor reads) : ISettingOverrideStore
{
    public async Task<IReadOnlyList<SettingOverride>> ListAsync(string scope, CancellationToken ct) =>
        await db.SettingOverrides.AsNoTracking().Where(o => o.Scope == scope && !o.Deleted).OrderBy(o => o.Key).ToListAsync(ct);

    public async Task<IReadOnlyList<SettingOverride>> ListScopesAsync(string scopePrefix, CancellationToken ct) =>
        await db.SettingOverrides.AsNoTracking().Where(o => o.Scope.StartsWith(scopePrefix) && !o.Deleted)
            .OrderBy(o => o.Scope).ThenBy(o => o.Key).ToListAsync(ct);

    public async Task<SettingOverride?> WriteAsync(string scope, string key, string? value, string actor, string? reason, DateTime now,
        CancellationToken ct)
    {
        var row = Stage(scope, key, value, await db.SettingOverrides.FirstOrDefaultAsync(o => o.Scope == scope && o.Key == key, ct),
            actor, reason, now);
        if (row is null)
            return null;
        // A concurrent write of the same key collides on the (override, revision) key and fails rather than losing a revision.
        await db.SaveChangesAsync(ct);
        return row;
    }

    public async Task<IReadOnlyList<SettingOverride>> WriteManyAsync(string scope, IReadOnlyList<KeyValuePair<string, string?>> values,
        string actor, string? reason, DateTime now, CancellationToken ct)
    {
        var keys = values.Select(v => v.Key).ToList();
        var existing = await db.SettingOverrides.Where(o => o.Scope == scope && keys.Contains(o.Key)).ToListAsync(ct);
        var written = new List<SettingOverride>();
        foreach (var (key, value) in values)
        {
            if (Stage(scope, key, value, existing.FirstOrDefault(o => o.Key == key), actor, reason, now) is { } row)
                written.Add(row);
        }

        // One SaveChanges is one transaction: every key of the batch is stored, or (a concurrent write colliding) none is.
        if (written.Count > 0)
            await db.SaveChangesAsync(ct);
        return written;
    }

    /// <summary>Adds the revision of one write to the context without saving; null when a clear has nothing to clear.</summary>
    private SettingOverride? Stage(string scope, string key, string? value, SettingOverride? row, string actor, string? reason, DateTime now)
    {
        if (value is null && (row is null || row.Deleted))
            return null;
        if (row is null)
        {
            row = new SettingOverride { Id = Guid.NewGuid(), Scope = scope, Key = key };
            db.SettingOverrides.Add(row);
        }

        row.Revision++;
        row.Value = value ?? "";
        row.Deleted = value is null;
        row.UpdatedBy = actor;
        row.UpdatedAt = now;
        row.Reason = reason;
        db.SettingOverrideRevisions.Add(new SettingOverrideRevision
        {
            OverrideId = row.Id, Revision = row.Revision, Value = row.Value, Deleted = row.Deleted, UpdatedBy = actor, UpdatedAt = now,
            Reason = reason,
        });
        return row;
    }

    public Task<IReadOnlyList<SettingOverrideRevision>> RevisionsAsync(string scope, string key, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is not null)
            return QueryAsync(db, ct);
        return reads.ExecuteReadAsync(ResilienceOperations.SettingOverrideRevisions, QueryAsync, ct);

        async Task<IReadOnlyList<SettingOverrideRevision>> QueryAsync(AppDbContext context, CancellationToken token)
        {
            var row = await context.SettingOverrides.AsNoTracking()
                .FirstOrDefaultAsync(o => o.Scope == scope && o.Key == key, token);
            if (row is null)
                return [];
            return await context.SettingOverrideRevisions.AsNoTracking().Where(r => r.OverrideId == row.Id)
                .OrderByDescending(r => r.Revision).ToListAsync(token);
        }
    }
}
