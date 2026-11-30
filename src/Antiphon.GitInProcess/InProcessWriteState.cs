namespace Antiphon.GitInProcess;

/// <summary>
/// The handshake between an in-process git write (fetch, push, worktree add) running on its own thread and the
/// caller that waits for it under a budget. Exactly one side wins: the write commits (it is then the answer, even
/// one the caller sees only after its budget), or the caller abandons it (the write then makes no further visible
/// change, and undoes what it can: a worktree add and a push leave nothing; a fetch abandoned before it could put
/// FETCH_HEAD back may leave a partial fetch, which the real git fetch run next rewrites). Running until either happens.
/// </summary>
internal sealed class InProcessWriteState
{
    private const int Running = 0, Committed = 1, Abandoned = 2;
    private int _state;

    /// <summary>Whether the caller has stopped waiting: the write must make no further visible change.</summary>
    public bool IsAbandoned => Volatile.Read(ref _state) == Abandoned;

    /// <summary>Called by the write at its commit point: false when the caller has already abandoned it.</summary>
    public bool TryCommit() => Interlocked.CompareExchange(ref _state, Committed, Running) != Abandoned;

    /// <summary>Called by the caller: false when the write has already committed (its result is the answer).</summary>
    public bool TryAbandon() => Interlocked.CompareExchange(ref _state, Abandoned, Running) != Committed;
}
