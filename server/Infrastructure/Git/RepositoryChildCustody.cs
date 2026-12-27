using System.Runtime.InteropServices;
using Antiphon.SessionRunner;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>
/// Evidence acquired before publishing a git start intent. No launch is made recoverable
/// unless the scope containing the writer and any as-yet unrecorded child is known.
/// </summary>
internal sealed record RepositoryChildCustody(string Scope, int OwnerPid, long Generation, int Group, string Marker)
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
            || LocalScope(writer) is not { } scope) return null;
        return new(scope, Environment.ProcessId, writer.StartTicks, group, marker);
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
        if (!intent && !completed && !(record is { ProcessId: > 0, StartTicks: > 0, Completed: false } && alive == false))
            return false;

        if (OperatingSystem.IsWindows())
            return record.KernelIdentity is null && WindowsRepositoryChildren.Gone(this, completed ? record.ProcessId : null);
        if (!OperatingSystem.IsLinux() || Group <= 1 || LinuxProcessIdentity.TryRead(Environment.ProcessId) is not { } here
            || LocalScope(here) != Scope) return false;
        if (completed && LinuxProcessIdentity.ObserveJournal(record.ProcessId!.Value, null) != LinuxChildState.Dead)
            return false;
        if (!intent && !completed && record.KernelIdentity is { } key && !key.StartsWith(here.BootId + "/", StringComparison.Ordinal))
            return false;

        if (LinuxProcessIdentity.ObserveJournal(OwnerPid, new LinuxProcessIdentity(here.BootId, Generation).ToJournalIdentity())
            is not (LinuxChildState.Dead or LinuxChildState.Reused)) return false;

        // Git inherits the writer's group at fork. Signal zero never sends a signal. Only
        // ESRCH proves absence. A shared group, EPERM or a zombie keeps the fence. Never probe -1.
        if (Probe(-Group, 0) != -1 || Marshal.GetLastPInvokeError() != 3) return false;

        // A detached helper can leave the process group. Apply the same inherited marker and
        // bounded, fail-closed /proc census as the normal git drain, even for a PID-less intent.
        var proc = new LinuxProcOperations();
        using var members = new LinuxOwnedGitMembers(proc, candidate => OutsideTree(candidate, proc.ReadIdentity));
        members.SetMarker(Marker);
        var scan = await members.ProbeAsync(new OwnedGitRoot(OwnerPid, null, Generation),
            new OwnedGitDeadline(TimeProvider.System, TimeSpan.FromSeconds(6)), ct);
        return scan.State == OwnedGitMembershipState.Empty;
    }

    // A concurrent exec can deny environ even to the same uid. With the writer and its
    // whole group gone, exclude only exited entries or an intact chain to an older or
    // external tree. PID 1 adopts orphans and is never evidence of unrelated parentage.
    internal bool OutsideTree(LinuxProcIdentity candidate, Func<int, LinuxProcIdentity?> read)
    {
        var current = read(candidate.Pid);
        if (current is null || !current.Alive) return true;
        if (current.StartTicks != candidate.StartTicks || current.ParentPid != candidate.ParentPid) return false;
        for (var depth = 0; depth < 64; depth++)
        {
            // A process injected from outside the PID namespace has PPid 0. A child of
            // this namespace's writer cannot have a creator in an ancestor namespace.
            if (current.ParentPid == 0) return true;
            if (current.ParentPid <= 1 || current.ParentPid == OwnerPid
                || read(current.ParentPid) is not { Alive: true } parent || parent.StartTicks > current.StartTicks)
                return false;
            if (parent.StartTicks < Generation) return true;
            current = parent;
        }
        return false;
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint EffectiveUser();

    [DllImport("libc", EntryPoint = "getpgrp")]
    private static extern int GetProcessGroup();

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Probe(int pid, int signal);
}
