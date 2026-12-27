using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

internal sealed record RetirementCommand(Guid AttemptId, Guid IntentId, Guid ReleasedTaskRevision);

/// <summary>One automatic retirement, with a separate contention budget for each mutation.
/// The workspace claim spans the gaps. Only a live repository lease authorizes a Git change.</summary>
internal sealed class RetirementLeaseScope(IRepositoryMutationLease leases, string repository,
    RepositoryLeaseOwnerTag owner, RepositoryLeaseWaiters? waiters, TimeProvider clock, CancellationToken caller)
    : IAsyncDisposable
{
    private readonly CancellationTokenSource _budget = CancellationTokenSource.CreateLinkedTokenSource(caller);
    private ITimer? _timer;
    private string? _common;
    private RepositoryLease? _held;

    public CancellationToken Token => _budget.Token;
    public RetirementCommand? Command { get; set; }
    public bool KeepBranch { get; set; }
    public Guid ReleaseToken { get; set; }

    public async Task<RepositoryLease?> AcquireAsync(CancellationToken ct)
    {
        if (_held is not null) return _held;
        if (_common is not null && waiters?.Snapshot(_common).Count > 0) return null;
        _held = await leases.TryAcquireAsync(repository, owner, ct);
        if (_held is { } lease && waiters is not null)
        {
            _common = lease.CommonDirectory;
            // A waiter can arrive after the first 30 seconds, including during a network operation.
            _timer = clock.CreateTimer(_ =>
            {
                if (waiters.Snapshot(lease.CommonDirectory).Count > 0) _budget.Cancel();
            }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));
        }
        return _held;
    }

    public async ValueTask ReleaseAsync()
    {
        if (_timer is not null) await _timer.DisposeAsync();
        _timer = null;
        if (_held is not null) await _held.DisposeAsync();
        _held = null;
    }

    public async ValueTask DisposeAsync()
    {
        await ReleaseAsync();
        _budget.Dispose();
    }
}
