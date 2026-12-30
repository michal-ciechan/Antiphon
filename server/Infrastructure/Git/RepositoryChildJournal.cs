using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Build;
using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>Standing admission fence that survives the server's lease handle closing on death.</summary>
internal sealed class RepositoryChildJournal : IDisposable
{
    internal const string IndexPurpose = "land-index-regen";
    // A worker-scoped crash barrier used by repository recovery tests. It observes the fully
    // flushed temporary before the only replacement; normal server processes leave it null.
    internal static Func<string, Task>? BeforeReplaceForTests { get; set; }
    private readonly string _path;
    private readonly Action<string> _deleteRecord;
    private readonly Action<string, string> _replaceRecord;
    private ChildRecord _record;
    private readonly IDisposable _entryLock;

    /// <summary>True once the entry is deleted: the repository is no longer fenced by this child.</summary>
    internal bool Removed { get; private set; }

    private RepositoryChildJournal(string path, ChildRecord record, Action<string> deleteRecord, Action<string, string> replaceRecord)
    {
        _path = path;
        _record = record;
        _deleteRecord = deleteRecord;
        _replaceRecord = replaceRecord;
        _entryLock = RepositoryChildLock.Create(path);
    }

    // Abandoning the operation closes only our copy. SafeFileHandle also closes on finalization.
    public void Dispose() => _entryLock.Dispose();

    public static Task<RepositoryChildJournal> BeginAsync(string repository, CancellationToken ct)
        => BeginAsync(repository, tag: null, ct);

    /// <summary>CARD-1076: <paramref name="tag"/> is stored on the record. A null tag is the untagged journal.</summary>
    internal static Task<RepositoryChildJournal> BeginAsync(string repository, RepositoryChildTag? tag, CancellationToken ct)
        => BeginAsync(repository, tag, File.Delete, ct);

    internal static Task<RepositoryChildJournal> BeginGitAsync(string repository, RepositoryChildTag? tag,
        ProcessStartInfo start, OwnedChildMarker? owned, CancellationToken ct)
    {
        owned?.Apply(start);
        return BeginAsync(repository, tag, ct);
    }

    // Instance-scoped filesystem seam: deletion sharing failures are Windows-only on real handles.
    internal static Task<RepositoryChildJournal> BeginAsync(string repository, RepositoryChildTag? tag,
        Action<string> deleteRecord, CancellationToken ct)
        => BeginAsync(repository, tag, deleteRecord, static (source, destination) => File.Move(source, destination, true), ct);

    // Replacement seam: a reader holding the journal denies the replace on real Windows handles only.
    internal static async Task<RepositoryChildJournal> BeginAsync(string repository, RepositoryChildTag? tag,
        Action<string> deleteRecord, Action<string, string> replaceRecord, CancellationToken ct)
    {
        // git's own answer, reused while the checkout's .git layout is unchanged (GitCommonDirectory).
        var common = await GitCommonDirectory.ResolveAsync(repository,
            () => new LandingGit().CommonDirectoryAsync(repository, ct));
        var directory = Path.Combine(common, "antiphon", "children");
        Directory.CreateDirectory(directory);
        var temp = tag?.Purpose == IndexPurpose ? LeaseTempDirectory.Ambient.Value : null;
        var journal = new RepositoryChildJournal(Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json"),
            new ChildRecord(1, common, null, null, Purpose: tag?.Purpose, TaskId: tag?.TaskId, WindowId: tag?.WindowId,
                TempPath: temp, TempOwner: temp is null ? null : File.ReadAllText(Path.Combine(temp, ".lease"))),
            deleteRecord, replaceRecord);
        try
        {
            await journal.SaveAsync(ct); // Durable before Process.Start.
            return journal;
        }
        catch
        {
            journal.Dispose();
            RepositoryChildLock.Delete(journal._path);
            throw;
        }
    }

    public async Task<long?> StartedAsync(Process child, CancellationToken ct)
    {
        long? startTicks = TryStartTicks(child, out var ticks) ? ticks : null;
        if (OperatingSystem.IsWindows() && _record.Purpose == IndexPurpose && startTicks.HasValue)
        {
            // The gate is still waiting for approval. Give only that process an
            // inheritable copy, never other children launched by this server.
            // The returned handle belongs to the gate and closes at its exit.
            const uint sameAccess = 2;
            using var server = Process.GetCurrentProcess();
            if (!DuplicateHandle(server.SafeHandle, ((FileStream)_entryLock).SafeFileHandle,
                    child.SafeHandle, out _, 0, true, sameAccess))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        await StartedAsync(child.Id, startTicks, ct);
        return startTicks;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(SafeProcessHandle sourceProcess, SafeFileHandle source,
        SafeProcessHandle targetProcess, out nint target, uint access, bool inherit, uint options);

    /// <summary>Records the child, or with no start identity records its already-exited root.</summary>
    internal async Task StartedAsync(int processId, long? startTicks, CancellationToken ct)
    {
        if (startTicks is { } ticks)
        {
            await StartedAsync(processId, ticks, ct);
            return;
        }
        // CARD-0661: a fast child exited (and on Linux was reaped, taking its /proc start
        // identity with it) before we read it. Its own handle has exited, so record it as
        // completed rather than failing the command. The file still fences admission until
        // Exited removes it after the streams drain, exactly as a started record does.
        _record = _record with { ProcessId = processId, StartTicks = null, KernelIdentity = null, Completed = true };
        await SaveAsync(ct);
    }

    /// <summary>The child's start identity, or false when it has already exited and the
    /// platform can no longer report it. A still-running child that cannot be read throws.</summary>
    internal static bool TryStartTicks(Process child, out long startTicks)
    {
        try
        {
            startTicks = child.StartTime.ToUniversalTime().Ticks;
            return true;
        }
        catch (Exception ex) when ((ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                                   && HasExitedAfterIdentityFailure(child))
        {
            startTicks = 0;
            return false;
        }
    }

    /// <summary>macOS cannot read a zombie's start time (proc_pidinfo task info is gone once it
    /// exits) and .NET reaps it on SIGCHLD asynchronously, so HasExited can still be false just
    /// after the read failed. Give that reap a bounded wait there; a running child still throws.</summary>
    private static bool HasExitedAfterIdentityFailure(Process child)
        => child.HasExited
           || (OperatingSystem.IsMacOS() && child.WaitForExit(TimeSpan.FromSeconds(5)));

    public async Task StartedAsync(int processId, long startTicks, CancellationToken ct)
    {
        _record = _record with
        {
            ProcessId = processId, StartTicks = startTicks, Completed = false,
            KernelIdentity = LinuxProcessIdentity.TryRead(processId)?.ToJournalIdentity()
        };
        await SaveAsync(ct);
    }

    public void Exited(Process child)
    {
        if (!child.HasExited) throw new InvalidOperationException("owned_child_still_running");
        Remove(); // Only this operation's journal, after its exact handle exited.
    }

    /// <summary>Removes this journal without a Process handle. The caller has already observed the
    /// root exit and is invoking this only once both redirected streams have closed. A server crash
    /// before that leaves the file for the recover-repository-children command.</summary>
    internal void StreamsClosed() => Remove();

    // Linux, after dropping our copy on handoff. An unreadable process may have
    // closed its streams while retaining an inherited copy of this entry's lock.
    internal void StreamsClosedIfUnlocked()
    {
        if (RepositoryChildLock.Read(_path) == ChildLockState.Free) Remove();
    }

    /// <summary>Process.Start definitely created no child (LandingGit.CreatedNoChild), so none needs fencing.</summary>
    public void NotStarted() => Remove();

    internal bool StartFailed(Exception error)
    {
        var noChild = LandingGit.CreatedNoChild(error);
        if (noChild) NotStarted();
        else Dispose(); // The child may exist. Keep the fence and close only the parent's handle.
        return noChild;
    }

    public async Task ExitedAsync(CancellationToken ct)
    {
        if (await _record.IsAliveAsync(new LandingGit(), ct) != false)
            throw new InvalidOperationException("owned_child_exit_unconfirmed");
        Remove();
    }

    private void Remove()
    {
        try
        {
            DeleteRecord();
            Removed = true;
        }
        finally { Dispose(); }
        RepositoryChildLock.Delete(_path);
    }

    private void DeleteRecord()
    {
        // Cleanup must finish independently of the cancelled command token. Windows scanners
        // and readers can briefly deny deletion even after the exact child and its pipes exit.
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                _deleteRecord(_path);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (elapsed.Elapsed < TimeSpan.FromSeconds(2))
                {
                    Thread.Sleep(50);
                    continue;
                }

                // Leave evidence for the next admission or explicit recovery.
                _record = _record with { CleanupFailure = "delete_failed" };
                Console.Error.WriteLine($"repository_child_journal_cleanup_failed path={_path}; run scripts/antiphon recover-repository-children");
                try { SaveAsync(CancellationToken.None).GetAwaiter().GetResult(); }
                catch (Exception saveError) when (saveError is IOException or UnauthorizedAccessException)
                {
                    // The same Windows handle may also deny replacement. Always emit the
                    // diagnostic even when its durable annotation cannot be written.
                    Console.Error.WriteLine($"repository_child_journal_cleanup_reason_unwritten path={_path}");
                }
                throw new IOException("repository_child_journal_cleanup_failed; run scripts/antiphon recover-repository-children", ex);
            }
        }
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        // A pre-replace crash must not leave an unknown file in children: the process never
        // started on the first save, and an update must retain its prior durable record.
        var staging = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(_path)!)!, "children-staging");
        Directory.CreateDirectory(staging);
        var temporary = Path.Combine(staging, Guid.NewGuid().ToString("N") + ".tmp");
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, _record, cancellationToken: ct);
            stream.Flush(true);
        }
        if (BeforeReplaceForTests is { } beforeReplace) await beforeReplace(temporary);
        // Windows denies replacing a file another handle holds open (a fence reader, the inspector,
        // a scanner), even one that shares Delete. Retry for the cleanup allowance, then fail loudly
        // with the prior record intact; the replace is atomic, so the fence is never lost.
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                _replaceRecord(temporary, _path);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (elapsed.Elapsed < ReplaceRetryAllowance)
                {
                    await Task.Delay(ReplaceRetryInterval, CancellationToken.None);
                    continue;
                }
                try { File.Delete(temporary); }
                catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
                Console.Error.WriteLine($"repository_child_journal_save_failed path={_path}");
                throw new IOException("repository_child_journal_save_failed; the prior record still fences admission", ex);
            }
        }
    }

    private static readonly TimeSpan ReplaceRetryAllowance = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReplaceRetryInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>Reader-side purposes that do not fence while the recorded process is alive.</summary>
    internal static readonly IReadOnlySet<string> LiveNonFencingPurposes = new HashSet<string>(StringComparer.Ordinal)
    {
        "remote-prep-push",
    };

    public static async Task<bool> HasUnfinishedAsync(string common, ILandingGit git, CancellationToken ct)
        => await FirstFencingAsync(common, git, ct) is not null;

    internal static async Task<bool> HasUnjoinedVerificationAsync(string common, Guid windowId, CancellationToken ct)
    {
        var directory = Path.Combine(common, "antiphon", "children");
        try
        {
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.Directory) == 0) return true;
            }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
            foreach (var path in Directory.EnumerateFiles(directory))
            {
                if (!path.EndsWith(".json", StringComparison.Ordinal)) return true;
                try
                {
                    await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    var record = await JsonSerializer.DeserializeAsync<ChildRecord>(stream, cancellationToken: ct);
                    if (record is not { SchemaVersion: 1 } || !LandingGit.PathsEqual(record.CommonDirectory, common)
                        || record.WindowId == windowId || record.Purpose == "land-verifier") return true;
                }
                catch (FileNotFoundException) { } // The concurrent owning preflight joined and removed its journal.
            }
            // A concurrent preflight keeps its own R and child fence. Closing this window
            // must not dispose that lease or turn its live child into permanent marker residue.
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return true; }
    }

    /// <summary>The first record that still fences, or null when every record is a live non-fencing push.</summary>
    internal static async Task<FencingRecord?> FirstFencingAsync(string common, ILandingGit git, CancellationToken ct,
        Guid? windowId = null, Guid? taskId = null, Action<string>? release = null)
    {
        var directory = Path.Combine(common, "antiphon", "children");
        try
        {
            try
            {
                if ((File.GetAttributes(directory) & FileAttributes.Directory) == 0) return FencingRecord.Untagged;
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            FencingRecord? first = null;
            foreach (var path in Directory.EnumerateFiles(directory))
            {
                ct.ThrowIfCancellationRequested();
                ChildRecord? record = null;
                bool? alive = null;
                var lockState = ChildLockState.Unknown;
                ChildRecord? accepted = null;
                try
                {
                    if (path.EndsWith(".json", StringComparison.Ordinal))
                    {
                        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                        record = await JsonSerializer.DeserializeAsync<ChildRecord>(stream, cancellationToken: ct);
                    }
                    if (record is { SchemaVersion: 1, CommonDirectory.Length: > 0 }
                        && LandingGit.PathsEqual(record.CommonDirectory, common))
                    {
                        accepted = record;
                        // Only regeneration always holds landing.lock for the entire child lifetime.
                        // Its next exclusive holder can join an abandoned invocation. Observers,
                        // verification windows and other kinds of child never get this authority.
                        if (release is not null && record is { Purpose: IndexPurpose, TaskId: not null, WindowId: null })
                        {
                            LandArtifactPaths.RequireNoLinks(path);
                            if (record.JoinIndexChild(path))
                            {
                                release(path);
                                continue;
                            }
                            first ??= new FencingRecord(record.Purpose, record.TaskId);
                            continue;
                        }
                        alive = await record.ObserveAsync(path, git, ct);
                        // The lock survives root exit until both streams drain. Only a live root
                        // permits either admission exception. Recovery below still uses the lock.
                        var matchingVerifier = windowId is not null && record.WindowId == windowId
                            && record.TaskId == taskId && record.Purpose == "land-verifier";
                        if (alive == true && !record.Completed
                            && (matchingVerifier || record.Purpose is string purpose && LiveNonFencingPurposes.Contains(purpose))
                            && await record.IsAliveAsync(git, ct) == true)
                            continue;
                        // Only lease admission (including startup) supplies this capability while
                        // holding landing.lock. Descriptions and other readers remain read-only.
                        if (alive == false && OperatingSystem.IsLinux() && release is not null)
                        {
                            release(path);
                            continue;
                        }
                    }
                    lockState = RepositoryChildLock.Read(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or System.Security.SecurityException)
                {
                    // Unreadable, malformed and undeletable entries remain fences.
                }
                first ??= new FencingRecord(record?.Purpose, record?.TaskId, alive == true,
                    RecoveryCanRemove(accepted, lockState, alive), lockState == ChildLockState.Missing);
                if (release is null) break;
            }
            return first;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return FencingRecord.Untagged; }
    }

    internal const string MissingLockReason =
        "no lock file, written by an older server: inspect and delete by hand";

    internal sealed record FencingRecord(string? Purpose, Guid? TaskId, bool Alive = false,
        bool Recoverable = false, bool MissingLock = false)
    {
        public static readonly FencingRecord Untagged = new(null, null);
    }

    // Same removal decision as RepositoryChildRecovery.State. alive is the Windows process answer.
    private static bool RecoveryCanRemove(ChildRecord? record, ChildLockState state, bool? alive)
    {
        if (record is not { SchemaVersion: 1 }) return false;
        if (state == ChildLockState.Held || state == ChildLockState.Unknown
            || state == ChildLockState.Missing && OperatingSystem.IsLinux())
            return false;
        if (record.ProcessId is null)
            return state == ChildLockState.Free && !record.Completed && record.KernelIdentity is null && record.StartTicks is null;
        if (record.ProcessId <= 0) return false;
        if (record.StartTicks is null)
            return record.Completed && record.KernelIdentity is null;
        if (record.Completed || record.StartTicks <= 0) return false;
        return OperatingSystem.IsLinux() || alive == false;
    }

    internal sealed record ChildRecord(int SchemaVersion, string CommonDirectory, [property: JsonRequired] int? ProcessId, [property: JsonRequired] long? StartTicks,
        bool Completed = false, string? Purpose = null, Guid? TaskId = null, Guid? WindowId = null,
        string? CleanupFailure = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? KernelIdentity = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TempPath = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TempOwner = null)
    {
        internal bool JoinIndexChild(string path)
        {
            if (Completed || ProcessId.HasValue != StartTicks.HasValue ||
                ProcessId is <= 1 || ProcessId == Environment.ProcessId || StartTicks is <= 0) return false;
            try
            {
                if (ProcessId is int pid && StartTicks is long ticks && !StopRecordedTree(pid, ticks)) return false;
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                return false;
            }
            // Windows can signal the gate before its kill-on-close job finishes.
            // The SDK tree inherits the lock. Any survivor or unknown keeps the fence.
            var state = RepositoryChildLock.Read(path);
            if (OperatingSystem.IsWindows() && state == ChildLockState.Held)
                SpinWait.SpinUntil(() => (state = RepositoryChildLock.Read(path)) != ChildLockState.Held,
                    OwnedProcessTree.ReapBoundMilliseconds);
            if (state != ChildLockState.Free) return false;
            if (TempPath is not null && TempOwner is not null && LeaseTempDirectory.TryStat(TempPath, out var id))
                LeaseTempDirectory.BestEffortRemove(TempPath, TempOwner, id);
            return true;
        }

        private bool StopRecordedTree(int pid, long ticks)
        {
            Process root;
            try { root = Process.GetProcessById(pid); }
            catch (ArgumentException) { return true; }
            using (root)
            {
                // UTC start ticks drift across Linux observers. The journal also carries the
                // kernel start token and boot id. On Windows pin the handle before reading it.
                if (OperatingSystem.IsLinux())
                {
                    var state = LinuxProcessIdentity.ObserveJournal(pid, KernelIdentity);
                    if (state != LinuxChildState.Alive) return state is LinuxChildState.Dead or LinuxChildState.Reused;
                }
                else
                {
                    _ = root.SafeHandle;
                    if (!TryStartTicks(root, out var actual) || actual != ticks) return true;
                }
                var report = OwnedProcessTree.Kill(root);
                return report is { StillAlive: 0, FollowStillAlive: 0 } && root.HasExited;
            }
        }

        internal Task<bool?> ObserveAsync(string path, ILandingGit git, CancellationToken ct, bool inspect = false)
        {
            var state = RepositoryChildLock.Read(path);
            if (state == ChildLockState.Held) return Task.FromResult<bool?>(true);
            if (state == ChildLockState.Unknown) return Task.FromResult<bool?>(null);
            if (OperatingSystem.IsLinux() && !(inspect && state == ChildLockState.Missing))
            {
                var valid = this is { ProcessId: null, StartTicks: null, Completed: false, KernelIdentity: null }
                    or { ProcessId: > 0, StartTicks: null, Completed: true, KernelIdentity: null }
                    or { ProcessId: > 0, StartTicks: > 0, Completed: false };
                return Task.FromResult<bool?>(valid && state == ChildLockState.Free ? false : null);
            }
            // The inspector preserves PID diagnostics for legacy entries. They grant no release.
            return IsAliveAsync(git, ct);
        }

        internal Task<bool?> IsAliveAsync(ILandingGit git, CancellationToken ct) =>
            ProcessId is int pid && StartTicks is long ticks
                ? git.IsJournalChildAliveAsync(pid, ticks, KernelIdentity, ct)
                : Task.FromResult<bool?>(null);
    }
}
