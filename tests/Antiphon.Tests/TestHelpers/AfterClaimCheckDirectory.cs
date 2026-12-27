using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// Change runner eligibility immediately after the first successful new-work check.
/// </summary>
internal sealed class AfterClaimCheckDirectory(PhoneHomeRunnerDirectory inner, Action afterCheck) : ISessionRunnerDirectory
{
    private readonly PhoneHomeRunnerDirectory _inner = inner;
    private int _armed;

    public ISessionRunnerClient Local => _inner.Local;

    public ISessionRunnerClient Resolve(string? runnerId) => _inner.Resolve(runnerId);

    public ISessionRunnerClient ResolveForNewWork(string? runnerId)
    {
        var client = ((ISessionRunnerDirectory)_inner).ResolveForNewWork(runnerId);
        if (string.Equals(runnerId, RollingRunnerSettings.Server2, StringComparison.Ordinal)
            && Interlocked.Exchange(ref _armed, 1) == 0)
        {
            afterCheck();
        }

        return client;
    }

    public RunnerState? DrainState(string? runnerId) => _inner.DrainState(runnerId);

    public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) =>
        _inner.GetOwnerAsync(sessionId, ct);

    public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) =>
        _inner.GetBindingAsync(sessionId, ct);

    public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) =>
        _inner.GetInventoryAsync(runnerId, ct);

    public IReadOnlyList<string> KnownRunnerIds => _inner.KnownRunnerIds;

    public Guid? GetLiveStoreId(string? runnerId) => _inner.GetLiveStoreId(runnerId);

    public Task<RunnerDescriptor?> DescribeAsync(string? runnerId, CancellationToken ct) =>
        _inner.DescribeAsync(runnerId, ct);

    public int? DeclaredCapacity(string runnerId) => _inner.DeclaredCapacity(runnerId);

    public IReadOnlyCollection<Guid> LiveRemoteSessionIds() => _inner.LiveRemoteSessionIds();

    public IReadOnlyCollection<Guid> UnknownRemoteSessionIds() => _inner.UnknownRemoteSessionIds();

    public bool RemoteInventoryPending(string? runnerId) => _inner.RemoteInventoryPending(runnerId);
}
