using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.Review.Extensions.Scripts;

/// <summary>Assigns limits at process creation and passes only the three standard pipe handles.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsScriptProcess : IDisposable
{
    private readonly KernelHandle _job;
    internal Process Process { get; }
    internal Stream Input { get; }
    internal Stream Output { get; }
    internal Stream Error { get; }

    private WindowsScriptProcess(KernelHandle job, Process process, Stream input, Stream output, Stream error) =>
        (_job, Process, Input, Output, Error) = (job, process, input, output, error);

    internal static WindowsScriptProcess Start(ProcessStartInfo start, int seconds, bool restricted)
    {
        var command = new StringBuilder(string.Join(" ", start.ArgumentList.Prepend(start.FileName).Select(Quote)));
        var environment = string.Join("", start.Environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => $"{pair.Key}={pair.Value}\0")) + "\0\0";
        if (start.Environment.Any(pair => pair.Key.Contains('=') || pair.Key.Contains('\0') || pair.Value?.Contains('\0') == true))
            throw new ArgumentException("Invalid script environment.");

        var job = CreateJobObjectW(IntPtr.Zero, null);
        Stream? input = null, output = null, error = null;
        try
        {
            Check(!job.IsInvalid);
            var limits = new ExtendedLimits
            {
                Basic = new BasicLimits
                {
                    Flags = 0x2000 | 0x0200 | 0x0008 | 0x0004, // kill-on-close, job memory, active processes, job CPU time
                    ActiveProcesses = 1,
                    JobTime = TimeSpan.FromSeconds(seconds).Ticks,
                },
                JobMemory = 512 * 1024 * 1024,
            };
            Check(SetInformationJobObject(job, 9, ref limits, Marshal.SizeOf<ExtendedLimits>()));
            input = Pipe(true, out var childInput);
            using var stdin = childInput;
            output = Pipe(false, out var childOutput);
            using var stdout = childOutput;
            error = Pipe(false, out var childError);
            using var stderr = childError;
            using var attributes = new Attributes(job, stdin, stdout, stderr);
            var startup = new StartupInfoEx
            {
                Size = Marshal.SizeOf<StartupInfoEx>(),
                Flags = 0x100, // STARTF_USESTDHANDLES
                Input = stdin.DangerousGetHandle(),
                Output = stdout.DangerousGetHandle(),
                Error = stderr.DangerousGetHandle(),
                Attributes = attributes.Pointer,
            };
            const uint flags = 0x08000000 | 0x00080000 | 0x00000400 | 0x00000004;
            ProcessInformation info;
            if (restricted)
            {
                using var token = RestrictedToken();
                Check(CreateProcessAsUserW(token, start.FileName, command, IntPtr.Zero, IntPtr.Zero, true, flags,
                    environment, start.WorkingDirectory, ref startup, out info));
            }
            else
            {
                Check(CreateProcessW(start.FileName, command, IntPtr.Zero, IntPtr.Zero, true, flags,
                    environment, start.WorkingDirectory, ref startup, out info));
            }
            using var processHandle = new KernelHandle(info.Process);
            using var threadHandle = new KernelHandle(info.Thread);
            var process = Process.GetProcessById(info.ProcessId);
            try
            {
                _ = process.SafeHandle;
                Check(ResumeThread(threadHandle) != uint.MaxValue);
                return new(job, process, input, output, error);
            }
            catch { process.Dispose(); throw; }
        }
        catch
        {
            job.Dispose();
            input?.Dispose();
            output?.Dispose();
            error?.Dispose();
            throw;
        }
    }

    internal void Stop() => _job.Dispose();

    public void Dispose()
    {
        Stop();
        Process.Dispose();
        Input.Dispose();
        Output.Dispose();
        Error.Dispose();
    }

    private static string Quote(string value)
    {
        if (value.Contains('\0'))
            throw new ArgumentException("Invalid script argument.");
        var result = new StringBuilder("\"");
        var slashes = 0;
        foreach (var character in value)
        {
            if (character == '\\')
            {
                slashes++;
                continue;
            }
            result.Append('\\', character == '"' ? slashes * 2 + 1 : slashes).Append(character);
            slashes = 0;
        }
        return result.Append('\\', slashes * 2).Append('"').ToString();
    }

    private static FileStream Pipe(bool parentWrites, out SafeFileHandle child)
    {
        var security = new SecurityAttributes { Size = Marshal.SizeOf<SecurityAttributes>(), Inherit = 1 };
        Check(CreatePipe(out var read, out var write, ref security, 0));
        var readOwner = new SafeFileHandle(read, true);
        var writeOwner = new SafeFileHandle(write, true);
        try
        {
            var parent = parentWrites ? writeOwner : readOwner;
            child = parentWrites ? readOwner : writeOwner;
            Check(SetHandleInformation(parent, 1, 0));
            return new(parent, parentWrites ? FileAccess.Write : FileAccess.Read);
        }
        catch
        {
            readOwner.Dispose();
            writeOwner.Dispose();
            throw;
        }
    }

    private static SafeAccessTokenHandle RestrictedToken()
    {
        // A restricted duplicate of our own primary token can be launched without SeAssignPrimaryTokenPrivilege.
        Check(OpenProcessToken(new IntPtr(-1), 0x008B, out var original)); // assign primary, duplicate, query, adjust default
        using (original)
        {
            Check(CreateRestrictedToken(original, 1, 0, IntPtr.Zero, 0, IntPtr.Zero, 0, IntPtr.Zero, out var token));
            try
            {
                Check(ConvertStringSidToSidW("S-1-16-4096", out var sid));
                try
                {
                    var label = new MandatoryLabel { Sid = sid, Attributes = 0x20 }; // SE_GROUP_INTEGRITY
                    Check(SetTokenInformation(token, 25, ref label, Marshal.SizeOf<MandatoryLabel>() + GetLengthSid(sid)));
                }
                finally { LocalFree(sid); }
                return token;
            }
            catch { token.Dispose(); throw; }
        }
    }

    private static void Check(bool ok)
    {
        if (!ok)
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private sealed class Attributes : IDisposable
    {
        public IntPtr Pointer { get; }
        private readonly IntPtr _job;
        private readonly IntPtr _handles;
        private bool _initialized;

        internal Attributes(KernelHandle job, SafeFileHandle input, SafeFileHandle output, SafeFileHandle error)
        {
            nuint size = 0;
            InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
            try
            {
                Pointer = Marshal.AllocHGlobal(checked((int)size));
                Check(InitializeProcThreadAttributeList(Pointer, 2, 0, ref size));
                _initialized = true;
                _job = Marshal.AllocHGlobal(IntPtr.Size);
                Marshal.WriteIntPtr(_job, job.DangerousGetHandle());
                Check(UpdateProcThreadAttribute(Pointer, 0, 0x0002000D, _job, (nuint)IntPtr.Size, IntPtr.Zero, IntPtr.Zero));
                _handles = Marshal.AllocHGlobal(3 * IntPtr.Size);
                Marshal.WriteIntPtr(_handles, input.DangerousGetHandle());
                Marshal.WriteIntPtr(_handles, IntPtr.Size, output.DangerousGetHandle());
                Marshal.WriteIntPtr(_handles, 2 * IntPtr.Size, error.DangerousGetHandle());
                Check(UpdateProcThreadAttribute(Pointer, 0, 0x00020002, _handles, (nuint)(3 * IntPtr.Size), IntPtr.Zero, IntPtr.Zero));
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            if (_initialized)
                DeleteProcThreadAttributeList(Pointer);
            Marshal.FreeHGlobal(Pointer);
            Marshal.FreeHGlobal(_job);
            Marshal.FreeHGlobal(_handles);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { internal int Size; internal IntPtr Descriptor; internal int Inherit; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MandatoryLabel { internal IntPtr Sid; internal int Attributes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        internal long ProcessTime, JobTime;
        internal uint Flags;
        internal nuint MinWorkingSet, MaxWorkingSet;
        internal uint ActiveProcesses;
        internal nuint Affinity;
        internal uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        internal BasicLimits Basic;
        internal ulong ReadOperations, WriteOperations, OtherOperations, ReadBytes, WriteBytes, OtherBytes;
        internal nuint ProcessMemory, JobMemory, PeakProcessMemory, PeakJobMemory;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        internal int Size;
        internal IntPtr Reserved, Desktop, Title;
        internal uint X, Y, XSize, YSize, XCount, YCount, Fill, Flags;
        internal ushort Show, ReservedSize;
        internal IntPtr ReservedBytes, Input, Output, Error, Attributes;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { internal IntPtr Process, Thread; internal int ProcessId, ThreadId; }

    private sealed class KernelHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public KernelHandle() : base(true) { }
        internal KernelHandle(IntPtr value) : this() => SetHandle(value);
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern KernelHandle CreateJobObjectW(IntPtr attributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(KernelHandle job, int type, ref ExtendedLimits limits, int size);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(KernelHandle thread);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out IntPtr read, out IntPtr write, ref SecurityAttributes attributes, int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(SafeFileHandle handle, int mask, int flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, nuint attribute, IntPtr value,
        nuint size, IntPtr previous, IntPtr returnSize);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessW(string application, StringBuilder command, IntPtr processAttributes,
        IntPtr threadAttributes, bool inherit, uint flags, string environment, string directory, ref StartupInfoEx startup,
        out ProcessInformation process);
    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, string application, StringBuilder command,
        IntPtr processAttributes, IntPtr threadAttributes, bool inherit, uint flags, string environment, string directory,
        ref StartupInfoEx startup, out ProcessInformation process);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, int access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CreateRestrictedToken(SafeAccessTokenHandle existing, int flags, int disabled, IntPtr disabledSids,
        int deleted, IntPtr deletedPrivileges, int restricted, IntPtr restrictedSids, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertStringSidToSidW(string value, out IntPtr sid);
    [DllImport("advapi32.dll")]
    private static extern int GetLengthSid(IntPtr sid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int type, ref MandatoryLabel label, int length);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
