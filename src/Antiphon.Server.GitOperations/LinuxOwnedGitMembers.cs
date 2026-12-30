using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Antiphon.Observability;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.Server.Infrastructure.Git;

internal sealed record LinuxProcIdentity(int Pid, int ParentPid, long StartTicks, char State)
{
    internal bool Alive => State is not ('Z' or 'X' or 'x');
    internal bool IsAgent { get; init; }
}

/// <summary>Only external /proc and signal I/O. Null identity means ENOENT, never unreadable.</summary>
internal interface ILinuxProcOperations
{
    bool HidesProcesses();
    IEnumerable<string> EnumerateEntries();
    LinuxProcIdentity? ReadIdentity(int pid);
    bool HasDisjointUserIds(int pid);
    bool IsSameUser(int pid);
    bool IsSharedHelper(int pid);
    ValueTask<byte[]> ReadEnvironmentAsync(int pid, CancellationToken token);
    ValueTask SignalAsync(int pid, CancellationToken token);
}

/// <summary>
/// Cooperative invocation membership, including reparented/setsid children. Not a sandbox:
/// exec with a replacement environment can remove the marker. On legacy kernels there is
/// still a non-atomic check-to-kill PID-reuse interval; a managed Process does not pin a PID.
/// Reachable unmarked children use a freshly validated ancestry chain, never an image/path.
/// Previously observed members of a rooted invocation also block join until their identity is gone.
/// Detached marker discovery is cooperative within the invoking user's credential scope.
/// </summary>
internal sealed class LinuxOwnedGitMembers(ILinuxProcOperations io, bool markerOnly = false) : ILinuxOwnedGitMembers
{
    internal const int MaxEntries = 16_384;
    internal const int MaxMembers = 4_096;
    internal const int MaxEnvironmentBytes = 2 * 1024 * 1024;
    private readonly Dictionary<int, long> _knownMembers = [];
    private bool _knownMemberLimitExceeded;
    private byte[]? _needle;
    internal LinuxOwnedGitMembers() : this(new LinuxProcOperations()) { }

    public void SetMarker(string marker)
    {
        if (string.IsNullOrEmpty(marker) || marker.Contains('\0'))
            throw new ArgumentException("owned_git_marker_invalid", nameof(marker));
        if (_needle is not null) throw new InvalidOperationException("owned_git_marker_already_set");
        _needle = Encoding.UTF8.GetBytes(OwnedGitProcess.MarkerVariable + "=" + marker + "\0");
    }

    public OwnedGitRoot CaptureRoot(int pid, DateTime? startUtc)
    {
        try { return new(pid, startUtc, io.ReadIdentity(pid)?.StartTicks); }
        catch (Exception ex) when (ObservationFailure(ex)) { return new(pid, startUtc, null); }
    }

    public async ValueTask<OwnedGitMembers> ProbeAsync(OwnedGitRoot? root, OwnedGitDeadline deadline,
        CancellationToken cancellationToken)
    {
        var scan = await ScanAsync(root, deadline, cancellationToken).ConfigureAwait(false);
        return scan.Verdict;
    }

    public async ValueTask<int> SignalAsync(OwnedGitRoot? root, OwnedGitDeadline deadline,
        CancellationToken cancellationToken) =>
        (await SweepAsync(root, deadline, cancellationToken).ConfigureAwait(false)).Attempts;

    internal async ValueTask<(int Attempts, OwnedGitMembers Observed)> SweepAsync(OwnedGitRoot? root, OwnedGitDeadline deadline,
        CancellationToken cancellationToken)
    {
        var attempted = 0;
        var signaled = new HashSet<int>();
        using var phase = AntiphonTrace.Span("git containment signal");
        // A marker needs no other rows. Act before advancing the enumerator so a
        // slow or cancelled remainder cannot discard the completed part of a scan.
        var scan = await ScanAsync(root, deadline, cancellationToken, markerOnly ? SignalMemberAsync : null)
            .ConfigureAwait(false);
        if (!markerOnly)
        {
            foreach (var member in scan.Members)
            {
                if (!Within(deadline, cancellationToken)) break;
                await SignalMemberAsync(member, scan.Rows).ConfigureAwait(false);
            }
        }
        phase?.SetTag("git.signals_attempted", attempted);
        return (attempted, scan.Verdict);

        async ValueTask SignalMemberAsync(Member member, Dictionary<int, LinuxProcIdentity> rows)
        {
            try
            {
                if (!await RevalidateAsync(member, rows, root, signaled, deadline, cancellationToken).ConfigureAwait(false)) return;
                if (!Within(deadline, cancellationToken)) return;
                attempted++;
                await io.SignalAsync(member.Identity.Pid, cancellationToken).ConfigureAwait(false);
                signaled.Add(member.Identity.Pid);
            }
            catch (Exception ex) when (ObservationFailure(ex)) { /* The next census must prove emptiness. */ }
        }
    }

    private sealed record Member(LinuxProcIdentity Identity, bool Marked);
    private sealed record Scan(List<Member> Members, Dictionary<int, LinuxProcIdentity> Rows, int Survivors, bool Unknown)
    {
        internal OwnedGitMembers Verdict => new(Unknown ? OwnedGitMembershipState.Unknown
            : Survivors == 0 ? OwnedGitMembershipState.Empty : OwnedGitMembershipState.Live, Survivors);
    }

    private async ValueTask<Scan> ScanAsync(OwnedGitRoot? root, OwnedGitDeadline deadline, CancellationToken token,
        Func<Member, Dictionary<int, LinuxProcIdentity>, ValueTask>? signal = null)
    {
        if (_needle is null) throw new InvalidOperationException("owned_git_marker_missing");
        using var phase = AntiphonTrace.Span("git containment census");
        var members = new List<Member>();
        var rows = new Dictionary<int, LinuxProcIdentity>();
        var unknown = false;
        var hidesProcesses = true;
        var memberLimitExceeded = false;
        var entries = 0;
        try
        {
            hidesProcesses = io.HidesProcesses();
            if (hidesProcesses) unknown = true;
            foreach (var entry in io.EnumerateEntries())
            {
                if (!Within(deadline, token)) { unknown = true; break; }
                if (!int.TryParse(entry, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 0) continue;
                if (++entries > MaxEntries) { unknown = true; break; }
                if (pid == 1 || pid == Environment.ProcessId) continue;
                try
                {
                    var identity = io.ReadIdentity(pid);
                    if (identity is null || !identity.Alive) continue;
                    if (identity.Pid != pid || identity.StartTicks < 0) { unknown = true; continue; }
                    if (root?.LinuxStartTicks is long lower && identity.StartTicks < lower) continue;
                    if (!markerOnly) rows[pid] = identity;
                    // The kernel supplies comm in the stat we already read. ssh-agent
                    // denies both exe and environ even to its owner.
                    if (markerOnly && identity.IsAgent) continue;
                    byte[] environment;
                    try { environment = await io.ReadEnvironmentAsync(pid, token).ConfigureAwait(false); }
                    catch (UnauthorizedAccessException) when (root is { Pid: > 1, LinuxStartTicks: >= 0 })
                    {
                        // Keep the identity in rows so a foreign-UID descendant with a root chain
                        // still counts. Marker-only repository probes with no root PID stay strict.
                        if (!io.HasDisjointUserIds(pid) || !SameInstance(io.ReadIdentity(pid), identity, checkParent: true))
                            unknown = true;
                        continue;
                    }
                    if (!Within(deadline, token)) { unknown = true; break; }
                    if (environment.Length > MaxEnvironmentBytes
                        || (environment.Length > 0 && environment[^1] != 0)) { unknown = true; continue; }
                    if (!Carries(environment, _needle)) continue;
                    if (markerOnly && io.IsSharedHelper(pid)) continue;
                    if (!SameInstance(io.ReadIdentity(pid), identity)) { unknown = true; continue; }
                    if (members.Count == MaxMembers) { memberLimitExceeded = true; break; }
                    var member = new Member(identity, true);
                    members.Add(member);
                    if (signal is not null) await signal(member, rows).ConfigureAwait(false);
                }
                catch (FileNotFoundException) { /* Gone, not unreadable. */ }
                catch (DirectoryNotFoundException) { }
                catch (Exception ex) when (ObservationFailure(ex)) { unknown = true; }
            }
            // This backstop is supplementary: absence of ancestry never proves Empty.
            // No chain is trusted unless the original root's raw identity is still present.
            if (!markerOnly && root is { Pid: > 1 })
            {
                var marked = members.Select(m => m.Identity.Pid).ToHashSet();
                foreach (var identity in rows.Values)
                {
                    if (!Within(deadline, token)) { unknown = true; break; }
                    if (marked.Contains(identity.Pid) || !HasRootChain(identity, rows, root)) continue;
                    if (members.Count == MaxMembers) { memberLimitExceeded = true; break; }
                    members.Add(new(identity, false));
                }
            }
        }
        catch (Exception ex) when (ObservationFailure(ex)) { unknown = true; }
        var survivors = members.Count;
        if (markerOnly || root is { Pid: > 1, LinuxStartTicks: >= 0 })
        {
            var known = ReconcileKnownMembers(members, hidesProcesses, memberLimitExceeded, deadline, token);
            survivors = known.Survivors;
            unknown |= known.Unknown;
        }
        else
        {
            unknown |= memberLimitExceeded;
        }
        if (!Within(deadline, token)) unknown = true;
        phase?.SetTag("git.members", survivors);
        phase?.SetTag("git.observation", unknown ? "unknown" : survivors == 0 ? "empty" : "live");
        return new(members, rows, survivors, unknown);
    }

    private (int Survivors, bool Unknown) ReconcileKnownMembers(List<Member> observed, bool hidesProcesses,
        bool memberLimitExceeded, OwnedGitDeadline deadline, CancellationToken token)
    {
        // SignalAsync and ProbeAsync share this evidence for join. Signaling still uses the
        // current scan's marker and ancestry checks, even for PIDs remembered here.
        lock (_knownMembers)
        {
            var unknown = false;
            foreach (var (pid, startTicks) in _knownMembers)
            {
                if (!Within(deadline, token)) { unknown = true; break; }
                try
                {
                    var current = io.ReadIdentity(pid);
                    if (current is null)
                    {
                        if (!hidesProcesses) _knownMembers.Remove(pid);
                    }
                    else if (current.Pid != pid || current.StartTicks < 0)
                    {
                        unknown = true;
                    }
                    else if (!current.Alive || current.StartTicks != startTicks)
                    {
                        _knownMembers.Remove(pid);
                    }
                }
                catch (Exception ex) when (ObservationFailure(ex)) { unknown = true; }
            }

            foreach (var member in observed)
            {
                var identity = member.Identity;
                if (_knownMembers.TryGetValue(identity.Pid, out var rememberedStartTicks))
                {
                    // A proved replacement supersedes the remembered instance even when its
                    // reconciliation read fails. An older concurrent scan cannot replace it.
                    if (identity.StartTicks > rememberedStartTicks)
                        _knownMembers[identity.Pid] = identity.StartTicks;
                    continue;
                }
                if (_knownMembers.Count == MaxMembers) { memberLimitExceeded = true; break; }
                _knownMembers.Add(identity.Pid, identity.StartTicks);
            }
            // If we could not retain every observed member, a later census cannot prove join.
            _knownMemberLimitExceeded |= memberLimitExceeded;
            return (_knownMembers.Count, unknown || _knownMemberLimitExceeded);
        }
    }

    private async ValueTask<bool> RevalidateAsync(Member member, Dictionary<int, LinuxProcIdentity> rows,
        OwnedGitRoot? root, HashSet<int> signaled, OwnedGitDeadline deadline, CancellationToken token)
    {
        var identity = member.Identity;
        if (!SameInstance(io.ReadIdentity(identity.Pid), identity)) return false;
        if (member.Marked)
        {
            // A readable environ alone does not prove a UID match (e.g. a privileged server).
            // A member can also exec a shared helper after the initial census.
            if (markerOnly && io.IsSharedHelper(identity.Pid)) return false;
            var environment = await io.ReadEnvironmentAsync(identity.Pid, token).ConfigureAwait(false);
            if (environment.Length > MaxEnvironmentBytes || (environment.Length > 0 && environment[^1] != 0)
                || !Carries(environment, _needle!) || !io.IsSameUser(identity.Pid)) return false;
        }
        else
        {
            if (!HasRootChain(identity, rows, root)) return false;
            var parent = identity;
            for (var depth = 0; depth < 64; depth++)
            {
                if (!Within(deadline, token)) return false;
                var fresh = io.ReadIdentity(parent.Pid);
                // A parent this wave just signaled may already be gone or a zombie. A
                // reused/unreadable live parent never inherits that sealed authority.
                if (fresh is null ? !signaled.Contains(parent.Pid)
                    : fresh.StartTicks != parent.StartTicks || fresh.ParentPid != parent.ParentPid
                      || (!fresh.Alive && !signaled.Contains(parent.Pid))) return false;
                if (parent.Pid == root!.Pid) break;
                if (!rows.TryGetValue(parent.ParentPid, out parent!)) return false;
            }
        }
        // Environment/ancestor reads are observable replacement boundaries too.
        return Within(deadline, token) && SameInstance(io.ReadIdentity(identity.Pid), identity);
    }

    private static bool HasRootChain(LinuxProcIdentity identity, Dictionary<int, LinuxProcIdentity> rows, OwnedGitRoot? root)
    {
        if (root?.LinuxStartTicks is not long ticks) return false;
        var current = identity;
        for (var depth = 0; depth < 64; depth++)
        {
            if (!current.Alive) return false;
            if (current.Pid == root.Pid) return current.StartTicks == ticks;
            if (!rows.TryGetValue(current.ParentPid, out var parent) || parent.StartTicks > current.StartTicks) return false;
            current = parent;
        }
        return false;
    }

    private static bool SameInstance(LinuxProcIdentity? fresh, LinuxProcIdentity prior, bool checkParent = false) =>
        fresh is not null && fresh.Pid == prior.Pid && fresh.StartTicks == prior.StartTicks && fresh.Alive
        && (!checkParent || fresh.ParentPid == prior.ParentPid);

    internal static bool Carries(ReadOnlySpan<byte> environment, ReadOnlySpan<byte> needle)
    {
        for (var offset = 0; offset < environment.Length;)
        {
            var end = environment[offset..].IndexOf((byte)0);
            if (end < 0) return false;
            if (environment.Slice(offset, end + 1).SequenceEqual(needle)) return true;
            offset += end + 1;
        }
        return false;
    }

    private static bool Within(OwnedGitDeadline deadline, CancellationToken token) =>
        !token.IsCancellationRequested && deadline.Remaining > TimeSpan.Zero;
    private static bool ObservationFailure(Exception ex) => ex is IOException or UnauthorizedAccessException
        or Win32Exception or InvalidDataException;
    public void Dispose() { }
}

internal sealed class LinuxProcOperations(Func<string, byte[]>? readEnvironment = null) : ILinuxProcOperations
{
    private uint[]? _observer;
    private uint[] Observer => _observer ??= ReadUserIds("/proc/self/status");

    public IEnumerable<string> EnumerateEntries() => Directory.EnumerateDirectories("/proc").Select(Path.GetFileName)!;

    public LinuxProcIdentity? ReadIdentity(int pid) => ReadIdentityFile(pid);
    internal static LinuxProcIdentity? ReadIdentityFile(int pid)
    {
        using var phase = AntiphonTrace.Span("git containment stat");
        // A short-lived Git child can be reaped before Attach. Handle ENOENT at open
        // so even an exit during lookup is ordinary absence, without an Exists race.
        const int readOnlyCloseOnExec = 0x80000; // O_RDONLY | O_CLOEXEC
        var path = "/proc/" + pid.ToString(CultureInfo.InvariantCulture) + "/stat";
        var fd = Open(path, readOnlyCloseOnExec);
        if (fd < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error == 2) return null; // ENOENT
            throw new IOException($"Cannot open {path}", new Win32Exception(error));
        }

        using var handle = new SafeFileHandle(fd, ownsHandle: true);
        using var stream = new FileStream(handle, FileAccess.Read);
        var buffer = new byte[4096];
        var count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        if (count == buffer.Length) throw new InvalidDataException("owned_git_stat_bound");
        var text = Encoding.UTF8.GetString(buffer, 0, count);
        var close = text.LastIndexOf(')');
        if (close < 0) throw new InvalidDataException("owned_git_stat_invalid");
        var fields = text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length <= 19 || fields[0].Length != 1
            || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parent)
            || !long.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
            throw new InvalidDataException("owned_git_stat_invalid");
        return new(pid, parent, ticks, fields[0][0])
        {
            IsAgent = text.AsSpan(0, close).EndsWith("(ssh-agent", StringComparison.Ordinal)
        };
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open(string path, int flags);

    public bool HasDisjointUserIds(int pid)
    {
        try
        {
            var candidate = ReadUserIds("/proc/" + pid.ToString(CultureInfo.InvariantCulture) + "/status");
            return !candidate.Any(Observer.Contains);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    public bool IsSameUser(int pid)
    {
        var uid = Observer[1];
        return ReadUserIds("/proc/" + pid.ToString(CultureInfo.InvariantCulture) + "/status").All(id => id == uid);
    }

    // Called only for the orphan sweep after the handle tree kill. A real ssh-agent
    // can deny both exe and environ reads. Its argv is still visible. An SSH master
    // daemonizes with setsid. A foreground transport is never exempt by name alone.
    public bool IsSharedHelper(int pid)
    {
        var directory = "/proc/" + pid.ToString(CultureInfo.InvariantCulture);
        using var stream = File.OpenRead(directory + "/cmdline");
        var buffer = new byte[8192];
        var count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        if (count == 0) throw new IOException("owned_git_command_unknown");
        var args = Encoding.UTF8.GetString(buffer, 0, count).Split('\0');
        var name = Path.GetFileName(args[0]);
        if (SharedImage(name)) return true;
        var image = Path.GetFileName(new FileInfo(directory + "/exe").LinkTarget);
        if (image is null) throw new IOException("owned_git_image_unknown");
        if (SharedImage(image)) return true;
        if (name != "git" && image != "git") return false;
        // Classify the subcommand, never a filename or commit message following it.
        for (var i = 1; i < args.Length - 1; i++)
        {
            if (args[i] is "-c" or "-C" or "--config-env" or "--git-dir" or "--work-tree") { i++; continue; }
            if (args[i].StartsWith('-')) continue;
            return args[i] is "fsmonitor--daemon" or "credential-cache--daemon";
        }
        if (count == buffer.Length) throw new IOException("owned_git_command_bound");
        return false;

        bool SharedImage(string name) => name is "ssh-agent" or "git-fsmonitor--daemon" or "git-credential-cache--daemon"
            || name == "ssh" && GetSessionId(pid) == pid;
    }

    [DllImport("libc", EntryPoint = "getsid", SetLastError = true)]
    private static extern int GetSessionId(int pid);

    private static uint[] ReadUserIds(string path)
    {
        foreach (var line in File.ReadLines(path))
        {
            if (!line.StartsWith("Uid:", StringComparison.Ordinal)) continue;
            // Linux reports real, effective, saved-set and filesystem UIDs in this order.
            var fields = line[4..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 4) break;
            var ids = new uint[fields.Length];
            for (var index = 0; index < ids.Length; index++)
                if (!uint.TryParse(fields[index], NumberStyles.None, CultureInfo.InvariantCulture, out ids[index]))
                    throw new InvalidDataException("owned_git_status_uid_invalid");
            return ids;
        }
        throw new InvalidDataException("owned_git_status_uid_invalid");
    }

    public async ValueTask<byte[]> ReadEnvironmentAsync(int pid, CancellationToken token)
    {
        if (readEnvironment is not null) return readEnvironment("/proc/" + pid.ToString(CultureInfo.InvariantCulture) + "/environ");
        using var phase = AntiphonTrace.Span("git containment environ");
        await using var stream = new FileStream("/proc/" + pid.ToString(CultureInfo.InvariantCulture) + "/environ",
            FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
        // One extra byte detects truncation. Never read the rest of an oversized environment.
        using var result = new MemoryStream();
        var buffer = new byte[8192];
        while (result.Length <= LinuxOwnedGitMembers.MaxEnvironmentBytes)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(0,
                Math.Min(buffer.Length, LinuxOwnedGitMembers.MaxEnvironmentBytes + 1 - (int)result.Length)), token).ConfigureAwait(false);
            if (count == 0) break;
            result.Write(buffer, 0, count);
        }
        return result.ToArray();
    }

    public bool HidesProcesses() => HidesOtherProcesses();
    internal static bool HidesOtherProcesses()
    {
        try
        {
            var found = false;
            foreach (var line in File.ReadLines("/proc/self/mountinfo"))
            {
                var fields = line.Split(' ');
                var separator = Array.IndexOf(fields, "-");
                if (fields.Length < 5 || fields[4] != "/proc" || separator < 0 || separator + 3 >= fields.Length) continue;
                found = true;
                foreach (var option in fields[5].Split(',').Concat(fields[separator + 3].Split(',')))
                    if (option.StartsWith("hidepid=", StringComparison.Ordinal) && option is not ("hidepid=0" or "hidepid=off")) return true;
            }
            return !found;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    public ValueTask SignalAsync(int pid, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (pid <= 1 || pid == Environment.ProcessId) throw new InvalidOperationException("owned_git_pid_refused");
        if (Kill(pid, 9) != 0 && Marshal.GetLastPInvokeError() != 3) // ESRCH is already gone.
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        return ValueTask.CompletedTask;
    }

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);
}
