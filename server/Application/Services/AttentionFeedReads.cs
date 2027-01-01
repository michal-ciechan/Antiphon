using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Runs the independent reads of one attention feed side by side. A DbContext serves one query at a time, so each
/// reader beyond the request's own is an <see cref="AttentionService"/> from a scope of its own, and a reader runs one
/// read at a time. Without a scope factory there is one reader, and the reads run one after another.
/// </summary>
internal sealed class AttentionFeedReads : IAsyncDisposable
{
    /// <summary>
    /// Connections one feed may hold. Postgres itself accepts 100 by default, for everything that uses it, and several
    /// pages and notifiers read the feed. Six readers were only about a tenth faster than four.
    /// </summary>
    internal const int Readers = 4;

    private readonly IServiceScopeFactory? _scopes;
    private readonly CancellationTokenSource _stop;
    private readonly SemaphoreSlim _free;
    private readonly Stack<AttentionService> _idle = new();
    private readonly List<AsyncServiceScope> _opened = [];
    private readonly List<Task> _started = [];
    private readonly List<(string Name, TimeSpan Took)> _timings = [];
    private Exception? _failure;

    internal AttentionFeedReads(AttentionService own, IServiceScopeFactory? scopes, CancellationToken ct)
    {
        _scopes = scopes;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _free = new SemaphoreSlim(scopes is null ? 1 : Readers);
        _idle.Push(own);
    }

    /// <summary>The finished reads, the slowest first.</summary>
    internal IReadOnlyList<(string Name, TimeSpan Took)> Timings
    {
        get { lock (_idle) return [.. _timings.OrderByDescending(t => t.Took)]; }
    }

    internal Task<T> Read<T>(string name, Func<AttentionService, CancellationToken, Task<T>> read, params Task[] after)
    {
        var task = RunAsync(name, read, after);
        _started.Add(task);
        return task;
    }

    /// <summary>Waits for every read. After a failure the others stop, and the first failure is thrown.</summary>
    internal async Task AllAsync()
    {
        try
        {
            await Task.WhenAll(_started);
        }
        catch when (_failure is { } failure)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
    }

    private async Task<T> RunAsync<T>(string name, Func<AttentionService, CancellationToken, Task<T>> read, Task[] after)
    {
        await Task.WhenAll(after);
        await _free.WaitAsync(_stop.Token);
        AttentionService? reader = null;
        try
        {
            reader = Take();
            var started = Stopwatch.GetTimestamp();
            var result = await read(reader, _stop.Token);
            lock (_idle) _timings.Add((name, Stopwatch.GetElapsedTime(started)));
            return result;
        }
        catch (Exception ex)
        {
            Interlocked.CompareExchange(ref _failure, ex, null);
            await _stop.CancelAsync();
            throw;
        }
        finally
        {
            if (reader is not null)
                lock (_idle) _idle.Push(reader);
            _free.Release();
        }
    }

    private AttentionService Take()
    {
        lock (_idle)
        {
            if (_idle.TryPop(out var idle)) return idle;
            var scope = _scopes!.CreateAsyncScope();
            _opened.Add(scope);
            return scope.ServiceProvider.GetRequiredService<AttentionService>();
        }
    }

    public async ValueTask DisposeAsync()
    {
        // The request's own context must not be given back while a read still uses it.
        await _stop.CancelAsync();
        await Task.WhenAll(_started).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        foreach (var scope in _opened) await scope.DisposeAsync();
        _free.Dispose();
        _stop.Dispose();
    }
}
