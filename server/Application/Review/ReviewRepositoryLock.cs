using System.Collections.Concurrent;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #322: one repository's lock. A polling pass (and an event handled inline) takes the whole repository. The work for
/// one PR (an event's refresh on its worker, a command, a pause, a sync, a debounced round) takes the repository shared and that
/// PR alone, so the PRs of a repository proceed in parallel while one PR's work never interleaves, and a pass still sees no PR
/// work under way. A waiting pass holds back new PR work, so a stream of events cannot starve it. Not re-entrant.
/// </summary>
public sealed class ReviewRepositoryLock
{
    private readonly object _sync = new();
    private readonly Queue<TaskCompletionSource> _waitingWriters = new();
    private readonly Queue<TaskCompletionSource> _waitingReaders = new();
    private readonly ConcurrentDictionary<int, SemaphoreSlim> _prs = new();
    private int _readers;
    private int _liveWriters;
    private bool _writer;

    /// <summary>The whole repository: waits for every PR's work to finish, and holds new PR work back until released.</summary>
    public async Task<IDisposable> EnterAllAsync(CancellationToken ct)
    {
        await EnterAsync(exclusive: true, ct);
        return new Lease(() => Release(exclusive: true));
    }

    /// <summary>One PR of the repository: other PRs proceed beside it, the same PR waits.</summary>
    public async Task<IDisposable> EnterPrAsync(int pr, CancellationToken ct)
    {
        await EnterAsync(exclusive: false, ct);
        var gate = _prs.GetOrAdd(pr, _ => new SemaphoreSlim(1, 1));
        try
        {
            await gate.WaitAsync(ct);
        }
        catch
        {
            Release(exclusive: false);
            throw;
        }

        return new Lease(() =>
        {
            gate.Release();
            Release(exclusive: false);
        });
    }

    /// <summary>For the status: PR work holding the repository now, and whether a pass holds or waits for it.</summary>
    internal (int Readers, bool Writer, int WaitingWriters) Peek()
    {
        lock (_sync)
            return (_readers, _writer, _liveWriters);
    }

    private async Task EnterAsync(bool exclusive, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        TaskCompletionSource waiter;
        lock (_sync)
        {
            if (exclusive ? !_writer && _readers == 0 && _liveWriters == 0 : !_writer && _liveWriters == 0)
            {
                if (exclusive)
                    _writer = true;
                else
                    _readers++;
                return;
            }

            waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (exclusive)
            {
                _waitingWriters.Enqueue(waiter);
                _liveWriters++;
            }
            else
            {
                _waitingReaders.Enqueue(waiter);
            }
        }

        await using var registration = ct.Register(() => Cancel(waiter, exclusive));
        await waiter.Task;
    }

    private void Cancel(TaskCompletionSource waiter, bool exclusive)
    {
        lock (_sync)
        {
            // Granted already: the caller holds the lock and releases it as usual.
            if (!waiter.TrySetCanceled())
                return;
            if (exclusive)
            {
                _liveWriters--;
                Grant();
            }
        }
    }

    private void Release(bool exclusive)
    {
        lock (_sync)
        {
            if (exclusive)
                _writer = false;
            else
                _readers--;
            Grant();
        }
    }

    // Under _sync. A waiting pass goes first once no PR work holds the repository; otherwise every waiting PR's work goes in.
    private void Grant()
    {
        if (_writer)
            return;
        if (_liveWriters > 0)
        {
            if (_readers > 0)
                return;
            while (_waitingWriters.TryDequeue(out var writer))
            {
                if (!writer.TrySetResult())
                    continue;
                _liveWriters--;
                _writer = true;
                return;
            }
        }

        while (_waitingReaders.TryDequeue(out var reader))
        {
            if (reader.TrySetResult())
                _readers++;
        }
    }

    private sealed class Lease(Action release) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                release();
        }
    }
}
