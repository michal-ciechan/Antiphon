using System.Collections.Concurrent;
using System.Data;
using System.Linq.Expressions;
using System.Reflection;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9, round (d): the in-memory database behind the transaction and locking fakes: the tables a test
/// registers (so an owned transaction can restore them on rollback) and the process-wide lock table.
/// <para>What the fakes model: a transaction's all-or-nothing effect on the registered tables; locks that block
/// another unit of work of the same <see cref="InMemoryDatabase"/> until the holder's transaction ends; set-based
/// updates that change rows atomically and return a count; duplicate keys and concurrency conflicts that the stores
/// report through <see cref="InMemoryWriteConflict"/>.</para>
/// <para>What they do not model, so tests that assert these stay on Postgres: isolation (a concurrent unit of work
/// sees another's uncommitted writes, and a rollback restores every registered table, including rows another unit of
/// work committed meanwhile); lock waits across processes or connections; deadlock detection; lock and statement
/// timeouts; Postgres collation, null semantics and timestamp precision in predicates. Use them for single-writer
/// tests of a service's logic, and for tests that only need "a second writer waits"; keep one Postgres test per
/// service for its real concurrency.</para>
/// </summary>
internal sealed class InMemoryDatabase
{
    private readonly List<(Func<object> Capture, Action<object> Restore)> _tables = [];
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, object> _rows = [];
    private readonly Dictionary<Type, Func<object, bool>> _exists = [];

    /// <summary>Registers a table: an owned transaction restores it on rollback, and the set-based writer and row locks reach it.</summary>
    public InMemoryRows<T> Table<T>(InMemoryRows<T> rows, Func<T, object> key) where T : class
    {
        _tables.Add((() => rows.Capture(), captured => rows.Restore((IReadOnlyList<T>)captured)));
        _rows[typeof(T)] = rows;
        _exists[typeof(T)] = id => rows.Any(row => Equals(key(row), id));
        return rows;
    }

    internal InMemoryRows<T> RowsOf<T>() where T : class =>
        _rows.TryGetValue(typeof(T), out var rows) ? (InMemoryRows<T>)rows
            : throw new InvalidOperationException($"No in-memory table for {typeof(T).Name}.");

    internal bool Exists(Type type, object key) =>
        _exists.TryGetValue(type, out var exists) ? exists(key)
            : throw new InvalidOperationException($"No in-memory table for {type.Name}.");

    internal IReadOnlyList<(Action<object> Restore, object Captured)> Capture() =>
        _tables.Select(t => (t.Restore, t.Capture())).ToList();

    internal SemaphoreSlim Lock(string name) => _locks.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));

    /// <summary>Opens a unit of work (in production, one scoped context).</summary>
    public InMemoryUnitOfWork OpenUnitOfWork() => new(this);
}

/// <summary>A write the fake refuses as Postgres would: a duplicate key (with its constraint name) or a stale row.</summary>
internal sealed class InMemoryWriteConflict(SaveOutcome outcome) : Exception(outcome.ToString())
{
    public SaveOutcome Outcome { get; } = outcome;
}

/// <summary>
/// CARD-1729 Phase 9, round (d): in-memory <see cref="IUnitOfWork"/>. Stores staged on it flush in
/// <see cref="SaveAsync"/> (in registration order); an owned transaction captures the registered tables at begin and
/// restores them on rollback or on disposal uncommitted; locks taken through it are released when its transaction ends.
/// </summary>
internal sealed class InMemoryUnitOfWork(InMemoryDatabase database) : IUnitOfWork
{
    private readonly List<Action> _flushes = [];
    private readonly List<Action> _discards = [];
    private readonly Dictionary<string, SemaphoreSlim> _held = new(StringComparer.Ordinal);
    private OwnedScope? _transaction;

    public InMemoryDatabase Database { get; } = database;

    public bool InTransaction => _transaction is not null;

    /// <summary>The isolation level the last owned transaction asked for (null: the default).</summary>
    public IsolationLevel? LastIsolation { get; private set; }

    /// <summary>Registers a store's flush (applied by <see cref="SaveAsync"/>) and discard (applied by <see cref="Discard"/>).</summary>
    public void Participate(Action flush, Action discard)
    {
        _flushes.Add(flush);
        _discards.Add(discard);
    }

    public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true)
    {
        if (_transaction is not null)
        {
            if (!joinExisting)
                throw new InvalidOperationException("A transaction is already open.");
            return Task.FromResult<ITransactionScope>(JoinedScope.Instance);
        }
        LastIsolation = isolation;
        _transaction = new OwnedScope(this, Database.Capture());
        return Task.FromResult<ITransactionScope>(_transaction);
    }

    public Task SaveAsync(CancellationToken ct)
    {
        foreach (var flush in _flushes)
            flush();
        return Task.CompletedTask;
    }

    public async Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true)
    {
        try
        {
            await SaveAsync(ct);
            return SaveOutcome.Saved;
        }
        catch (InMemoryWriteConflict conflict) when (captureConcurrencyConflict || conflict.Outcome is SaveOutcome.DuplicateKey)
        {
            return conflict.Outcome;
        }
    }

    public void Discard()
    {
        foreach (var discard in _discards)
            discard();
    }

    internal void RequireTransaction(string what)
    {
        if (_transaction is null)
            throw new InvalidOperationException($"{what} needs a transaction: it is held until the transaction ends.");
    }

    /// <summary>Postgres locks are re-entrant within one session: a lock this unit of work holds is not taken again.</summary>
    internal bool Holds(string name) => _held.ContainsKey(name);

    internal void Hold(string name, SemaphoreSlim gate) => _held[name] = gate;

    private void End()
    {
        _transaction = null;
        foreach (var gate in _held.Values)
            gate.Release();
        _held.Clear();
    }

    private sealed class OwnedScope(InMemoryUnitOfWork owner, IReadOnlyList<(Action<object> Restore, object Captured)> before)
        : ITransactionScope
    {
        private bool _done;
        public bool Owned => true;

        public Task CommitAsync(CancellationToken ct)
        {
            _done = true;
            owner.End();
            return Task.CompletedTask;
        }

        public Task RollbackAsync(CancellationToken ct)
        {
            if (_done)
                return Task.CompletedTask;
            _done = true;
            foreach (var (restore, captured) in before)
                restore(captured);
            owner.End();
            return Task.CompletedTask;
        }

        public async ValueTask DisposeAsync() => await RollbackAsync(CancellationToken.None);
    }

    private sealed class JoinedScope : ITransactionScope
    {
        public static readonly JoinedScope Instance = new();
        public bool Owned => false;
        public Task CommitAsync(CancellationToken ct) => Task.CompletedTask;
        public Task RollbackAsync(CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

/// <summary>
/// CARD-1729 Phase 9, round (d): in-memory <see cref="IAdvisoryLocks"/>. One semaphore per name per
/// <see cref="InMemoryDatabase"/>, held until the unit of work's transaction ends. Single process only.
/// </summary>
internal sealed class InMemoryAdvisoryLocks(InMemoryUnitOfWork unitOfWork) : IAdvisoryLocks
{
    public async Task AcquireAsync(string name, CancellationToken ct)
    {
        unitOfWork.RequireTransaction("An advisory lock");
        var key = "advisory:" + name;
        if (unitOfWork.Holds(key))
            return;
        var gate = unitOfWork.Database.Lock(key);
        await gate.WaitAsync(ct);
        unitOfWork.Hold(key, gate);
    }

    public Task<bool> TryAcquireAsync(string name, CancellationToken ct)
    {
        unitOfWork.RequireTransaction("An advisory lock");
        var key = "advisory:" + name;
        if (unitOfWork.Holds(key))
            return Task.FromResult(true);
        var gate = unitOfWork.Database.Lock(key);
        if (!gate.Wait(0))
            return Task.FromResult(false);
        unitOfWork.Hold(key, gate);
        return Task.FromResult(true);
    }
}

/// <summary>
/// CARD-1729 Phase 9, round (d): in-memory <see cref="IRowLocks"/>: one semaphore per (entity, key), held until the
/// transaction ends. It locks the key whether or not the row exists, and reports existence from the registered table.
/// </summary>
internal sealed class InMemoryRowLocks(InMemoryUnitOfWork unitOfWork) : IRowLocks
{
    public async Task<bool> LockAsync<TEntity>(object key, CancellationToken ct) where TEntity : class
    {
        unitOfWork.RequireTransaction("A row lock");
        if (!unitOfWork.Database.Exists(typeof(TEntity), key))
            return false;
        var name = $"row:{typeof(TEntity).FullName}:{key}";
        if (unitOfWork.Holds(name))
            return true;
        var gate = unitOfWork.Database.Lock(name);
        await gate.WaitAsync(ct);
        unitOfWork.Hold(name, gate);
        return true;
    }
}

/// <summary>
/// CARD-1729 Phase 9, round (d): in-memory <see cref="ISetBasedWriter"/> over the registered tables. The predicate runs
/// in process (ordinal strings, exact values), and the change applies to every matching row in one step.
/// </summary>
internal sealed class InMemorySetBasedWriter(InMemoryDatabase database) : ISetBasedWriter
{
    public Task<int> UpdateAsync<TEntity>(
        Expression<Func<TEntity, bool>> where, IReadOnlyList<ColumnValue<TEntity>> values, CancellationToken ct)
        where TEntity : class
    {
        var match = where.Compile();
        var setters = values.Select(v => (Property: PropertyOf(v.Column), v.Value)).ToList();
        return Task.FromResult(database.RowsOf<TEntity>().UpdateWhere(match, row =>
        {
            foreach (var (property, value) in setters)
                property.SetValue(row, value);
        }));
    }

    public Task<int> DeleteAsync<TEntity>(Expression<Func<TEntity, bool>> where, CancellationToken ct) where TEntity : class =>
        Task.FromResult(database.RowsOf<TEntity>().DeleteWhere(where.Compile()));

    private static PropertyInfo PropertyOf(LambdaExpression column) =>
        (column.Body is UnaryExpression { NodeType: ExpressionType.Convert } convert ? convert.Operand : column.Body)
            is MemberExpression { Member: PropertyInfo property }
            ? property
            : throw new NotSupportedException("A set-based update column must be a direct property: " + column);
}
