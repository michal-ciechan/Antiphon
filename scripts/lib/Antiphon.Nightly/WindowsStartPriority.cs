// CARD-2895: CPU class, I/O priority and page priority are inherited from the parent at CreateProcess.
// A priority-class creation flag sets only the CPU class (measured on this host: a NORMAL_PRIORITY_CLASS
// child of a BelowNormal parent is born Normal with the parent's low I/O and page priority). The parent is
// therefore set to all three before the start. Borrow puts the same three back afterwards, because
// SetPriorityClass does not restore I/O or page priority. Production is Normal (I/O 2, page 5). A build or
// test child is BelowNormal (I/O 1, page 2), which is what a task born at the scheduler default 7 carries.
// ASCII only.
#nullable disable
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Antiphon.Nightly
{
    /// <summary>Windows start priority for a production process, and for a build or test child.</summary>
    public static class WindowsStartPriority
    {
        /// <summary>
        /// ITaskSettings.Priority for the AppHost and session-runner tasks. 5 is NORMAL_PRIORITY_CLASS
        /// (the band is 4-6) and, at process creation, normal I/O and page priority.
        /// </summary>
        public const int ProductionTaskPriority = 5;

        // NtQueryInformationProcess / NtSetInformationProcess information classes.
        private const int IoInformation = 33;
        private const int PageInformation = 39;
        private const int BelowNormalIo = 1;
        private const int NormalIo = 2;
        private const int BelowNormalPage = 2;
        private const int NormalPage = 5;

        /// <summary>One process's CPU class, I/O priority and page priority.</summary>
        public readonly struct Snapshot
        {
            /// <summary>The three values read from one process.</summary>
            public Snapshot(ProcessPriorityClass priorityClass, int ioPriority, int pagePriority)
            {
                PriorityClass = priorityClass;
                IoPriority = ioPriority;
                PagePriority = pagePriority;
            }

            /// <summary>The CPU priority class.</summary>
            public ProcessPriorityClass PriorityClass { get; }

            /// <summary>The I/O priority (0 very low, 1 low, 2 normal).</summary>
            public int IoPriority { get; }

            /// <summary>The memory page priority.</summary>
            public int PagePriority { get; }
        }

        /// <summary>Reads the CPU class, I/O priority and page priority of a process. Windows only.</summary>
        public static Snapshot Read(Process process)
        {
            if (process == null) throw new ArgumentNullException(nameof(process));
            if (!OperatingSystem.IsWindows()) throw new NotSupportedException("priority class, I/O priority and page priority are Windows process attributes");
            return new Snapshot(process.PriorityClass, Query(process, IoInformation), Query(process, PageInformation));
        }

        /// <summary>
        /// Sets this process to the CPU class and the I/O and page priority that go with it. BelowNormal and Idle
        /// get low I/O and page priority; every other class gets normal I/O and page priority. No-op off Windows.
        /// A failure to set one of the three leaves the process as far as the call got.
        /// </summary>
        public static void Apply(ProcessPriorityClass priority)
        {
            if (!OperatingSystem.IsWindows()) return;
            try
            {
                using var process = Process.GetCurrentProcess();
                process.PriorityClass = priority;
                int io;
                int page;
                if (priority == ProcessPriorityClass.BelowNormal || priority == ProcessPriorityClass.Idle)
                {
                    io = BelowNormalIo;
                    page = BelowNormalPage;
                }
                else
                {
                    io = NormalIo;
                    page = NormalPage;
                }
                Set(process, IoInformation, io);
                Set(process, PageInformation, page);
            }
            catch (Exception e) when (e is InvalidOperationException || e is Win32Exception || e is NotSupportedException)
            {
            }
        }

        /// <summary>
        /// Sets this process for the lifetime of the returned value, then puts the CPU class, I/O priority and page
        /// priority back to the values read on entry. Off Windows, or when those values cannot be read, the return
        /// changes nothing.
        /// </summary>
        public static IDisposable Borrow(ProcessPriorityClass priority)
        {
            if (!OperatingSystem.IsWindows()) return Noop.Instance;
            ProcessPriorityClass savedClass;
            int savedIo;
            int savedPage;
            try
            {
                using var process = Process.GetCurrentProcess();
                savedClass = process.PriorityClass;
                savedIo = Query(process, IoInformation);
                savedPage = Query(process, PageInformation);
            }
            catch (Exception e) when (e is InvalidOperationException || e is Win32Exception || e is NotSupportedException)
            {
                return Noop.Instance;
            }
            Apply(priority);
            return new Restore(savedClass, savedIo, savedPage);
        }

        private static int Query(Process process, int informationClass)
        {
            int returned;
            var status = NtQueryInformationProcess(process.Handle, informationClass, out var value, sizeof(int), out returned);
            if (status != 0) throw new Win32Exception("NtQueryInformationProcess " + informationClass.ToString(CultureInfo.InvariantCulture) + " returned " + status.ToString(CultureInfo.InvariantCulture));
            return value;
        }

        private static void Set(Process process, int informationClass, int value)
        {
            var status = NtSetInformationProcess(process.Handle, informationClass, ref value, sizeof(int));
            if (status != 0) throw new Win32Exception("NtSetInformationProcess " + informationClass.ToString(CultureInfo.InvariantCulture) + " returned " + status.ToString(CultureInfo.InvariantCulture));
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQueryInformationProcess(IntPtr process, int informationClass, out int information, int length, out int returned);

        [DllImport("ntdll.dll")]
        private static extern int NtSetInformationProcess(IntPtr process, int informationClass, ref int information, int length);

        private sealed class Restore : IDisposable
        {
            private readonly ProcessPriorityClass _class;
            private readonly int _io;
            private readonly int _page;
            private bool _disposed;

            public Restore(ProcessPriorityClass priorityClass, int io, int page)
            {
                _class = priorityClass;
                _io = io;
                _page = page;
            }

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                try
                {
                    using var process = Process.GetCurrentProcess();
                    process.PriorityClass = _class;
                    Set(process, IoInformation, _io);
                    Set(process, PageInformation, _page);
                }
                catch (Exception e) when (e is InvalidOperationException || e is Win32Exception || e is NotSupportedException)
                {
                }
            }
        }

        private sealed class Noop : IDisposable
        {
            public static readonly Noop Instance = new Noop();

            public void Dispose()
            {
            }
        }
    }
}
