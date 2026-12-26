using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Services;

/// <summary>One automatic retirement, with a separate contention budget for each mutation.
/// The workspace claim spans the gaps. Only a live repository lease authorizes a Git change.</summary>
internal sealed class RetirementLeaseScope(IRepositoryMutationLease leases, string repository,
    RepositoryLeaseOwnerTag owner, RepositoryLeaseWaiters? waiters, TimeProvider clock, CancellationToken caller)
    : IAsyncDisposable
{
    private readonly CancellationTokenSource _budget = CancellationTokenSource.CreateLinkedTokenSource(caller);
    private ITimer? _timer;
    private string? _common;
    public CancellationToken Token => _budget.Token;
    private RepositoryLease? Held { get; private set; }
    public Guid? IntentId { get; set; }

    public async Task<RepositoryLease?> AcquireAsync(CancellationToken ct)
    {
        if (Held is not null) return Held;
        if (_common is not null && waiters?.Any(_common) == true) return null;
        Held = await leases.TryAcquireAsync(repository, owner, ct);
        if (Held is { } lease && waiters is not null)
        {
            _common = lease.CommonDirectory;
            // A waiter can arrive after the first 30 seconds, including during a network operation.
            _timer = clock.CreateTimer(_ =>
            {
                if (waiters.Any(lease.CommonDirectory)) _budget.Cancel();
            }, null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));
        }
        return Held;
    }

    public async ValueTask ReleaseAsync()
    {
        if (_timer is not null) await _timer.DisposeAsync();
        _timer = null;
        if (Held is not null) await Held.DisposeAsync();
        Held = null;
    }

    public async ValueTask DisposeAsync()
    {
        await ReleaseAsync();
        _budget.Dispose();
    }
}
