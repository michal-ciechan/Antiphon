#nullable disable

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Antiphon.Nightly
{
    public sealed partial class NativeProcessOwner
    {
        /// <summary>Shares the caller's standard handles and owns the phase in a private job until empty.</summary>
        internal static int RunBuildSlotPhase(ProcessStartInfo start, CancellationToken cancellation)
        {
            IntPtr job = IntPtr.Zero, root = IntPtr.Zero, thread = IntPtr.Zero, environment = IntPtr.Zero;
            IntPtr attributes = IntPtr.Zero, jobList = IntPtr.Zero;
            var attributesInitialized = false;
            try
            {
                job = CreateJobObjectW(IntPtr.Zero, null);
                Check(job != IntPtr.Zero, "CreateJobObject");
                var limits = new ExtendedLimits();
                limits.Basic.LimitFlags = 0x2000; // KILL_ON_JOB_CLOSE; breakaway is disabled.
                Check(SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<ExtendedLimits>()), "SetInformationJobObject");

                var entries = start.Environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(pair => pair.Key + "=" + pair.Value);
                environment = Marshal.StringToHGlobalUni(string.Join("\0", entries) + "\0");
                var command = new StringBuilder(Quote(start.FileName) + " " + string.Join(" ", start.ArgumentList.Select(Quote)));
                var size = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
                attributes = Marshal.AllocHGlobal(size);
                Check(InitializeProcThreadAttributeList(attributes, 1, 0, ref size), "InitializeProcThreadAttributeList");
                attributesInitialized = true;
                jobList = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(jobList, job);
                const int jobListAttribute = 0x0002000D; // PROC_THREAD_ATTRIBUTE_JOB_LIST (Windows 10+).
                Check(UpdateProcThreadAttribute(attributes, 0, (IntPtr)jobListAttribute, jobList, (IntPtr)IntPtr.Size,
                    IntPtr.Zero, IntPtr.Zero), "UpdateProcThreadAttribute job list");
                var startup = new StartupInfoEx
                {
                    Startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfoEx>() },
                    Attributes = attributes,
                };
                // The root belongs to the kill-on-close job even if this CLI dies inside CreateProcess.
                Check(CreateProcessW(start.FileName, command, IntPtr.Zero, IntPtr.Zero, true,
                    CreateSuspended | CreateUnicodeEnvironment | ExtendedStartupInfoPresent, environment,
                    string.IsNullOrEmpty(start.WorkingDirectory) ? null : start.WorkingDirectory, ref startup, out var info),
                    "CreateProcess in build-slot job");
                root = info.Process;
                thread = info.Thread;
                if (!cancellation.IsCancellationRequested)
                    Check(ResumeThread(thread) != uint.MaxValue, "ResumeThread");

                while (!cancellation.IsCancellationRequested)
                {
                    var wait = WaitForSingleObject(root, 250);
                    Check(wait != uint.MaxValue, "Root wait");
                    if (wait != 0) continue;
                    Check(GetExitCodeProcess(root, out var exit), "GetExitCodeProcess");
                    return unchecked((int)exit);
                }
                return BuildSlot.Interrupted;
            }
            finally
            {
                try
                {
                    if (root != IntPtr.Zero) JoinBuildSlotPhase(job, root);
                }
                finally
                {
                    Close(ref job);
                    Close(ref root);
                    Close(ref thread);
                    if (attributesInitialized) DeleteProcThreadAttributeList(attributes);
                    if (attributes != IntPtr.Zero) Marshal.FreeHGlobal(attributes);
                    if (jobList != IntPtr.Zero) Marshal.FreeHGlobal(jobList);
                    if (environment != IntPtr.Zero) Marshal.ZeroFreeGlobalAllocUnicode(environment);
                }
            }
        }

        private static void JoinBuildSlotPhase(IntPtr job, IntPtr root)
        {
            var clock = Stopwatch.StartNew();
            try
            {
                if (Count(job) != 0)
                    Check(TerminateJobObject(job, 1) || Count(job) == 0, "TerminateJobObject");
                while (!RootExited(root) || Count(job) != 0)
                {
                    if (clock.ElapsedMilliseconds >= BuildSlotProcesses.CleanupMilliseconds)
                        throw new BuildSlotCleanupException("Windows phase still has processes with no confirmed exit");
                    Thread.Sleep(20);
                }
            }
            catch (Win32Exception e)
            {
                throw new BuildSlotCleanupException("cannot verify Windows job cleanup", e);
            }
        }
    }
}
