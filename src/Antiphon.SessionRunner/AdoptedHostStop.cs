using System.Diagnostics;
using System.Runtime.InteropServices;
using Antiphon.PtyHost.Client;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.SessionRunner;

/// <summary>Forced stops of hosts found on disk. A liveness observation never grants stop authority.</summary>
internal static class AdoptedHostStop
{
    public static bool TryStop(PtyHostManifest manifest, ProcessStopIntentStore? intents,
        ProcessStopPath path, out ProcessStopIntentDto? intent)
    {
        intent = null;
        if (manifest.VerificationBinding is not null || manifest.HostPid <= 0 || manifest.SessionId == Guid.Empty
            || manifest.HostStartTimeUtc == default || manifest.HostStartTimeUtc.Kind != DateTimeKind.Utc
            || manifest.HostIdentity is not { } recorded)
            return false;

        try
        {
            // Pin before reading identity. A PID recycled between the comparison and the signal
            // cannot redirect either a pidfd or the Windows process handle to its new occupant.
            using var host = Process.GetProcessById(manifest.HostPid);
            using var pidFd = OperatingSystem.IsLinux() ? new SafeFileHandle(OpenPidFd(host.Id, 0), ownsHandle: true) : null;
            if (OperatingSystem.IsWindows())
            {
                _ = host.SafeHandle;
                if (host.StartTime.ToUniversalTime() != manifest.HostStartTimeUtc) return false;
            }
            else if (pidFd is null || pidFd.IsInvalid || intents is null) return false;

            if (host.HasExited || Path.GetFileName(recorded.Image) != PtyHostLauncher.HostExeName
                || PtyHostProcessIdentity.TryRead(host.Id, host.MainModule?.FileName) != recorded)
                return false;
            var argv = OperatingSystem.IsWindows() ? WindowsProcessArguments.Read(host.SafeHandle)
                : PtyHostLauncher.LinuxArguments(host.Id);
            if (!PtyHostLauncher.NamesSession(argv, manifest.SessionId)) return false;

            if (pidFd is null)
            {
                host.Kill();
                return true;
            }

            intent = intents!.StopProcess(host, manifest.SessionId, manifest.AcceptedStartedAt ?? DateTime.MinValue,
                ProcessStopTarget.Host, path, manifest.HostInstanceId ?? Guid.Empty,
                () => PidFdSendSignal(pidFd, 9, IntPtr.Zero, 0) == 0);
            return intent.Outcome == ProcessStopOutcome.Issued && host.WaitForExit(1000);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException
            or UnauthorizedAccessException or System.ComponentModel.Win32Exception or NotSupportedException
            or EntryPointNotFoundException or DllNotFoundException)
        {
            return false;
        }
    }

    public static void SetAside(string file, Guid sessionId, ILogger logger)
    {
        logger.LogWarning("pty_host_stop_unproven: session {SessionId} lacks a confirmed host stop, retaining its manifest", sessionId);
        try { File.Move(file, file + ".unproven"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("pty_host_manifest_retained: could not move the manifest for session {SessionId}", sessionId);
        }
    }

    [DllImport("libc", EntryPoint = "pidfd_open")]
    private static extern int OpenPidFd(int pid, uint flags);

    [DllImport("libc", EntryPoint = "pidfd_send_signal")]
    private static extern int PidFdSendSignal(SafeFileHandle pidFd, int signal, IntPtr info, uint flags);
}
