using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Server.Application.Services;

/// <summary>Recorded desktop representation only; no remote workspace or deletion authority.</summary>
internal static class DesktopWorkspaceCleanup
{
    // CARD-1729 phase 7: the database-free members live in Core (DesktopWorkspaceRepresentation).
    internal const string NotRequiredReason = DesktopWorkspaceRepresentation.NotRequiredReason;

    internal static string? Reason(AgentTask task) => DesktopWorkspaceRepresentation.Reason(task);

    internal static async Task<WorktreeRemoval?> DecideAsync(AppDbContext db, AgentTask task, CancellationToken ct)
    {
        if (Reason(task) is not { } reason) return null;
        if (reason != NotRequiredReason) return new(false, false, false, reason);
        try
        {
            var context = await new TaskWorkspaceContextResolver(db).ResolveAsync(task, ct);
            return NotRequired(context.BindingId);
        }
        catch (ConflictException ex) { return new(false, false, false, ex.Code ?? "ref_only_binding_invalid"); }
    }

    internal static WorktreeRemoval NotRequired(Guid? binding) => DesktopWorkspaceRepresentation.NotRequired(binding);
}
