namespace Antiphon.Tests.TestHelpers.Ports;

// Identity and staged changes within one fake unit of work. Tests use only one writer.
internal sealed class SequentialTrackedRows<T> where T : class
{
    private readonly Func<T, object> _key;
    private readonly Dictionary<object, T> _tracked = [];
    private readonly List<T> _added = [];

    public SequentialTrackedRows(InMemoryUnitOfWork unitOfWork, Func<T, object> key)
    {
        _key = key;
        Rows = unitOfWork.Database.Table(new InMemoryRows<T>(key), key);
        unitOfWork.Participate(Flush, Discard);
    }

    public InMemoryRows<T> Rows { get; }

    public void Add(T row) => _added.Add(row);

    public T? Find(Func<T, bool> match) =>
        Rows.FirstOrDefault(match) is { } row ? Track(row) : null;

    public T Track(T row)
    {
        var key = _key(row);
        if (_tracked.TryGetValue(key, out var current))
            return current;

        _tracked.Add(key, row);
        return row;
    }

    private void Flush()
    {
        foreach (var row in _tracked.Values)
            Rows.Update(row);
        foreach (var row in _added)
        {
            Rows.Insert(row);
            _tracked.Add(_key(row), row);
        }

        _added.Clear();
    }

    private void Discard()
    {
        _tracked.Clear();
        _added.Clear();
    }
}
