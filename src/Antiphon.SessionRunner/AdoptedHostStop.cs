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

    internal sealed record LegacyProof(PtyHostProcessIdentity Host, int? AgentPid, LinuxProcessIdentity? Agent);

    public static bool TryStop(PtyHostManifest manifest, LegacyProof? legacy = null,
        ProcessStopIntentStore? intents = null)
    {
        if (manifest.VerificationBinding is not null || manifest.HostPid <= 0 || manifest.SessionId == Guid.Empty
            || manifest.HostStartTimeUtc == default || manifest.HostStartTimeUtc.Kind != DateTimeKind.Utc
            || (manifest.HostIdentity ?? legacy?.Host) is not { } recorded || manifest.HostInstanceId is not { } instance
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
            using var signal = manifest.HostIdentity is null ? BindSignal(host.Id) : null;
            if (!MatchesImageAndGeneration()
                || !PtyHostLauncher.NamesSession(PtyHostLauncher.LinuxArguments(host.Id), manifest.SessionId))
                return false;

            if (manifest.HostIdentity is null)
                return signal is not null && intents is not null
                    && StopLegacyHost(signal, manifest, instance, legacy!, intents)
                    && host.WaitForExit(1000);

            // Current hosts own their terminal and stop over their instance socket.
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

    private static bool StopLegacyHost(AnonymousPipeServerStream host, PtyHostManifest manifest,
        Guid instance, LegacyProof legacy, ProcessStopIntentStore intents)
    {
        // Losing the terminal sends SIGHUP, which a blocked agent can ignore.
        // Use only the child reported on the proven connection, never a disk PID.
        if (legacy is { AgentPid: int agentPid, Agent: { } agent })
        {
            try
            {
                using var child = BindSignal(agentPid);
                if (child is not null && LinuxProcessIdentity.TryRead(agentPid) == agent
                    && File.ReadLines($"/proc/{agentPid}/status").Contains($"PPid:\t{manifest.HostPid}"))
                    Send(child, ProcessStopTarget.Child, agentPid, manifest.ChildStartTimeUtc);
            }
            catch (Exception ex) when (Unavailable(ex)) { /* Child may have exited. Still stop the verified host. */ }
        }
        return Send(host, ProcessStopTarget.Host, manifest.HostPid, manifest.HostStartTimeUtc);

        bool Send(AnonymousPipeServerStream bound, ProcessStopTarget target, int pid, DateTime? started)
        {
            var stop = intents.Attempt(new()
            {
                RequestId = Guid.NewGuid(), SessionId = manifest.SessionId, HostInstanceId = instance,
                AcceptedStartedAt = manifest.AcceptedStartedAt ?? DateTime.MinValue, RequestedAtUtc = DateTime.UtcNow,
                Target = target, TargetPid = pid, TargetStartedAtUtc = started,
                AttemptedSignal = SigKill, Path = ProcessStopPath.OwnerShutdown,
            }, () =>
            {
                var reader = bound.ClientSafePipeHandle;
                if (Fcntl(reader, SetSignal, SigKill) != 0 || Fcntl(reader, SetFlags, AsyncNotification) != 0)
                    return false;
                bound.WriteByte(1);
                return true;
            });
            return stop.Outcome == ProcessStopOutcome.Issued;
        }
    }

    // Linux 4.15 predates pidfd. F_SETOWN takes a kernel reference to the process
    // on a private pipe. Bind before checking the generation, enable notification
    // only for a verified stop. The reference cannot follow a recycled PID.
    private static AnonymousPipeServerStream? BindSignal(int pid)
    {
        var signal = new AnonymousPipeServerStream(PipeDirection.Out);
        if (Fcntl(signal.ClientSafePipeHandle, SetOwner, pid) == 0) return signal;
        signal.Dispose();
        return null;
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
