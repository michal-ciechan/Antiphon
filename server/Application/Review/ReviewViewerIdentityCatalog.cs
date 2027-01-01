using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #97: the in-memory logins <see cref="ReviewIdentityMapper"/> reads. <see cref="StartAsync"/> loads the table
/// after startup migration, then one reload every <see cref="RefreshInterval"/>. A reload captures the generation,
/// reads, and swaps only when that generation is unchanged, so a <see cref="Set"/> that landed during the read is kept.
/// A failed read leaves the previous snapshot and is logged without the login.
/// </summary>
public sealed class ReviewViewerIdentityCatalog : IReviewViewerIdentityCatalog, IHostedService
{
    /// <summary>How often a second process's save is picked up. A constant, not a setting.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(10);

    private readonly IServiceScopeFactory? _scopes;
    private readonly ILogger<ReviewViewerIdentityCatalog> _logger;
    private readonly object _gate = new();
    private Dictionary<(string Identity, string Host), string> _snapshot = new(KeyComparer.Instance);
    private long _generation;
    private CancellationTokenSource? _stop;
    private Task? _loop;

    public ReviewViewerIdentityCatalog(ILogger<ReviewViewerIdentityCatalog> logger, IServiceScopeFactory? scopes = null)
    {
        _logger = logger;
        _scopes = scopes;
    }

    public bool TryGet(string identity, string host, out string login)
    {
        Dictionary<(string Identity, string Host), string> snapshot;
        lock (_gate)
            snapshot = _snapshot;
        return snapshot.TryGetValue((identity, host), out login!);
    }

    public IReadOnlyList<string> FindByLogin(string login, string host)
    {
        Dictionary<(string Identity, string Host), string> snapshot;
        lock (_gate)
            snapshot = _snapshot;
        return snapshot.Where(entry => string.Equals(entry.Key.Host, host, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(entry.Value)
                && string.Equals(entry.Value.Trim(), login, StringComparison.OrdinalIgnoreCase))
            .Select(entry => entry.Key.Identity)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    public void Set(string identity, string host, string login)
    {
        lock (_gate)
        {
            var next = new Dictionary<(string Identity, string Host), string>(_snapshot, KeyComparer.Instance);
            next[(identity, host)] = login;
            _snapshot = next;
            _generation++;
        }
    }

    public void Remove(string identity, string host)
    {
        lock (_gate)
        {
            var next = new Dictionary<(string Identity, string Host), string>(_snapshot, KeyComparer.Instance);
            next.Remove((identity, host));
            _snapshot = next;
            _generation++;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        ReloadOnce();
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loop = LoopAsync(_stop.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_stop is not null)
            await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is not null)
            await _loop.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _stop?.Dispose();
        _stop = null;
    }

    private async Task LoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(RefreshInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                ReloadOnce();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The host is stopping. WaitForNextTickAsync throws only for this token.
        }
    }

    internal void ReloadOnce()
    {
        if (_scopes is null)
            return;
        using var scope = _scopes.CreateScope();
        using var passCost = BackgroundCosts.Start(scope.ServiceProvider, nameof(ReviewViewerIdentityCatalog));
        ReloadOnce(scope.ServiceProvider.GetRequiredService<IReviewViewerIdentityStore>());
    }

    /// <summary>One synchronous reload. Tests call this; they do not wait <see cref="RefreshInterval"/>.</summary>
    internal void ReloadOnce(IReviewViewerIdentityStore store)
    {
        var generation = Volatile.Read(ref _generation);
        IReadOnlyList<ReviewViewerIdentity> rows;
        try
        {
            rows = store.LoadAll();
        }
        catch (Exception ex)
        {
            // The type name only: a row's login must not reach the log.
            _logger.LogWarning(
                "Review viewer identity catalog reload failed ({Error}); keeping the previous snapshot",
                ex.GetType().Name);
            return;
        }

        var next = new Dictionary<(string Identity, string Host), string>(KeyComparer.Instance);
        foreach (var row in rows)
            next[(row.Identity, row.Host)] = row.Login;

        lock (_gate)
        {
            if (generation != _generation)
                return;
            _snapshot = next;
        }
    }

    /// <summary>Ordinal ignore-case on both parts of the key. A case-sensitive comparer misses <c>First.Last</c>.</summary>
    internal sealed class KeyComparer : IEqualityComparer<(string Identity, string Host)>
    {
        public static readonly KeyComparer Instance = new();

        public bool Equals((string Identity, string Host) x, (string Identity, string Host) y) =>
            StringComparer.OrdinalIgnoreCase.Equals(x.Identity, y.Identity)
            && StringComparer.OrdinalIgnoreCase.Equals(x.Host, y.Host);

        public int GetHashCode((string Identity, string Host) obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Identity),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Host));
    }
}
