using Antiphon.Server.Infrastructure.Git;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>Every known endpoint in the generation is a deletion root, including mirrors.</summary>
internal static class CardDoneArtifactRoots
{
    public static async Task<IReadOnlyList<string>> ReadAsync(AppDbContext db, Guid cleanupId, CancellationToken ct)
    {
        return Expand(await new CardWorktreeMirrorCleanupStore(db).ListArtifactRootPathsAsync(cleanupId, ct));
    }

    internal static IReadOnlyList<string> Expand(IEnumerable<string> roots) =>
        roots.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal)
            .SelectMany(p => new[] { p, WorktreeSetAside.SetAsidePath(p) }).ToArray();
}
