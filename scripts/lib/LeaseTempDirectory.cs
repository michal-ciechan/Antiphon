#nullable disable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace Antiphon.Build
{
    // CARD-1981. A Linux build lease gets a private TMPDIR so the SDK's empty
    // six-character directory is created there and removed with the lease.
    // Windows keeps its own TEMP. The leak was observed on Linux only.
    // A lease goes when its handle is disposed, when its process exits without that (.NET 9 exits so on SIGTERM; .NET 10
    // ends without ProcessExit, so there this class watches SIGTERM itself; an owner that also wants SIGINT registers for
    // it), or, for a process killed outright, when its killer calls RemoveOwnedBy: the marker names the owner's pid. At
    // process exit the children that still use the lease are killed first.
    public static class LeaseTempDirectory
    {
        public static readonly AsyncLocal<string> Ambient = new AsyncLocal<string>();
        private static readonly Regex OwnedPath = new Regex("^/tmp/aslot-[0-9a-f]{8}\\z", RegexOptions.CultureInvariant);
        internal static readonly ConcurrentDictionary<LeaseTempHandle, byte> Live = new ConcurrentDictionary<LeaseTempHandle, byte>();

        // Held for the life of the process: a collected registration stops watching.
        private static readonly IDisposable Termination;

        static LeaseTempDirectory()
        {
            AppDomain.CurrentDomain.ProcessExit += (sender, e) => RemoveLive();
            // .NET 10 calls the newest handler first: an owner that ends its children in its own order calls Watch before it
            // registers, runs before this one and cancels the signal.
            if (OperatingSystem.IsLinux() && Environment.Version.Major >= 10)
                Termination = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context => { if (!context.Cancel) RemoveLive(); });
        }

        /// <summary>For an owner that handles SIGTERM itself: call it before registering, so that the owner's handler runs first.</summary>
        public static void Watch()
        {
        }

        private static void RemoveLive()
        {
            foreach (var handle in Live.Keys)
            {
                KillUsers(handle.DirectoryPath);
                handle.Dispose();
            }
        }

        public static LeaseTempHandle TryCreate()
        {
            if (!OperatingSystem.IsLinux())
                return null;
            try
            {
                for (var attempt = 0; attempt < 8; attempt++)
                {
                    var path = "/tmp/aslot-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    if (!OwnedPath.IsMatch(path) || Directory.Exists(path) || File.Exists(path))
                        continue;
                    Directory.CreateDirectory(path);
                    try
                    {
                        File.SetUnixFileMode(path, (UnixFileMode)0x1C0);
                        var token = Guid.NewGuid().ToString("N") + OwnerSuffix(Environment.ProcessId);
                        var marker = path + "/.lease";
                        File.WriteAllText(marker, token);
                        File.SetUnixFileMode(marker, (UnixFileMode)0x180);
                        LinuxStat id;
                        if (!TryStat(path, out id) || id.IsSymlink || !id.IsDirectory)
                        {
                            Abandon(path);
                            continue;
                        }
                        var handle = new LeaseTempHandle(path, token, id, StartTicks());
                        Live.TryAdd(handle, 0);
                        return handle;
                    }
                    catch (Exception)
                    {
                        Abandon(path);
                    }
                }
            }
            catch (Exception)
            {
            }
            return null;
        }

        // Removes the leases of a process the caller has seen exit. Without it a killed owner leaves them for good.
        public static void RemoveOwnedBy(int pid)
        {
            if (!OperatingSystem.IsLinux())
                return;
            try
            {
                foreach (var path in Directory.EnumerateDirectories("/tmp", "aslot-*"))
                {
                    LinuxStat id;
                    var marker = path + "/.lease";
                    if (!OwnedPath.IsMatch(path) || !File.Exists(marker) || !TryStat(path, out id))
                        continue;
                    string token;
                    try { token = File.ReadAllText(marker); }
                    catch (Exception) { continue; }
                    if (token.EndsWith(OwnerSuffix(pid), StringComparison.Ordinal))
                        BestEffortRemove(path, token, id);
                }
            }
            catch (Exception)
            {
            }
        }

        // Kills every process started with this TMPDIR. A few passes: a child may start another while the first one runs.
        private static void KillUsers(string path)
        {
            var variable = "TMPDIR=" + path;
            var found = true;
            for (var pass = 0; found && pass < 5; pass++)
            {
                found = false;
                foreach (var entry in Directory.EnumerateDirectories("/proc"))
                {
                    int pid;
                    if (!int.TryParse(Path.GetFileName(entry), out pid) || pid == Environment.ProcessId)
                        continue;
                    try
                    {
                        if (Array.IndexOf(File.ReadAllText(entry + "/environ").Split('\0'), variable) < 0)
                            continue;
                        found = true;
                        using (var user = Process.GetProcessById(pid))
                        {
                            user.Kill();
                            user.WaitForExit(2000);
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        private static string OwnerSuffix(int pid) => " " + pid.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // Linux stat field 22 counts clock ticks since boot. Use the same clock for the
        // lease so even a surviving process from an earlier use of this path is excluded.
        [DllImport("libc", EntryPoint = "sysconf")]
        private static extern long Sysconf(int name);

        private static long StartTicks()
        {
            try
            {
                var hz = Sysconf(2); // _SC_CLK_TCK
                var uptime = File.ReadAllText("/proc/uptime").Split(' ')[0];
                if (hz > 0)
                    return (long)(decimal.Parse(uptime, CultureInfo.InvariantCulture) * hz);
            }
            catch (Exception) { }
            return 0;
        }

        private static (int Parent, long Start) Identity(int pid)
        {
            var stat = File.ReadAllText("/proc/" + pid + "/stat");
            // The command (field 2) may itself contain spaces and parentheses.
            var fields = stat.Substring(stat.LastIndexOf(')') + 2).Split(' ');
            return (int.Parse(fields[1], CultureInfo.InvariantCulture), long.Parse(fields[19], CultureInfo.InvariantCulture));
        }

        // CARD-0873. A killed test can leave a detached host. Snapshot parentage before
        // signalling anything. Kill(true) would also reach children with a different TMPDIR.
        private static void KillPtyHosts(string path, long leaseStart)
        {
            var users = new List<(int Pid, int Parent, long Start, bool Host)>();
            var variable = "TMPDIR=" + path;
            foreach (var entry in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(entry), out var pid) || pid == Environment.ProcessId)
                    continue;
                try
                {
                    var (parent, start) = Identity(pid);
                    if (start < leaseStart)
                        continue;
                    var args = File.ReadAllText(entry + "/cmdline").Split('\0');
                    if (args.Any(arg => Path.GetFileName(arg) is "MSBuild.dll" or "VBCSCompiler.dll" or "MSBuild" or "VBCSCompiler"))
                        continue;
                    users.Add((pid, parent, start, Path.GetFileName(args[0]) == "Antiphon.PtyHost"));
                }
                catch (Exception) { } // Exited or unreadable.
            }

            var children = users.ToLookup(user => user.Parent);
            foreach (var host in users.Where(user => user.Host))
                Stop(host.Pid, host.Start);

            void Stop(int pid, long start)
            {
                try
                {
                    if (Array.IndexOf(File.ReadAllText("/proc/" + pid + "/environ").Split('\0'), variable) < 0)
                        return;
                    foreach (var child in children[pid])
                        if (!child.Host && child.Start >= start)
                            Stop(child.Pid, child.Start);

                    using var process = Process.GetProcessById(pid);
                    if (Identity(pid).Start != start)
                        return; // PID recycled since the snapshot.
                    process.Kill();
                    process.WaitForExit(2000);
                }
                catch (Exception) { }
            }
        }

        // Removes a directory this process just created and has not published.
        // A path statx cannot identify is left in place. A symlink is left in place,
        // including its target.
        private static void Abandon(string path)
        {
            try
            {
                if (path == null || !OwnedPath.IsMatch(path))
                    return;
                LinuxStat now;
                if (!TryStat(path, out now) || now.IsSymlink || !now.IsDirectory)
                    return;
                var markerPath = path + "/.lease";
                LinuxStat marker;
                if (TryStat(markerPath, out marker))
                {
                    if (marker.IsSymlink || marker.IsDirectory)
                        return;
                    File.Delete(markerPath);
                }
                Directory.Delete(path, false);
            }
            catch (Exception)
            {
            }
        }

        internal static void BestEffortRemove(string path, string token, LinuxStat created, long leaseStart = 0)
        {
            try
            {
                if (path == null || token == null || !OwnedPath.IsMatch(path))
                    return;
                LinuxStat now;
                if (!TryStat(path, out now) || now.IsSymlink || !now.IsDirectory)
                    return;
                if (now.Ino != created.Ino || now.DevMajor != created.DevMajor || now.DevMinor != created.DevMinor)
                    return;
                var markerPath = path + "/.lease";
                LinuxStat marker;
                if (!TryStat(markerPath, out marker) || marker.IsSymlink || marker.IsDirectory)
                    return;
                if (File.ReadAllText(markerPath) != token)
                    return;
                if (leaseStart > 0)
                    KillPtyHosts(path, leaseStart);
                RemoveChildren(path);
                Directory.Delete(path, false);
            }
            catch (Exception)
            {
            }
        }

        private static void RemoveChildren(string path)
        {
            foreach (var child in Directory.EnumerateFileSystemEntries(path))
            {
                LinuxStat stat;
                if (!TryStat(child, out stat))
                    continue;
                if (stat.IsSymlink)
                {
                    try { File.Delete(child); } catch (Exception) { }
                    continue;
                }
                if (stat.IsDirectory)
                {
                    RemoveChildren(child);
                    try { Directory.Delete(child, false); } catch (Exception) { }
                    continue;
                }
                try { File.Delete(child); } catch (Exception) { }
            }
        }

        internal static bool TryStat(string path, out LinuxStat stat)
        {
            stat = new LinuxStat();
            if (!OperatingSystem.IsLinux())
                return false;
            LinuxStatx raw;
            if (Statx(-100, path, 0x100, 0x103, out raw) != 0 || (raw.Mask & 0x101) != 0x101)
                return false;
            var type = raw.Mode & 0xF000;
            stat = new LinuxStat
            {
                Ino = raw.Ino,
                DevMajor = raw.DevMajor,
                DevMinor = raw.DevMinor,
                IsDirectory = type == 0x4000,
                IsSymlink = type == 0xA000,
            };
            return true;
        }

        [StructLayout(LayoutKind.Explicit, Size = 256)]
        private struct LinuxStatx
        {
            [FieldOffset(0)] public uint Mask;
            [FieldOffset(28)] public ushort Mode;
            [FieldOffset(32)] public ulong Ino;
            [FieldOffset(136)] public uint DevMajor;
            [FieldOffset(140)] public uint DevMinor;
        }

        [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
        private static extern int Statx(int fd, string path, int flags, uint mask, out LinuxStatx stat);

        internal struct LinuxStat
        {
            public ulong Ino;
            public uint DevMajor;
            public uint DevMinor;
            public bool IsDirectory;
            public bool IsSymlink;
        }
    }

    public sealed class LeaseTempHandle : IDisposable
    {
        private readonly string _token;
        private readonly LeaseTempDirectory.LinuxStat _created;
        private readonly long _leaseStart;
        private int _disposed;

        internal LeaseTempHandle(string path, string token, LeaseTempDirectory.LinuxStat created, long leaseStart)
        {
            DirectoryPath = path;
            _token = token;
            _created = created;
            _leaseStart = leaseStart;
        }

        public string DirectoryPath { get; private set; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            LeaseTempDirectory.Live.TryRemove(this, out _);
            LeaseTempDirectory.BestEffortRemove(DirectoryPath, _token, _created, _leaseStart);
        }
    }
}
