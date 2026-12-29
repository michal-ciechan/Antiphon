using System.Data;
using System.Linq.Expressions;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the unit of work an Application service's stores share (in production, the scoped
/// database context). It owns, or joins, the database transaction and commits the stores' tracked changes.
/// </summary>
public interface IUnitOfWork
{
    /// <summary>Whether a transaction is open on this unit of work (owned here or by a caller).</summary>
    bool InTransaction { get; }

    /// <summary>
    /// Opens a transaction, or joins the one a caller already opened. An owned scope commits or rolls back the
    /// transaction and rolls back if disposed uncommitted; a joined scope's commit and rollback do nothing, because
    /// the caller that owns the transaction decides. <paramref name="isolation"/> applies only to an owned transaction
    /// (null is the provider default, Read Committed on Postgres), exactly as an explicit BeginTransaction did.
    /// With <paramref name="joinExisting"/> false, an already open transaction is an error.
    /// </summary>
    Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true);

    /// <summary>Commits the tracked changes. A failure throws, as SaveChanges does.</summary>
    Task SaveAsync(CancellationToken ct);

    /// <summary>
    /// Commits the tracked changes, returning a duplicate-key or concurrency conflict as a typed outcome instead of
    /// throwing. Set <paramref name="captureConcurrencyConflict"/> to false to preserve the original concurrency
    /// exception. Any other failure still throws.
    /// </summary>
    Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true);

    /// <summary>Forgets every tracked change and instance (after a rollback or a failed save).</summary>
    void Discard();
}

public interface ITransactionScope : IAsyncDisposable
{
    /// <summary>True when this scope opened the transaction; false when it joined a caller's.</summary>
    bool Owned { get; }

    Task CommitAsync(CancellationToken ct);

    Task RollbackAsync(CancellationToken ct);
}

/// <summary>The outcome of <see cref="IUnitOfWork.TrySaveAsync"/>.</summary>
public abstract record SaveOutcome
{
    private SaveOutcome() { }

    public static readonly SaveOutcome Saved = new SavedOutcome();

    public sealed record SavedOutcome : SaveOutcome;

    /// <summary>A unique index or key refused the write (Postgres 23505). <see cref="Constraint"/> names it when known.</summary>
    public sealed record DuplicateKey(string? Constraint) : SaveOutcome;

    /// <summary>A row the save updated or deleted changed (or vanished) since it was read: a concurrency token mismatch.</summary>
    public sealed record ConcurrencyConflict : SaveOutcome;
}

/// <summary>
/// CARD-1729 Phase 9, round (d): row reservations. The lock is held until the current transaction ends, so a
/// transaction is required.
/// </summary>
public interface IRowLocks
{
    /// <summary>Locks the row FOR UPDATE. Returns false when no such row exists.</summary>
    Task<bool> LockAsync<TEntity>(object key, CancellationToken ct) where TEntity : class;

    /// <summary>Excludes writers but admits foreign-key checks. Stores without key-share locks use their ordinary writer lock.</summary>
    Task<bool> LockForNoKeyUpdateAsync<TEntity>(object key, CancellationToken ct) where TEntity : class =>
        LockAsync<TEntity>(key, ct);
}

/// <summary>
/// CARD-1729 Phase 9, round (d): named, transaction-scoped advisory locks (<c>pg_advisory_xact_lock(hashtext(name))</c>),
/// released when the current transaction ends. A transaction is required.
/// </summary>
public interface IAdvisoryLocks
{
    /// <summary>Waits for the lock.</summary>
    Task AcquireAsync(string name, CancellationToken ct);

    /// <summary>Takes the lock if it is free; false when another transaction holds it.</summary>
    Task<bool> TryAcquireAsync(string name, CancellationToken ct);
}

/// <summary>
/// CARD-1729 Phase 9, round (d): set-based updates and deletes (<c>ExecuteUpdate</c>/<c>ExecuteDelete</c>) that return the
/// number of rows they changed, the compare-and-swap shape. They bypass the unit of work's tracking: a tracked instance
/// of a changed row is not refreshed. Predicates must stay simple column comparisons: the in-memory fake evaluates them
/// in process (ordinal strings, exact DateTime comparison), not as Postgres would collate.
/// </summary>
public interface ISetBasedWriter
{
    Task<int> UpdateAsync<TEntity>(Expression<Func<TEntity, bool>> where, IReadOnlyList<ColumnValue<TEntity>> values, CancellationToken ct)
        where TEntity : class;

    Task<int> DeleteAsync<TEntity>(Expression<Func<TEntity, bool>> where, CancellationToken ct) where TEntity : class;
}

/// <summary>One assignment of a set-based update: a column of <typeparamref name="TEntity"/> and its new value.</summary>
public sealed record ColumnValue<TEntity>(LambdaExpression Column, Type ColumnType, object? Value)
{
    public static ColumnValue<TEntity> Of<TValue>(Expression<Func<TEntity, TValue>> column, TValue value) =>
        new(column, typeof(TValue), value);
}
