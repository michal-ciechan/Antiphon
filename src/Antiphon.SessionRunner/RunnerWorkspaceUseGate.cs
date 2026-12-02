using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// Optional S3 boundary shared by runtime and mirror service. C1032_FenceStartOrders and
/// C1032_FenceCreationOrders exercise its lock before session/pane/repository admission.
/// No production composition installs it in S3.
/// </summary>
public sealed class RunnerWorkspaceUseGate(RunnerWorkspaceRemovalJournal journal) : IRunnerWorkspaceOwnership
{
    internal RunnerWorkspaceRemovalJournal RemovalJournal => journal;
    // One runner-local admission lane also serializes Git registration changes in a common repository.
    private readonly SemaphoreSlim _admission = new(1, 1);
    private readonly object _ownerSync = new();
    private readonly List<Owner> _owners = [];
    private volatile bool _censusReady;
    private volatile bool _censusUnknown;

    internal async Task<IAsyncDisposable> AcquireRemovalAsync(string path, string registrationRoot, CancellationToken ct)
    {
        // Lock order: dispatcher MutationLock (if present) -> workspace admission -> journal/
        // binding registration store -> session/custody/pane locks. Never reacquire MutationLock
        // from an admitted callback. Owner checks are synchronous; no await under _ownerSync.
        // Legacy removal refuses competing admission rather than waiting for a live use lease.
        if (!await _admission.WaitAsync(0, ct))
            throw new PhoneHomeAdmissionException("workspace_in_use", "Workspace admission is in use.", 409);
        try
        {
            var records = journal.Read();
            if (!_censusReady || _censusUnknown || Normalize(path) is null || records is null
                || records.Any(i => Overlaps(i.Command.Binding.WorktreePath, registrationRoot)))
                throw new PhoneHomeAdmissionException("workspace_retiring_or_unknown", "Workspace removal is held.", 409);
            // Both legacy removers prune repository-wide registrations. Protect retained owners
            // throughout that root, including an absent sibling whose registration is still used.
            if (HasOwner(registrationRoot))
                throw new PhoneHomeAdmissionException("workspace_in_use", "Workspace ownership is in use.", 409);
            return new Lease(_admission);
        }
        catch { _admission.Release(); throw; }
    }

    internal async Task<IAsyncDisposable?> TryAcquireSlotQuarantineRemovalAsync(string path, CancellationToken ct)
    {
        if (!await _admission.WaitAsync(0, ct))
            return null;
        try
        {
            if (_censusReady && !_censusUnknown && !IsRetiring(path) && !HasOwner(path))
                return new Lease(_admission);
        }
        catch
        {
            _admission.Release();
            throw;
        }
        _admission.Release();
        return null;
    }

    public async Task<IAsyncDisposable> AcquireUseAsync(string path, CancellationToken ct)
    {
        await _admission.WaitAsync(ct);
        try
        {
            var records = journal.Read();
            if (Normalize(path) is null || records is null
                || records.Any(i => Overlaps(i.Command.Binding.WorktreePath, path)))
                throw new PhoneHomeAdmissionException("workspace_retiring_or_unknown", "Workspace admission is held.", 409);
            return new Lease(_admission);
        }
        catch { _admission.Release(); throw; }
    }

    public async Task<IAsyncDisposable> AcquireCensusAsync(CancellationToken ct)
    {
        _censusReady = false;
        await _admission.WaitAsync(ct);
        _censusUnknown = false;
        return new Lease(_admission);
    }

    internal async Task<IAsyncDisposable> AcquireRetainedUseAsync(string? path, Guid id, string generation,
        Func<bool> stillOwned, CancellationToken ct)
    {
        await _admission.WaitAsync(ct);
        RecordOwner(path, id, stillOwned, generation);
        return new Lease(_admission);
    }

    Task<IAsyncDisposable> IRunnerWorkspaceOwnership.AcquireRetainedUseAsync(string? path, Guid id, string generation,
        Func<bool> stillOwned, CancellationToken ct) => AcquireRetainedUseAsync(path, id, generation, stillOwned, ct);

    public void CompleteCensus() => _censusReady = !_censusUnknown;
    public void MarkCensusUnknown() => _censusUnknown = true;

    public void RecordOwner(string? path, Guid id, Func<bool> stillOwned, string? generation = null)
    {
        var normalized = path is null ? null : Normalize(path);
        if (normalized is null) { MarkCensusUnknown(); return; }
        lock (_ownerSync)
        {
            // Retain older generations/paths when the same session id is reused. Prune only a
            // positively absent owner, keeping unreadable process observations as debt.
            _owners.RemoveAll(owner =>
            {
                try { return !owner.StillOwned(); }
                catch { return false; }
            });
            if (generation is not null && _owners.Any(o => o.SessionId == id && o.Path == normalized && o.Generation == generation))
                return;
            _owners.Add(new(normalized, id, generation, stillOwned));
        }
    }

    public bool IsRetiring(string? path)
    {
        var records = journal.Read();
        return path is null || Normalize(path) is null || records is null
            || records.Any(i => Overlaps(i.Command.Binding.WorktreePath, path));
    }

    public bool HasOwnershipConflict(string path) => IsRetiring(path) && HasOwner(path);

    private bool HasOwner(string path)
    {
        lock (_ownerSync)
        {
            foreach (var owner in _owners)
            {
                if (!Overlaps(owner.Path, path)) continue;
                try { if (owner.StillOwned()) return true; }
                catch { return true; }
            }
            return false;
        }
    }

    public Task<bool> TryRetireAsync(CompletedCardWorkspaceCommand command, Func<Task> admitted,
        CancellationToken ct) => RetireAsync(command, admitted, waitForAdmission: true, ct);

    // C1017_RunnerProcessOwnerHolds includes a held use lease. Cleanup refuses that
    // admission; S3's deterministic gate-order callbacks keep their waiting contract.
    internal Task<bool> TryRetireRemovalAsync(CompletedCardWorkspaceCommand command, Func<Task> admitted,
        CancellationToken ct) => RetireAsync(command, admitted, waitForAdmission: false, ct);

    private async Task<bool> RetireAsync(CompletedCardWorkspaceCommand command, Func<Task> admitted,
        bool waitForAdmission, CancellationToken ct)
    {
        // A census in progress returns a safety hold, rather than waiting behind its external I/O.
        if (!_censusReady || _censusUnknown) return false;
        if (waitForAdmission) await _admission.WaitAsync(ct);
        else if (!await _admission.WaitAsync(0, ct)) return false;
        try
        {
            if (!_censusReady || _censusUnknown || HasOwner(command.Binding.WorktreePath)
                || !journal.Record(command)) return false;
            // C1032_FenceStartOrders observes the persisted intent from another reader here.
            await admitted();
            return true;
        }
        finally { _admission.Release(); }
    }

    internal static string? Normalize(string path) => RunnerWorkspacePaths.Normalize(path);

    internal static bool Overlaps(string left, string right)
    {
        var a = Normalize(left); var b = Normalize(right);
        if (a is null || b is null) return true;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return a.Equals(b, comparison) || a.StartsWith(b + Path.DirectorySeparatorChar, comparison)
            || b.StartsWith(a + Path.DirectorySeparatorChar, comparison);
    }

    private sealed record Owner(string Path, Guid SessionId, string? Generation, Func<bool> StillOwned);
    private sealed class Lease(SemaphoreSlim admission) : IAsyncDisposable
    {
        private int _released;
        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) admission.Release();
            return ValueTask.CompletedTask;
        }
    }
}
