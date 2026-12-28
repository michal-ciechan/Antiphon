using System.Diagnostics;
using System.IO.Pipes;
using Antiphon.PtyHost.Client;
using Antiphon.PtyHost.Protocol;

namespace Antiphon.SessionRunner;

/// <summary>Forced stops of hosts found on disk. A liveness observation never grants stop authority.</summary>
internal static class AdoptedHostStop
{
    public static bool TryStop(PtyHostManifest manifest)
    {
        if (manifest.VerificationBinding is not null || manifest.HostPid <= 0 || manifest.SessionId == Guid.Empty
            || manifest.HostStartTimeUtc == default || manifest.HostStartTimeUtc.Kind != DateTimeKind.Utc
            || manifest.HostIdentity is not { } recorded || manifest.HostInstanceId is not { } instance
            || instance == Guid.Empty)
            return false;

        try
        {
            using var host = Process.GetProcessById(manifest.HostPid);
            if (OperatingSystem.IsWindows())
            {
                // Retain the process handle through termination, even if the PID is recycled.
                var handle = host.SafeHandle;
                if (host.StartTime.ToUniversalTime() != manifest.HostStartTimeUtc || !MatchesImageAndGeneration()
                    || !PtyHostLauncher.NamesSession(WindowsProcessArguments.Read(handle), manifest.SessionId))
                    return false;
                host.Kill();
                return true;
            }

            // Linux 4.15 has no pidfd. Address the exact host instance over its independent
            // shutdown pipe. The connected socket cannot follow a recycled PID.
            if (!OperatingSystem.IsLinux() || !MatchesImageAndGeneration()
                || !PtyHostLauncher.NamesSession(PtyHostLauncher.LinuxArguments(host.Id), manifest.SessionId))
                return false;
            using var pipe = new NamedPipeClientStream(".", PtyHostProcessIdentity.StopPipe(manifest.PipeName, instance),
                PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(0);
            if (PtyHostPeerCredentials.Read(pipe.SafePipeHandle)?.Pid != host.Id) return false;
            pipe.Write(manifest.SessionId.ToByteArray());
            return host.WaitForExit(1000);

            bool MatchesImageAndGeneration() => !host.HasExited
                && Path.GetFileName(recorded.Image) == PtyHostLauncher.HostExeName
                && PtyHostProcessIdentity.TryRead(host.Id, host.MainModule?.FileName) == recorded;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or TimeoutException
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
}
