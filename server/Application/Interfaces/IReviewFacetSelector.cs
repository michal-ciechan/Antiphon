namespace Antiphon.Server.Application.Interfaces;

/// <summary>GitHub #175: what a facet declares it applies to: globs over the changed paths and/or languages (<c>csharp</c>, <c>k8s</c>, ...).</summary>
public sealed record ReviewFacetSelectors(IReadOnlyList<string> Globs, IReadOnlyList<string> Languages)
{
    public bool IsEmpty => Globs.Count == 0 && Languages.Count == 0;
}

/// <summary>
/// GitHub #174: what a facet selection sees: the repo, the run's changed paths and the facet bundles that exist. GitHub #175: each
/// available facet's selectors (from its <c>layer.yaml</c>; empty for a facet that declares none), the declared <c>facetOrder</c>,
/// and the facets the run or its eval variant forces or excludes (facet name to who asked, for the reason).
/// </summary>
public sealed record ReviewFacetSelectionContext(string Repo, IReadOnlyList<string> ChangedPaths, IReadOnlyList<string> Available)
{
    public IReadOnlyDictionary<string, ReviewFacetSelectors> Selectors { get; init; } = new Dictionary<string, ReviewFacetSelectors>();

    public IReadOnlyList<string> Order { get; init; } = [];

    public IReadOnlyDictionary<string, string> Force { get; init; } = new Dictionary<string, string>();

    public IReadOnlyDictionary<string, string> Exclude { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// GitHub #174: one facet decision for a run and why (for example <c>12 of 14 production files match languages csharp</c>).
/// GitHub #175: <see cref="Selected"/> is false for a facet that was considered and does not apply; <see cref="Files"/> of
/// <see cref="Of"/> counts the production files that matched its selectors.
/// </summary>
public sealed record ReviewFacetChoice(string Name, string Reason)
{
    public bool Selected { get; init; } = true;

    public int? Files { get; init; }

    public int? Of { get; init; }
}

/// <summary>
/// GitHub #174: picks the language/framework facet bundles (<c>Review:Layers:Facets</c>, or a bundle's own <c>facets/&lt;name&gt;/</c>)
/// that layer between the team and the repo for one run, in the order they apply. GitHub #175: returns a decision for every facet
/// it considered (available, forced or excluded), selected ones first in <c>facetOrder</c>; the default selector matches each
/// facet's globs and languages against the PR's production files.
/// </summary>
public interface IReviewFacetSelector
{
    IReadOnlyList<ReviewFacetChoice> Select(ReviewFacetSelectionContext context);
}
