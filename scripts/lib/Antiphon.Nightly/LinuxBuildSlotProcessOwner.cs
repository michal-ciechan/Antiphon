using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Antiphon.Nightly
{
    /// <summary>Owns a single phase inside the dedicated test-server CLI process.</summary>
    internal static class LinuxBuildSlotProcessOwner
    {
        private const int SetChildSubreaper = 36;
        private const int GetChildSubreaper = 37;
        private const int NoHang = 1;
        private const int Exited = 4;
        private const int NoWait = 0x01000000;
        private const int NoChild = 10;
        private const int Interrupted = 4;
        private const int NoSuchProcess = 3;
        private const int SigKill = 9;

        internal static int Run(ProcessStartInfo start, CancellationToken cancellation)
        {
            // Adoption is process-wide. The dedicated serial CLI has no concurrent child launches.
            // Refuse to take responsibility for a process that was already present.
            if (ObserveChildren())
                throw new BuildSlotCleanupException("Linux process ownership requires a CLI with no existing children");
            if (ReadPrctl(GetChildSubreaper, out var original, 0, 0, 0) != 0
                || WritePrctl(SetChildSubreaper, 1, 0, 0, 0) != 0)
                throw new BuildSlotCleanupException("cannot establish Linux child ownership", new Win32Exception());

            try
            {
                using var root = Process.Start(start) ?? throw new InvalidOperationException("the command did not start");
                try
                {
                    while (!cancellation.IsCancellationRequested && !root.WaitForExit(250)) { }
                    return cancellation.IsCancellationRequested ? BuildSlot.Interrupted : root.ExitCode;
                }
                finally
                {
                    Join(root);
                }
            }
            finally
            {
                if (WritePrctl(SetChildSubreaper, (nuint)original, 0, 0, 0) != 0)
                    throw new BuildSlotCleanupException("cannot restore Linux child ownership", new Win32Exception());
            }
        }

        private static void Join(Process root)
        {
            var clock = Stopwatch.StartNew();
            try
            {
                if (!root.HasExited)
                {
                    try { root.Kill(); }
                    catch (InvalidOperationException) when (root.HasExited) { }
                }
                if (!root.WaitForExit(Remaining(clock)))
                    throw new BuildSlotCleanupException($"Linux process {root.Id} still has no confirmed exit");

                while (true)
                {
                    // A process in a different session is still reparented here. Each kill can
                    // expose another generation. ECHILD is the kernel's confirmation of emptiness.
                    var reaped = WaitPid(-1, IntPtr.Zero, NoHang);
                    var errno = Marshal.GetLastPInvokeError();
                    if (reaped == -1 && errno == NoChild) return;
                    if (reaped == -1 && errno != Interrupted)
                        throw new Win32Exception(errno, "waitpid");
                    if (Remaining(clock) == 0)
                        throw new BuildSlotCleanupException($"Linux descendants of process {root.Id} still have no confirmed exit");
                    if (reaped != 0) continue;

                    SignalAdoptedChildren();
                    Thread.Sleep(Math.Min(20, Remaining(clock)));
                }
            }
            catch (Exception e) when (e is Win32Exception || e is IOException || e is UnauthorizedAccessException || e is InvalidOperationException)
            {
                throw new BuildSlotCleanupException($"cannot verify Linux process cleanup for pid {root.Id}", e);
            }
        }

        private static int Remaining(Stopwatch clock) =>
            Math.Max(0, BuildSlotProcesses.CleanupMilliseconds - (int)clock.ElapsedMilliseconds);

        private static bool ObserveChildren()
        {
            while (true)
            {
                if (WaitId(0, 0, out _, Exited | NoHang | NoWait) == 0) return true;
                var errno = Marshal.GetLastPInvokeError();
                if (errno == NoChild) return false;
                if (errno != Interrupted)
                    throw new BuildSlotCleanupException("cannot verify initial Linux child ownership", new Win32Exception(errno));
            }
        }

        private static void SignalAdoptedChildren()
        {
            foreach (var task in Directory.EnumerateDirectories("/proc/self/task"))
            {
                string children;
                try { children = File.ReadAllText(Path.Combine(task, "children")); }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }

                foreach (var entry in children.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!int.TryParse(entry, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) || pid <= 1)
                        throw new IOException("invalid adopted Linux child identity");
                    // Only our own unreaped direct children are listed. Their PIDs cannot be
                    // reused before the next waitpid. A partial list cannot establish completion.
                    if (Kill(pid, SigKill) != 0 && Marshal.GetLastPInvokeError() != NoSuchProcess)
                        throw new Win32Exception(Marshal.GetLastPInvokeError(), $"kill adopted pid {pid}");
                }
            }
        }

        [StructLayout(LayoutKind.Sequential, Size = 128)]
        private struct SignalInfo { public int Signal; }

        [DllImport("libc", EntryPoint = "prctl", SetLastError = true)]
        private static extern int ReadPrctl(int option, out int value, nuint arg3, nuint arg4, nuint arg5);

        [DllImport("libc", EntryPoint = "prctl", SetLastError = true)]
        private static extern int WritePrctl(int option, nuint value, nuint arg3, nuint arg4, nuint arg5);

        [DllImport("libc", EntryPoint = "waitid", SetLastError = true)]
        private static extern int WaitId(int type, int id, out SignalInfo info, int options);

        [DllImport("libc", EntryPoint = "waitpid", SetLastError = true)]
        private static extern int WaitPid(int pid, IntPtr status, int options);

        [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
        private static extern int Kill(int pid, int signal);
    }
}
