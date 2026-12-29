using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Antiphon.PtyHost.Client;
using Antiphon.PtyHost.Protocol;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.SessionRunner;

/// <summary>Forced stops of hosts found on disk. A liveness observation never grants stop authority.</summary>
internal static class AdoptedHostStop
{
    // Older hosts have an instance id but no host identity or stop listener. Capture
    // the generation during the conversation, before requesting the live status.
    // A manifest alone, or a different process echoing the hello, cannot grant this.
    public static PtyHostProcessIdentity? LegacyIdentity(PtyHostManifest manifest, PtyHostClient client)
    {
        if (manifest.HostIdentity is not null || manifest.VerificationBinding is not null
            || manifest.HostInstanceId is not { } instance || instance == Guid.Empty
            || client.Hello.HostInstanceId != instance || client.Hello.SessionId != manifest.SessionId)
            return null;
        try
        {
            if (client.ConnectedPeerPid != manifest.HostPid) return null;
            using var host = Process.GetProcessById(manifest.HostPid);
            return PtyHostProcessIdentity.TryRead(host.Id, host.MainModule?.FileName);
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    public static bool TryStop(PtyHostManifest manifest, PtyHostProcessIdentity? legacyIdentity = null,
        ProcessStopIntentStore? intents = null)
    {
        if (manifest.VerificationBinding is not null || manifest.HostPid <= 0 || manifest.SessionId == Guid.Empty
            || manifest.HostStartTimeUtc == default || manifest.HostStartTimeUtc.Kind != DateTimeKind.Utc
            || (manifest.HostIdentity ?? legacyIdentity) is not { } recorded || manifest.HostInstanceId is not { } instance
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
                host.Kill(entireProcessTree: true);
                return host.WaitForExit(1000);
            }

            if (!OperatingSystem.IsLinux()) return false;
            if (manifest.HostIdentity is null)
            {
                if (intents is null) return false;
                // Linux 4.15 predates pidfd. F_SETOWN takes a kernel reference to the process
                // on a private pipe. Bind before checking the generation, enable notification
                // only for a verified stop. The reference cannot follow a recycled PID.
                using var signal = new AnonymousPipeServerStream(PipeDirection.Out);
                var reader = signal.ClientSafePipeHandle;
                if (Fcntl(reader, SetOwner, host.Id) != 0 || !MatchesImageAndGeneration()
                    || !PtyHostLauncher.NamesSession(PtyHostLauncher.LinuxArguments(host.Id), manifest.SessionId))
                    return false;
                var stop = intents.Attempt(new()
                {
                    RequestId = Guid.NewGuid(), SessionId = manifest.SessionId, HostInstanceId = instance,
                    AcceptedStartedAt = manifest.AcceptedStartedAt ?? DateTime.MinValue, RequestedAtUtc = DateTime.UtcNow,
                    Target = ProcessStopTarget.Host, TargetPid = host.Id, TargetStartedAtUtc = manifest.HostStartTimeUtc,
                    AttemptedSignal = SigKill, Path = ProcessStopPath.OwnerShutdown,
                }, () =>
                {
                    if (Fcntl(reader, SetSignal, SigKill) != 0 || Fcntl(reader, SetFlags, AsyncNotification) != 0)
                        return false;
                    signal.WriteByte(1);
                    return true;
                });
                return stop.Outcome == ProcessStopOutcome.Issued && host.WaitForExit(1000);
            }

            // Current hosts own their terminal and stop over their instance socket.
            if (!MatchesImageAndGeneration()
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
        catch (Exception ex) when (Unavailable(ex)) { return false; }
    }

    private const int SetOwner = 8, SetSignal = 10, SetFlags = 4, AsyncNotification = 0x2000, SigKill = 9;

    [DllImport("libc", EntryPoint = "fcntl")]
    private static extern int Fcntl(SafePipeHandle fd, int command, int value);

    private static bool Unavailable(Exception ex) =>
        ex is ArgumentException or InvalidOperationException or IOException or TimeoutException
            or UnauthorizedAccessException or System.ComponentModel.Win32Exception or NotSupportedException
            or EntryPointNotFoundException or DllNotFoundException;

    public const string Unproven = "pty_host_stop_unproven";

    // Without a start stamp only absence counts. Never use a minimum date to infer PID reuse.
    public static bool MayBeAlive(PtyHostManifest manifest, IProcessLivenessProbe probe) =>
        probe.IsAlive(manifest.HostPid, manifest.HostStartTimeUtc == default ? DateTime.UtcNow : manifest.HostStartTimeUtc);
}
