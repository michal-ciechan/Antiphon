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
    private static PtyHostProcessIdentity? Read(Process host) =>
        PtyHostProcessIdentity.TryRead(host.Id, host.MainModule?.FileName?.Replace(" (deleted)", ""));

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
            return Read(host);
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

    internal sealed record LegacyProof(PtyHostProcessIdentity Host, int? AgentPid, LinuxProcessIdentity? Agent);

    // A server blocked on terminal input can still prove ownership of its listening
    // socket. Read the kernel peer without sending a frame or waiting for a greeting.
    public static LegacyProof? HeldPeer(PtyHostManifest manifest)
    {
        if (manifest.HostIdentity is not null || manifest.VerificationBinding is not null
            || manifest.HostInstanceId is null || manifest.HostStartTimeUtc == default)
            return null;
        try
        {
            using var pipe = new NamedPipeClientStream(".", manifest.PipeName, PipeDirection.InOut,
                PipeOptions.CurrentUserOnly);
            pipe.Connect(250);
            if (PtyHostPeerCredentials.Read(pipe.SafePipeHandle)?.Pid != manifest.HostPid) return null;
            using var host = Process.GetProcessById(manifest.HostPid);
            var identity = Read(host);
            return identity is null ? null : new(identity, manifest.ChildPid,
                manifest.ChildPid is int pid ? LinuxProcessIdentity.TryRead(pid) : null);
        }
        catch (Exception ex) when (Unavailable(ex)) { return null; }
    }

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
            using var signal = BindSignal(host.Id);
            if (!MatchesImageAndGeneration()
                || !PtyHostLauncher.NamesSession(PtyHostLauncher.LinuxArguments(host.Id), manifest.SessionId))
                return false;

            return StopLinuxHost(host, signal, manifest, instance, legacy, intents);

            bool MatchesImageAndGeneration() => !host.HasExited
                && Path.GetFileName(recorded.Image) == PtyHostLauncher.HostExeName
                && Read(host) == recorded;
        }
        catch (Exception ex) when (Unavailable(ex)) { return false; }
    }

    private static bool StopLinuxHost(Process host, AnonymousPipeServerStream? signal, PtyHostManifest manifest,
        Guid instance, LegacyProof? legacy, ProcessStopIntentStore? intents)
    {
        // Pin the direct child while its verified parent still owns it. The old host
        // cannot help, and even a current host's watchdog can beat terminal teardown.
        // A disk PID on its own is never authority to signal a process.
        var pid = manifest.ChildPid.GetValueOrDefault();
        using var childSignal = pid > 0 ? BindSignal(pid) : null;
        using var child = childSignal is null ? null : VerifiedChild();
        if (host.HasExited) return false;

        if (manifest.HostIdentity is not null)
        {
            using var pipe = new NamedPipeClientStream(".", PtyHostProcessIdentity.StopPipe(manifest.PipeName, instance),
                PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(0);
            if (PtyHostPeerCredentials.Read(pipe.SafePipeHandle)?.Pid != host.Id) return false;
            pipe.Write(manifest.SessionId.ToByteArray());
            host.WaitForExit(1000);
        }
        if (child is not null && !child.HasExited
            && !Send(childSignal!, ProcessStopTarget.Child, pid, manifest.ChildStartTimeUtc))
            return false;

        return (host.HasExited || (signal is not null
            && Send(signal, ProcessStopTarget.Host, manifest.HostPid, manifest.HostStartTimeUtc)
            && host.WaitForExit(1000))) && (child is null || child.WaitForExit(1000));

        Process? VerifiedChild()
        {
            try
            {
                if (legacy is not null && (legacy.AgentPid != pid || legacy.Agent is null
                    || LinuxProcessIdentity.TryRead(pid) != legacy.Agent)) return null;
                if (!File.ReadLines($"/proc/{pid}/status").Contains($"PPid:\t{host.Id}")) return null;
                return Process.GetProcessById(pid);
            }
            catch (Exception ex) when (Unavailable(ex)) { return null; }
        }

        bool Send(AnonymousPipeServerStream bound, ProcessStopTarget target, int pid, DateTime? started)
        {
            if (intents is null) return false;
            var stop = intents.Attempt(new()
            {
                RequestId = Guid.NewGuid(), SessionId = manifest.SessionId, HostInstanceId = instance,
                AcceptedStartedAt = manifest.AcceptedStartedAt ?? DateTime.MinValue, RequestedAtUtc = DateTime.UtcNow,
                Target = target, TargetPid = pid, TargetStartedAtUtc = started,
                AttemptedSignal = SigKill, Path = ProcessStopPath.OwnerShutdown,
            }, () => SendSignal(bound));
            return stop.Outcome == ProcessStopOutcome.Issued;
        }
    }

    // Linux 4.15 predates pidfd. F_SETOWN takes a kernel reference to the process
    // on a private pipe. Bind before checking the generation, enable notification
    // only for a verified stop. The reference cannot follow a recycled PID.
    internal static AnonymousPipeServerStream? BindSignal(int pid)
    {
        var signal = new AnonymousPipeServerStream(PipeDirection.Out);
        if (Fcntl(signal.ClientSafePipeHandle, SetOwner, pid) == 0) return signal;
        signal.Dispose();
        return null;
    }

    internal static bool SendSignal(AnonymousPipeServerStream bound)
    {
        var reader = bound.ClientSafePipeHandle;
        if (Fcntl(reader, SetSignal, SigKill) != 0 || Fcntl(reader, SetFlags, AsyncNotification) != 0)
            return false;
        bound.WriteByte(1);
        return true;
    }

    private const int SetOwner = 8, SetSignal = 10, SetFlags = 4, AsyncNotification = 0x2000, SigKill = 9;

    [DllImport("libc", EntryPoint = "fcntl")]
    private static extern int Fcntl(SafePipeHandle fd, int command, int value);

    private static bool Unavailable(Exception ex) =>
        ex is ArgumentException or InvalidOperationException or IOException or TimeoutException
            or UnauthorizedAccessException or System.ComponentModel.Win32Exception or NotSupportedException
            or EntryPointNotFoundException or DllNotFoundException;

    public const string Unproven = "pty_host_stop_unproven";

    // The legacy time window can detect absence. Recorded kernel generations
    // also detect reuse inside it. An unreadable observation proves neither.
    public static bool MayBeAlive(PtyHostManifest manifest, IProcessLivenessProbe probe)
    {
        if (!probe.IsAlive(manifest.HostPid, manifest.HostStartTimeUtc == default ? DateTime.UtcNow : manifest.HostStartTimeUtc))
            return false;
        if (manifest.HostIdentity is not { } expected) return true;
        try
        {
            using var host = Process.GetProcessById(manifest.HostPid);
            if (OperatingSystem.IsWindows() && manifest.HostStartTimeUtc != default
                && host.StartTime.ToUniversalTime() != manifest.HostStartTimeUtc) return false;
            var actual = Read(host);
            return actual is null || actual with { Image = expected.Image } == expected;
        }
        catch (Exception ex) when (Unavailable(ex)) { return true; }
    }
}
