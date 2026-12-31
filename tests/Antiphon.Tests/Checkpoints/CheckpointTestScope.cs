using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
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
    private readonly bool _sharedTemp;
    private bool _sealed;
    private static long _nextSharedSweepAsk;

    private static bool SharedSweepMayBeDue()
    {
        var now = Environment.TickCount64;
        var next = Volatile.Read(ref _nextSharedSweepAsk);
        return now >= next && Interlocked.CompareExchange(ref _nextSharedSweepAsk, now + 60_000, next) == next;
    }

    public CheckpointTestScope(ProcessIdentityProbe? probe = null, Action<string>? beforeMarker = null,
        Action<string, IReadOnlyList<string>>? beforeReturn = null, Action<string>? beforeDelete = null,
        TimeProvider? cleanupClock = null)
        : this(CheckpointCleanupDefaults.Context, CheckpointTestTemp.Root, probe, beforeMarker,
            beforeReturn, beforeDelete, cleanupClock) => _sharedTemp = true;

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
            // The shared folder was swept by the assembly hook and is due again only after CheckpointSweepOptions.Interval
            // (minutes): this process asks once a minute, not at every root, each of which read the shared state file.
            if (!_sharedTemp || SharedSweepMayBeDue()) coordinator.SweepOnce(Console.Out);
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
                // The tree check (ContainedCleanup.SafeTree's reads and refusals) also collects the run journals and the
                // read-only entries from the attribute read it makes of every entry, so the tree is read once, not again
                // by a journal search and a read-only listing (group-110 rounds 27 and 29).
                var inventory = ContainedCleanup.SafeAncestors(root, _context) ? SafeTreeInventory(root, 100000) : null;
                if (inventory is null)
                    throw new IOException("linked or incomplete root inventory");
                foreach (var journal in inventory.Journals)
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
                var native = _io is CheckpointNativeIo;
                if (native)
                    foreach (var path in inventory.ReadOnly)
                    {
                        // As ReadOnlyDirectory.ClearReadOnly: only the ReadOnly bit, on the attributes read now.
                        var current = File.GetAttributes(path);
                        if ((current & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(path, current & ~FileAttributes.ReadOnly);
                    }
                void Remove(string path, bool recursive)
                {
                    _beforeDelete?.Invoke(path);
                    _io.RemoveDirectory(path, recursive);
                }
                // The inventory above refuses a tree with a link anywhere, and its writers have been joined.
                if (native) ReadOnlyDirectory.Delete(root, Remove, attributesCleared: true, linksAbsent: true);
                else Remove(root, true);
                new CheckpointTempRootSweep(_context, _temp).Unregister(root);
                CheckpointUsageEvent.Write("root-delete", root, context: _context);
            }
            catch (Exception ex) { failures.Add(root + ": " + ex.Message); }
        }
        if (failures.Count > 0)
            throw new IOException("checkpoint fixture teardown failed: " + string.Join("; ", failures));
    }

    private sealed record RootInventory(List<string> Journals, List<string> ReadOnly);

    // ContainedCleanup.SafeTree's walk, read for read (one Attributes per entry, one Enumerate per directory, the same
    // entry bound, a reparse point anywhere or an IO/access failure refuses: null), keeping from those same attribute
    // reads the run journals Journals used to find and the read-only entries (the root included) ReadOnlyDirectory
    // .ClearReadOnly clears.
    private RootInventory? SafeTreeInventory(string root, int maxEntries)
    {
        if (_io is CheckpointNativeIo && OperatingSystem.IsWindows()) return ListedTreeInventory(root, maxEntries);
        var inventory = new RootInventory([], []);
        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(root));
        var count = 0;
        try
        {
            while (pending.Count > 0)
            {
                var path = pending.Pop();
                if (++count > maxEntries) return null;
                var attributes = _io.Attributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0) return null;
                if ((attributes & FileAttributes.ReadOnly) != 0) inventory.ReadOnly.Add(path);
                if ((attributes & FileAttributes.Directory) == 0)
                {
                    if (string.Equals(Path.GetFileName(path), RunOwnershipStore.FileName, _context.PathComparison))
                        inventory.Journals.Add(path);
                    continue;
                }
                foreach (var child in _io.Enumerate(path)) pending.Push(child);
            }
            return inventory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return null; }
    }

    // Windows, native IO: the same walk, with each child's attributes taken from the directory listing that names it
    // (NtQueryDirectoryFile: for a single-name entry, the dwFileAttributes GetFileAttributesEx returns: reparse point,
    // directory, read-only; a hard-linked file's listed copy may lag a change made through another name)
    // instead of one attribute read per entry, which was about a third of the per-entry teardown cost (group-110 round
    // 34). The root's own attributes are still read directly. Same entry bound, the root counted; the listing skips no
    // attribute and stops on an inaccessible directory, as Enumerate does; a reparse point anywhere, or an IO/access
    // failure, refuses (null).
    private RootInventory? ListedTreeInventory(string root, int maxEntries)
    {
        var inventory = new RootInventory([], []);
        var options = new EnumerationOptions
        {
            AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false, ReturnSpecialDirectories = false,
        };
        var full = Path.GetFullPath(root);
        var count = 0;
        try
        {
            var own = _io.Attributes(full);
            if (!Classify(full, own)) return null;
            var pending = new Stack<string>();
            if ((own & FileAttributes.Directory) != 0) pending.Push(full);
            while (pending.Count > 0)
            {
                var directory = pending.Pop();
                var listing = new System.IO.Enumeration.FileSystemEnumerable<(string Path, FileAttributes Attributes)>(directory,
                    (ref System.IO.Enumeration.FileSystemEntry entry) => (entry.ToFullPath(), entry.Attributes), options);
                foreach (var (path, attributes) in listing)
                {
                    if (!Classify(path, attributes)) return null;
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
                }
            }
            return inventory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return null; }

        bool Classify(string path, FileAttributes attributes)
        {
            if (++count > maxEntries) return false;
            if ((attributes & FileAttributes.ReparsePoint) != 0) return false;
            if ((attributes & FileAttributes.ReadOnly) != 0) inventory.ReadOnly.Add(path);
            if ((attributes & FileAttributes.Directory) == 0
                && string.Equals(Path.GetFileName(path), RunOwnershipStore.FileName, _context.PathComparison))
                inventory.Journals.Add(path);
            return true;
        }
    }
}

/// <summary>
/// Group-110 round 30: where the default <see cref="CheckpointTestScope"/> allocates its <c>c723-</c> roots. Every
/// custody write check walks each ancestor of its path to the drive root (a link read and a <c>.git</c> probe per
/// level), so on Windows the roots live in <c>%SystemDrive%\antiphon-checkpoint-tests</c> (one level below the drive
/// root) instead of the per-user %TEMP% (five levels down). The folder is shared by every checkpoint test host of
/// this user, exactly as %TEMP% is: the same marker, index (<c>.checkpoint-temp-roots</c>) and stale sweep rules apply.
/// <para>
/// Admitted only when all of these hold, otherwise the roots stay in <see cref="Path.GetTempPath"/> as before:
/// Windows; <c>ANTIPHON_CHECKPOINT_TEST_ROOT</c> is not <c>0</c>; the temp root is still the per-user default
/// (a caller that set TEMP to a sandbox keeps it); the folder and its ancestors are plain directories (no link);
/// no <c>.git</c> exists at the folder or any ancestor (a fixture must not discover an outer repository, round 19);
/// the folder is owned by this user (the token user or its default owner); and its ACL is protected and allows nobody
/// but this user, the token's default owner and SYSTEM. A missing folder is created with exactly that ACL in one call.
/// <c>ANTIPHON_CHECKPOINT_TEST_ROOT=&lt;absolute path&gt;</c> names another folder for an A/B, under the same checks.
/// A refusal is written once to stderr. Linux and macOS keep /tmp, which is already shallow.
/// </para>
/// </summary>
internal static class CheckpointTestTemp
{
    internal const string Variable = "ANTIPHON_CHECKPOINT_TEST_ROOT";
    internal const string ShallowName = "antiphon-checkpoint-tests";

    internal sealed record Choice(string? Path, string? Declined);

    private static readonly Lazy<Choice> Chosen = new(() =>
    {
        var choice = Choose(create: true);
        // A planted or damaged folder silently disabling the speed-up is visible once per host; a deliberate opt-out
        // or a sandbox TEMP (whose child stderr a test may read) stays quiet.
        if (choice.Declined is { } reason && reason is not ("platform" or "switch" or "caller-temp"))
            Console.Error.WriteLine("checkpoint test roots stay in %TEMP%: " + reason);
        return choice;
    });

    /// <summary>The parent of this process's default roots: the admitted shallow folder, else the OS temp root.</summary>
    internal static string Root => Chosen.Value.Path ?? Path.GetTempPath();

    /// <summary>Why the shallow folder was not used (null when it is).</summary>
    internal static string? Declined => Chosen.Value.Declined;

    /// <summary>For the assembly sweep: the admitted folder when it already exists. Never creates it.</summary>
    internal static string? ExistingShallowRoot() => Chosen.IsValueCreated ? Chosen.Value.Path : Choose(create: false).Path;

    private static Choice Choose(bool create) => Choose(Environment.GetEnvironmentVariable(Variable), Path.GetTempPath(),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetEnvironmentVariable("SystemDrive"), create);

    internal static Choice Choose(string? setting, string osTemp, string? localAppData, string? systemDrive, bool create)
    {
        if (!OperatingSystem.IsWindows()) return new(null, "platform");
        if (setting == "0") return new(null, "switch");
        try
        {
            string candidate;
            if (!string.IsNullOrEmpty(setting)) candidate = setting;
            else
            {
                if (string.IsNullOrEmpty(localAppData)) return new(null, "no-local-app-data");
                if (!string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(localAppData, "Temp"))),
                        Path.TrimEndingDirectorySeparator(Path.GetFullPath(osTemp)), StringComparison.OrdinalIgnoreCase))
                    return new(null, "caller-temp");
                if (systemDrive is not { Length: 2 } || systemDrive[1] != ':' || !char.IsAsciiLetter(systemDrive[0]))
                    return new(null, "no-system-drive");
                candidate = systemDrive + "\\" + ShallowName;
            }
            var refused = Admit(candidate, create);
            return refused is null ? new(Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate)), null) : new(null, refused);
        }
        catch (Exception ex)
        {
            // Any failure to prove the folder keeps the old location.
            return new(null, "error " + ex.GetType().Name);
        }
    }

    /// <summary>Null when <paramref name="candidate"/> may hold roots; otherwise the refusal.</summary>
    [SupportedOSPlatform("windows")]
    internal static string? Admit(string candidate, bool create)
    {
        if (!Path.IsPathFullyQualified(candidate) || candidate.StartsWith(@"\\", StringComparison.Ordinal)) return "not-local-absolute";
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        var parent = Path.GetDirectoryName(full);
        if (parent is null) return "drive-root";
        for (var at = parent; at is not null; at = Path.GetDirectoryName(at))
        {
            var attributes = File.GetAttributes(at);
            if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                return "linked-ancestor";
        }
        // Before any creation: a folder inside a repository is never made only to be refused.
        for (var at = full; at is not null; at = Path.GetDirectoryName(at))
        {
            var git = Path.Combine(at, ".git");
            if (File.Exists(git) || Directory.Exists(git)) return "inside-repository";
        }
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("no token user");
        var tokenOwner = identity.Owner ?? user;
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        if (!Directory.Exists(full) && !File.Exists(full))
        {
            if (!create) return "absent";
            // Created with its ACL in one call: no window in which another user may add entries, and no inherited
            // grant (C:\ gives Authenticated Users Modify on new subfolders).
            var security = new DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var sid in new[] { user, system })
                security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                    AccessControlType.Allow));
            new DirectoryInfo(full).Create(security);
        }
        var own = File.GetAttributes(full);
        if ((own & FileAttributes.ReparsePoint) != 0) return "linked";
        if ((own & FileAttributes.Directory) == 0) return "not-directory";
        var acl = new DirectoryInfo(full).GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access);
        var owner = acl.GetOwner(typeof(SecurityIdentifier));
        if (owner is null || (!owner.Equals(user) && !owner.Equals(tokenOwner))) return "foreign-owner";
        if (!acl.AreAccessRulesProtected) return "inherited-acl";
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && !rule.IdentityReference.Equals(user)
                && !rule.IdentityReference.Equals(tokenOwner) && !rule.IdentityReference.Equals(system))
                return "shared-acl";
        // A .git created inside between the first check and now.
        var inner = Path.Combine(full, ".git");
        return File.Exists(inner) || Directory.Exists(inner) ? "inside-repository" : null;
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
    protected string TinyToolDirectory() => TinyToolDirectory(TempDir());

    protected static string TinyToolDirectory(string root)
    {
        var source = Path.Combine(root, "tool-source");
        Directory.CreateDirectory(source);
        File.WriteAllBytes(Path.Combine(source, "Antiphon.Checkpoints.dll"), [0x43, 0x38, 0x30, 0x34]);
        File.WriteAllText(Path.Combine(source, "Antiphon.Checkpoints.deps.json"), "{}");
        File.WriteAllText(Path.Combine(source, "sentinel.txt"), "tiny-tool-source");
        return source;
    }
    protected void RegisterCheckpointWork(Task work) => (_scope ?? throw new InvalidOperationException("checkpoint test has no scope")).Register(work);
    protected void RegisterCheckpointChild(Process child) => (_scope ?? throw new InvalidOperationException("checkpoint test has no scope")).Register(child);
}
