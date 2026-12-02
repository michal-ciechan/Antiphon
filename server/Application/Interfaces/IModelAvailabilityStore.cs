using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9: the model availability holds <c>ModelAvailability</c> reads and writes. The store shares its
/// caller's unit of work: tracked reads return the store's own instances, <see cref="Add"/> stages a hold that a later
/// <see cref="SaveAsync"/> (this store's, or the caller's own save of the same context) commits, and reads do not see
/// a staged, unsaved hold. An open hold has no ClearedAt; a live one is also not past its DisabledUntil.
/// </summary>
public interface IModelAvailabilityStore
{
    /// <summary>Live holds (open, and DisabledUntil null or after <paramref name="now"/>), tracked, by kind then alias.</summary>
    Task<IReadOnlyList<ModelAvailabilityHold>> ListLiveAsync(DateTime now, CancellationToken ct);

    /// <summary>The kind and alias of every live hold, untracked.</summary>
    Task<IReadOnlyList<(AgentKind Kind, string ModelAlias)>> LiveKeysAsync(DateTime now, CancellationToken ct);

    /// <summary>Open holds that have elapsed (DisabledUntil at or before <paramref name="now"/>) or are legacy AutoDetected open-ended rows, tracked.</summary>
    Task<IReadOnlyList<ModelAvailabilityHold>> ListSweepableAsync(DateTime now, CancellationToken ct);

    /// <summary>The open hold for exactly (kind, alias), tracked, or null.</summary>
    Task<ModelAvailabilityHold?> FindOpenAsync(AgentKind kind, string alias, CancellationToken ct);

    /// <summary>The open holds for (kind, alias) and for the kind-wide alias, tracked.</summary>
    Task<IReadOnlyList<ModelAvailabilityHold>> ListOpenForAliasAsync(AgentKind kind, string alias, string kindWideAlias, CancellationToken ct);

    /// <summary>Stages a new hold.</summary>
    void Add(ModelAvailabilityHold hold);

    /// <summary>Commits staged holds and changes to holds this store returned (and whatever else the unit of work holds).</summary>
    Task SaveAsync(CancellationToken ct);
}
