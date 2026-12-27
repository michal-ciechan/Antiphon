using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Antiphon.Observability;

namespace Antiphon.Server.Infrastructure.Git;

internal sealed record LinuxProcIdentity(int Pid, int ParentPid, long StartTicks, char State, bool KernelThread = false)
{
    internal bool Alive => State is not ('Z' or 'X' or 'x');
}

/// <summary>Only external /proc and signal I/O. Null identity means ENOENT, never unreadable.</summary>
internal interface ILinuxProcOperations
{
    bool HidesProcesses();
    IEnumerable<string> EnumerateEntries();
    LinuxProcIdentity? ReadIdentity(int pid);
    bool HasDisjointUserIds(int pid);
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
internal sealed class LinuxOwnedGitMembers(ILinuxProcOperations io) : ILinuxOwnedGitMembers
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
        return new(scan.Unknown ? OwnedGitMembershipState.Unknown
            : scan.Survivors == 0 ? OwnedGitMembershipState.Empty : OwnedGitMembershipState.Live,
            scan.Survivors);
    }

    // A detached helper can fork and exit between listing /proc and opening its stat.
    // Require a pass with no new generations, even when every listed process vanished.
    internal async ValueTask<bool> EmptyAfterWriterExitAsync(OwnedGitRoot writer, OwnedGitDeadline deadline,
        CancellationToken token)
    {
        // False means listed but still inconclusive. Two different processes in exec
        // on successive passes must each get a second observation.
        var examined = new Dictionary<(int Pid, long Start), bool>();
        while (Within(deadline, token))
        {
            var scan = await ScanAsync(writer, deadline, token, examined).ConfigureAwait(false);
            if (scan.Survivors != 0 || examined.Count > MaxEntries || !Within(deadline, token)) return false;
            if (!scan.Changed) return !scan.Unknown;
        }
        return false;
    }

    public async ValueTask<int> SignalAsync(OwnedGitRoot? root, OwnedGitDeadline deadline,
        CancellationToken cancellationToken)
    {
        var scan = await ScanAsync(root, deadline, cancellationToken).ConfigureAwait(false);
        var attempted = 0;
        var signaled = new HashSet<int>();
        using var phase = AntiphonTrace.Span("git containment signal");
        foreach (var member in scan.Members)
        {
            if (!Within(deadline, cancellationToken)) break;
            try
            {
                if (!await RevalidateAsync(member, scan.Rows, root, signaled, deadline, cancellationToken).ConfigureAwait(false)) continue;
                if (!Within(deadline, cancellationToken)) break;
                attempted++;
                await io.SignalAsync(member.Identity.Pid, cancellationToken).ConfigureAwait(false);
                signaled.Add(member.Identity.Pid);
            }
            catch (Exception ex) when (ObservationFailure(ex)) { /* The next census must prove emptiness. */ }
        }
        phase?.SetTag("git.signals_attempted", attempted);
        return attempted;
    }

    private sealed record Member(LinuxProcIdentity Identity, bool Marked);
    private sealed record Scan(List<Member> Members, Dictionary<int, LinuxProcIdentity> Rows, int Survivors, bool Unknown, bool Changed);

    private async ValueTask<Scan> ScanAsync(OwnedGitRoot? root, OwnedGitDeadline deadline, CancellationToken token,
        Dictionary<(int Pid, long Start), bool>? examined = null)
    {
        if (_needle is null) throw new InvalidOperationException("owned_git_marker_missing");
        using var phase = AntiphonTrace.Span("git containment census");
        var members = new List<Member>();
        var rows = new Dictionary<int, LinuxProcIdentity>();
        var unknown = false;
        var changed = false;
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
                    if (identity is null) { changed = true; continue; }
                    if (identity.Pid != pid || identity.StartTicks < 0) { unknown = true; continue; }
                    if (root?.LinuxStartTicks is long lower && identity.StartTicks < lower) continue;
                    var key = (pid, identity.StartTicks);
                    if (examined is not null)
                    {
                        if (identity.KernelThread || examined.GetValueOrDefault(key)) continue;
                        changed |= examined.TryAdd(key, false);
                    }
                    if (!identity.Alive)
                    {
                        if (examined is not null) examined[key] = true;
                        changed = true;
                        continue;
                    }
                    rows[pid] = identity;
                    byte[] environment;
                    try { environment = await io.ReadEnvironmentAsync(pid, token).ConfigureAwait(false); }
                    catch (UnauthorizedAccessException)
                    {
                        // A zombie environ is EACCES. Dying between the stat and this read is not a holder.
                        // A foreign-UID descendant stays in rows for the ancestry backstop. A marker probe
                        // has no root pid, so a still-live unreadable environ stays unknown.
                        var fresh = io.ReadIdentity(pid);
                        if (fresh is null || fresh.Pid != identity.Pid || fresh.StartTicks != identity.StartTicks || !fresh.Alive)
                        {
                            if (examined is not null && fresh is { Alive: false }
                                && fresh.Pid == identity.Pid && fresh.StartTicks == identity.StartTicks)
                                examined[key] = true;
                            changed = true;
                            continue;
                        }
                        if (root is { Pid: > 1, LinuxStartTicks: >= 0 }
                            && io.HasDisjointUserIds(pid)
                            && fresh.ParentPid == identity.ParentPid)
                        {
                            if (examined is not null) examined[key] = true;
                        }
                        else unknown = true;
                        continue;
                    }
                    if (!Within(deadline, token)) { unknown = true; break; }
                    if (examined is not null && environment.Length == 0
                        || environment.Length > MaxEnvironmentBytes
                        || (environment.Length > 0 && environment[^1] != 0)) { unknown = true; continue; }
                    if (!Carries(environment, _needle))
                    {
                        if (examined is not null) examined[key] = true;
                        continue;
                    }
                    if (!SameInstance(io.ReadIdentity(pid), identity)) { unknown = true; continue; }
                    if (members.Count == MaxMembers) { memberLimitExceeded = true; break; }
                    members.Add(new(identity, true));
                }
                catch (FileNotFoundException) { changed = true; }
                catch (DirectoryNotFoundException) { changed = true; }
                catch (Exception ex) when (ObservationFailure(ex)) { unknown = true; }
            }
            // This backstop is supplementary: absence of ancestry never proves Empty.
            // No chain is trusted unless the original root's raw identity is still present.
            var marked = members.Select(m => m.Identity.Pid).ToHashSet();
            foreach (var identity in rows.Values)
            {
                if (!Within(deadline, token)) { unknown = true; break; }
                if (marked.Contains(identity.Pid) || !HasRootChain(identity, rows, root)) continue;
                if (members.Count == MaxMembers) { memberLimitExceeded = true; break; }
                members.Add(new(identity, false));
            }
        }
        catch (Exception ex) when (ObservationFailure(ex)) { unknown = true; }
        var survivors = members.Count;
        if (root is { Pid: > 1, LinuxStartTicks: >= 0 })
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
        return new(members, rows, survivors, unknown, changed);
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
            var environment = await io.ReadEnvironmentAsync(identity.Pid, token).ConfigureAwait(false);
            if (environment.Length > MaxEnvironmentBytes || (environment.Length > 0 && environment[^1] != 0)
                || !Carries(environment, _needle!)) return false;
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
    public IEnumerable<string> EnumerateEntries() => Directory.EnumerateDirectories("/proc").Select(Path.GetFileName)!;

    public LinuxProcIdentity? ReadIdentity(int pid) => ReadIdentityFile(pid);
    internal static LinuxProcIdentity? ReadIdentityFile(int pid)
    {
        using var phase = AntiphonTrace.Span("git containment stat");
        try
        {
            using var stream = File.OpenRead("/proc/" + pid.ToString(CultureInfo.InvariantCulture) + "/stat");
            var buffer = new byte[4096];
            var count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (count == buffer.Length) throw new InvalidDataException("owned_git_stat_bound");
            var text = Encoding.UTF8.GetString(buffer, 0, count);
            var close = text.LastIndexOf(')');
            if (close < 0) throw new InvalidDataException("owned_git_stat_invalid");
            var fields = text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            const uint kernelThread = 0x00200000; // PF_KTHREAD in stat field 9
            if (fields.Length <= 19 || fields[0].Length != 1
                || !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parent)
                || !uint.TryParse(fields[6], NumberStyles.None, CultureInfo.InvariantCulture, out var flags)
                || !long.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks))
                throw new InvalidDataException("owned_git_stat_invalid");
            return new(pid, parent, ticks, fields[0][0], (flags & kernelThread) != 0);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public bool HasDisjointUserIds(int pid)
    {
        try
        {
            var observer = ReadUserIds("/proc/self/status");
            var candidate = ReadUserIds("/proc/" + pid.ToString(CultureInfo.InvariantCulture) + "/status");
            return !candidate.Any(observer.Contains);
        }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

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
