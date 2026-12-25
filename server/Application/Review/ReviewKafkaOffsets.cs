namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #322: the consumed events whose work is still on the refresh workers, per partition, in offset order. An offset is
/// committed only past events whose work is done, so a restart (or a lost partition) hands the unfinished ones over again; the
/// consumer itself has moved on, which is why its lag stays near zero while the workers catch up.
/// </summary>
internal sealed class ReviewKafkaOffsets
{
    private readonly Dictionary<int, Queue<(long Offset, Task Work)>> _partitions = [];

    /// <summary>Events consumed and not yet committed.</summary>
    public int Uncommitted { get; private set; }

    // A drained queue still belongs to this assignment. Only Drop forgets its saved restart position.
    public bool HasPartition(int partition) => _partitions.ContainsKey(partition);

    public void Add(int partition, long offset, Task work)
    {
        if (!_partitions.TryGetValue(partition, out var queue))
            _partitions[partition] = queue = new Queue<(long, Task)>();
        queue.Enqueue((offset, work));
        Uncommitted++;
    }

    /// <summary>Per partition with progress, the next offset to commit: one past the newest event before the oldest unfinished one.</summary>
    public IReadOnlyList<(int Partition, long Next)> Committable()
    {
        List<(int, long)>? ready = null;
        foreach (var (partition, queue) in _partitions)
        {
            long? next = null;
            while (queue.TryPeek(out var head) && head.Work.IsCompleted)
            {
                queue.Dequeue();
                Uncommitted--;
                next = head.Offset + 1;
            }

            if (next is { } offset)
                (ready ??= []).Add((partition, offset));
        }

        return ready ?? (IReadOnlyList<(int, long)>)[];
    }

    /// <summary>The oldest unfinished event's work, for back-pressure when too many wait uncommitted.</summary>
    public Task? Oldest() =>
        _partitions.Values.Select(queue => queue.TryPeek(out var head) ? head.Work : null).FirstOrDefault(work => work is { IsCompleted: false });

    /// <summary>Partitions given to another consumer: their uncommitted events are handled again by whoever holds them now.</summary>
    public void Drop(IEnumerable<int> partitions)
    {
        foreach (var partition in partitions)
        {
            if (_partitions.Remove(partition, out var queue))
                Uncommitted -= queue.Count;
        }
    }
}
