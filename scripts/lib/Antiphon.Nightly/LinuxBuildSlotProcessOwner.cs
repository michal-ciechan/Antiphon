using System;
using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Threading;

namespace Antiphon.Nightly
{
    /// <summary>One private Linux subreaper per server-test phase.</summary>
    public static class LinuxBuildSlotProcessOwner
    {
        public const string WorkerArgument = "--internal-build-slot-phase";
        private const int NoHang = 1;
        private const int NoChild = 10;
        private const int Interrupted = 4;

        internal static int Run(ProcessStartInfo start, CancellationToken cancellation)
        {
            using var stop = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
            using var result = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
            var command = start.FileName;
            var arguments = start.ArgumentList.ToArray();
            start.ArgumentList.Clear();
            start.FileName = Environment.ProcessPath ?? throw new InvalidOperationException("cannot find the scripts CLI executable");
            if (BuildSlotCommandLine.IsDotnet(start.FileName))
                start.ArgumentList.Add(Assembly.GetEntryAssembly()?.Location
                    ?? throw new InvalidOperationException("cannot find the scripts CLI assembly"));
            start.ArgumentList.Add(WorkerArgument);
            start.ArgumentList.Add(stop.GetClientHandleAsString());
            start.ArgumentList.Add(result.GetClientHandleAsString());
            start.ArgumentList.Add(command);
            foreach (var argument in arguments) start.ArgumentList.Add(argument);

            using var worker = Process.Start(start) ?? throw new InvalidOperationException("the Linux phase worker did not start");
            stop.DisposeLocalCopyOfClientHandle();
            result.DisposeLocalCopyOfClientHandle();
            while (!cancellation.IsCancellationRequested && !worker.WaitForExit(50)) { }
            // EOF also requests cleanup if the CLI dies. Never signal a worker by a recycled PID.
            stop.Close();
            if (!worker.WaitForExit(BuildSlotProcesses.CleanupMilliseconds) || worker.ExitCode != 0)
                throw new BuildSlotCleanupException("Linux phase worker did not confirm process cleanup");
            using var reader = new BinaryReader(result);
            try { return reader.ReadInt32(); }
            catch (EndOfStreamException e)
            {
                throw new BuildSlotCleanupException("Linux phase worker returned no exit status", e);
            }
        }

        /// <summary>Entry point for a fresh worker before the CLI creates any other children.</summary>
        public static int RunWorker(string[] args)
        {
            if (!OperatingSystem.IsLinux() || Environment.ProcessId == 1 || args.Length < 4) return 1;
            try
            {
                using var stop = new AnonymousPipeClientStream(PipeDirection.In, args[1]);
                using var result = new AnonymousPipeClientStream(PipeDirection.Out, args[2]);
                var stopFd = stop.SafePipeHandle.DangerousGetHandle().ToInt32();
                Check(Fcntl(stopFd, 2, 1) == 0, "close stop pipe on exec");
                Check(Fcntl(result.SafePipeHandle.DangerousGetHandle().ToInt32(), 2, 1) == 0, "close result pipe on exec");
                // This worker cannot adopt other launches or act as PID 1. Use default SIGCHLD
                // and native waits throughout: nobody can reap a child while a signal is pending.
                Check(Signal(17, IntPtr.Zero) != new IntPtr(-1), "reset SIGCHLD");
                Check(Prctl(36, 1, 0, 0, 0) == 0, "set child subreaper");
                Check(SetSid() >= 0, "isolate phase from the CLI console signal group");

                using var writer = new BinaryWriter(result);
                writer.Write(StopRequested(stopFd) ? BuildSlot.Interrupted : RunDriver(args[3..], stopFd));
                return 0;
            }
            catch (Exception e) when (e is Win32Exception || e is IOException || e is UnauthorizedAccessException)
            {
                Console.Error.WriteLine("test-server: Linux phase worker: " + e.Message);
                return 1;
            }
        }

        private static int RunDriver(string[] arguments, int stopFd)
        {
            using var argv = new Utf8Vector(arguments);
            using var env = new Utf8Vector(Environment.GetEnvironmentVariables().Cast<DictionaryEntry>()
                .Select(pair => pair.Key + "=" + pair.Value).ToArray());
            var error = PosixSpawnPath(out var pid, arguments[0], IntPtr.Zero, IntPtr.Zero, argv.Pointer, env.Pointer);
            if (error != 0)
            {
                Console.Error.WriteLine("test-server: cannot start " + arguments[0] + ": " + new Win32Exception(error).Message);
                return 1;
            }
            try
            {
                while (!StopRequested(stopFd))
                {
                    if (Wait(pid, out var status) == pid)
                    {
                        var signal = status & 0x7f;
                        return signal != 0 ? 128 + signal : (status >> 8) & 0xff;
                    }
                    Thread.Sleep(20);
                }
                return BuildSlot.Interrupted;
            }
            finally
            {
                Join();
            }
        }

        private static void Join()
        {
            var clock = Stopwatch.StartNew();
            while (clock.ElapsedMilliseconds < BuildSlotProcesses.CleanupMilliseconds)
            {
                var reaped = Wait(-1, out _);
                if (reaped < 0) return; // ECHILD: the private worker has no descendants left.
                if (reaped > 0) continue;

                // Only this thread forks and waits. Orphaned descendants (including those in
                // other sessions) become this worker's children, never a foreign PID 1's work.
                foreach (var entry in File.ReadAllText("/proc/thread-self/children").Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!int.TryParse(entry, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid <= 1)
                        throw new IOException("invalid Linux phase child identity");
                    // waitid confirms direct parentage in this PID namespace, even if procfs
                    // is mounted from another one. Keep any zombie unreaped until after kill.
                    if (WaitId(1, pid, out _, 4 | NoHang | 0x01000000) != 0)
                    {
                        if (Marshal.GetLastPInvokeError() == NoChild) continue;
                        throw new Win32Exception();
                    }
                    if (Kill(pid, 9) != 0 && Marshal.GetLastPInvokeError() != 3)
                        throw new Win32Exception();
                }
                Thread.Sleep(20);
            }
            throw new IOException("Linux phase still has children with no confirmed exit");
        }

        private static int Wait(int pid, out int status)
        {
            int waited;
            do { waited = WaitPid(pid, out status, NoHang); }
            while (waited < 0 && Marshal.GetLastPInvokeError() == Interrupted);
            if (waited < 0 && (pid != -1 || Marshal.GetLastPInvokeError() != NoChild))
                throw new Win32Exception();
            return waited;
        }

        private static bool StopRequested(int fd)
        {
            var poll = new PollFd { Fd = fd, Events = 1 }; // POLLIN, or HUP when the owner closes the pipe.
            int ready;
            do { ready = Poll(ref poll, 1, 0); }
            while (ready < 0 && Marshal.GetLastPInvokeError() == Interrupted);
            Check(ready >= 0, "poll phase stop");
            return ready > 0;
        }

        private static void Check(bool success, string operation)
        {
            if (!success) throw new Win32Exception(Marshal.GetLastPInvokeError(), operation);
        }

        private sealed class Utf8Vector : IDisposable
        {
            public IntPtr Pointer { get; }
            private readonly IntPtr[] _strings;

            internal Utf8Vector(string[] entries)
            {
                _strings = new IntPtr[entries.Length + 1];
                Pointer = Marshal.AllocHGlobal(_strings.Length * IntPtr.Size);
                try
                {
                    for (var i = 0; i < entries.Length; i++)
                        _strings[i] = Marshal.StringToCoTaskMemUTF8(entries[i]);
                    Marshal.Copy(_strings, 0, Pointer, _strings.Length);
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            public void Dispose()
            {
                foreach (var entry in _strings) Marshal.FreeCoTaskMem(entry);
                Marshal.FreeHGlobal(Pointer);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PollFd { public int Fd; public short Events, Returned; }

        [StructLayout(LayoutKind.Sequential, Size = 128)]
        private struct SignalInfo { public int Signal; }

        [DllImport("libc", EntryPoint = "setsid", SetLastError = true)]
        private static extern int SetSid();

        [DllImport("libc", EntryPoint = "posix_spawnp")]
        private static extern int PosixSpawnPath(out int pid, [MarshalAs(UnmanagedType.LPUTF8Str)] string path,
            IntPtr actions, IntPtr attributes, IntPtr argv, IntPtr envp);

        [DllImport("libc", EntryPoint = "fcntl", SetLastError = true)]
        private static extern int Fcntl(int fd, int command, int value);

        [DllImport("libc", EntryPoint = "signal", SetLastError = true)]
        private static extern IntPtr Signal(int signal, IntPtr handler);

        [DllImport("libc", EntryPoint = "prctl", SetLastError = true)]
        private static extern int Prctl(int option, nuint value, nuint arg3, nuint arg4, nuint arg5);

        [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
        private static extern int Poll(ref PollFd fds, nuint count, int timeout);

        [DllImport("libc", EntryPoint = "waitid", SetLastError = true)]
        private static extern int WaitId(int type, int id, out SignalInfo info, int options);

        [DllImport("libc", EntryPoint = "waitpid", SetLastError = true)]
        private static extern int WaitPid(int pid, out int status, int options);

        [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
        private static extern int Kill(int pid, int signal);
    }
}
