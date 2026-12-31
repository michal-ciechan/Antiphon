using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Antiphon.SessionRunner;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.Server.Infrastructure.Git;

internal static class WindowsIndexTree
{
    private static string Name(Guid id) => $@"Global\Antiphon.Index.{id:N}";

    // The gate is still waiting on stdin. It must own the sole non-inheritable
    // job handle before approval. Closing it stops even a late-spawning SDK.
    internal static void Attach(Guid id, Process gate, SafeFileHandle entryLock)
    {
        using var job = CreateJobObjectW(0, Name(id));
        const int alreadyExists = 183;
        if (job.IsInvalid || Marshal.GetLastWin32Error() == alreadyExists)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        const int extendedLimitInformation = 9;
        const uint killOnJobClose = 0x2000, sameAccess = 2;
        var limits = new ExtendedLimits { Basic = new BasicLimits { LimitFlags = killOnJobClose } };
        using var server = Process.GetCurrentProcess();
        if (!SetInformationJobObject(job, extendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>())
            || !AssignProcessToJobObject(job, gate.SafeHandle)
            || !DuplicateHandle(server.SafeHandle, job, gate.SafeHandle, out _, 0, false, sameAccess)
            // A separate, inherited lock fences any helper still unwinding or
            // launched outside the job. A holder is never authority to kill.
            || !DuplicateHandle(server.SafeHandle, entryLock, gate.SafeHandle, out _, 0, true, sameAccess))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    // A signalled gate alone does not prove job teardown. Only a missing job
    // and the last close of the SDK lock allow release, under landing.lock.
    internal static bool Joined(Guid id, string path)
    {
        if (id == Guid.Empty) return false;
        var state = RepositoryChildLock.Read(path);
        if (state == ChildLockState.Held)
            SpinWait.SpinUntil(() => (state = RepositoryChildLock.Read(path)) != ChildLockState.Held,
                OwnedProcessTree.ReapBoundMilliseconds);
        if (state != ChildLockState.Free) return false;
        const int fileNotFound = 2;
        using var job = OpenJobObjectW(4 /* JOB_OBJECT_QUERY */, false, Name(id));
        return job.IsInvalid && Marshal.GetLastWin32Error() == fileNotFound;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenJobObjectW(uint access, bool inherit, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DuplicateHandle(SafeProcessHandle sourceProcess, SafeFileHandle source,
        SafeProcessHandle targetProcess, out nint target, uint access, bool inherit, uint options);

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long ProcessTime, JobTime;
        public uint LimitFlags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimits limits, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);
}
