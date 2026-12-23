#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;

namespace Antiphon.Scripts
{
    internal static class DiskCensusProbe
    {
        internal static (string Path, string CallerPid, string Mode) StartArguments(string path, int callerPid) =>
            (path, callerPid.ToString(CultureInfo.InvariantCulture), "0");
    }

    /// <summary>
    /// argv, holder-probe process, report text and the stdout path list for disk-census.
    /// </summary>
    internal static class DiskCensusCommand
    {
        internal const string Name = "disk-census";
        internal const string Usage = "disk-census --root <dir> --temp <dir> [--probe <path>] [--proof <file>] [--report <file>]";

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
            try
            {
                proof = proofFile is null ? Array.Empty<string>() : File.ReadAllLines(proofFile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return UsageError();
            }

            TextWriter report = Console.Error;
            StreamWriter? owned = null;
            if (reportFile is not null)
            {
                owned = new StreamWriter(new FileStream(reportFile, FileMode.Create, FileAccess.Write, FileShare.Read));
                report = owned;
            }
            try
            {
                return Execute(new LinuxDiskCensusIo(), TimeProvider.System, target => ObserveProbe(probe, target), ExpectedUid,
                    DiskCensusLimits.Production, root, temp, proof, Console.Out, report);
            }
            finally
            {
                owned?.Dispose();
            }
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
            private readonly HashSet<string> _mounts = new(StringComparer.Ordinal);
            public LinuxDiskCensusIo()
            {
                foreach (var drive in DriveInfo.GetDrives()) _mounts.Add(drive.Name);
            }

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
                    kind == DiskCensusKind.File ? stat.Size : 0, stat.Device) { Inode = stat.Inode, MountPoint = _mounts.Contains(path) };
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
