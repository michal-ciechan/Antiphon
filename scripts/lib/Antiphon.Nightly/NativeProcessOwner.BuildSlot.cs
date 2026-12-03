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
            var assigned = false;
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
                var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
                Check(CreateProcessW(start.FileName, command, IntPtr.Zero, IntPtr.Zero, true,
                    CreateSuspended | CreateUnicodeEnvironment, environment,
                    string.IsNullOrEmpty(start.WorkingDirectory) ? null : start.WorkingDirectory, ref startup, out var info),
                    "CreateProcess suspended");
                root = info.Process;
                thread = info.Thread;
                uint packageLength = 0;
                if (GetPackageFullName(root, ref packageLength, null) != 15700)
                    throw new InvalidOperationException("build-slot job custody requires an unpackaged executable");
                Check(AssignProcessToJobObject(job, root), "AssignProcessToJobObject");
                assigned = true;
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
                    if (root != IntPtr.Zero) JoinBuildSlotPhase(job, root, assigned);
                }
                finally
                {
                    Close(ref job);
                    Close(ref root);
                    Close(ref thread);
                    if (environment != IntPtr.Zero) Marshal.ZeroFreeGlobalAllocUnicode(environment);
                }
            }
        }

        private static void JoinBuildSlotPhase(IntPtr job, IntPtr root, bool assigned)
        {
            var clock = Stopwatch.StartNew();
            try
            {
                if (assigned)
                {
                    if (Count(job) != 0)
                        Check(TerminateJobObject(job, 1) || Count(job) == 0, "TerminateJobObject");
                }
                else
                {
                    // An unassigned root is still suspended and could never have spawned a child.
                    Check(TerminateProcess(root, 1) || RootExited(root), "TerminateProcess");
                }

                while (!RootExited(root) || (assigned && Count(job) != 0))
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
