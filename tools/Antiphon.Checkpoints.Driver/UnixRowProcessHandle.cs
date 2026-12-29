using System.ComponentModel;
using System.IO.Pipes;
using System.Text;

namespace Antiphon.Checkpoints;

/// <summary>What a handle did at its child's end, by pid and name (CARD-0774).</summary>
internal interface IRowEndReport
{
    /// <summary>Who kept the child's output open after its end.</summary>
    string? HeldPipe { get; }
    /// <summary>Every process that was ended with the row.</summary>
    string? Ended { get; }
    /// <summary>Records a holder if the post-kill drain expires before handover can report it.</summary>
    void NoteDrainTimeout();
}

/// <summary>A line of the child's output could not be handed over (a full disk). The child has been ended.</summary>
internal sealed class RowOutputException(Exception cause)
    : Exception($"output could not be written: {cause.GetType().Name}: {cause.Message}", cause);

/// <summary>
/// One child on Linux and macOS, where no job object holds a row together. A grandchild that was reparented (setsid,
/// <c>nohup &amp;</c>) is outside the tree a kill walks, and it keeps the inherited output pipe open, so the row would
/// wait for it. This handle reads the pipes itself: the child's exit and the end of its output are two events. When
/// the output stays open after the exit, or the row is killed, it ends the processes that are proven to be the row's:
/// <list type="bullet">
/// <item>the live child's descendants, by parent pid;</item>
/// <item>a process whose environment carries this child's marker, which every descendant inherits;</item>
/// <item>where there is no environment to read (the kernel hides that of Apple's own programs), a process that writes to
/// this child's pipe as its stdout or stderr. Only the child was given the pipe there.</item>
/// </list>
/// Any other holder is named and left running, and so is a compiler or build server with all it runs: other rows may be
/// using it, and its children inherit the marker of whichever row started it.
/// </summary>
internal sealed class UnixRowProcessHandle : IProcessHandle, IRowEndReport
{
    // Output that is still in the pipe when the child ends is read within this time.
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(2);
    // No writer is visible (another user's process, or this host is too busy to read) and nothing arrives.
    private static readonly TimeSpan IdleGrace = TimeSpan.FromSeconds(5);
    // A writer that is not this row's to end, or that nobody can see, keeps writing.
    private static readonly TimeSpan WriterBound = TimeSpan.FromSeconds(10);
    private const int MaxNamed = 8;

    private readonly Process _process;
    private Stopwatch? _sinceEnd;
    private readonly UnixRowProcessTable _table;
    private readonly string _marker = Guid.NewGuid().ToString("N");
    private readonly object _gate = new();
    private readonly SortedDictionary<int, (UnixRowProcess? Process, bool Owned)> _held = [];
    private readonly SortedDictionary<int, UnixRowProcess> _ended = [];
    private readonly TaskCompletionSource<Exception> _failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<string> _pipes = [];
    private readonly List<Pump> _pumps = [];
    private Task _closed = Task.CompletedTask;

    public UnixRowProcessHandle(ProcessStartInfo start, UnixRowProcessTable? table = null)
    {
        _table = table ?? UnixRowProcessTable.Current;
        var outer = start.Environment.TryGetValue(UnixRowProcessTable.Variable, out var value) ? value : null;
        start.Environment[UnixRowProcessTable.Variable] = string.IsNullOrEmpty(outer) ? _marker : outer + "," + _marker;
        _process = new Process { StartInfo = start, EnableRaisingEvents = true };
    }

    public bool HasExited => _process.HasExited;
    public int ExitCode => _process.ExitCode;

    public string? HeldPipe
    {
        get
        {
            lock (_gate)
            {
                if (_held.Count == 0) return null;
                var more = _held.Count > MaxNamed ? $"; and {_held.Count - MaxNamed} more" : "";
                return "output pipe held by " + string.Join("; ", _held.Values.Take(MaxNamed).Select(Describe)) + more;
            }
        }
    }

    public string? Ended
    {
        get
        {
            lock (_gate)
                return _ended.Count == 0 ? null
                    : "processes ended with the row: " + string.Join("; ", _ended.Values.Select(process => Describe((process, true))));
        }
    }

    private string Describe((UnixRowProcess? Process, bool Owned) holder) => holder.Process is not { } process
        ? "a process this user cannot see"
        : $"pid={process.Pid} name={process.Name} " + (!_table.Lives(process) ? "ended"
            : process.SharedServer ? "left running (shared build server)"
            : holder.Owned ? "still running after the kill" : "left running (not proven to be this row's)");

    public bool Start() => _process.Start();

    public void BeginRead(Action<string?> stdout, Action<string?> stderr)
    {
        foreach (var (reader, line) in new[] { (_process.StandardOutput, stdout), (_process.StandardError, stderr) })
        {
            var descriptor = reader.BaseStream is PipeStream pipe ? (int)pipe.SafePipeHandle.DangerousGetHandle() : -1;
            if (_table.PipeRead(descriptor) is { } identity) _pipes.Add(identity);
            _pumps.Add(new Pump(reader, descriptor, line, cause => _failed.TrySetResult(cause)));
        }
        _closed = Task.WhenAll(_pumps.Select(pump => pump.Done));
    }

    public async Task WaitForExitAsync(CancellationToken cancellationToken)
    {
        var exit = _process.WaitForExitAsync(cancellationToken);
        await Task.WhenAny(exit, _failed.Task).ConfigureAwait(false);
        ThrowIfOutputFailed();
        await exit.ConfigureAwait(false);
        await HandOverAsync(cancellationToken).ConfigureAwait(false);
        ThrowIfOutputFailed();
    }

    // The child has ended. What it wrote is still handed over, however slowly the reader takes it.
    private async Task HandOverAsync(CancellationToken cancellationToken)
    {
        if (_sinceEnd is null)
        {
            _sinceEnd = Stopwatch.StartNew();
            foreach (var pump in _pumps) pump.ChildEnded();
        }
        if (await ClosedWithinAsync(Grace, cancellationToken).ConfigureAwait(false)) return;
        for (var before = _pumps.Sum(pump => pump.Read); ;)
        {
            var writers = EndRow(detachedOnly: false);
            if (await ClosedWithinAsync(writers == Writers.Left ? Grace : IdleGrace, cancellationToken).ConfigureAwait(false)) return;
            var now = _pumps.Sum(pump => pump.Read);
            var moving = now != before || _pumps.Any(pump => pump.Busy);
            if (!moving) break;
            // Output without a writer ends by itself. What comes after the child's own is a writer's, who may write for ever.
            if (_sinceEnd.Elapsed > WriterBound && await OnlyLaterOutputAsync(cancellationToken).ConfigureAwait(false)) break;
            before = now;
        }
        NoteUnknownHolder();
        foreach (var pump in _pumps) pump.Abandon();
    }

    public void NoteDrainTimeout()
    {
        if (HasExited && _pumps.Any(pump => pump.HasWriter))
            NoteUnknownHolder();
    }

    private void NoteUnknownHolder()
    {
        lock (_gate)
            if (_held.Count == 0)
                _held[0] = default;
    }

    // Two looks: a block that was just read is in neither the pipe nor the reader's hands.
    private async Task<bool> OnlyLaterOutputAsync(CancellationToken cancellationToken)
    {
        var first = _pumps.ConvertAll(pump => pump.IsIdle);
        await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        return _pumps.Select((pump, index) => pump.PastChild || first[index] && pump.IsIdle).All(past => past);
    }

    // Nobody reads the pipe any more, so the child would block in its next write until the row's limit.
    private void ThrowIfOutputFailed()
    {
        if (!_failed.Task.IsCompleted) return;
        Kill(entireProcessTree: true);
        foreach (var pump in _pumps) pump.Abandon(handOver: false);
        throw new RowOutputException(_failed.Task.Result);
    }

    private async Task<bool> ClosedWithinAsync(TimeSpan bound, CancellationToken cancellationToken)
    {
        try
        {
            await Task.WhenAny(_closed, _failed.Task).WaitAsync(bound, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) { return false; }
    }

    public void Kill(bool entireProcessTree)
    {
        if (entireProcessTree) EndRow(detachedOnly: true);
        try { if (!_process.HasExited) _process.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
    }

    /// <summary>Ends what belongs to this row and notes who held the pipe. While the child itself still runs, its
    /// ordinary descendants hold the pipe as they should: only the detached ones are news. After its end nothing is ended
    /// unless somebody still writes to the pipe.</summary>
    private Writers EndRow(bool detachedOnly)
    {
        var left = false;
        var seen = false;
        var ordinary = new HashSet<int>();
        // A process can start another one between the look and the kill, so look again until nothing is left.
        for (var round = 0; round < 20; round++)
        {
            var root = 0;
            try { if (!_process.HasExited) root = _process.Id; }
            catch (InvalidOperationException) { }
            var all = _table.List(_marker);
            var tree = Descendants(all, [root]);
            if (detachedOnly) ordinary.UnionWith(tree);
            var writes = _pipes.Count == 0 ? [] : all.Select(process => (process, on: _table.Writes(process.Pid, _pipes)))
                .Where(item => item.on.Count > 0).ToDictionary(item => item.process.Pid, item => item.on);
            if (!detachedOnly && round == 0 && writes.Count == 0) return Writers.None;
            left = writes.Count > 0;
            var shared = Below(all, all.Where(process => process.SharedServer).Select(process => process.Pid));
            var owned = Descendants(all, all.Where(process => !shared.Contains(process.Pid) && (process.Marked || tree.Contains(process.Pid)
                || process.EnvironmentHidden && writes.TryGetValue(process.Pid, out var on) && on.Any(descriptor => descriptor is 1 or 2)))
                .Select(process => process.Pid));
            foreach (var process in all)
            {
                if (!writes.ContainsKey(process.Pid) || ordinary.Contains(process.Pid)) continue;
                seen = true;
                lock (_gate) _held.TryAdd(process.Pid, (process, owned.Contains(process.Pid)));
            }
            // The child first: it can start no more.
            var ending = all.Where(process => owned.Contains(process.Pid)).OrderBy(process => process.Pid == root ? 0 : 1).ToList();
            foreach (var process in ending)
            {
                lock (_gate) _ended.TryAdd(process.Pid, process);
                _table.Kill(process);
            }
            if (ending.Count == 0) break;
            Thread.Sleep(25);
        }
        return left ? Writers.Left : seen ? Writers.Ended : Writers.None;
    }

    private enum Writers { None, Ended, Left }

    private static HashSet<int> Descendants(IReadOnlyList<UnixRowProcess> all, IEnumerable<int> from) =>
        Below(all.Where(process => !process.SharedServer).ToList(), from);

    // The given processes and everything below them. A child starts after its parent, so a later process that took over
    // a dead parent's pid gains no children.
    private static HashSet<int> Below(IReadOnlyList<UnixRowProcess> all, IEnumerable<int> from)
    {
        var known = from.Where(pid => pid > 1).ToHashSet();
        var byPid = all.ToDictionary(process => process.Pid);
        for (var grown = true; grown;)
        {
            grown = false;
            foreach (var process in all)
                if (known.Contains(process.Parent) && byPid.TryGetValue(process.Parent, out var parent)
                    && parent.Token <= process.Token)
                    grown |= known.Add(process.Pid);
        }
        return known;
    }

    public void Dispose()
    {
        foreach (var pump in _pumps) pump.Abandon(handOver: false);
        _process.Dispose();
    }

    /// <summary>Reads one pipe into lines. Abandoning it hands over the unfinished last line and nothing after it.</summary>
    private sealed class Pump
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly StreamReader _reader;
        private readonly int _descriptor;
        private readonly Action<string?> _line;
        private readonly Action<Exception> _fail;
        private readonly byte[] _bytes = new byte[4096];
        private readonly StringBuilder _rest = new();
        private bool _afterReturn, _ended;
        private long _read, _childsLast = long.MaxValue;
        private volatile bool _busy;

        public Pump(StreamReader reader, int descriptor, Action<string?> line, Action<Exception> fail)
        {
            _descriptor = descriptor;
            _fail = fail;
            _reader = reader;
            _line = line;
            Done = Task.Run(ReadAsync);
        }

        public Task Done { get; }
        public long Read => Interlocked.Read(ref _read);
        public bool Busy => _busy;
        /// <summary>Everything written so far has been handed over.</summary>
        public bool IsIdle => Done.IsCompleted || !_busy && UnixRowProcessTable.Look(_descriptor).Empty;
        public bool HasWriter => _descriptor >= 0 && UnixRowProcessTable.Look(_descriptor).HasWriter;
        /// <summary>More was handed over than the pipe can have held when the child ended, and somebody can still write.</summary>
        public bool PastChild => Read > _childsLast && HasWriter;
        public void ChildEnded() => _childsLast = Read + _bytes.Length + UnixRowProcessTable.Capacity(_descriptor);

        private async Task ReadAsync()
        {
            // Bytes, not text: a text reader asks for more when a full block ends inside a character, and the lines wait.
            var bytes = _bytes;
            var decoder = _reader.CurrentEncoding.GetDecoder();
            var buffer = new char[_reader.CurrentEncoding.GetMaxCharCount(bytes.Length)];
            while (true)
            {
                int count;
                // As in the runtime's own reader, a canceled read and a broken pipe are the end of the output.
                try { count = await _reader.BaseStream.ReadAsync(bytes, _stop.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { count = 0; }
                lock (_gate)
                {
                    if (_ended) return;
                    if (count == 0) { End(); return; }
                    _busy = true;
                    Interlocked.Add(ref _read, count);
                    foreach (var c in buffer.AsSpan(0, decoder.GetChars(bytes, 0, count, buffer, 0)))
                        if (!_ended) Take(c);
                    _busy = false;
                }
            }
        }

        // \n, \r and \r\n each end one line.
        private void Take(char c)
        {
            if (c == '\n' && _afterReturn) { _afterReturn = false; return; }
            _afterReturn = c == '\r';
            if (c is not ('\r' or '\n')) { _rest.Append(c); return; }
            var line = _rest.ToString();
            _rest.Clear();
            HandOver(line);
        }

        private void HandOver(string? line)
        {
            try { _line(line); }
            catch (Exception ex)
            {
                _ended = true;
                _fail(ex);
            }
        }

        private void End()
        {
            _ended = true;
            if (_rest.Length > 0) HandOver(_rest.ToString());
            HandOver(null);
        }

        public void Abandon(bool handOver = true)
        {
            lock (_gate)
            {
                if (!_ended && handOver) End();
                _ended = true;
            }
            _stop.Cancel();
            _reader.Dispose();
        }
    }
}
