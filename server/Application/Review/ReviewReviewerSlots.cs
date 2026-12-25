using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review;

/// <summary>CARD-2524: a run's reviewer slot kind: an eval case run is <see cref="ReviewReviewerSlotKind.Eval"/>, another dry run
/// <see cref="ReviewReviewerSlotKind.DryRun"/>, anything else <see cref="ReviewReviewerSlotKind.Live"/>.</summary>
public static class ReviewReviewerSlotKinds
{
    public static ReviewReviewerSlotKind Of(ReviewRun run) =>
        run.EvalId is not null ? ReviewReviewerSlotKind.Eval
        : run.DryRun ? ReviewReviewerSlotKind.DryRun
        : ReviewReviewerSlotKind.Live;
}

/// <summary>
/// CARD-2524: the reviewer slots of a one-shot transport (<c>Review:Agents:Cli:MaxParallel</c>, <c>Review:Agents:Api:MaxParallel</c>).
/// A free slot goes to the oldest waiting live call; only when no live call waits does it go to the oldest dry-run or eval call that
/// may take one. Eval calls hold at most <see cref="EvalLimit"/> slots at once, counted inside <see cref="Total"/>, so an eval batch
/// never takes every slot and a live call never waits behind a queued eval or dry-run call. A slot is never taken back from a call
/// that holds it.
/// </summary>
public sealed class ReviewReviewerSlots
{
    private readonly object _lock = new();
    private readonly LinkedList<Waiter> _live = new();
    private readonly LinkedList<Waiter> _background = new();
    private int _inUse;
    private int _evalInUse;

    /// <param name="total">The transport's slots; less than 1 is 1.</param>
    /// <param name="evalLimit">The slots eval calls may hold at once; less than 1 is 1, more than <paramref name="total"/> is the total.</param>
    public ReviewReviewerSlots(int total, int evalLimit)
    {
        Total = Math.Max(1, total);
        EvalLimit = Math.Clamp(evalLimit, 1, Total);
    }

    public int Total { get; }

    public int EvalLimit { get; }

    /// <summary>Slots held now, for diagnostics and tests.</summary>
    public int InUse
    {
        get { lock (_lock) return _inUse; }
    }

    /// <summary>Slots eval calls hold now, for diagnostics and tests.</summary>
    public int EvalInUse
    {
        get { lock (_lock) return _evalInUse; }
    }

    /// <summary>Calls waiting for a slot, live and background together.</summary>
    public int Waiting
    {
        get { lock (_lock) return _live.Count + _background.Count; }
    }

    /// <summary>
    /// Waits for a slot for a <paramref name="kind"/> call; dispose the returned lease to give it back. A cancelled wait leaves the
    /// queue and throws; a wait granted before its cancellation is seen returns the lease, which the caller still disposes.
    /// </summary>
    public async Task<IDisposable> WaitAsync(ReviewReviewerSlotKind kind, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Waiter waiter;
        lock (_lock)
        {
            waiter = new Waiter(kind);
            (kind == ReviewReviewerSlotKind.Live ? _live : _background).AddLast(waiter.Entry);
            Grant();
        }

        if (waiter.Granted.Task.IsCompleted)
            return await waiter.Granted.Task;

        await using (ct.Register(() => Cancel(waiter, ct)))
            return await waiter.Granted.Task;
    }

    private void Cancel(Waiter waiter, CancellationToken ct)
    {
        lock (_lock)
        {
            // Granted already: the lease is the caller's to dispose.
            if (waiter.Entry.List is not { } list)
                return;
            // Leaving the queue frees no slot, and the grant skips nothing a waiter could hold back, so there is nothing to grant.
            list.Remove(waiter.Entry);
            waiter.Granted.TrySetCanceled(ct);
        }
    }

    private void Release(ReviewReviewerSlotKind kind)
    {
        lock (_lock)
        {
            _inUse--;
            if (kind == ReviewReviewerSlotKind.Eval)
                _evalInUse--;
            Grant();
        }
    }

    /// <summary>Under the lock: hands free slots to live waiters first, then to the oldest background waiter that may take one.</summary>
    private void Grant()
    {
        while (_inUse < Total)
        {
            var next = _live.First ?? FirstAdmissibleBackground();
            if (next is null)
                return;
            next.List!.Remove(next);
            var waiter = next.Value;
            _inUse++;
            if (waiter.Kind == ReviewReviewerSlotKind.Eval)
                _evalInUse++;
            waiter.Granted.TrySetResult(new Lease(this, waiter.Kind));
        }
    }

    private LinkedListNode<Waiter>? FirstAdmissibleBackground()
    {
        for (var node = _background.First; node is not null; node = node.Next)
        {
            if (node.Value.Kind != ReviewReviewerSlotKind.Eval || _evalInUse < EvalLimit)
                return node;
        }

        return null;
    }

    private sealed class Waiter
    {
        public Waiter(ReviewReviewerSlotKind kind)
        {
            Kind = kind;
            Entry = new LinkedListNode<Waiter>(this);
        }

        public ReviewReviewerSlotKind Kind { get; }

        // Continuations run off the lock holder's thread.
        public TaskCompletionSource<IDisposable> Granted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public LinkedListNode<Waiter> Entry { get; }
    }

    private sealed class Lease(ReviewReviewerSlots owner, ReviewReviewerSlotKind kind) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.Release(kind);
        }
    }
}
