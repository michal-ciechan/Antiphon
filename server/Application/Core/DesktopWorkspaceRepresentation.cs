using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-1729 phase 7: the database-free half of <see cref="DesktopWorkspaceCleanup"/> (a task's recorded
/// desktop representation and the not-required removal result), in Core so the Git layer's guarded removals
/// can use it. DesktopWorkspaceCleanup keeps the database decision and forwards these members.
/// </summary>
internal static class DesktopWorkspaceRepresentation
{
    internal const string NotRequiredReason = "desktop_not_required";

    /// <summary>The caller identity of the desktop legacy release policy's system releases.</summary>
    internal const string SystemCallerIdentity = "system:desktop-legacy-policy";

    internal static string? Reason(AgentTask task) => task.DesktopWorkspaceKind switch
    {
        DesktopWorkspaceKind.RefOnly => NotRequiredReason,
        DesktopWorkspaceKind.Checkout when task.TaskRefWorkspaceBindingId is null => null,
        DesktopWorkspaceKind.Checkout => "desktop_workspace_binding_contradictory",
        _ => "desktop_workspace_kind_invalid"
    };

    internal static WorktreeRemoval NotRequired(Guid? binding) => binding is null || binding == Guid.Empty
        ? new(false, false, false, "ref_only_binding_required")
        : new(false, false, false, null)
        {
            DesktopCleanupDisposition = DesktopCleanupDisposition.NotRequired,
            DesktopWorkspaceKind = DesktopWorkspaceKind.RefOnly,
            TaskRefWorkspaceBindingId = binding
        };
}
