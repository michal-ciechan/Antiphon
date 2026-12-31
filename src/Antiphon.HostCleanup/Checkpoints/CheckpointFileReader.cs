using System.Security.Cryptography;
using System.Text;
using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Checkpoints;

/// <summary>Verify metadata and final path on the exact handle read.</summary>
public static class CheckpointFileReader
{
    public const int DocumentLimit = 4 * 1024 * 1024;
    public const int SourceLimit = 1024 * 1024;
    public const long ContentLimit = 1L << 30; // Content stamps stream; receipt reads keep their 64 MiB bound.
    // A three-second silence window measures the read. It opens when the first read is issued:
    // the worker start, stat, open, inspect and stream setup before it are bounded only by the
    // overall budget (CARD-2082 follow-up: a loaded chunk start spent 3s there and a prompt
    // 278-byte read was refused as read-stalled: 0 of 278). Bytes that return after it has elapsed
    // are not progress, and the window is not widened. A zero-byte stall before any byte is
    // retried once inside the overall budget. A clean end of file is accepted only when the
    // bytes read equal the inspected size and the retained handle still has that size.
    // The terminal stall names a holder when one is
    // known. Dedicated I/O and monitor waits remove the pool-starvation reason for CARD-1599's
    // six-second stopgap. Windows overlapped reads wait on their own event on this thread, so
    // completion does not depend on a pool worker.
    // The overall budget assumes at least 1 MiB/s after a 30s allowance: tiny receipts get
    // 31s, and an inclusive 1 GiB stamp gets 1054s. Short reads cannot restart that budget.
    public static readonly TimeSpan StallDeadline = TimeSpan.FromSeconds(3);
    public static TimeSpan OverallDeadline(long size) => TimeSpan.FromSeconds(30 + Math.Ceiling(size / (1024d * 1024)));
    public const int ReadChunk = 256 * 1024;

    /// <summary>Test only: the real time a cancelled read may take to unwind, in the setting flow only. A test whose clock is
    /// simulated must not depend on when its reader thread gets a processor. Never set by a host.</summary>
    internal static readonly AsyncLocal<TimeSpan?> CancelHandoff = new();

    public static string? Refusal(bool isRegularFile, ulong linkCount, string resolvedPath, string root) =>
        Refusal(CheckpointCleanupDefaults.Context, isRegularFile, linkCount, resolvedPath, root);

    public static string? Refusal(CheckpointCleanupContext context, bool isRegularFile, ulong linkCount, string resolvedPath, string root)
    {
        if (!isRegularFile) return "selected file is not regular";
        if (linkCount != 1) return "selected file has multiple links";
        if (!context.IsStrictlyInside(root, resolvedPath)) return "opened file is outside root";
        return null;
    }

    public static string Read(string root, string path, int limit, Action? afterVerification = null) =>
        Read(root, path, limit, out _, afterVerification);

    public static string Read(string root, string path, int limit, out int byteCount, Action? afterVerification = null)
    {
        var bytes = ReadBytes(root, path, limit, afterVerification);
        byteCount = bytes.Length;
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    public static byte[] ReadBytes(string root, string path, int limit, Action? afterVerification = null, CancellationToken cancellationToken = default) =>
        ReadBytes(CheckpointCleanupDefaults.Context, root, path, limit, afterVerification, cancellationToken);

    public static byte[] ReadBytes(CheckpointCleanupContext context, string root, string path, int limit,
        Action? afterVerification = null, CancellationToken cancellationToken = default) =>
        ReadBytes(context, root, path, limit, null, afterVerification, cancellationToken);

    internal static byte[] ReadBytes(CheckpointCleanupContext context, string root, string path, int limit,
        FileAttributes? seen, Action? afterVerification, CancellationToken cancellationToken)
    {
        return ReadBudget.Run(context.Time, limit, cancellationToken, budget =>
        {
            using var content = new MemoryStream();
            Consume(context, root, path, limit, afterVerification, cancellationToken, budget, span => content.Write(span), seen: seen);
            return content.ToArray();
        });
    }

    public static (long Length, string Sha256) Digest(CheckpointCleanupContext context, string root, string path,
        long limit, CancellationToken cancellationToken = default) => Digest(context, root, path, limit, null, cancellationToken);

    // seen: the Windows attributes the caller has just read for this path (ReceiptFile), so they are not read twice
    // before the open. The opened handle's own metadata decides as before.
    internal static (long Length, string Sha256) Digest(CheckpointCleanupContext context, string root, string path,
        long limit, FileAttributes? seen, CancellationToken cancellationToken)
    {
        return ReadBudget.Run(context.Time, limit, cancellationToken, budget =>
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;
            Consume(context, root, path, limit, null, cancellationToken, budget, span =>
            {
                hash.AppendData(span);
                total += span.Length;
            }, seen: seen);
            return (total, Convert.ToHexString(hash.GetHashAndReset()));
        });
    }

    // Consume's verification without the read: the same stat, no-follow open, handle metadata (regular, one link, final
    // path strictly inside root) and size bound, then stop. The open asks for no data access (MetadataOnly) where the
    // implementation can; the refusals are Consume's own.
    public static void Verify(CheckpointCleanupContext context, string root, string path, long limit,
        CancellationToken cancellationToken = default) => Verify(context, root, path, limit, null, cancellationToken);

    internal static void Verify(CheckpointCleanupContext context, string root, string path, long limit,
        FileAttributes? seen, CancellationToken cancellationToken)
    {
        ReadBudget.Run<object?>(context.Time, limit, cancellationToken, budget =>
        {
            Consume(context, root, path, limit, null, cancellationToken, budget, _ => { }, metadataOnly: true, seen);
            return null;
        });
    }

    private delegate void ContentSink(ReadOnlySpan<byte> bytes);

    private static void Consume(CheckpointCleanupContext context, string root, string path, long limit,
        Action? afterVerification, CancellationToken cancellationToken, ReadBudget budget, ContentSink sink,
        bool metadataOnly = false, FileAttributes? seen = null)
    {
        budget.Check();
        CheckpointReadOpen request;
        // macOS takes the Linux request: UnixFlags are x64 Linux values, which each platform translates.
        if (context.Io.Platform is CheckpointPlatform.Linux or CheckpointPlatform.MacOS)
        {
            var before = context.Io.Stat(path);
            if (before.Kind == "unknown" || before.Kind == "absent") throw new IOException("opened-handle verification failed");
            if ((before.Mode & 0xF000) != 0x8000) throw new InvalidDataException("selected file is not regular");
            request = new(0x80000 | 0x20000 | 0x800, 0, metadataOnly); // CLOEXEC | NOFOLLOW | NONBLOCK
        }
        else if (context.Io.Platform == CheckpointPlatform.Windows)
        {
            if (((seen ?? context.Io.Attributes(path)) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                throw new InvalidDataException("selected file is not regular");
            // The handle is opened overlapped. WindowsReadStream issues ReadFile with its own
            // OVERLAPPED and must not bind that handle to the thread-pool completion port.
            request = new(0, 0x00200000 | 0x08000000 | 0x40000000, metadataOnly); // OPEN_REPARSE_POINT | SEQUENTIAL_SCAN | OVERLAPPED
        }
        else throw new InvalidDataException("opened-handle verification unsupported on this platform");
        using var handle = context.Io.OpenRead(path, request);
        var metadata = handle.Inspect();
        var refusal = Refusal(context, metadata.Regular, metadata.Links, metadata.Path, root);
        if (refusal is not null) throw new InvalidDataException(refusal);
        if (metadata.Size > (ulong)limit) throw new InvalidDataException("selected file exceeds size limit");
        budget.Inspect(metadata.Size);
        if (metadataOnly) return;
        afterVerification?.Invoke();
        using var stream = handle.OpenStream();
        long total = 0;
        var buffer = new byte[(int)Math.Min((ulong)ReadChunk, metadata.Size + 1)];
        var zeroStallRetried = false;
        budget.BindHolder(() => context.Io is ICheckpointReadHolders holders ? holders.Holder(path) : null);
        budget.BeginRead();
        try
        {
            // One byte past the limit is requested so a file that grows during the read is still refused.
            while (true)
            {
                budget.Check();
                // A cancelled in-flight read stays a stall. Only a completed zero-byte read is retried.
                var count = stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - total + 1)), budget.Token)
                    .AsTask().WaitAsync(budget.Token).GetAwaiter().GetResult();
                // The silence window is the read. Bytes that return after it has elapsed are not progress.
                // Only a zero-byte stall before any byte is retried, once, inside the overall budget.
                try { budget.Check(); }
                catch (Exception ex) when (RetryableStall(ex, budget, cancellationToken) && count == 0 && total == 0 && !zeroStallRetried)
                {
                    zeroStallRetried = true;
                    budget.RearmStall();
                    continue;
                }
                if (count > 0)
                {
                    if (total + count > limit) throw new InvalidDataException("selected file exceeds size limit");
                    sink(buffer.AsSpan(0, count));
                    total += count;
                    budget.Progress(count);
                    // Continue in full chunks if a file grows after inspection. The size and
                    // EOF checks below still decide whether the read can be accepted.
                    if ((ulong)total > metadata.Size && buffer.Length < ReadChunk)
                        buffer = new byte[ReadChunk];
                    continue;
                }
                var observed = handle.Size();
                if (total == (long)metadata.Size && observed == metadata.Size) break;
                throw new InvalidDataException($"read-truncated: {total} of {metadata.Size} bytes; retained size {observed}");
            }
        }
        catch (Exception ex) when (ex is ReadStalledException ||
            (ex is OperationCanceledException && budget.Stalled && !cancellationToken.IsCancellationRequested))
        {
            // A stall at the old EOF is complete only if the retained handle still has the inspected size.
            // A zero-byte stall was already retried once above; an EOF stall is not retried.
            budget.CheckOverall();
            if (total == (long)metadata.Size && handle.Size() == metadata.Size)
            {
                budget.CheckOverall();
                return;
            }
            throw new IOException(budget.StallText());
        }
    }

    private static bool RetryableStall(Exception ex, ReadBudget budget, CancellationToken cancellationToken) =>
        ex is ReadStalledException ||
        (ex is OperationCanceledException && budget.Stalled && !cancellationToken.IsCancellationRequested);
    // One dedicated I/O thread owns the handle, buffers and sink through disposal. The caller
    // waits on a monitor, not a pool timer. If a syscall cannot be cancelled, that thread keeps
    // ownership until it returns; it cannot publish bytes or touch a disposed caller-owned sink.
    private sealed class ReadBudget
    {
        private readonly object _gate = new();
        private readonly TimeProvider _time;
        private readonly CancellationToken _caller;
        private CancellationTokenSource _stop;
        private readonly long _started;
        private long _progress;
        private long _total;
        private ulong _size;
        private TimeSpan _overall;
        private Exception? _refusal;
        private bool _completed;
        private bool _reading;
        private Func<string?>? _holder;
        private bool _holderResolved;
        private string? _holderText;

        private ReadBudget(TimeProvider time, long limit, CancellationToken caller)
        {
            _time = time;
            _caller = caller;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(caller);
            _started = _progress = time.GetTimestamp();
            _overall = OverallDeadline(limit);
        }

        public CancellationToken Token => _stop.Token;
        public bool Stalled { get { lock (_gate) return _refusal is ReadStalledException; } }

        public static T Run<T>(TimeProvider time, long limit, CancellationToken caller, Func<ReadBudget, T> action)
        {
            caller.ThrowIfCancellationRequested();
            var budget = new ReadBudget(time, limit, caller);
            T result = default!;
            Exception? error = null;
            try
            {
                ReadWorkers.Start(() =>
                {
                    try { result = action(budget); }
                    catch (Exception ex) { error = ex; }
                    finally
                    {
                        lock (budget._gate)
                        {
                            budget._stop.Dispose();
                            budget._completed = true;
                            Monitor.PulseAll(budget._gate);
                        }
                    }
                });
            }
            catch { budget._stop.Dispose(); throw; }
            lock (budget._gate)
            {
                while (!budget._completed)
                {
                    var refusal = budget.Refusal();
                    if (refusal is not null)
                    {
                        budget._refusal = refusal;
                        budget._stop.Cancel();
                        // Let a cancellable read unwind and perform the retained-handle EOF check.
                        // This is a bounded cancellation handoff, never a join of a hung syscall.
                        // An overall expiry has no handoff allowance.
                        var handoff = CancelHandoff.Value ?? TimeSpan.FromMilliseconds(100);
                        var left = budget._overall - time.GetElapsedTime(budget._started);
                        if (left < handoff) handoff = left;
                        if (!budget._completed && handoff > TimeSpan.Zero)
                            Monitor.Wait(budget._gate, handoff);
                        if (budget._completed) break;
                        // A delivered chunk, or the one zero-byte retry, cleared this stall during the handoff.
                        if (refusal is ReadStalledException && budget._refusal is null) continue;
                        throw refusal is ReadStalledException ? new IOException(refusal.Message) : refusal;
                    }
                    // Polling also observes manual TimeProviders and caller cancellation without
                    // installing any timer or queueing any thread-pool work.
                    var remaining = budget.Remaining();
                    if (remaining <= TimeSpan.Zero) continue;
                    Monitor.Wait(budget._gate, remaining < TimeSpan.FromMilliseconds(10)
                        ? remaining : TimeSpan.FromMilliseconds(10));
                }
            }
            if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            caller.ThrowIfCancellationRequested();
            return result;
        }

        public void Inspect(ulong size)
        {
            lock (_gate)
            {
                _size = size;
                _overall = OverallDeadline((long)size);
            }
            Check();
        }

        public void BindHolder(Func<string?> holder) => _holder = holder;

        // Opens the silence window once, when the first read is about to be issued. Setup before it
        // is bounded by the overall budget only, so scheduler or JIT delay is not a stall.
        public void BeginRead()
        {
            lock (_gate)
            {
                if (_reading) return;
                _reading = true;
                _progress = _time.GetTimestamp();
                Monitor.PulseAll(_gate);
            }
        }

        public void Progress(int count)
        {
            lock (_gate)
            {
                _total += count;
                _progress = _time.GetTimestamp();
                if (_refusal is ReadStalledException) _refusal = null;
                ReplaceCancelledStop();
                Monitor.PulseAll(_gate);
            }
        }

        // The one zero-byte retry keeps the original overall start and opens a fresh silence window.
        public void RearmStall()
        {
            lock (_gate)
            {
                if (_refusal is ReadStalledException) _refusal = null;
                _progress = _time.GetTimestamp();
                ReplaceCancelledStop();
                Monitor.PulseAll(_gate);
            }
        }

        public string StallText()
        {
            lock (_gate) return FormatStall();
        }

        private void ReplaceCancelledStop()
        {
            if (!_stop.IsCancellationRequested || _caller.IsCancellationRequested) return;
            _stop.Dispose();
            _stop = CancellationTokenSource.CreateLinkedTokenSource(_caller);
        }

        public void Check()
        {
            lock (_gate)
            {
                var refusal = _refusal ?? Refusal();
                if (refusal is null) return;
                _refusal = refusal;
                throw refusal;
            }
        }

        public void CheckOverall()
        {
            _caller.ThrowIfCancellationRequested();
            lock (_gate)
                if (_time.GetElapsedTime(_started) >= _overall)
                    throw OverallRefusal();
        }

        // All state accesses below are under _gate. A short read never extends _started.
        private TimeSpan Remaining()
        {
            var overall = _overall - _time.GetElapsedTime(_started);
            if (!_reading) return overall;
            var stall = StallDeadline - _time.GetElapsedTime(_progress);
            return stall < overall ? stall : overall;
        }

        private Exception? Refusal()
        {
            if (_caller.IsCancellationRequested) return new OperationCanceledException(_caller);
            if (_time.GetElapsedTime(_started) >= _overall) return OverallRefusal();
            if (_reading && _time.GetElapsedTime(_progress) >= StallDeadline)
                return new ReadStalledException(FormatStall());
            return null;
        }

        private string FormatStall()
        {
            var text = $"read-stalled: {_total} of {_size} bytes; no progress within {StallDeadline.TotalSeconds:0}s";
            if (!_holderResolved)
            {
                _holderResolved = true;
                _holderText = SanitizeHolder(_holder?.Invoke());
            }
            return _holderText is null ? text : text + "; holder=" + _holderText;
        }

        private static string? SanitizeHolder(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var chars = new char[Math.Min(value.Length, 80)];
            var count = 0;
            foreach (var ch in value)
            {
                if (count == chars.Length) break;
                if (ch is >= (char)32 and < (char)127 && ch != ';') chars[count++] = ch;
            }
            var text = new string(chars, 0, count).Trim();
            return text.Length == 0 ? null : text;
        }

        private IOException OverallRefusal() => new($"read-deadline-exceeded: {_total} of {_size} bytes; overall limit {_overall.TotalSeconds:0}s");
    }

    private sealed class ReadStalledException(string message) : IOException(message);

    // The dedicated "checkpoint-file-read" threads, reused. Each read still runs alone on one of these
    // threads, never on a pool worker, and that thread owns it until the action returns: a read stuck in
    // a syscall keeps its thread busy and the next read gets another one. A thread that finishes waits
    // briefly for the next read instead of exiting, so a burst of small reads (ledger stamps, receipt
    // reads) does not pay one thread start each. The caller's execution context flows to the action
    // exactly as Thread.Start flows it; a caller with flow suppressed gets the default context, as a
    // thread started under suppression did. Every read runs inside ExecutionContext.Run, which restores
    // the worker's own (default) context afterwards, so no AsyncLocal value outlives its read.
    private static class ReadWorkers
    {
        private static readonly TimeSpan IdleLifetime = TimeSpan.FromSeconds(5);
        private static readonly object Gate = new();
        private static readonly Stack<Worker> Idle = new();

        public static void Start(Action action)
        {
            var work = Bind(action);
            Worker? worker = null;
            lock (Gate)
            {
                if (Idle.Count > 0) worker = Idle.Pop();
            }
            if (worker is not null)
            {
                worker.Assign(work);
                return;
            }
            var created = new Worker(work);
            // UnsafeStart: the worker's own context is the default one, never its creator's; each read
            // brings the context it runs under.
            new Thread(created.Loop) { IsBackground = true, Name = "checkpoint-file-read" }.UnsafeStart();
        }

        private static Work Bind(Action action) => new(action, ExecutionContext.Capture());

        private readonly record struct Work(Action Action, ExecutionContext? Context);

        private sealed class Worker(Work first)
        {
            private readonly object _gate = new();
            private Work? _work = first;

            public void Assign(Work work)
            {
                lock (_gate)
                {
                    _work = work;
                    Monitor.Pulse(_gate);
                }
            }

            public void Loop()
            {
                // Started unsafely, so this is the default context; a suppressed-flow read runs under it.
                var baseline = ExecutionContext.Capture();
                while (true)
                {
                    Work work;
                    lock (_gate)
                    {
                        work = _work!.Value;
                        _work = null;
                    }
                    var context = work.Context ?? baseline;
                    if (context is null) work.Action();
                    else ExecutionContext.Run(context, static state => ((Action)state!)(), work.Action);
                    lock (Gate) Idle.Push(this);
                    lock (_gate)
                    {
                        while (_work is null)
                        {
                            if (Monitor.Wait(_gate, IdleLifetime)) continue;
                            // Idle for the whole lifetime: leave unless a caller has just taken this worker,
                            // in which case its read is about to be assigned.
                            bool retired;
                            lock (Gate) retired = RemoveIdle(this);
                            if (retired) return;
                        }
                    }
                }
            }
        }

        private static bool RemoveIdle(Worker worker)
        {
            if (!Idle.Contains(worker)) return false;
            var kept = Idle.Where(item => !ReferenceEquals(item, worker)).Reverse().ToArray();
            Idle.Clear();
            foreach (var item in kept) Idle.Push(item);
            return true;
        }
    }
}
