using System.Data;
using System.Linq.Expressions;
using Antiphon.Server.Application.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IUnitOfWork"/> over the scoped <see cref="AppDbContext"/>. An owned scope is an
/// EF transaction; a joined scope wraps the caller's current one and leaves it alone, the
/// <c>CurrentTransaction is null ? Begin : null</c> pattern the services used.
/// </summary>
public sealed class EfUnitOfWork(AppDbContext db) : IUnitOfWork
{
    public bool InTransaction => db.Database.CurrentTransaction is not null;

    public async Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true)
    {
        if (joinExisting && db.Database.CurrentTransaction is not null)
            return JoinedScope.Instance;
        var transaction = isolation is { } level
            ? await db.Database.BeginTransactionAsync(level, ct)
            : await db.Database.BeginTransactionAsync(ct);
        return new OwnedScope(transaction);
    }

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    public async Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return SaveOutcome.Saved;
        }
        catch (DbUpdateConcurrencyException) when (captureConcurrencyConflict)
        {
            return new SaveOutcome.ConcurrencyConflict();
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } unique)
        {
            return new SaveOutcome.DuplicateKey(unique.ConstraintName);
        }
    }

    public void Discard() => db.ChangeTracker.Clear();

    private sealed class OwnedScope(IDbContextTransaction transaction) : ITransactionScope
    {
        public bool Owned => true;
        public Task CommitAsync(CancellationToken ct) => transaction.CommitAsync(ct);
        public Task RollbackAsync(CancellationToken ct) => transaction.RollbackAsync(ct);
        public ValueTask DisposeAsync() => transaction.DisposeAsync();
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

/// <summary>CARD-1729 Phase 9, round (d): <see cref="IRowLocks"/> on the entity's table.</summary>
public sealed class EfRowLocks(AppDbContext db) : IRowLocks
{
    public Task<bool> LockAsync<TEntity>(object key, CancellationToken ct) where TEntity : class =>
        LockRowAsync<TEntity>(key, "FOR UPDATE", ct);

    public Task<bool> LockForNoKeyUpdateAsync<TEntity>(object key, CancellationToken ct) where TEntity : class =>
        LockRowAsync<TEntity>(key, "FOR NO KEY UPDATE", ct);

    private async Task<bool> LockRowAsync<TEntity>(object key, string mode, CancellationToken ct) where TEntity : class
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A row lock needs a transaction: it is held until the transaction ends.");
        var entity = db.Model.FindEntityType(typeof(TEntity))
            ?? throw new InvalidOperationException($"{typeof(TEntity).Name} is not mapped.");
        var table = entity.GetTableName()!;
        var schema = entity.GetSchema();
        var keyProperty = entity.FindPrimaryKey()?.Properties.SingleOrDefault()
            ?? throw new InvalidOperationException($"{typeof(TEntity).Name} needs a single-column primary key to be row-locked.");
        var column = keyProperty.GetColumnName(StoreObjectIdentifier.Table(table, schema))!;
        var from = schema is null ? Quote(table) : Quote(schema) + "." + Quote(table);
        var rows = await db.Database.SqlQueryRaw<int>(
                $"SELECT 1 AS \"Value\" FROM {from} WHERE {Quote(column)} = {{0}} {mode}", key)
            .ToListAsync(ct);
        return rows.Count > 0;
    }

    private static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";
}

/// <summary>CARD-1729 Phase 9, round (d): <see cref="IAdvisoryLocks"/> as <c>pg_advisory_xact_lock(hashtext(name))</c>.</summary>
public sealed class EfAdvisoryLocks(AppDbContext db) : IAdvisoryLocks
{
    public async Task AcquireAsync(string name, CancellationToken ct)
    {
        RequireTransaction();
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext({name}))", ct);
    }

    public async Task<bool> TryAcquireAsync(string name, CancellationToken ct)
    {
        RequireTransaction();
        var acquired = await db.Database.SqlQueryRaw<bool>(
            "SELECT pg_try_advisory_xact_lock(hashtext({0})) AS \"Value\"", name).ToListAsync(ct);
        return acquired.Single();
    }

    private void RequireTransaction()
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("An advisory lock here is transaction-scoped: open a transaction first.");
    }
}

/// <summary>CARD-1729 Phase 9, round (d): <see cref="ISetBasedWriter"/> as <c>ExecuteUpdate</c>/<c>ExecuteDelete</c>.</summary>
public sealed class EfSetBasedWriter(AppDbContext db) : ISetBasedWriter
{
    public Task<int> UpdateAsync<TEntity>(
        Expression<Func<TEntity, bool>> where, IReadOnlyList<ColumnValue<TEntity>> values, CancellationToken ct)
        where TEntity : class
    {
        if (values.Count == 0)
            throw new ArgumentException("A set-based update needs at least one column.", nameof(values));
        var calls = Expression.Parameter(typeof(SetPropertyCalls<TEntity>), "s");
        var method = (System.Reflection.MethodInfo)typeof(SetPropertyCalls<TEntity>)
            .GetMethods().Single(m => m.Name == nameof(SetPropertyCalls<TEntity>.SetProperty)
                && m.GetParameters()[1].ParameterType.IsGenericParameter);
        Expression body = calls;
        foreach (var value in values)
            body = Expression.Call(body, method.MakeGenericMethod(value.ColumnType), value.Column,
                Expression.Constant(value.Value, value.ColumnType));
        var setters = Expression.Lambda<Func<SetPropertyCalls<TEntity>, SetPropertyCalls<TEntity>>>(body, calls);
        return db.Set<TEntity>().Where(where).ExecuteUpdateAsync(setters, ct);
    }

    public Task<int> DeleteAsync<TEntity>(Expression<Func<TEntity, bool>> where, CancellationToken ct) where TEntity : class =>
        db.Set<TEntity>().Where(where).ExecuteDeleteAsync(ct);
}
