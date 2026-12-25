namespace Antiphon.IO.ReadThrough;

/// <summary>A background read started by <see cref="ReadThroughFileSystem.Warm"/>.</summary>
public sealed class ReadThroughWarmup
{
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int read;
    private int failed;
    private int cancelled;

    internal ReadThroughWarmup(int total) => Total = total;

    /// <summary>Distinct files to read.</summary>
    public int Total { get; }

    /// <summary>Files read so far (kept, or read and left because they changed recently).</summary>
    public int Read => Volatile.Read(ref read);

    /// <summary>Files that could not be read; their callers read them again and see the error.</summary>
    public int Failed => Volatile.Read(ref failed);

    /// <summary>Completes once every reader has stopped. It never faults.</summary>
    public Task Completion => completion.Task;

    /// <summary>Stops the readers after the files they are reading now.</summary>
    public void Cancel() => Interlocked.Exchange(ref cancelled, 1);

    internal bool IsCancelled => Volatile.Read(ref cancelled) != 0;

    internal void CountRead() => Interlocked.Increment(ref read);

    internal void CountFailed() => Interlocked.Increment(ref failed);

    internal void Finish() => completion.TrySetResult();
}
