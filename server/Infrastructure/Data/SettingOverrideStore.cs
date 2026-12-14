using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #264: <see cref="ISettingOverrideStore"/> over the scoped <see cref="AppDbContext"/>.</summary>
public sealed class SettingOverrideStore(AppDbContext db) : ISettingOverrideStore
{
    public async Task<IReadOnlyList<SettingOverride>> ListAsync(string scope, CancellationToken ct) =>
        await db.SettingOverrides.AsNoTracking().Where(o => o.Scope == scope && !o.Deleted).OrderBy(o => o.Key).ToListAsync(ct);

    public async Task<IReadOnlyList<SettingOverride>> ListScopesAsync(string scopePrefix, CancellationToken ct) =>
        await db.SettingOverrides.AsNoTracking().Where(o => o.Scope.StartsWith(scopePrefix) && !o.Deleted)
            .OrderBy(o => o.Scope).ThenBy(o => o.Key).ToListAsync(ct);

    public async Task<SettingOverride?> WriteAsync(string scope, string key, string? value, string actor, string? reason, DateTime now,
        CancellationToken ct)
    {
        var row = await db.SettingOverrides.FirstOrDefaultAsync(o => o.Scope == scope && o.Key == key, ct);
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
        // A concurrent write of the same key collides on the (override, revision) key and fails rather than losing a revision.
        await db.SaveChangesAsync(ct);
        return row;
    }

    public async Task<IReadOnlyList<SettingOverrideRevision>> RevisionsAsync(string scope, string key, CancellationToken ct)
    {
        var row = await db.SettingOverrides.AsNoTracking().FirstOrDefaultAsync(o => o.Scope == scope && o.Key == key, ct);
        if (row is null)
            return [];
        return await db.SettingOverrideRevisions.AsNoTracking().Where(r => r.OverrideId == row.Id)
            .OrderByDescending(r => r.Revision).ToListAsync(ct);
    }
}
