namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #174: what a facet selection sees: the repo, the run's changed paths and the facet bundles that exist.</summary>
public sealed record ReviewFacetSelectionContext(string Repo, IReadOnlyList<string> ChangedPaths, IReadOnlyList<string> Available);

/// <summary>GitHub #174: one facet chosen for a run and why (for example <c>12 of 14 production files are C#</c>).</summary>
public sealed record ReviewFacetChoice(string Name, string Reason);

/// <summary>
/// GitHub #174: picks the language/framework facet bundles (<c>Review:Layers:Facets</c>, or a bundle's own <c>facets/&lt;name&gt;/</c>)
/// that layer between the team and the repo for one run, in the order they apply. The selection rules (globs, languages,
/// <c>facetOrder</c>) are GitHub #175; the default selector picks none.
/// </summary>
public interface IReviewFacetSelector
{
    IReadOnlyList<ReviewFacetChoice> Select(ReviewFacetSelectionContext context);
}
