namespace Antiphon.Server.Application.Settings;

/// <summary>
/// Code owners at intake (GitHub #75), section <c>Review:Owners</c>. CODEOWNERS at the base SHA comes first
/// (<c>.github/</c>, the root, then <c>docs/</c>); when there is none, or it matches none of the changed files,
/// the <see cref="Fallbacks"/> are tried in order until one gives an owner.
/// </summary>
public sealed class ReviewOwnerSettings
{
    public const string Catalog = "catalog";
    public const string Fixed = "fixed";

    /// <summary>
    /// The fallback sources, in order: <c>catalog</c> (a service catalog file's <c>spec.owner</c>, see
    /// <see cref="CatalogPath"/>) and <c>fixed</c> (the repo's <see cref="ReviewRepoOwners.Owners"/>). Empty: none.
    /// </summary>
    public List<string> Fallbacks { get; set; } = [];

    /// <summary>The service catalog file read at the base SHA, Backstage style: <c>spec.owner</c> is the owner.</summary>
    public string CatalogPath { get; set; } = "catalog-info.yaml";

    /// <summary>Per repo (<c>owner/name</c>): fixed owners, and fallbacks that replace the instance list.</summary>
    public Dictionary<string, ReviewRepoOwners> Repos { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> FallbacksFor(string repo) =>
        Repos.TryGetValue(repo, out var entry) && entry.Fallbacks is { Count: > 0 } own ? own : Fallbacks;

    public IReadOnlyList<string> FixedOwnersFor(string repo) =>
        Repos.TryGetValue(repo, out var entry) ? entry.Owners : [];
}

public sealed class ReviewRepoOwners
{
    /// <summary>Owners for the <c>fixed</c> fallback: <c>@org/team</c> or a login.</summary>
    public List<string> Owners { get; set; } = [];

    /// <summary>When set, this repo's fallback order instead of the instance's.</summary>
    public List<string>? Fallbacks { get; set; }
}
