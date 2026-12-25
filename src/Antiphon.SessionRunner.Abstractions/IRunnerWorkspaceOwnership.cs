namespace Antiphon.SessionRunner;

/// <summary>
/// Herdr extraction slice 8: the part of the runner's workspace use gate (<c>RunnerWorkspaceUseGate</c>,
/// the only implementation) that the Herdr backend records pane owners through during the startup
/// census, adoption and the pending retry. Same members, same gate, same lock.
/// </summary>
internal interface IRunnerWorkspaceOwnership
{
    /// <summary>The census cannot vouch for every owner (an unreadable record).</summary>
    void MarkCensusUnknown();

    /// <summary>Records <paramref name="id"/> as an owner of <paramref name="path"/> while <paramref name="stillOwned"/> holds.</summary>
    void RecordOwner(string? path, Guid id, Func<bool> stillOwned, string? generation = null);

    /// <summary>True when <paramref name="path"/> is being retired (or cannot be resolved).</summary>
    bool IsRetiring(string? path);

    /// <summary>Takes the admission lane, records the owner, and returns the lease.</summary>
    Task<IAsyncDisposable> AcquireRetainedUseAsync(string? path, Guid id, string generation,
        Func<bool> stillOwned, CancellationToken ct);
}
