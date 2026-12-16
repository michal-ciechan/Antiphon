using System.Diagnostics;
using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.Tests.TestHelpers;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

internal sealed class CheckpointTestScope : IAsyncDisposable
{
    internal const string MarkerName = TestRootGuard.MarkerName;
    private readonly List<string> _roots = [];
    private readonly List<Task> _work = [];
    private readonly List<ProcessIdentity> _children = [];
    private readonly HashSet<ProcessIdentity> _syntheticChildren = [];
    private readonly CheckpointCleanupContext _context;
    private readonly ICheckpointCleanupIo _io;
    private readonly string _temp;
    private readonly ProcessIdentityProbe _probe;
    private readonly Action<string>? _beforeMarker;
    private readonly Action<string, IReadOnlyList<string>>? _beforeReturn;
    private readonly Action<string>? _beforeDelete;
    private readonly TimeProvider _cleanupClock;
    private readonly string _attemptId = Guid.NewGuid().ToString("N");
    private bool _sealed;

    public CheckpointTestScope(ProcessIdentityProbe? probe = null, Action<string>? beforeMarker = null,
        Action<string, IReadOnlyList<string>>? beforeReturn = null, Action<string>? beforeDelete = null,
        TimeProvider? cleanupClock = null)
        : this(CheckpointCleanupDefaults.Context, Path.GetTempPath(), probe, beforeMarker,
            beforeReturn, beforeDelete, cleanupClock) { }

    public CheckpointTestScope(CheckpointCleanupContext context, string temp,
        ProcessIdentityProbe? probe = null, Action<string>? beforeMarker = null,
        Action<string, IReadOnlyList<string>>? beforeReturn = null, Action<string>? beforeDelete = null,
        TimeProvider? cleanupClock = null)
    {
        _context = context;
        _io = context.Io;
        _temp = Path.GetFullPath(temp);
        _probe = probe ?? new ProcessIdentityProbe(context);
        _beforeMarker = beforeMarker;
        _beforeReturn = beforeReturn;
        _beforeDelete = beforeDelete;
        _cleanupClock = cleanupClock ?? context.Time;
    }

    public IReadOnlyList<string> Roots => _roots;

    public string TempDir()
    {
        if (_sealed) throw new InvalidOperationException("checkpoint test scope is sealed");
        var id = Guid.CreateVersion7().ToString("N");
        var path = Path.Combine(_temp, "c723-" + id);
        _io.CreateDirectory(path);
        try
        {
            var owner = _probe.Current();
            var marker = new CheckpointRootMarker
            {
                RootId = id, AttemptId = _attemptId,
                AssemblyInvocationId = $"{owner.Host}:{owner.Boot}:{owner.PidNamespace}:{owner.Pid}:{owner.StartUtcTicks}",
                CreatedAt = _context.Time.GetUtcNow(), RootPath = Path.GetFullPath(path), Owner = owner,
            };
            var markerPath = Path.Combine(path, MarkerName);
            _beforeMarker?.Invoke(path);
            var write = new CheckpointWrite(_context);
            SafeWrite.Require(write.OpenCreate(markerPath, write.Under(path), out var markerFile));
            using (markerFile)
                JsonSerializer.Serialize(markerFile!, marker);
            var coordinator = new CheckpointTempRootSweep(_context, _temp);
            coordinator.Register(path);
            // Registration precedes the caller's first observation of the root.
            _roots.Add(path);
            CheckpointUsageEvent.Write("root-create", path, context: _context);
            _beforeReturn?.Invoke(path, _roots);
            coordinator.SweepOnce(Console.Out);
            return path;
        }
        catch
        {
            var marker = Path.Combine(path, MarkerName);
            if (_io.FileExists(marker)) _io.Unlink(marker);
            if (_io.DirectoryExists(path) && !_io.Enumerate(path).Any()) _io.RemoveDirectory(path, recursive: false);
            throw;
        }
    }

    public void Register(Task task)
    {
        if (_sealed) throw new InvalidOperationException("checkpoint test scope is sealed");
        _work.Add(task);
    }

    public void Register(Process process)
    {
        if (_sealed) throw new InvalidOperationException("checkpoint test scope is sealed");
        try
        {
            _children.Add(_probe.Capture(process.Id));
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException or ArgumentException)
        {
            // The child exited before its start token could be read. Nothing remains to kill.
            // A non-positive token would fail dispose as identity-missing, so the child is not recorded.
        }
    }

    public void Register(ProcessIdentity child)
    {
        if (_sealed) throw new InvalidOperationException("checkpoint test scope is sealed");
        _children.Add(child);
        _syntheticChildren.Add(child);
    }

    public ValueTask DisposeAsync() => DisposeAsync(null);

    public async ValueTask DisposeAsync(Exception? originalFailure)
    {
        _sealed = true;
        var failures = new List<string>();
        if (originalFailure is not null) failures.Add("original test failure: " + originalFailure.Message);
        var unsafeChild = false;
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10), _cleanupClock);
        foreach (var work in _work)
        {
            try { await work.WaitAsync(cleanup.Token); }
            catch (Exception ex) { failures.Add("registered work: " + ex.Message); }
        }
        // A failed join is not permission to remove paths that work can still write.
        var unfinishedWork = _work.Any(work => !work.IsCompleted);
        foreach (var child in _children)
        {
            var observed = _probe.Observe(child);
            if (observed.Verdict == ProcessVerdict.AliveSame)
            {
                if (_syntheticChildren.Contains(child))
                { failures.Add("child " + child.Pid + ": " + observed.Reason); unsafeChild = true; continue; }
                try
                {
                    using var process = Process.GetProcessById(child.Pid);
                    // A Process from GetProcessById holds no handle, so Kill would reopen by pid.
                    // Opening the handle first pins the pid on Windows: the re-check below and the
                    // kill then name one process, never a later occupant of a reused pid.
                    // A child that exits on its own between the observation and the open is gone, not a
                    // teardown failure (SafeHandle throws InvalidOperationException for an exited process).
                    if (OperatingSystem.IsWindows())
                    {
                        try { _ = process.SafeHandle; }
                        catch (InvalidOperationException) { continue; }
                    }
                    if (_probe.Observe(child).Verdict == ProcessVerdict.AliveSame)
                    {
                        process.Kill(entireProcessTree: true);
                        await process.WaitForExitAsync(cleanup.Token);
                    }
                }
                catch (Exception ex) { failures.Add("child " + child.Pid + ": " + ex.Message); unsafeChild = true; }
            }
            else if (observed.Verdict == ProcessVerdict.ReusedPid && !_syntheticChildren.Contains(child))
            {
                // The pid now hosts a process with a different start token. Two live processes never
                // share a pid, so the child this scope captured (at Register, while the caller's
                // undisposed Process kept the pid from being reused) has
                // exited and the OS handed its pid to an unrelated process: Windows recycles pids
                // within seconds under process churn. That is the Dead outcome; the occupant is not
                // ours and is never signalled.
                continue;
            }
            else if (observed.Verdict is ProcessVerdict.Unknown or ProcessVerdict.ReusedPid)
            { failures.Add("child " + child.Pid + ": " + observed.Reason); unsafeChild = true; }
        }
        foreach (var root in _roots)
        {
            try
            {
                if (!_io.DirectoryExists(root)) continue;
                if (unfinishedWork) { failures.Add(root + ": unfinished registered work; root retained"); continue; }
                if (unsafeChild) { failures.Add(root + ": live or uncertain child"); continue; }
                if (!ContainedCleanup.SafeAncestors(root, _context) || !ContainedCleanup.SafeTree(root, 100000, _context))
                    throw new IOException("linked or incomplete root inventory");
                // Native: one listing of the tree (attributes come with each entry) instead of a read per entry here and
                // again in ClearReadOnly; SafeTree has just refused any link in it (group-110 round 27).
                var inventory = _io is CheckpointNativeIo ? NativeInventory(root) : null;
                foreach (var journal in inventory?.Journals ?? Journals(root))
                {
                    var run = Path.GetDirectoryName(journal)!;
                    var record = RunOwnershipStore.Read(run, _context);
                    if (record is null) throw new IOException("invalid nested run custody: " + run);
                    if (record.Phase is "launched" or "launch-attempted")
                    {
                        var status = new ToolCopyCleanup(_probe, context: _context).ObserveExecutor(run);
                        var child = ExecutorOwnershipStore.Read(run, _context)?.Executor ?? record.Launched;
                        var inline = child is not null && child == _probe.Current();
                        if (status.Verdict != ProcessVerdict.Dead && !inline)
                            throw new IOException("nested executor " + status.Reason + ": " + run);
                    }
                }
                // The inventory and custody checks above precede any attribute changes.
                // Git loose objects are read-only on Windows; fixture disposal owns these bytes.
                if (inventory is not null)
                    foreach (var path in inventory.ReadOnly)
                    {
                        // As ReadOnlyDirectory.ClearReadOnly: only the ReadOnly bit, on the attributes read now.
                        var current = File.GetAttributes(path);
                        if ((current & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(path, current & ~FileAttributes.ReadOnly);
                    }
                _beforeDelete?.Invoke(root);
                if (inventory is null)
                    _io.RemoveDirectory(root, recursive: true);
                else
                {
                    // A listing's attributes can lag a change the per-entry read sees; a refused delete then takes
                    // the full read-only pass and deletes again, as before.
                    try { _io.RemoveDirectory(root, recursive: true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        if (!_io.DirectoryExists(root)) throw;
                        ReadOnlyDirectory.ClearReadOnly(root);
                        _io.RemoveDirectory(root, recursive: true);
                    }
                }
                new CheckpointTempRootSweep(_context, _temp).Unregister(root);
                CheckpointUsageEvent.Write("root-delete", root, context: _context);
            }
            catch (Exception ex) { failures.Add(root + ": " + ex.Message); }
        }
        if (failures.Count > 0)
            throw new IOException("checkpoint fixture teardown failed: " + string.Join("; ", failures));
    }

    private sealed record RootInventory(List<string> Journals, List<string> ReadOnly);

    // The run journals Journals finds and the read-only entries ReadOnlyDirectory.ClearReadOnly clears (the root
    // included), from one recursive listing that does not enter a reparse point.
    private RootInventory NativeInventory(string root)
    {
        var inventory = new RootInventory([], []);
        var rootAttributes = File.GetAttributes(root);
        if ((rootAttributes & FileAttributes.ReadOnly) != 0) inventory.ReadOnly.Add(root);
        var entries = new System.IO.Enumeration.FileSystemEnumerable<(string Path, FileAttributes Attributes, bool Directory)>(root,
            (ref System.IO.Enumeration.FileSystemEntry entry) => (entry.ToFullPath(), entry.Attributes, entry.IsDirectory),
            new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false })
        {
            ShouldRecursePredicate = (ref System.IO.Enumeration.FileSystemEntry entry) =>
                (entry.Attributes & FileAttributes.ReparsePoint) == 0,
        };
        foreach (var (path, attributes, directory) in entries)
        {
            if ((attributes & FileAttributes.ReadOnly) != 0) inventory.ReadOnly.Add(path);
            if (!directory && string.Equals(Path.GetFileName(path), RunOwnershipStore.FileName, _context.PathComparison))
                inventory.Journals.Add(path);
        }
        return inventory;
    }

    private IEnumerable<string> Journals(string root)
    {
        foreach (var entry in _io.Enumerate(root))
        {
            if ((_io.Attributes(entry) & FileAttributes.Directory) != 0)
            {
                foreach (var journal in Journals(entry)) yield return journal;
            }
            else if (string.Equals(Path.GetFileName(entry), RunOwnershipStore.FileName, _context.PathComparison))
                yield return entry;
        }
    }
}

public abstract partial class CheckpointTestBase
{
    private CheckpointTestScope? _scope;

    // The lifecycle host links this base without the main assembly's diagnostics.
    partial void CaptureDiagnostics(IReadOnlyList<string> roots);

    [Before(Test)]
    public void OpenCheckpointScope() => _scope = new CheckpointTestScope();

    [After(Test)]
    public async Task CloseCheckpointScopeAsync()
    {
        if (_scope is not null)
        {
            CaptureDiagnostics(_scope.Roots);
            // CARD-1620: the whole base cleanup hook (work joins, child checks, root deletion).
            using var phase = TestTiming.BeginPhase(TestPhaseKind.FixtureTeardown, "checkpoint-scope");
            await _scope.DisposeAsync();
        }
    }

    protected string TempDir() => (_scope ?? throw new InvalidOperationException("checkpoint test has no scope")).TempDir();
    protected string TinyToolDirectory()
    {
        var source = Path.Combine(TempDir(), "tool-source");
        Directory.CreateDirectory(source);
        File.WriteAllBytes(Path.Combine(source, "Antiphon.Checkpoints.dll"), [0x43, 0x38, 0x30, 0x34]);
        File.WriteAllText(Path.Combine(source, "Antiphon.Checkpoints.deps.json"), "{}");
        File.WriteAllText(Path.Combine(source, "sentinel.txt"), "tiny-tool-source");
        return source;
    }
    protected void RegisterCheckpointWork(Task work) => (_scope ?? throw new InvalidOperationException("checkpoint test has no scope")).Register(work);
    protected void RegisterCheckpointChild(Process child) => (_scope ?? throw new InvalidOperationException("checkpoint test has no scope")).Register(child);
}
