using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.Git;

public sealed class RepositoryMutationLease(ILandingGit git, IRepositoryFenceObserver? fences = null,
    RepositoryLeaseWaiters? leaseWaiters = null, TimeProvider? clock = null, ILogger<RepositoryMutationLease>? logger = null)
    : IRepositoryMutationLease
{
    private readonly IRepositoryFenceObserver? _fences = fences;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private void NotifyFenced(string common) => _fences?.Fenced(common);
    private void NotifyReleased() => leaseWaiters?.SignalReady();
    private static readonly StringComparer PathKeyComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly object _ownersGate = new();
    private readonly Dictionary<string, OwnerSlot> _owners = new(PathKeyComparer);
    private readonly Dictionary<string, long> _lastRecovery = new(PathKeyComparer);
    private readonly HashSet<string> _reportedWindowsJournals = new(PathKeyComparer);
    private readonly RepositoryVerificationWindows _windows = new(git, clock ?? TimeProvider.System);
    public bool SupportsVerificationWindows => true;

    public Task<RepositoryLease?> TryAcquirePreflightAsync(string repository, RepositoryPreflight preflight,
        RepositoryLeaseOwnerTag owner, CancellationToken ct) => AcquireAsync(repository, owner, ct, preflight);

    public async Task<RepositoryVerificationWindow?> OpenVerificationWindowAsync(RepositoryLease lease,
        IAsyncDisposable executionLease, RepositoryVerificationIdentity identity, CancellationToken ct)
    {
        if (!Owns(lease, lease.CommonDirectory))
            throw new InvalidOperationException("verification_window_repository_lease_required");
        return await _windows.OpenAsync(lease.CommonDirectory, executionLease, identity, ct);
    }

    public bool AllowsWorktree(RepositoryLease lease, string path, string branch) =>
        lease is OwnedLease owned && ReferenceEquals(owned.Provider, this) && !owned.Disposed
        && (owned.Preflight is null || owned.Preflight.WorktreePath is { } expected
            && LandingGit.PathsEqual(expected, path) && owned.Preflight.Branch == branch);

    public Task<RepositoryLease?> TryAcquireAsync(string repository, RepositoryLeaseOwnerTag owner, CancellationToken ct) =>
        AcquireAsync(repository, owner, ct);

    private async Task<RepositoryLease?> AcquireAsync(string repository, RepositoryLeaseOwnerTag tag, CancellationToken ct,
        RepositoryPreflight? preflight = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tag.Purpose);
        var common = await git.CommonDirectoryAsync(repository, ct);
        if (tag.Purpose == RepositoryLeasePurposes.SalvagePrune && leaseWaiters?.Snapshot(common).Count > 0)
            return null;
        if (leaseWaiters is not null && tag is { TaskId: not null,
                Purpose: RepositoryLeasePurposes.DesktopLegacyRelease or RepositoryLeasePurposes.WorktreeRetirement })
            await leaseWaiters.WaitForRetirementTurnAsync(common, () => HasPriorityOwner(common), ct);

        // Land admission and post-verification reacquisition both retry a busy lease.
        void NoteBusy()
        {
            if (tag is { Purpose: RepositoryLeasePurposes.Land, TaskId: Guid id })
                leaseWaiters?.Register(common, id, tag.Purpose, _clock.GetUtcNow());
        }

        var directory = Path.Combine(common, "antiphon");
        Directory.CreateDirectory(directory);
        ct.ThrowIfCancellationRequested();
        try
        {
            var stream = new FileStream(Path.Combine(directory, "landing.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            OwnerSlot? registered = null;
            try
            {
                var admission = await _windows.InspectAsync(common, preflight, ct);
                if (!admission.Allowed
                    || admission.WindowId is not null && preflight is not null
                        && leaseWaiters?.AllowsPreflightTurn(common, preflight.Identity) == false
                    || await RepositoryChildJournal.FirstFencingAsync(common, git, ct,
                        admission.WindowId, admission.TaskId, () => BeginRecovery(common), TryReleaseJournal) is not null)
                {
                    await stream.DisposeAsync();
                    NotifyFenced(common);
                    NoteBusy();
                    return null;
                }

                var slot = new OwnerSlot(Guid.NewGuid(), tag, _clock.GetUtcNow(), _clock.GetTimestamp());
                lock (_ownersGate)
                    _owners[PathKey(common)] = slot;
                registered = slot;
                if (tag is { Purpose: RepositoryLeasePurposes.Land, TaskId: Guid id })
                    leaseWaiters?.Clear(id);
                return new OwnedLease(this, common, stream, slot,
                    admission.WindowId is null ? null : preflight);
            }
            catch
            {
                if (registered is not null)
                    ReleaseOwner(common, registered.AcquisitionId);
                await stream.DisposeAsync();
                throw;
            }
        }
        catch (IOException) { NoteBusy(); return null; }
    }

    // Startup visits only registered repositories with child evidence. As on admission,
    // a busy landing.lock leaves the current writer alone. Never take a lease or wake waiters here.
    internal async Task RecoverAtStartupAsync(IEnumerable<string> repositories, CancellationToken ct)
    {
        foreach (var path in repositories.Distinct(PathKeyComparer))
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(path)) continue;
            try
            {
                var common = await git.CommonDirectoryAsync(path, ct);
                var directory = Path.Combine(common, "antiphon");
                if (!Directory.Exists(Path.Combine(directory, "children"))) continue;
                await using var stream = new FileStream(Path.Combine(directory, "landing.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                await RepositoryChildJournal.FirstFencingAsync(common, git, ct,
                    beginRecovery: () => BeginRecovery(common), tryRelease: TryReleaseJournal);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger?.LogWarning("Repository child recovery deferred for {Repository} ({Reason})", path, ex.GetType().Name);
            }
        }
    }

    private bool BeginRecovery(string common)
    {
        var key = PathKey(common);
        lock (_ownersGate)
        {
            var now = _clock.GetTimestamp();
            if (_lastRecovery.TryGetValue(key, out var last) && _clock.GetElapsedTime(last, now) < TimeSpan.FromSeconds(30))
                return false;
            _lastRecovery[key] = now;
            return true;
        }
    }

    private bool TryReleaseJournal(string path)
    {
        LandArtifactPaths.RequireNoLinks(path);
        if (OperatingSystem.IsWindows())
        {
            ReportWindowsCandidate(path);
            return false;
        }

        File.Delete(path);
        logger?.LogInformation("Recovered repository child journal {Journal} after process tree exit", path);
        return true;
    }

    internal void ReportWindowsCandidate(string path)
    {
        lock (_ownersGate)
            if (!_reportedWindowsJournals.Add(path)) return;
        logger?.LogInformation("Windows would release repository child journal {Journal} because the writer exited and no possible descendant remains", path);
    }

    private bool HasPriorityOwner(string common)
    {
        lock (_ownersGate)
            return _owners.TryGetValue(PathKey(common), out var slot)
                && slot.Tag.Purpose is RepositoryLeasePurposes.Dispatch or RepositoryLeasePurposes.Land
                    or RepositoryLeasePurposes.WorktreeSettlement;
    }

    public bool Owns(RepositoryLease lease, string commonDirectory) => lease is OwnedLease owned
        && ReferenceEquals(owned.Provider, this) && !owned.Disposed
        && LandingGit.PathsEqual(owned.CommonDirectory, commonDirectory);

    public async Task<RepositoryLeaseOwner?> FindOwnerAsync(string repository, CancellationToken ct)
    {
        // Resolve the common directory only. Opening landing.lock here would become a second authority.
        var common = await git.CommonDirectoryAsync(repository, ct);
        lock (_ownersGate)
        {
            return _owners.TryGetValue(PathKey(common), out var slot)
                ? slot.ToOwner()
                : RepositoryLeaseOwner.Unknown;
        }
    }

    public async Task<string?> DescribeUnavailableAsync(string repository, CancellationToken ct)
    {
        var common = await git.CommonDirectoryAsync(repository, ct);
        var admission = await _windows.InspectAsync(common, null, ct);
        if (!admission.Allowed)
        {
            // CARD-0743: a landing's build runs with the lease released, behind this window. Only a window this
            // provider itself holds open, with no other unfinished child, is known to need no recovery.
            const string code = "verification_window_active_or_recovery_required";
            if (admission.Active is { } window
                && await RepositoryChildJournal.FirstFencingAsync(common, git, ct, window.Id, window.TaskId) is null)
                // The verifier takes its build slot inside the window, so the window cannot tell a wait from a build.
                return $"the landing of task {DelegationReportIdentity.Short(window.TaskId)} is running its verification build "
                    + $"or waiting for a build slot, since {window.OpenedAt.UtcDateTime:O} ({code}; no recovery needed now)";
            return code + "; inspect " + Path.Combine(common, "antiphon", "verification-window.json");
        }
        var fence = await RepositoryChildJournal.FirstFencingAsync(common, git, ct);
        if (fence is null)
            return null;
        NotifyFenced(common);
        var sentence = "unfinished repository child journal under "
            + Path.Combine(common, "antiphon", "children");
        if (fence.Purpose is not null || fence.TaskId is not null)
            sentence += " (purpose=" + (fence.Purpose ?? "") + " task=" + (fence.TaskId?.ToString("N") ?? "") + ")";
        if (fence.Alive)
        {
            lock (_ownersGate)
                if (_owners.TryGetValue(PathKey(common), out var slot))
                    sentence += $" (owner={slot.Tag.Purpose} task={slot.Tag.TaskId:N})";
            return sentence + "; child is running, wait for it to finish";
        }
        return sentence + "; run scripts/antiphon recover-repository-children";
    }

    private void ReleaseOwner(string common, Guid acquisitionId)
    {
        lock (_ownersGate)
        {
            var key = PathKey(common);
            if (_owners.TryGetValue(key, out var slot) && slot.AcquisitionId == acquisitionId)
                _owners.Remove(key);
        }
    }

    private static string PathKey(string common) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(common));

    private void LogLongHold(OwnerSlot slot)
    {
        var held = _clock.GetElapsedTime(slot.Started);
        if (held > TimeSpan.FromSeconds(30))
            logger?.LogWarning("Repository mutation lease held for {Seconds:F3}s by {Purpose} task={TaskId} acquisition={AcquisitionId} acquired={AcquiredAt:O}",
                held.TotalSeconds, slot.Tag.Purpose, slot.Tag.TaskId, slot.AcquisitionId, slot.AcquiredAt);
    }

    private sealed record OwnerSlot(Guid AcquisitionId, RepositoryLeaseOwnerTag Tag, DateTimeOffset AcquiredAt, long Started)
    {
        public RepositoryLeaseOwner ToOwner() => new(
            RepositoryLeaseOwnerState.Known, Tag.TaskId, Tag.Purpose, AcquisitionId, AcquiredAt);
    }

    private sealed class OwnedLease(RepositoryMutationLease provider, string common, FileStream stream, OwnerSlot slot,
        RepositoryPreflight? preflight)
        : RepositoryLease
    {
        public RepositoryMutationLease Provider { get; } = provider;
        public bool Disposed { get; private set; }
        public override string CommonDirectory { get; } = common;
        public RepositoryPreflight? Preflight { get; } = preflight;

        public override async ValueTask DisposeAsync()
        {
            lock (Provider._ownersGate)
            {
                if (Disposed) return;
                Disposed = true;
            }

            Provider.ReleaseOwner(CommonDirectory, slot.AcquisitionId);
            await stream.DisposeAsync();
            Provider.NotifyReleased();
            Provider.LogLongHold(slot);
        }
    }
}
