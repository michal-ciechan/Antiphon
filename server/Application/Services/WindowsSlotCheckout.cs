using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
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
    /// CARD-2140 S3a D-1. The start of the <c>WorkspaceSlotLeased</c> event detail that records the task's current
    /// attempt as the holder of its current direct slot and generation (the format <see cref="RemoteWorkspaceReadiness"/> writes).
    /// </summary>
    public static string DirectLeasePrefix(AgentTask task) =>
        $"slot {task.RemoteWorkspaceSlotId} generation {task.RemoteWorkspaceSlotGeneration ?? 0} task attempt {task.Attempt} on runner '{RunnerPlatformWire.DesktopId}' preparation ";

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
