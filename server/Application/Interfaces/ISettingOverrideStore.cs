using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// GitHub #264: the database overrides of configuration keys. A write is a new revision with who, when and why; a clear is
/// a tombstone revision, so the history of a key stays one thread.
/// </summary>
public interface ISettingOverrideStore
{
    /// <summary>Every override of the scope that is not cleared, untracked.</summary>
    Task<IReadOnlyList<SettingOverride>> ListAsync(string scope, CancellationToken ct);

    /// <summary>Every override not cleared whose scope starts with <paramref name="scopePrefix"/> (the runner scopes), untracked.</summary>
    Task<IReadOnlyList<SettingOverride>> ListScopesAsync(string scopePrefix, CancellationToken ct);

    /// <summary>Sets <paramref name="key"/> to <paramref name="value"/>, or clears it when null; null when there was nothing to clear.</summary>
    Task<SettingOverride?> WriteAsync(string scope, string key, string? value, string actor, string? reason, DateTime now, CancellationToken ct);

    /// <summary>
    /// CARD-2543: writes several keys of one scope in one transaction, each as <see cref="WriteAsync"/> would (a null value clears; a
    /// clear of a key with no override is skipped). Returns the rows written; empty when nothing changed.
    /// </summary>
    Task<IReadOnlyList<SettingOverride>> WriteManyAsync(string scope, IReadOnlyList<KeyValuePair<string, string?>> values, string actor,
        string? reason, DateTime now, CancellationToken ct);

    /// <summary>The key's revisions, newest first.</summary>
    Task<IReadOnlyList<SettingOverrideRevision>> RevisionsAsync(string scope, string key, CancellationToken ct);
}
