using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// The audit detail of a <see cref="DelegationCapabilityEvent"/>: name, roots and the scope the row carries when the
/// event is written, optionally followed by <c>; reason=...</c>. Shared by <see cref="DelegationCapabilityService"/> and
/// the board/project delete cascade (CARD-2315), which revokes from the persistence layer. The detail is capped at
/// <see cref="DelegationCapabilityEvent.DetailMaxLength"/>; the reason is never the part that is cut.
/// </summary>
internal static class DelegationCapabilityEventDetail
{
    public static string For(DelegationCapability row, string? reason = null)
    {
        var roots = DelegationCapabilityRoots.Parse(row.RootsJson);
        var detail =
            $"name={row.Name}; roots={string.Join(", ", roots)}; boardId={row.BoardId}; projectId={row.ProjectId}";
        var suffix = reason is null ? string.Empty : $"; reason={reason}";
        var room = DelegationCapabilityEvent.DetailMaxLength - suffix.Length;
        if (detail.Length > room)
            detail = detail[..room];
        return detail + suffix;
    }
}
