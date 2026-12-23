using System.Reflection;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9: a table of entity rows for the in-memory port fakes. Rows are copied on the way in and on the
/// way out (a shallow member-wise copy, which is what a row's scalar columns are), so an edit to an entity a
/// service loaded is invisible until the fake commits it, as with a database.
/// </summary>
internal sealed class InMemoryRows<T>(Func<T, object> key) where T : class
{
    private static readonly MethodInfo MemberwiseCloneMethod =
        typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private readonly object _gate = new();
    private readonly List<T> _rows = [];

    public static T Copy(T row) => (T)MemberwiseCloneMethod.Invoke(row, null)!;

    /// <summary>Copies of the rows, in insertion order.</summary>
    public IReadOnlyList<T> Snapshot()
    {
        lock (_gate)
            return _rows.Select(Copy).ToList();
    }

    /// <summary>A copy of the first row matching <paramref name="match"/> in insertion order, or null.</summary>
    public T? FirstOrDefault(Func<T, bool> match)
    {
        lock (_gate)
            return _rows.FirstOrDefault(match) is { } row ? Copy(row) : null;
    }

    public bool Any(Func<T, bool> match)
    {
        lock (_gate)
            return _rows.Any(match);
    }

    /// <summary>Inserts a copy. A duplicate primary key throws, as the database's primary key would.</summary>
    public void Insert(T row)
    {
        lock (_gate)
        {
            if (_rows.Any(existing => Equals(key(existing), key(row))))
                throw new InvalidOperationException($"Duplicate {typeof(T).Name} key {key(row)}.");
            _rows.Add(Copy(row));
        }
    }

    /// <summary>
    /// Inserts a copy unless a stored row conflicts with it (a unique index). The check and the insert are one step,
    /// so two concurrent callers cannot both insert.
    /// </summary>
    public bool TryInsert(T row, Func<T, bool> conflicts)
    {
        lock (_gate)
        {
            if (_rows.Any(conflicts))
                return false;
            Insert(row);
            return true;
        }
    }

    /// <summary>Replaces the stored row with a copy of <paramref name="row"/>. False when no row has its key.</summary>
    public bool Update(T row)
    {
        lock (_gate)
        {
            var index = _rows.FindIndex(existing => Equals(key(existing), key(row)));
            if (index < 0)
                return false;
            _rows[index] = Copy(row);
            return true;
        }
    }

    /// <summary>
    /// Writes onto the stored row only the column values that differ between <paramref name="original"/> (the row as
    /// it was read) and <paramref name="current"/>, as an ORM's changed-property UPDATE does; columns another writer
    /// changed meanwhile survive. False when no row has the key.
    /// </summary>
    public bool UpdateChanged(T original, T current)
    {
        lock (_gate)
        {
            var stored = _rows.FirstOrDefault(existing => Equals(key(existing), key(current)));
            if (stored is null)
                return false;
            foreach (var property in Columns)
            {
                var now = property.GetValue(current);
                if (!Equals(property.GetValue(original), now))
                    property.SetValue(stored, now);
            }
            return true;
        }
    }

    /// <summary>The scalar, writable properties of <typeparamref name="T"/>: what a table stores.</summary>
    private static readonly PropertyInfo[] Columns = typeof(T)
        .GetProperties(BindingFlags.Instance | BindingFlags.Public)
        .Where(p => p.CanRead && p.CanWrite && IsColumn(p.PropertyType))
        .ToArray();

    private static bool IsColumn(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        return underlying.IsPrimitive || underlying.IsEnum || underlying == typeof(string) || underlying == typeof(decimal)
            || underlying == typeof(DateTime) || underlying == typeof(DateTimeOffset) || underlying == typeof(Guid)
            || underlying == typeof(TimeSpan);
    }

    /// <summary>Edits the stored row in place, as a test editing the database directly would.</summary>
    public void Edit(object id, Action<T> edit)
    {
        lock (_gate)
            edit(_rows.Single(existing => Equals(key(existing), id)));
    }

    public bool Delete(object id)
    {
        lock (_gate)
            return _rows.RemoveAll(existing => Equals(key(existing), id)) > 0;
    }

    /// <summary>Applies <paramref name="change"/> to every stored row matching <paramref name="match"/> in one step; the count.</summary>
    public int UpdateWhere(Func<T, bool> match, Action<T> change)
    {
        lock (_gate)
        {
            var rows = _rows.Where(match).ToList();
            foreach (var row in rows)
                change(row);
            return rows.Count;
        }
    }

    /// <summary>Removes every stored row matching <paramref name="match"/>; the count.</summary>
    public int DeleteWhere(Func<T, bool> match)
    {
        lock (_gate)
            return _rows.RemoveAll(row => match(row));
    }

    /// <summary>A copy of the whole table, for a transaction to restore on rollback.</summary>
    public IReadOnlyList<T> Capture() => Snapshot();

    /// <summary>Replaces the whole table with copies of <paramref name="rows"/>.</summary>
    public void Restore(IReadOnlyList<T> rows)
    {
        lock (_gate)
        {
            _rows.Clear();
            _rows.AddRange(rows.Select(Copy));
        }
    }
}
