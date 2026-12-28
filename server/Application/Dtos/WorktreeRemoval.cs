using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Dtos;

/// <summary>
/// Result of a best-effort worktree cleanup (CARD-0328). <see cref="IsClean"/> is true only when
/// nothing remains — residue names what is left and why.
/// </summary>
public sealed record WorktreeRemoval(
    bool Unregistered,
    bool DirectoryGone,
    bool BranchDeleted,
    string? Residue,
    WorktreeCleanupReference? Diagnostics = null)
{
    public bool IsClean => Residue is null && DesktopCleanupDisposition == Antiphon.Server.Domain.Enums.DesktopCleanupDisposition.Required;
    public DesktopCleanupDisposition DesktopCleanupDisposition { get; init; }
    public DesktopWorkspaceKind DesktopWorkspaceKind { get; init; }
    public Guid? TaskRefWorkspaceBindingId { get; init; }
    internal long? RemovedPayloadBytes { get; init; }

    /// <summary>
    /// CARD-0665 D-8: operator-facing detail beside the bare <see cref="Residue"/> code, such as
    /// the protected ignored paths that refused removal or the retained evidence count.
    /// </summary>
    public string? Detail { get; init; }

    /// <summary>The residue and its detail in one line.</summary>
    public string? Reason => Detail is null ? Residue : $"{Residue} ({Detail})";

    public static WorktreeRemoval Clean { get; } = new(true, true, true, null);
}

/// <summary>Refusal codes of a guarded removal that the release policy also reads. Here so that neither layer names the other.</summary>
public static class WorktreeRemovalReasons
{
    /// <summary>An entry whose path is too long for the delete to open.</summary>
    public const string PathTooLong = "worktree_path_too_long";

    /// <summary>An entry whose name Win32 cannot open.</summary>
    public const string PathNameUnsupported = "worktree_path_unsupported_name";
}
