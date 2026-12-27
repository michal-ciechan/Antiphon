using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Antiphon.SessionRunner;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>
/// Evidence acquired before publishing a git start intent. No launch is made recoverable
/// unless the scope containing the writer and any as-yet unrecorded child is known.
/// </summary>
internal sealed record RepositoryChildCustody(string Scope, int OwnerPid, long Generation, int Group, string Marker,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? InitStartTicks = null)
{
    internal static RepositoryChildCustody? Capture(string marker)
    {
        if (OperatingSystem.IsWindows())
        {
            try { return WindowsRepositoryChildren.Capture(marker); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            { return null; }
        }
        if (!OperatingSystem.IsLinux()) return null;
        var group = GetProcessGroup();
        if (group <= 1 || LinuxProcessIdentity.TryRead(Environment.ProcessId) is not { } writer
            || LocalScope(writer) is not { } scope || LinuxProcessIdentity.TryRead(1) is not { StartTicks: > 0 } init) return null;
        return new(scope, Environment.ProcessId, writer.StartTicks, group, marker, init.StartTicks);
    }

    private static string? LocalScope(LinuxProcessIdentity identity)
    {
        var ns = new FileInfo("/proc/self/ns/pid").LinkTarget;
        // The detached helper census is relative to the invoking user's credentials.
        return ns is null ? null : $"{identity.BootId}/{ns}/{EffectiveUser()}";
    }

    internal async ValueTask<bool> GoneAsync(RepositoryChildJournal.ChildRecord record, bool? alive, CancellationToken ct)
    {
        if (OwnerPid <= 0 || Generation <= 0 || string.IsNullOrEmpty(Scope)
            || !Guid.TryParseExact(Marker, "N", out _)) return false;
        var intent = record is { ProcessId: null, StartTicks: null, Completed: false, KernelIdentity: null };
        var completed = record is { ProcessId: > 0, StartTicks: null, Completed: true, KernelIdentity: null };
        var started = record is { ProcessId: > 0, StartTicks: > 0, Completed: false };
        if (alive == true || !intent && !completed && !started) return false;

        if (OperatingSystem.IsWindows())
            return (!started || alive == false) && record.KernelIdentity is null
                && WindowsRepositoryChildren.Gone(this, completed ? record.ProcessId : null);
        if (!OperatingSystem.IsLinux() || Group <= 1 || InitStartTicks is not > 0 || InitStartTicks > Generation
            || LinuxProcessIdentity.TryRead(1) is not { StartTicks: > 0 } here || LocalScope(here) != Scope) return false;
        if (record.KernelIdentity is { } key && (alive != false || !key.StartsWith(here.BootId + "/", StringComparison.Ordinal)))
            return false;

        // Namespace numbers can be recycled on this boot. A different init proves that
        // every process in the prior namespace exited, even for a UTC-only PID now in use.
        if (InitStartTicks != here.StartTicks) return true;
        if (started && alive != false) return false;
        if (completed && LinuxProcessIdentity.ObserveJournal(record.ProcessId!.Value, null) != LinuxChildState.Dead)
            return false;
        if (LinuxProcessIdentity.ObserveJournal(OwnerPid, new LinuxProcessIdentity(here.BootId, Generation).ToJournalIdentity())
            is not (LinuxChildState.Dead or LinuxChildState.Reused)) return false;

        // Git inherits the writer's group at fork. Signal zero never sends a signal. Only
        // ESRCH proves absence. A shared group, EPERM or a zombie keeps the fence. Never probe -1.
        if (Probe(-Group, 0) != -1 || Marshal.GetLastPInvokeError() != 3) return false;

        // A detached helper can leave the process group. Apply the same inherited marker and
        // bounded, fail-closed /proc census as the normal git drain, even for a PID-less intent.
        using var members = new LinuxOwnedGitMembers();
        members.SetMarker(Marker);
        return await members.EmptyAfterWriterExitAsync(new OwnedGitRoot(OwnerPid, null, Generation),
            new OwnedGitDeadline(TimeProvider.System, TimeSpan.FromSeconds(6)), ct);
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint EffectiveUser();

    [DllImport("libc", EntryPoint = "getpgrp")]
    private static extern int GetProcessGroup();

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Probe(int pid, int signal);
}
