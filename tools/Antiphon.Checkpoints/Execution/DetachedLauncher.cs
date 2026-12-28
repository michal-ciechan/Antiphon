using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Antiphon.Checkpoints;

public sealed record LaunchRequest(string FileName, IReadOnlyList<string> Arguments, string WorkingDirectory)
{
    /// <summary>Not Windows: the file that takes the executor's stderr. Unset, it goes to /dev/null.</summary>
    public string? ErrorFile { get; init; }
}

public sealed class DetachedLauncher
{
    /// <summary>The executor's stderr in its run directory: all there is when it cannot start at all.</summary>
    internal const string ErrorFileName = "executor-start.log";

    private const string OwnSession = "ANTIPHON_CHECKPOINT_OWN_SESSION";

    private readonly IPlatform _platform;

    public DetachedLauncher(IPlatform platform) => _platform = platform;

    public int Start(LaunchRequest request)
    {
        if (_platform.IsWindows)
            return StartWindows(request);
        return StartLinux(request);
    }

    private static int StartLinux(LaunchRequest request)
    {
        // macOS has no setsid utility. There the tool, which is the only program it launches, makes its own session first.
        var own = OperatingSystem.IsMacOS();
        var psi = new ProcessStartInfo(own ? "/bin/sh" : "setsid")
        {
            UseShellExecute = false,
            WorkingDirectory = request.WorkingDirectory,
        };
        if (!own)
        {
            psi.ArgumentList.Add("--");
            psi.ArgumentList.Add("/bin/sh");
        }
        // As on Windows, the executor inherits none of the starter's handles: a caller that pipes the starter's output
        // would otherwise wait for the whole detached run (CARD-0774). setsid itself still reports to the starter.
        foreach (var argument in new[] { "-c", (own ? $"export {OwnSession}=$$; " : "") + "exec \"$@\" </dev/null >/dev/null 2>\"$0\"", request.ErrorFile ?? "/dev/null", request.FileName })
            psi.ArgumentList.Add(argument);
        foreach (var argument in request.Arguments)
            psi.ArgumentList.Add(argument);
        // The detached run is not a member of the row that starts it.
        psi.Environment.Remove(UnixRowProcessTable.Variable);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("setsid did not start");
        // Process.Start confirms exec of the utility, before it necessarily calls setsid(2).
        // Until the child leads its own session, a signal to the starter group can kill it.
        var pid = process.Id;
        var started = Stopwatch.StartNew();
        while (getsid(pid) != pid)
        {
            if (started.Elapsed < TimeSpan.FromSeconds(10))
            {
                if (process.WaitForExit(1))
                    throw new IOException($"setsid pid={pid} exit={process.ExitCode} before detachment was confirmed"
                        + (request.ErrorFile is null ? "" : "; see " + request.ErrorFile));
                continue;
            }

            // Do not let a stalled launch start work later after reporting failure.
            try
            {
                process.Kill();
                if (!process.WaitForExit(TimeSpan.FromSeconds(10)))
                    throw new IOException($"setsid pid={pid} timed out and did not exit after kill");
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                throw new IOException($"setsid pid={pid} timed out and could not be stopped", ex);
            }
            throw new IOException($"setsid pid={pid} timed out before detachment was confirmed");
        }
        return pid;
    }

    /// <summary>The first step of a detached executor on macOS, as in the pty-host: the launcher waits for the new session.
    /// The variable names the one process that it is for, so no child of the executor follows it.</summary>
    internal static void LeaveStarterSession()
    {
        if (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable(OwnSession) is not { } pid) return;
        Environment.SetEnvironmentVariable(OwnSession, null);
        if (pid != Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) || setsid() >= 0) return;
        Console.Error.WriteLine("setsid failed: " + new Win32Exception(Marshal.GetLastPInvokeError()).Message);
        Environment.Exit(ExitCodes.Invalid);
    }

    [DllImport("libc")]
    private static extern int getsid(int pid);

    [DllImport("libc", SetLastError = true)]
    private static extern int setsid();

    private static int StartWindows(LaunchRequest request)
    {
        // DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP. CREATE_BREAKAWAY_FROM_JOB is intentionally absent
        // so the session kill-on-close job still owns the executor.
        var info = CreateDetached(request);
        CloseHandle(info.hThread);
        CloseHandle(info.hProcess);
        return info.dwProcessId;
    }

    /// <summary>
    /// Windows only: starts <paramref name="request"/> with no console at all (DETACHED_PROCESS |
    /// CREATE_NEW_PROCESS_GROUP), no inherited handles and the caller's environment, and returns it as a
    /// <see cref="Process"/>. The creation handle stays open until the returned object holds its own, so the pid
    /// cannot name a different process in between. For a child that reads no input and writes no output: it gets
    /// no console (so no conhost.exe) and no console control events, as with a console of its own.
    /// CREATE_BREAKAWAY_FROM_JOB stays absent, so the caller's job still owns the child.
    /// </summary>
    internal static Process StartRetained(LaunchRequest request)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("StartRetained is Windows only");
        var info = CreateDetached(request);
        try
        {
            var process = Process.GetProcessById(info.dwProcessId);
            try
            {
                // Open the object's own handle while the creation handle still pins the pid.
                _ = process.Handle;
                return process;
            }
            catch
            {
                process.Dispose();
                throw;
            }
        }
        catch (Exception ex)
        {
            // Whatever failed after the start, the child does not outlive it: ended through the creation handle.
            TerminateProcess(info.hProcess, 1);
            if (ex is ArgumentException or InvalidOperationException or Win32Exception)
                throw new InvalidOperationException("detached child did not stay running", ex);
            throw;
        }
        finally
        {
            CloseHandle(info.hThread);
            CloseHandle(info.hProcess);
        }
    }

    private static ProcessInformation CreateDetached(LaunchRequest request)
    {
        var command = new StringBuilder();
        command.Append(Quote(request.FileName));
        foreach (var argument in request.Arguments)
        {
            command.Append(' ');
            command.Append(Quote(argument));
        }

        var startup = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
        const uint flags = 0x00000008 | 0x00000200;
        // CreateProcessW may write to its command line, so it gets a buffer of its own, not a string.
        if (!CreateProcessW(null, command, IntPtr.Zero, IntPtr.Zero, false, flags, IntPtr.Zero,
                request.WorkingDirectory, ref startup, out var info))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcessW failed");
        }

        return info;
    }

    private static string Quote(string value)
    {
        if (value.Length == 0)
            return "\"\"";
        if (value.IndexOfAny([' ', '\t', '"']) < 0)
            return value;
        return "\"" + value.Replace("\"", "\\\"") + "\"";
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string lpCurrentDirectory,
        ref StartupInfo lpStartupInfo,
        out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);
}
