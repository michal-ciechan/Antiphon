using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Antiphon.Checkpoints;

/// <summary>
/// One live process of this user. <paramref name="Token"/> is its start time in the kernel's own unit, so the pair
/// (pid, token) names one process and never a later one with the same pid. <paramref name="Name"/> is the kernel's short
/// name: arguments and environment can hold secrets and never leave <see cref="UnixRowProcessTable"/>.
/// </summary>
internal sealed record UnixRowProcess(int Pid, int Parent, long Token, string Name, bool Marked, bool EnvironmentHidden, bool SharedServer);

/// <summary>What the kernel says about processes and pipes on Linux and macOS (CARD-0774). Every "cannot tell" is a no.</summary>
internal abstract class UnixRowProcessTable
{
    internal const string Variable = "ANTIPHON_CHECKPOINT_CHILD";
    private const int SigKill = 9;

    internal static UnixRowProcessTable Current { get; } = OperatingSystem.IsMacOS() ? new MacOs() : new Linux();

    /// <summary>The live processes this user can see, without this process and pid 1.</summary>
    internal IReadOnlyList<UnixRowProcess> List(string marker)
    {
        var found = new List<UnixRowProcess>();
        foreach (var pid in Pids().Distinct())
        {
            if (pid <= 1 || pid == Environment.ProcessId || Stat(pid) is not { Alive: true } stat) continue;
            var (arguments, environment) = Strings(pid);
            found.Add(new UnixRowProcess(pid, stat.Parent, stat.Token, SafeName(stat.Name), Carries(environment, marker),
                environment is { Count: 0 }, IsSharedServer(arguments)));
        }
        return found;
    }

    /// <summary>Ends this one process. A pid that names another process by now is left alone.</summary>
    internal void Kill(UnixRowProcess process)
    {
        // Linux: the handle pins the process, so the check and the signal cannot see different ones.
        var handle = OperatingSystem.IsLinux() ? syscall(PidFdOpen, process.Pid, 0, 0, 0) : -1;
        try
        {
            if (!Lives(process)) return;
            if (handle >= 0) _ = syscall(PidFdSendSignal, handle, SigKill, 0, 0);
            else _ = kill(process.Pid, SigKill);
        }
        finally { if (handle >= 0) _ = close((int)handle); }
    }

    internal bool Lives(UnixRowProcess process) => Stat(process.Pid) is { Alive: true } now && now.Token == process.Token;

    /// <summary>The identity of the pipe this process reads at <paramref name="descriptor"/>.</summary>
    internal abstract string? PipeRead(int descriptor);

    /// <summary>Whether something is in the pipe right now, and whether somebody can still write to it.</summary>
    internal static (bool Empty, bool HasWriter) Look(int descriptor)
    {
        var look = new PollFd { Descriptor = descriptor, Events = 1 }; // POLLIN
        var ready = poll(ref look, 1, 0);
        return (ready == 0, ready >= 0 && (look.Returned & 0x10) == 0); // POLLHUP, also while there is still something to read
    }

    /// <summary>The most that a pipe holds: 64 KiB, unless a Linux writer changed it.</summary>
    internal static int Capacity(int descriptor) =>
        OperatingSystem.IsLinux() && fcntl(descriptor, 1032) is > 0 and var size ? size : 65_536; // F_GETPIPE_SZ

    /// <summary>The descriptors through which <paramref name="pid"/> can write to one of these pipes.</summary>
    internal abstract IReadOnlyList<int> Writes(int pid, IReadOnlyCollection<string> pipes);

    protected abstract IEnumerable<int> Pids();
    protected abstract (int Parent, long Token, bool Alive, string Name)? Stat(int pid);
    /// <summary>A null list is unreadable. An empty environment is one the kernel hides, or really none.</summary>
    protected abstract (IReadOnlyList<string> Arguments, IReadOnlyList<string>? Environment) Strings(int pid);

    // A checkpoint inside a row adds its own marker behind the outer one, so both rows still find the process.
    private static bool Carries(IReadOnlyList<string>? environment, string marker) => environment is not null
        && environment.Any(entry => entry.StartsWith(Variable + "=", StringComparison.Ordinal)
            && entry[(Variable.Length + 1)..].Split(',').Contains(marker, StringComparer.Ordinal));

    // A compiler or build server outlives the build that started it and serves the builds of other rows. The command line
    // is only ever a reason to leave a process alone.
    internal static bool IsSharedServer(IReadOnlyList<string> arguments)
    {
        bool Has(string text) => arguments.Any(argument => argument.Length > 1
            && argument[1..].StartsWith(text, StringComparison.OrdinalIgnoreCase));
        return arguments.Any(argument => Path.GetFileName(argument) is "VBCSCompiler" or "VBCSCompiler.dll")
            || Has("nodemode:8") || Has("nodemode:") && Has("nodeReuse:true");
    }

    private static string SafeName(string name)
    {
        var safe = new string(name.Take(32).Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '+' ? c : '_').ToArray());
        return safe.Length == 0 ? "unknown" : safe;
    }

    private static List<string> Split(ReadOnlySpan<byte> text)
    {
        var strings = new List<string>();
        while (text.Length > 0)
        {
            var end = text.IndexOf((byte)0);
            if (end < 0) end = text.Length;
            if (end > 0) strings.Add(Encoding.UTF8.GetString(text[..end]));
            text = text[Math.Min(end + 1, text.Length)..];
        }
        return strings;
    }

    private static bool Unreadable(Exception ex) => ex is IOException or UnauthorizedAccessException;

    private sealed class Linux : UnixRowProcessTable
    {
        protected override IEnumerable<int> Pids() => Directory.EnumerateDirectories("/proc")
            .Select(path => int.TryParse(Path.GetFileName(path), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ? pid : 0);

        protected override (int, long, bool, string)? Stat(int pid)
        {
            try
            {
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                // The name can contain spaces and parentheses. Only the last ')' ends it.
                var open = stat.IndexOf('(');
                var close = stat.LastIndexOf(')');
                if (open < 0 || close < open) return null;
                var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                return fields.Length > 19 && int.TryParse(fields[1], out var parent) && long.TryParse(fields[19], out var token)
                    ? (parent, token, fields[0] is not ("Z" or "X" or "x"), stat[(open + 1)..close]) : null;
            }
            catch (Exception ex) when (Unreadable(ex)) { return null; }
        }

        protected override (IReadOnlyList<string>, IReadOnlyList<string>?) Strings(int pid)
        {
            try
            {
                var environment = Split(File.ReadAllBytes($"/proc/{pid}/environ"));
                return (Split(File.ReadAllBytes($"/proc/{pid}/cmdline")), environment);
            }
            catch (Exception ex) when (Unreadable(ex)) { return ([], null); }
        }

        internal override string? PipeRead(int descriptor) => Link("/proc/self/fd/" + descriptor.ToString(CultureInfo.InvariantCulture));

        internal override IReadOnlyList<int> Writes(int pid, IReadOnlyCollection<string> pipes)
        {
            try
            {
                return Directory.EnumerateFileSystemEntries($"/proc/{pid}/fd").Where(path => Link(path) is { } link && pipes.Contains(link))
                    .Select(path => int.Parse(Path.GetFileName(path), CultureInfo.InvariantCulture)).ToList();
            }
            catch (Exception ex) when (Unreadable(ex)) { return []; }
        }

        private static string? Link(string path)
        {
            try { return new FileInfo(path).LinkTarget; }
            catch (Exception ex) when (Unreadable(ex)) { return null; }
        }
    }

    private sealed class MacOs : UnixRowProcessTable
    {
        private const uint ProcUidOnly = 4;                       // <sys/proc_info.h>
        private const int ProcPidListFds = 1, ProcPidTbsdInfo = 3, ProcPidFdPipeInfo = 6, FdTypePipe = 6;
        private const int BsdInfoSize = 136, PipeFdInfoSize = 184, PipeHandle = 160, PipePeer = 168;
        private const uint Zombie = 5;                            // <sys/proc.h> SZOMB

        protected override IEnumerable<int> Pids()
        {
            var pids = new int[Math.Max(1024, proc_listpids(ProcUidOnly, geteuid(), null, 0) / sizeof(int) + 256)];
            return pids.Take(Math.Max(0, proc_listpids(ProcUidOnly, geteuid(), pids, pids.Length * sizeof(int)) / sizeof(int)));
        }

        protected override (int, long, bool, string)? Stat(int pid)
        {
            // struct proc_bsdinfo: status @4, pid @12, ppid @16, comm[16] @48, name[32] @64, start seconds @120, microseconds @128.
            var info = new byte[BsdInfoSize];
            if (proc_pidinfo(pid, ProcPidTbsdInfo, 0, info, info.Length) != info.Length || BitConverter.ToInt32(info, 12) != pid) return null;
            var name = Split(info.AsSpan(64, 32)).FirstOrDefault() ?? Split(info.AsSpan(48, 16)).FirstOrDefault() ?? "";
            return (BitConverter.ToInt32(info, 16), BitConverter.ToInt64(info, 120) * 1_000_000 + BitConverter.ToInt64(info, 128),
                BitConverter.ToUInt32(info, 4) != Zombie, name);
        }

        protected override (IReadOnlyList<string>, IReadOnlyList<string>?) Strings(int pid)
        {
            // KERN_PROCARGS2: int argc, the executable path, padding, argc arguments, then the environment. The kernel
            // leaves the environment out for Apple's own programs (/bin/sh, /bin/sleep).
            int[] name = [1, 49, pid];
            nuint size = 0;
            if (sysctl(name, 3, null, ref size, 0, 0) != 0 || size == 0) return ([], null);
            var buffer = new byte[size];
            if (sysctl(name, 3, buffer, ref size, 0, 0) != 0 || size <= sizeof(int)) return ([], null);
            var text = buffer.AsSpan(sizeof(int), (int)size - sizeof(int));
            text = text[Math.Max(0, text.IndexOf((byte)0))..].TrimStart((byte)0);
            var arguments = new List<string>();
            for (var left = BitConverter.ToInt32(buffer, 0); left > 0 && text.Length > 0; left--)
            {
                // An empty argument counts too, or the first variable would pass for an argument.
                var end = text.IndexOf((byte)0);
                if (end < 0) end = text.Length;
                arguments.Add(Encoding.UTF8.GetString(text[..end]));
                text = text[Math.Min(end + 1, text.Length)..];
            }
            return (arguments, Split(text));
        }

        internal override string? PipeRead(int descriptor) => Pipe(Environment.ProcessId, descriptor, PipeHandle);

        internal override IReadOnlyList<int> Writes(int pid, IReadOnlyCollection<string> pipes)
        {
            // struct proc_fdinfo: descriptor @0, type @4. The far end of a writer is the end this tool reads.
            var size = proc_pidinfo(pid, ProcPidListFds, 0, null, 0);
            if (size <= 0) return [];
            var list = new byte[size + 256];
            size = proc_pidinfo(pid, ProcPidListFds, 0, list, list.Length);
            var writes = new List<int>();
            for (var at = 0; at + 8 <= size; at += 8)
            {
                var descriptor = BitConverter.ToInt32(list, at);
                if (BitConverter.ToInt32(list, at + 4) == FdTypePipe && Pipe(pid, descriptor, PipePeer) is { } pipe && pipes.Contains(pipe))
                    writes.Add(descriptor);
            }
            return writes;
        }

        // struct pipe_fdinfo: this end's handle @160, the other end's @168.
        private static string? Pipe(int pid, int descriptor, int end)
        {
            var info = new byte[PipeFdInfoSize];
            return proc_pidfdinfo(pid, descriptor, ProcPidFdPipeInfo, info, info.Length) == info.Length
                && BitConverter.ToUInt64(info, end) is not 0 and var handle ? handle.ToString("x", CultureInfo.InvariantCulture) : null;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd { public int Descriptor; public short Events, Returned; }

    // <asm-generic/unistd.h>: the same numbers on x86-64 and arm64.
    private const int PidFdSendSignal = 424, PidFdOpen = 434;

    [DllImport("libc")] private static extern nint syscall(nint number, nint first, nint second, nint third, nint fourth);
    [DllImport("libc")] private static extern int kill(int pid, int signal);
    [DllImport("libc")] private static extern int close(int descriptor);
    [DllImport("libc")] private static extern int poll(ref PollFd descriptors, nuint count, int timeout);
    [DllImport("libc")] private static extern int fcntl(int descriptor, int command);
    [DllImport("libc")] private static extern uint geteuid();
    [DllImport("libc")] private static extern int sysctl(int[] name, uint nameLength, byte[]? value, ref nuint length, nint newValue, nuint newLength);
    [DllImport("libproc")] private static extern int proc_listpids(uint type, uint typeInfo, int[]? buffer, int size);
    [DllImport("libproc")] private static extern int proc_pidinfo(int pid, int flavor, ulong argument, byte[]? buffer, int size);
    [DllImport("libproc")] private static extern int proc_pidfdinfo(int pid, int descriptor, int flavor, byte[] buffer, int size);
}
