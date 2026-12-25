using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Antiphon.SessionRunner;

/// <summary>CARD-0824 S1. Non-git filesystem work of the slot pool, so a test can inject a failure.</summary>
public interface IWorkspaceSlotFileSystem
{
    void CreateDirectory(string path);

    /// <summary>Copies a file and verifies the destination bytes equal the source.</summary>
    void CopyVerified(string source, string destination);
}

/// <summary>One process holding a slot: its cwd or an open descriptor is under the slot.</summary>
public sealed record WorkspaceSlotHolder(int Pid, string Argv0, string Kind);

/// <summary>CARD-0824 S1 §3.4. Processes whose cwd or open handle lies under a path.</summary>
public interface IWorkspaceSlotProcessProbe
{
    IReadOnlyList<WorkspaceSlotHolder> Holders(string path);
}

/// <summary>CARD-2403. Budget, exit, timeout and bounded stderr from one holder-probe invocation.</summary>
public sealed record HolderScanObservation(int BudgetMilliseconds, int? ExitCode, bool TimedOut, string Stderr);

/// <summary>
/// Complete means every visible process was observed or proven unable to hold the path.
/// </summary>
public sealed record HolderScan(bool Complete, IReadOnlyList<WorkspaceSlotHolder> Holders, HolderScanObservation? Observation = null);

/// <summary>
/// CARD-1677 S1. The fail-closed holder scan. Retention uses it, and the slot pool uses it when the
/// probe implements it (CARD-0824 S3): an incomplete scan is lingering. A probe that only implements
/// <see cref="IWorkspaceSlotProcessProbe"/> stays holders-only.
/// </summary>
public interface IWorkspaceHolderScan
{
    HolderScan Scan(string path);

    HolderScan Scan(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Scan(path);
    }

    Func<string, HolderScan> Capture(CancellationToken ct) => path => Scan(path, ct);

    // The Linux delete has already pinned this entry in the observing process.
    HolderScan ScanForUnlink(string path, CancellationToken ct) => Scan(path, ct);
}

/// <summary>CARD-0824 S1 §3.2a. Volume free space and bounded pool measurement.</summary>
public interface IWorkspaceSlotDiskProbe
{
    (long FreeBytes, long TotalBytes) Volume(string path);

    WorkspaceSlotMeasurement Measure(string path, WorkspaceSlotWalk budget, bool collectOutput = false);
}

public sealed record WorkspaceSlotMeasurement(long? Bytes, IReadOnlySet<string>? Output = null, string? Unknown = null);

/// <summary>One monotonic deadline for the entire decision, including all roots.</summary>
public sealed class WorkspaceSlotWalk(TimeProvider clock, TimeSpan limit, CancellationToken cancellation)
{
    private readonly long _start = clock.GetTimestamp();

    public bool Expired
    {
        get
        {
            cancellation.ThrowIfCancellationRequested();
            return clock.GetElapsedTime(_start) >= limit;
        }
    }
}

public sealed class PhysicalWorkspaceSlotFileSystem : IWorkspaceSlotFileSystem
{
    public void CreateDirectory(string path) => Directory.CreateDirectory(path);

    public void CopyVerified(string source, string destination)
    {
        var directory = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        File.Copy(source, destination, overwrite: true);
        if (!File.ReadAllBytes(source).AsSpan().SequenceEqual(File.ReadAllBytes(destination)))
            throw new IOException("Retained evidence " + destination + " does not match its source.");
    }
}

/// <summary>
/// Linux process custody scan. The mixed-UID runner image supplies a read-only proc observer.
/// Without it, an unreadable live process keeps the scan incomplete.
/// </summary>
public sealed class ProcWorkspaceSlotProcessProbe : IWorkspaceSlotProcessProbe, IWorkspaceHolderScan
{
    private const string Observer = "/usr/local/lib/antiphon-workspace-holder-probe";
    private readonly string _procRoot;
    private readonly string _observer;
    private readonly bool _isLinux;
    private readonly TimeProvider _time;
    private readonly TimeSpan _budget;

    public ProcWorkspaceSlotProcessProbe() : this("/proc")
    {
    }

    /// <summary>CARD-1677 S-3 test seam: an unreadable proc root makes <see cref="Scan"/> incomplete.</summary>
    /// <remarks>CARD-2403: <paramref name="observer"/> replaces the production probe path. The default stays <c>/usr/local/lib/antiphon-workspace-holder-probe</c>.</remarks>
    internal ProcWorkspaceSlotProcessProbe(string procRoot = "/proc", bool? isLinux = null,
        TimeProvider? time = null, TimeSpan? budget = null, string? observer = null)
    {
        _procRoot = procRoot;
        _isLinux = isLinux ?? OperatingSystem.IsLinux();
        _time = time ?? TimeProvider.System;
        _budget = budget ?? TimeSpan.FromSeconds(5);
        _observer = string.IsNullOrEmpty(observer) ? Observer : observer;
    }

    /// <summary>The child from the latest capability observe. Production disposes the previous child on the next scan.</summary>
    internal Process? LastChild { get; private set; }

    /// <summary>CARD-0824 S1 slot path: unchanged fail-open result (an unreadable table reports no holders).</summary>
    public IReadOnlyList<WorkspaceSlotHolder> Holders(string path) => Scan(path).Holders;

    /// <summary>CARD-1677 D-7: the same scan, but an unreadable table or a non-Linux host is incomplete.</summary>
    public HolderScan Scan(string path) => Scan(path, CancellationToken.None);

    public HolderScan Scan(string path, CancellationToken ct) => Scan(path, ct, excludeOwnDescriptors: false);

    public HolderScan ScanForUnlink(string path, CancellationToken ct) => Scan(path, ct, excludeOwnDescriptors: true);

    private HolderScan Scan(string path, CancellationToken ct, bool excludeOwnDescriptors)
    {
        var root = Normalize(path);
        return HasObserver
            ? ObserveWithCapabilities(root, ct, excludeOwnDescriptors)
            : ReadTable(root, ct, excludeOwnDescriptors).For(root);
    }

    public Func<string, HolderScan> Capture(CancellationToken ct)
    {
        if (HasObserver)
            return path => Scan(path, ct);
        var snapshot = ReadTable(null, ct);
        return path => snapshot.For(Normalize(path));
    }

    private bool HasObserver => _isLinux && File.Exists(_observer)
        && (_observer != Observer || _procRoot == "/proc");

    private HolderScan ObserveWithCapabilities(string path, CancellationToken ct, bool excludeOwnDescriptors)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(_observer)
        {
            WorkingDirectory = "/",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.Environment.Clear();
        start.ArgumentList.Add(path);
        start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(excludeOwnDescriptors ? "1" : "0");
        try
        {
            LastChild?.Dispose();
            var process = Process.Start(start);
            LastChild = process;
            if (process is null)
                return new(false, []);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(_budget);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            try
            {
                process.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();
                var holders = new List<WorkspaceSlotHolder>();
                var complete = process.ExitCode == 0;
                foreach (var line in stdout.GetAwaiter().GetResult().Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var fields = line.Split(' ');
                    if (fields is not [var number, "c" or "f"] || !int.TryParse(number, out var pid) || pid <= 0)
                    {
                        complete = false;
                        continue;
                    }
                    holders.Add(new(pid, Argv0(Path.Combine(_procRoot, number)), fields[1] == "c" ? "cwd" : "fd"));
                }
                return new(complete, holders, ProbeObservation(process.ExitCode, timedOut: false, stderr.GetAwaiter().GetResult()));
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(); } catch (InvalidOperationException) { }
                // The observer has a native alarm as well and does not fork.
                process.WaitForExit(1000);
                var errorText = "";
                try { errorText = stderr.GetAwaiter().GetResult(); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException) { }
                try { stdout.GetAwaiter().GetResult(); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException) { }
                ct.ThrowIfCancellationRequested();
                int? exit = process.HasExited ? process.ExitCode : null;
                return new(false, [], ProbeObservation(exit, timedOut: true, errorText));
            }
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            return new(false, [], ProbeObservation(null, timedOut: false, ex.GetType().Name + ": " + ex.Message));
        }
    }

    private HolderScanObservation ProbeObservation(int? exitCode, bool timedOut, string stderr) =>
        new((int)_budget.TotalMilliseconds, exitCode, timedOut, BoundProbeStderr(stderr));

    private static string BoundProbeStderr(string text)
    {
        var normalized = text.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);
        return normalized.Length <= 200 ? normalized : normalized[..200];
    }

    private sealed record OpenPath(int Pid, string Process, string Kind, string Path);

    private sealed record Snapshot(bool Complete, List<OpenPath> Paths)
    {
        internal HolderScan For(string root) => new(Complete, Paths
            .Where(item => Under(item.Path, root))
            .DistinctBy(item => item.Pid)
            .Select(item => new WorkspaceSlotHolder(item.Pid, Argv0(item.Process), item.Kind)).ToArray());
    }

    private Snapshot ReadTable(string? target, CancellationToken ct, bool excludeOwnDescriptors = false)
    {
        var paths = new List<OpenPath>();
        if (!_isLinux)
            return new(false, paths);
        var start = _time.GetTimestamp();
        var self = Environment.ProcessId;
        var sawSelf = false;
        var complete = true;
        var buffer = new byte[4096];

        bool Expired()
        {
            ct.ThrowIfCancellationRequested();
            return _time.GetElapsedTime(start) >= _budget;
        }

        void Observe(int pid, string process, string kind, string? path)
        {
            if (path?.StartsWith('/') != true)
                return;
            const string deleted = " (deleted)";
            if (path.EndsWith(deleted, StringComparison.Ordinal))
                path = path[..^deleted.Length];
            if (target is null || Under(path, target))
                paths.Add(new(pid, process, kind, path));
        }

        try
        {
            foreach (var entry in Directory.EnumerateDirectories(_procRoot))
            {
                if (Expired())
                    return new(false, paths);
                if (!int.TryParse(Path.GetFileName(entry), out var pid))
                    continue;
                if (pid == self)
                    sawSelf = true;
                var (cwd, cwdError) = ReadLink(Path.Combine(entry, "cwd"), buffer);
                if (cwdError != 0)
                {
                    if (!Exited(entry))
                        complete = false;
                    continue;
                }
                Observe(pid, entry, "cwd", cwd);
                if (excludeOwnDescriptors && pid == self)
                    continue;
                try
                {
                    foreach (var fd in Directory.EnumerateFileSystemEntries(Path.Combine(entry, "fd")))
                    {
                        if (Expired())
                            return new(false, paths);
                        var (path, error) = ReadLink(fd, buffer);
                        // A descriptor closed after readdir has ceased to hold anything.
                        if (error != 0 && error is not (2 or 3))
                            complete = false;
                        Observe(pid, entry, "fd", path);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (!Exited(entry))
                        complete = false;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            complete = false;
        }
        return new(sawSelf && complete && !Expired(), paths);
    }

    /// <summary>
    /// CARD-2688. Field 22 of <c>/proc/&lt;pid&gt;/stat</c> (start time in clock ticks since boot). Null when the
    /// process is gone (absent or exited); empty when it may exist but its start is unknown, including off Linux.
    /// </summary>
    internal static string? StartTime(int pid, string procRoot = "/proc")
    {
        if (!OperatingSystem.IsLinux() || pid <= 0)
            return "";
        try
        {
            var stat = File.ReadAllText(Path.Combine(procRoot, pid.ToString(CultureInfo.InvariantCulture), "stat"));
            var end = stat.LastIndexOf(')');
            var fields = end < 0 || end + 2 >= stat.Length ? [] : stat[(end + 2)..].Split(' ');
            if (fields.Length > 0 && fields[0] is "Z" or "X" or "x")
                return null;
            return fields.Length > 19 ? fields[19] : "";
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException) { return null; }
        catch (IOException ex) when (LinuxProcFile.EndedDuringRead(ex)) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    /// <summary>
    /// CARD-2688. True when the text names at least one holder (<c>pid=N</c>, optionally followed by
    /// <c>start=T</c>) and every named process is gone: absent, exited, or a reused pid whose start differs.
    /// A live pid without a recorded start is not gone, and off Linux nothing is.
    /// </summary>
    internal static bool NamedProcessesGone(string text, string procRoot = "/proc")
    {
        var named = System.Text.RegularExpressions.Regex.Matches(text, @"\bpid=(\d+)(?: start=(\d+))?");
        return OperatingSystem.IsLinux() && named.Count > 0 && named.All(match =>
        {
            if (!int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                return false;
            var start = StartTime(pid, procRoot);
            return start is null || match.Groups[2].Success && start.Length > 0 && start != match.Groups[2].Value;
        });
    }

    private static bool Exited(string entry) =>
        ProcEntryExited(() => File.ReadAllText(Path.Combine(entry, "stat")));

    internal static bool ProcEntryExited(Func<string> readStat)
    {
        try
        {
            var stat = readStat();
            var end = stat.LastIndexOf(')');
            return end >= 0 && end + 2 < stat.Length && stat[end + 2] is 'Z' or 'X' or 'x';
        }
        catch (DirectoryNotFoundException) { return true; }
        catch (IOException ex) when (LinuxProcFile.EndedDuringRead(ex)) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static (string? Path, int Error) ReadLink(string path, byte[] buffer)
    {
        var count = ReadLinkNative(path, buffer, (nuint)buffer.Length);
        if (count < 0)
            return (null, Marshal.GetLastPInvokeError());
        return count == buffer.Length ? (null, 36) : (Encoding.UTF8.GetString(buffer, 0, (int)count), 0);
    }

    [DllImport("libc", EntryPoint = "readlink", SetLastError = true)]
    private static extern nint ReadLinkNative(string path, [Out] byte[] buffer, nuint capacity);

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool Under(string target, string root) =>
        target == root || target.StartsWith(root + "/", StringComparison.Ordinal);

    private static string Argv0(string entry)
    {
        try
        {
            var raw = File.ReadAllText(entry + "/cmdline");
            var end = raw.IndexOf('\0');
            return end < 0 ? raw : raw[..end];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }
}

// Only telemetry needs directory-specific Windows semantics. Admission keeps its own probe.
internal sealed class HeartbeatVolumeProbe(IWorkspaceSlotDiskProbe disk) : IWorkspaceSlotDiskProbe
{
    public (long FreeBytes, long TotalBytes) Volume(string path)
    {
        long free, total;
        if (OperatingSystem.IsWindows() && disk is PhysicalWorkspaceSlotDiskProbe)
        {
            // DriveInfo on Windows reduces the path to the drive root, even for a mount point.
            if (!GetDiskFreeSpaceExW(Path.GetFullPath(path), out free, out total, out _))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        else
            (free, total) = disk.Volume(path);

        if (total <= 0 || free < 0 || free > total)
            throw new InvalidDataException("Invalid workspace volume reading.");
        return (free, total);
    }

    public WorkspaceSlotMeasurement Measure(string path, WorkspaceSlotWalk budget, bool collectOutput = false)
        => throw new NotSupportedException();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out long available, out long total, out long free);
}

public sealed class PhysicalWorkspaceSlotDiskProbe : IWorkspaceSlotDiskProbe
{
    private static readonly EnumerationOptions Options = new() { IgnoreInaccessible = false, AttributesToSkip = 0 };
    internal Func<string, IEnumerable<string>> Enumerate { get; init; } =
        directory => Directory.EnumerateFileSystemEntries(directory, "*", Options);

    public (long FreeBytes, long TotalBytes) Volume(string path)
    {
        // On Linux the worktree volume can be mounted separately from /.
        var drive = new DriveInfo(Path.GetFullPath(path));
        return (drive.AvailableFreeSpace, drive.TotalSize);
    }

    public WorkspaceSlotMeasurement Measure(string path, WorkspaceSlotWalk budget, bool collectOutput = false)
    {
        try
        {
            if (budget.Expired) return new(null, Unknown: "timeout");
            var root = Entry(path);
            if (root.Kind != 0x4000) return new(null, Unknown: "not_directory");

            long total = 0;
            HashSet<string>? output = collectOutput && OperatingSystem.IsLinux() ? new(StringComparer.Ordinal) : null;
            var pending = new Stack<(string Directory, string? Candidate, bool Protected)>();
            pending.Push((path, null, output is null));
            while (pending.TryPop(out var parent))
            {
                if (budget.Expired) return new(null, Unknown: "timeout");
                foreach (var child in Enumerate(parent.Directory))
                {
                    if (budget.Expired) return new(null, Unknown: "timeout");
                    // Unix enumeration can decode distinct byte names to the same string.
                    if (OperatingSystem.IsLinux() && Path.GetFileName(child.AsSpan()).Contains('\uFFFD'))
                        return new(null, Unknown: "ambiguous_filename");
                    var entry = Entry(child);
                    if (entry.Mount.HasValue && entry.Mount != root.Mount) return new(null, Unknown: "mount");
                    var candidate = parent.Candidate;
                    if (entry.Kind == 0x8000)
                        total = checked(total + entry.Size);
                    if (entry.Kind != 0x4000)
                    {
                        if (candidate is not null && (entry.Links > 1 || child.EndsWith("/node_modules", StringComparison.Ordinal)))
                            output!.Remove(candidate);
                        continue;
                    }

                    // Keep the enclosing candidate even when excluded. Its children cannot become
                    // separate deletion targets. Names are relative Git directory paths, including '/'.
                    var protect = parent.Protected;
                    if (!protect)
                    {
                        var name = Path.GetFileName(child);
                        if (name == "node_modules" || child.AsSpan(path.Length + 1).SequenceEqual("client/dist"))
                        {
                            protect = true;
                            if (candidate is not null) output!.Remove(candidate);
                        }
                        else if (candidate is null && name is "bin" or "obj")
                        {
                            candidate = child[(path.Length + 1)..] + "/";
                            output!.Add(candidate);
                        }
                    }
                    pending.Push((child, candidate, protect));
                }
            }
            return budget.Expired ? new(null, Unknown: "timeout") : new(total, output);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            return new(null, Unknown: budget.Expired ? "timeout" : ex.GetType().Name);
        }
    }

    private static (int Kind, uint Links, long Size, ulong? Mount) Entry(string path)
    {
        if (OperatingSystem.IsLinux()) return TempSweepNative.SlotEntry(path);
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0) return (0xa000, 1, 0, 0);
        if ((attributes & FileAttributes.Directory) != 0) return (0x4000, 1, 0, 0);
        return (0x8000, 1, new FileInfo(path).Length, 0);
    }
}
