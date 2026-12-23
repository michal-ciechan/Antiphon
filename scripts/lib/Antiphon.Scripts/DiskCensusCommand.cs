#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Antiphon.Scripts
{
    internal static class DiskCensusProbe
    {
        internal static (string Path, string CallerPid, string Mode) StartArguments(string path, int callerPid) =>
            (path, callerPid.ToString(CultureInfo.InvariantCulture), "0");
    }

    // A mountinfo root is a path on the filesystem, never a path to open in this namespace.
    internal sealed class DiskCensusMount(string path, string point, ulong device)
    {
        private string? _root;
        private bool _seen;
        private bool _conflict;

        internal bool IsExactMount { get; private set; } = path == point;

        // A malformed inventory invalidates the whole pass. A missing projection only
        // matters when that mapping is needed for admission.
        internal static (string? Temp, string? Work, HashSet<string> Nested)? Project(
            IEnumerable<string> lines, DiskCensusMount temp, DiskCensusMount work)
        {
            var nested = new HashSet<string>(StringComparer.Ordinal);
            foreach (var line in lines)
            {
                // Six mandatory fields, optional tags, then "- type source options".
                // An optional tag such as shared:7 cannot stand in for mount options.
                var fields = line.Split(' ');
                if (fields.Length < 10 || Array.IndexOf(fields, "-") != fields.Length - 4 || Array.IndexOf(fields, "") >= 0
                    || !Number(fields[0]) || !Number(fields[1])
                    || fields[2].Split(':') is not [var major, var minor] || !Number(major) || !Number(minor)
                    || fields[5].Split(',', 2)[0] is not ("rw" or "ro")
                    || DecodePath(fields[3]) is not { } root || DecodePath(fields[4]) is not { } mount)
                    return null;
                temp.Observe(mount, fields[2], root, nested);
                work.Observe(mount, fields[2], root, nested);
            }
            return (temp.Projection(), work.Projection(), nested);

            static bool Number(string value) => uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _);
        }

        private void Observe(string mount, string mountedDevice, string root, HashSet<string> nested)
        {
            if (DiskCensus.Below(mount, path))
                nested.Add(mount);
            else if (mount == point)
            {
                if (_seen) _conflict = true;
                _seen = true;
                if (mountedDevice == DeviceNumber(device)) _root = root;
            }
            else if (mount == path)
            {
                IsExactMount = true;
                _conflict = true; // The cached boundary was only an ancestor.
            }
            else if (mount.Length > point.Length && DiskCensus.Below(path, mount))
                _conflict = true; // A deeper point disagrees with the observed boundary.
        }

        private string? Projection()
        {
            if (_conflict || _root == null) return null;
            if (path == point) return _root;
            var suffix = point == "/" ? path : path[point.Length..];
            return _root == "/" ? suffix : _root + suffix;
        }

        private static string DeviceNumber(ulong device)
        {
            // Linux dev_t splits the low 8 minor and low 12 major bits from their high bits.
            var major = ((device >> 8) & 0xfff) | ((device >> 32) & 0xfffff000);
            var minor = (device & 0xff) | ((device >> 12) & 0xffffff00);
            return string.Create(CultureInfo.InvariantCulture, $"{major}:{minor}");
        }

        private static string? DecodePath(string raw)
        {
            if (raw == "/") return raw;
            if (!raw.StartsWith('/') || raw.Contains('\uFFFD')) return null;
            if (raw.Contains('\\'))
            {
                var decoded = new StringBuilder(raw.Length);
                for (var i = 0; i < raw.Length; i++)
                {
                    if (raw[i] != '\\') decoded.Append(raw[i]);
                    else
                    {
                        if (i + 3 >= raw.Length) return null;
                        switch (raw.Substring(i + 1, 3))
                        {
                            case "040": decoded.Append(' '); break;
                            case "134": decoded.Append('\\'); break;
                            default: return null; // Includes escaped tabs and newlines.
                        }
                        i += 3;
                    }
                }
                raw = decoded.ToString();
            }
            return Array.TrueForAll(raw[1..].Split('/'), DiskCensus.SafeName) ? raw : null;
        }
    }

    /// <summary>
    /// argv, holder-probe process, report text and the stdout path list for disk-census.
    /// </summary>
    internal static class DiskCensusCommand
    {
        internal const string Name = "disk-census";
        internal const string Usage = "disk-census --root <dir> --temp <dir> [--probe <path>] [--proof <file>] [--report <new-file>]";

        private const string DefaultRoot = "/work";
        private const string DefaultTemp = "/tmp";
        private const string DefaultProbe = "/usr/local/lib/antiphon-workspace-holder-probe";
        private const int ExpectedUid = 1654;
        private const int UsageExit = 2;

        internal static int Run(string[] args)
        {
            var root = DefaultRoot;
            var temp = DefaultTemp;
            var probe = DefaultProbe;
            string? proofFile = null;
            string? reportFile = null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 1; index < args.Length; index++)
            {
                var flag = args[index];
                if (flag is not ("--root" or "--temp" or "--probe" or "--proof" or "--report"))
                    return UsageError();
                if (!seen.Add(flag) || index + 1 >= args.Length)
                    return UsageError();
                var value = args[++index];
                if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
                    return UsageError();
                switch (flag)
                {
                    case "--root": root = value; break;
                    case "--temp": temp = value; break;
                    case "--probe": probe = value; break;
                    case "--proof": proofFile = value; break;
                    default: reportFile = value; break;
                }
            }

            IReadOnlyList<string> proof;
            StreamWriter? owned = null;
            try
            {
                proof = proofFile is null ? Array.Empty<string>() : File.ReadAllLines(proofFile);
                if (reportFile is not null)
                {
                    // Check ancestors from the root down before opening a fresh leaf.
                    var file = new FileInfo(reportFile);
                    var parents = new Stack<DirectoryInfo>();
                    for (var parent = file.Directory; parent != null; parent = parent.Parent)
                        parents.Push(parent);
                    foreach (var parent in parents)
                        if ((parent.Attributes & FileAttributes.ReparsePoint) != 0)
                            return UsageError();
                    owned = new StreamWriter(file.Open(FileMode.CreateNew, FileAccess.Write, FileShare.Read));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return UsageError();
            }

            using (owned)
                return Execute(new LinuxDiskCensusIo(), TimeProvider.System, target => ObserveProbe(probe, target), ExpectedUid,
                    DiskCensusLimits.Production, root, temp, proof, Console.Out, owned ?? Console.Error);
        }

        internal static int Execute(
            DiskCensusIo io,
            TimeProvider clock,
            Func<string, DiskCensusObservation> probe,
            int expectedUid,
            DiskCensusLimits limits,
            string root,
            string temp,
            IReadOnlyList<string> proofLines,
            TextWriter stdout,
            TextWriter report)
        {
            var result = DiskCensus.Classify(io, clock, probe, expectedUid, limits, root, temp, proofLines);
            report.Write("complete=");
            report.Write(result.Complete ? "true" : "false");
            report.Write('\n');
            foreach (var line in result.Verdicts)
            {
                report.Write(line);
                report.Write('\n');
            }
            if (result.Complete)
            {
                foreach (var path in result.EligiblePaths)
                {
                    stdout.Write(path);
                    stdout.Write('\n');
                }
            }
            return result.Complete ? 0 : 1;
        }

        private static int UsageError()
        {
            Console.Error.WriteLine("usage: antiphon-scripts " + Usage);
            return UsageExit;
        }

        private static DiskCensusObservation ObserveProbe(string probePath, string target)
        {
            if (string.IsNullOrWhiteSpace(probePath) || !File.Exists(probePath))
                return new DiskCensusObservation { PathExisted = false, Stdout = "" };
            var arguments = DiskCensusProbe.StartArguments(target, Environment.ProcessId);
            var start = new ProcessStartInfo(probePath)
            {
                WorkingDirectory = "/",
                UseShellExecute = false,
                RedirectStandardOutput = true,
            };
            start.ArgumentList.Add(arguments.Path);
            start.ArgumentList.Add(arguments.CallerPid);
            start.ArgumentList.Add(arguments.Mode);
            try
            {
                using var process = Process.Start(start);
                if (process is null)
                    return new DiskCensusObservation { PathExisted = true, ExitCode = 1, Stdout = "" };
                var stdout = process.StandardOutput.ReadToEndAsync();
                if (!process.WaitForExit(5000))
                {
                    try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    process.WaitForExit(1000);
                    return new DiskCensusObservation { PathExisted = true, TimedOut = true, Stdout = "" };
                }
                return new DiskCensusObservation
                {
                    PathExisted = true,
                    ExitCode = process.ExitCode,
                    Stdout = stdout.GetAwaiter().GetResult() ?? "",
                };
            }
            catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
            {
                return new DiskCensusObservation { PathExisted = true, ExitCode = 1, Stdout = "" };
            }
        }

        private sealed class LinuxDiskCensusIo : DiskCensusIo
        {
            private const uint FormatMask = 0xF000;
            private const uint FormatDirectory = 0x4000;
            private const uint FormatFile = 0x8000;
            private const uint FormatLink = 0xA000;

            // Bind mounts can have the same device as their parent. Capture mount paths once.
            private readonly Lazy<HashSet<string>> _mounts = new(() =>
            {
                var mounts = new HashSet<string>(StringComparer.Ordinal);
                foreach (var drive in DriveInfo.GetDrives()) mounts.Add(drive.Name);
                return mounts;
            });

            public IEnumerable<string> ReadMountInfo() => File.ReadLines("/proc/self/mountinfo");

            public DiskCensusNode Stat(string path)
            {
                if (LStat(path, out var stat) != 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == 2)
                        return new DiskCensusNode(DiskCensusKind.Absent, 0, default, null);
                    throw new IOException("unreadable stat " + error.ToString(CultureInfo.InvariantCulture));
                }
                var format = stat.Mode & FormatMask;
                var kind = format switch
                {
                    FormatDirectory => DiskCensusKind.Directory,
                    FormatFile => DiskCensusKind.File,
                    FormatLink => DiskCensusKind.Symlink,
                    _ => DiskCensusKind.Other,
                };
                DateTime written;
                try
                {
                    written = DateTime.UnixEpoch.AddSeconds(stat.MtimeSeconds).AddTicks((stat.MtimeNanoseconds + 99) / 100);
                }
                catch (ArgumentOutOfRangeException ex)
                {
                    throw new IOException("unreadable stat time", ex);
                }
                return new DiskCensusNode(kind, unchecked((int)stat.Uid), DateTime.SpecifyKind(written, DateTimeKind.Utc), null,
                    kind == DiskCensusKind.File ? stat.Size : 0, stat.Device) { Inode = stat.Inode, MountPoint = _mounts.Value.Contains(path) };
            }

            public IEnumerable<string> ListChildren(string path)
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(path))
                    yield return Path.GetFileName(entry);
            }

            [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
            private static extern int LStat(string path, out LinuxStat stat);

            [StructLayout(LayoutKind.Explicit, Size = 144)]
            private struct LinuxStat
            {
                [FieldOffset(0)] public ulong Device;
                [FieldOffset(8)] public ulong Inode;
                [FieldOffset(24)] public uint Mode;
                [FieldOffset(28)] public uint Uid;
                [FieldOffset(48)] public long Size;
                [FieldOffset(88)] public long MtimeSeconds;
                [FieldOffset(96)] public long MtimeNanoseconds;
            }
        }
    }
}
