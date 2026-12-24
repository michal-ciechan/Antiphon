using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0824 S3 D-4. A Windows slot is the registered checkout. Until the runner reports the slot
/// path, <see cref="AgentTask.WorktreePath"/> holds <see cref="PendingPrefix"/> and no
/// <c>card-task-*</c> directory is created. If the preparation decides legacy instead, the legacy
/// mirror path replaces the sentinel. server2 never uses the sentinel.
/// </summary>
public static class WindowsSlotCheckout
{
    public const string PendingPrefix = "windows-slot-pending:";

    public static bool IsPending(string? path) =>
        path?.StartsWith(PendingPrefix, StringComparison.Ordinal) == true;

    public static string Pending(Guid taskId) => PendingPrefix + taskId.ToString("N");

    /// <summary>CARD-2140 S2. A direct (null runner) task admitted to a desktop slot whose slot is not recorded yet.</summary>
    public static bool IsDirectPending(AgentTask task) =>
        string.IsNullOrEmpty(task.RunnerId) && IsPending(task.WorktreePath);

    /// <summary>
    /// CARD-2140 S3a. The stored binding of a direct slot: a null runner with a recorded slot lease. Such a task's
    /// <see cref="AgentTask.WorktreePath"/> is a runner-owned directory that a later task may reuse after release.
    /// </summary>
    public static bool IsDirectSlot(AgentTask task) =>
        string.IsNullOrEmpty(task.RunnerId) && task.RemoteWorkspaceSlotId is not null;

    /// <summary>
    /// CARD-2140 S3b-1 (b). Whether a direct task's canonical branch may still be behind its pushed work: its slot is unreleased
    /// (the release pass moves the branch first), or it is pending and can still lease. Review 84f428f4 D-3: a finished task on
    /// the pending sentinel never leases again, so its canonical branch is already its source.
    /// </summary>
    public static bool DirectBranchUnsettled(AgentTask task) =>
        IsDirectSlot(task) && task.RemoteWorkspaceSlotReleasedAt is null
        || IsDirectPending(task) && task.Status is not (AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled);

    /// <summary>
    /// CARD-2140 S3b-1 (d). Whether a direct slot task may launch in its recorded slot: the slot is unreleased and no release
    /// has been asked. The release pass claims a direct slot by clearing <see cref="AgentTask.RemoteWorktreePath"/> in a
    /// conditional update before it sends the release, because after a release request the runner may free the slot by
    /// itself. Until then the runner still holds the lease for this task, so any attempt of the task may run there.
    /// </summary>
    public static bool DirectSlotHeld(AgentTask task) =>
        task.RemoteWorkspaceSlotReleasedAt is null && !string.IsNullOrEmpty(task.RemoteWorktreePath);

    /// <summary>
    /// CARD-2140 S3b-1 (d). Returns a requeued direct slot task whose slot is released to the pending sentinel, so the S2
    /// hand-off leases a new slot from its pushed branch. The slot coordinates go; the events keep the history.
    /// </summary>
    public static void RearmPending(AgentTask task)
    {
        task.WorktreePath = Pending(task.Id);
        task.RemoteWorktreePath = null;
        task.RemoteWorkspaceSlotId = null;
        task.RemoteWorkspaceSlotGeneration = null;
        task.RemoteWorkspaceSlotReleasedAt = null;
    }

    /// <summary>CARD-2140 S3a. The value a released direct slot task's <see cref="AgentTask.WorktreePath"/> is retired to.</summary>
    public static string Released(Guid taskId) => DirectSlotLandSource.For(taskId);

    public static bool IsReleased(string? path) => DirectSlotLandSource.Is(path);

    /// <summary>
    /// CARD-2140 S3a. The path land uses for the task's source. A direct slot lands from its branch and the observed
    /// origin tip, never from the slot, held or released, so its source path is always the released sentinel.
    /// </summary>
    public static string? LandSourcePath(AgentTask task) =>
        IsDirectSlot(task) ? Released(task.Id) : task.WorktreePath;

    public static bool IsWindows(RunnerDescriptor? runner)
    {
        if (runner is null)
            return false;
        var platform = RunnerPlatformWire.Normalize(runner.Platform)
            ?? RunnerPlatformWire.Normalize(runner.Capabilities?.Platform);
        return platform == RunnerPlatformWire.Windows;
    }

    /// <summary>
    /// The Windows allow-list verdict. Callers already know the runner is Windows and advertises
    /// <c>workspaceSlotV1</c>, and that the restart-only slot flag is on.
    /// </summary>
    public static WorkspaceSlotDecision DecideListed(DelegationSettings settings, AgentTask task)
    {
        if (!WorkspaceSlotRoles.TryParse(settings.WindowsSlotRoles, out var set, out _))
            return new(false, WorkspaceSlotRoleVerdict.WindowsRolesInvalid);

        var verdict = set.Admits(task.Role, task.SourceLandingOperationId);
        if (verdict.Reason == WorkspaceSlotRoleVerdict.RolesNone)
            return new(false, WorkspaceSlotRoleVerdict.WindowsRolesNone);
        if (!verdict.Lease)
            return new(false, verdict.Reason);

        var id = task.RunnerId ?? "";
        if (string.Equals(id, RunnerPlatformWire.DesktopId, StringComparison.Ordinal))
            return new(false, WorkspaceSlotRoleVerdict.WindowsRunnerDesktop);
        var ids = settings.WindowsSlotRunnerIds ?? [];
        if (!ids.Contains(id, StringComparer.Ordinal))
            return new(false, WorkspaceSlotRoleVerdict.WindowsRunnerNotListed);
        return new(true, verdict.Reason);
    }
}
