using System.ComponentModel;
using System.IO.Pipes;
using System.Text;

namespace Antiphon.Checkpoints;

/// <summary>A handle that can tell who kept its child's output open after the child's end (CARD-0774).</summary>
internal interface IHeldPipeReport
{
    string? HeldPipe { get; }
}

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
internal sealed class UnixRowProcessHandle : IProcessHandle, IHeldPipeReport
{
    // Output that is still in the pipe when the child ends is read within this time.
    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(2);
    // No holder is visible (another user's process, or this host is too busy to read): wait a little longer.
    private static readonly TimeSpan UnseenGrace = TimeSpan.FromSeconds(5);
    private const int MaxNamed = 8;

    private readonly Process _process;
    private readonly UnixRowProcessTable _table;
    private readonly string _marker = Guid.NewGuid().ToString("N");
    private readonly object _gate = new();
    private readonly SortedDictionary<int, (UnixRowProcess? Process, bool Owned)> _held = [];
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
            if (reader.BaseStream is PipeStream pipe && _table.PipeRead((int)pipe.SafePipeHandle.DangerousGetHandle()) is { } identity)
                _pipes.Add(identity);
            _pumps.Add(new Pump(reader, line));
        }
        _closed = Task.WhenAll(_pumps.Select(pump => pump.Done));
    }

    public async Task WaitForExitAsync(CancellationToken cancellationToken)
    {
        await _process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        if (await ClosedWithinAsync(Grace, cancellationToken).ConfigureAwait(false)) return;
        var seen = EndRow(detachedOnly: false);
        if (await ClosedWithinAsync(seen ? Grace : UnseenGrace, cancellationToken).ConfigureAwait(false)) return;
        if (HeldPipe is null)
            lock (_gate) _held[0] = default;
        foreach (var pump in _pumps) pump.Abandon();
    }

    private async Task<bool> ClosedWithinAsync(TimeSpan bound, CancellationToken cancellationToken)
    {
        try
        {
            await _closed.WaitAsync(bound, cancellationToken).ConfigureAwait(false);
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
    /// ordinary descendants hold the pipe as they should: only the detached ones are news. True when a holder was seen.</summary>
    private bool EndRow(bool detachedOnly)
    {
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
            foreach (var process in ending) _table.Kill(process);
            if (ending.Count == 0) break;
            Thread.Sleep(25);
        }
        return seen;
    }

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
        private readonly Action<string?> _line;
        private readonly StringBuilder _rest = new();
        private bool _afterReturn, _ended;

        public Pump(StreamReader reader, Action<string?> line)
        {
            _reader = reader;
            _line = line;
            Done = Task.Run(ReadAsync);
        }

        public Task Done { get; }

        private async Task ReadAsync()
        {
            var buffer = new char[4096];
            while (true)
            {
                int count;
                // As in the runtime's own reader, a canceled read and a broken pipe are the end of the output.
                try { count = await _reader.ReadAsync(buffer, _stop.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) { count = 0; }
                lock (_gate)
                {
                    if (_ended) return;
                    if (count == 0) { End(); return; }
                    foreach (var c in buffer.AsSpan(0, count)) Take(c);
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
            _line(line);
        }

        private void End()
        {
            _ended = true;
            if (_rest.Length > 0) _line(_rest.ToString());
            _line(null);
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
