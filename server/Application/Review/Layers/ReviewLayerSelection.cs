using System.Text.Json.Serialization;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.FileSystemGlobbing;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>
/// GitHub #175: a run's own layer choices, over what Antiphon picks: the team whose bundle applies (<c>org/team</c>), facets to
/// apply whatever the diff holds (<see cref="Facets"/>), and facets to leave out (<see cref="ExcludeFacets"/>). A run request
/// (<c>POST /api/review-runs</c> <c>layerSelection</c>) and an eval variant (<c>layerSelection</c>) set them; the request's
/// fields win over the variant's.
/// </summary>
public sealed record ReviewLayerSelection
{
    public const int MaxFacets = 20;

    public string? Team { get; init; }

    public List<string>? Facets { get; init; }

    public List<string>? ExcludeFacets { get; init; }

    [JsonIgnore]
    public bool IsEmpty => string.IsNullOrWhiteSpace(Team) && Facets is not { Count: > 0 } && ExcludeFacets is not { Count: > 0 };

    /// <summary>Whether the selection can lower what a run reviews (another team, or a facet left out): a policy admin's choice.</summary>
    [JsonIgnore]
    public bool NarrowsReview => !string.IsNullOrWhiteSpace(Team) || ExcludeFacets is { Count: > 0 };

    /// <summary>Why the selection cannot apply, or null.</summary>
    public string? Problem()
    {
        if (Team is { } team && !string.IsNullOrWhiteSpace(team) && !ReviewLayerSettings.IsTeam(team))
            return $"layerSelection.team '{team}' is not org/team.";
        foreach (var (field, names) in new[] { ("facets", Facets), ("excludeFacets", ExcludeFacets) })
        {
            if (names is null)
                continue;
            if (names.Count > MaxFacets)
                return $"layerSelection.{field} lists at most {MaxFacets} facets.";
            if (names.FirstOrDefault(n => !ReviewLayerSettings.IsFacetName(n?.Trim())) is { } bad)
                return $"layerSelection.{field} '{bad}' is not a facet name (letters, digits, '-', '_' or '.').";
        }

        return (Facets ?? []).Select(f => f.Trim()).Intersect((ExcludeFacets ?? []).Select(f => f.Trim()), StringComparer.Ordinal).FirstOrDefault()
            is { } both ? $"layerSelection forces and excludes facet '{both}'." : null;
    }

    /// <summary>The selection for storage: trimmed, distinct, null when empty.</summary>
    public ReviewLayerSelection? Normalized()
    {
        var normalized = new ReviewLayerSelection
        {
            Team = string.IsNullOrWhiteSpace(Team) ? null : Team.Trim(),
            Facets = Names(Facets),
            ExcludeFacets = Names(ExcludeFacets),
        };
        return normalized.IsEmpty ? null : normalized;

        static List<string>? Names(List<string>? names) =>
            names?.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct(StringComparer.Ordinal).ToList() is { Count: > 0 } list ? list : null;
    }

    /// <summary>
    /// The run's selection (<paramref name="run"/>) over the eval variant's (<paramref name="variant"/>): the run's team wins; a facet
    /// the run forces is not excluded by the variant, and one the run excludes is not forced by it.
    /// </summary>
    public static (string? Team, string? TeamBy, Dictionary<string, string> Force, Dictionary<string, string> Exclude) Merge(
        ReviewLayerSelection? run, ReviewLayerSelection? variant)
    {
        var force = new Dictionary<string, string>(StringComparer.Ordinal);
        var exclude = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (selection, by) in new[] { (variant, "the eval variant"), (run, "the run") })
        {
            if (selection?.Normalized() is not { } own)
                continue;
            foreach (var name in own.Facets ?? [])
            {
                exclude.Remove(name);
                force[name] = by;
            }

            foreach (var name in own.ExcludeFacets ?? [])
            {
                force.Remove(name);
                exclude[name] = by;
            }
        }

        var team = run?.Normalized()?.Team is { } runTeam ? (runTeam, "chosen by the run")
            : variant?.Normalized()?.Team is { } variantTeam ? (variantTeam, "chosen by the eval variant")
            : ((string?)null, (string?)null);
        return (team.Item1, team.Item2, force, exclude);
    }
}

/// <summary>
/// GitHub #175: the team a run's team bundle comes from, by the explicit map <c>Review:Layers:RepoTeams</c>: the most specific
/// entry for the repo; with <c>Paths</c>, the team that owns most of the PR's changed files (a path belongs to the longest glob it
/// matches, else to the entry's <c>Team</c>); else the entry's <c>Team</c>. Null when no entry decides, and then the repo's layer
/// team applies (stored, else the CODEOWNERS catch-all owner).
/// </summary>
public static class ReviewLayerTeams
{
    public static (string Team, string Reason)? Mapped(ReviewLayerSettings layers, string repo, IReadOnlyList<string> changedPaths)
    {
        var entry = layers.RepoTeams.Select((e, index) => (Entry: e, Index: index, Rank: e.Specificity(repo)))
            .Where(e => e.Rank >= 0)
            .OrderByDescending(e => e.Rank).ThenByDescending(e => e.Index)
            .Select(e => e.Entry).FirstOrDefault();
        if (entry is null)
            return null;
        var pattern = entry.Repos.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r.Trim())
            .OrderByDescending(r => ReviewRepoInstructionsSettings.MatchSpecificity([r], repo)).First();
        if (entry.Paths.Count > 0 && changedPaths.Count > 0)
        {
            var globs = entry.Paths.Where(p => !string.IsNullOrWhiteSpace(p.Key) && ReviewTriggerSnapshot.NormalizeTeam(p.Value) is not null)
                .OrderByDescending(p => p.Key.Length).ThenBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => (Glob: p.Key.Trim(), Team: ReviewTriggerSnapshot.NormalizeTeam(p.Value)!, Matcher: GlobMatcher(p.Key.Trim()))).ToList();
            var fallback = entry.Team is { } whole ? ReviewTriggerSnapshot.NormalizeTeam(whole) : null;
            var owned = new Dictionary<string, (int Files, string Where)>(StringComparer.Ordinal);
            foreach (var path in changedPaths.Select(p => p.Replace('\\', '/').TrimStart('/')))
            {
                var owner = globs.FirstOrDefault(g => g.Matcher.Match(path).HasMatches);
                var team = owner.Team ?? fallback;
                if (team is null)
                    continue;
                var where = owner.Team is null ? "the rest of the repo" : owner.Glob;
                owned[team] = owned.TryGetValue(team, out var count) ? (count.Files + 1, count.Where) : (1, where);
            }

            if (owned.Count > 0)
            {
                var (team, (files, where)) = owned.OrderByDescending(o => o.Value.Files).ThenBy(o => o.Key, StringComparer.Ordinal).First();
                return (team, $"Review:Layers:RepoTeams {pattern}: owns {files} of {changedPaths.Count} changed files ({where})");
            }
        }

        return entry.Team is { } mapped && ReviewTriggerSnapshot.NormalizeTeam(mapped) is { } normalized
            ? (normalized, $"Review:Layers:RepoTeams {pattern}")
            : null;
    }

    private static Matcher GlobMatcher(string glob)
    {
        var matcher = new Matcher(StringComparison.Ordinal);
        matcher.AddInclude(glob);
        return matcher;
    }
}

/// <summary>
/// GitHub #175: the built-in selectors of well-known languages and frameworks, as globs over source files and project files
/// (<c>csharp</c>: <c>*.cs</c> and <c>*.csproj</c>; <c>go</c>: <c>*.go</c> and <c>go.mod</c>; <c>k8s</c>: kustomization files). A facet's
/// <c>layer.yaml</c> names them under <c>selectors.languages</c>; a facet that declares no selectors and is named after one (a
/// <c>csharp</c> facet) selects it.
/// </summary>
public static class ReviewFacetLanguages
{
    public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> Globs = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
    {
        ["csharp"] = ["**/*.cs", "**/*.csx", "**/*.razor", "**/*.cshtml", "**/*.csproj", "**/*.sln", "**/*.slnx", "**/Directory.Build.props",
            "**/Directory.Build.targets", "**/Directory.Packages.props", "**/global.json"],
        ["fsharp"] = ["**/*.fs", "**/*.fsi", "**/*.fsx", "**/*.fsproj"],
        ["typescript"] = ["**/*.ts", "**/*.tsx", "**/*.mts", "**/*.cts", "**/tsconfig.json", "**/tsconfig.*.json", "**/package.json"],
        ["javascript"] = ["**/*.js", "**/*.jsx", "**/*.mjs", "**/*.cjs", "**/package.json"],
        ["python"] = ["**/*.py", "**/*.pyi", "**/pyproject.toml", "**/setup.py", "**/setup.cfg", "**/requirements*.txt", "**/Pipfile"],
        ["go"] = ["**/*.go", "**/go.mod"],
        ["java"] = ["**/*.java", "**/pom.xml", "**/build.gradle"],
        ["kotlin"] = ["**/*.kt", "**/*.kts"],
        ["rust"] = ["**/*.rs", "**/Cargo.toml"],
        ["ruby"] = ["**/*.rb", "**/Gemfile", "**/*.gemspec"],
        ["php"] = ["**/*.php", "**/composer.json"],
        ["swift"] = ["**/*.swift", "**/Package.swift"],
        ["cpp"] = ["**/*.c", "**/*.cc", "**/*.cpp", "**/*.cxx", "**/*.h", "**/*.hh", "**/*.hpp", "**/*.hxx", "**/CMakeLists.txt"],
        ["sql"] = ["**/*.sql"],
        ["shell"] = ["**/*.sh", "**/*.bash"],
        ["powershell"] = ["**/*.ps1", "**/*.psm1", "**/*.psd1"],
        ["terraform"] = ["**/*.tf", "**/*.tfvars"],
        ["docker"] = ["**/Dockerfile", "**/*.dockerfile", "**/docker-compose*.yml", "**/docker-compose*.yaml", "**/compose.yaml", "**/compose.yml"],
        ["k8s"] = ["**/kustomization.yaml", "**/kustomization.yml", "**/Kustomization"],
        ["helm"] = ["**/Chart.yaml"],
    };

    private static readonly IReadOnlyDictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["c#"] = "csharp", ["cs"] = "csharp", ["f#"] = "fsharp", ["ts"] = "typescript", ["js"] = "javascript", ["py"] = "python",
        ["golang"] = "go", ["kt"] = "kotlin", ["rs"] = "rust", ["rb"] = "ruby", ["c"] = "cpp", ["c++"] = "cpp", ["sh"] = "shell",
        ["bash"] = "shell", ["pwsh"] = "powershell", ["tf"] = "terraform", ["kubernetes"] = "k8s", ["kustomize"] = "k8s",
        ["dockerfile"] = "docker",
    };

    /// <summary>The language's canonical name (<c>C#</c> and <c>cs</c> are <c>csharp</c>), or null when it is not known.</summary>
    public static string? Canonical(string? language)
    {
        var name = (language ?? "").Trim().ToLowerInvariant();
        name = Aliases.GetValueOrDefault(name) ?? name;
        return Globs.ContainsKey(name) ? name : null;
    }
}

/// <summary>
/// GitHub #175: the default facet selection. A facet applies when at least one of the PR's production files (the files
/// <c>Review:Files</c> classes as production or config: code and its project, build and deploy files, not tests, docs, snapshots
/// or generated files; every changed file but generated ones when none is production) matches its selectors: the globs and
/// languages its <c>layer.yaml</c> declares, else the built-in language of its name. A facet the run or eval variant excludes never
/// applies; one it forces always does. Selected facets come first, in <c>facetOrder</c> (then by name); every decision carries
/// its file counts.
/// </summary>
public sealed class ReviewFacetSelector(ReviewFileClassifier? classifier = null) : IReviewFacetSelector
{
    public IReadOnlyList<ReviewFacetChoice> Select(ReviewFacetSelectionContext context)
    {
        var files = classifier ?? ReviewFileClassifier.Default;
        var changed = context.ChangedPaths.Select(p => p.Replace('\\', '/').TrimStart('/')).Where(p => p.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var counted = changed.Where(p => files.Classify(p) is ReviewFileClass.Production or ReviewFileClass.Config).ToList();
        var noun = "production files";
        if (counted.Count == 0)
        {
            counted = changed.Where(p => files.Classify(p) != ReviewFileClass.Generated).ToList();
            noun = "changed files (none is production)";
        }

        var names = context.Available.Concat(context.Force.Keys).Concat(context.Exclude.Keys)
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()).Distinct(StringComparer.Ordinal).ToList();
        var decisions = new List<ReviewFacetChoice>();
        foreach (var name in names)
        {
            var selectors = context.Selectors.GetValueOrDefault(name) is { IsEmpty: false } declared ? declared
                : ReviewFacetLanguages.Canonical(name) is { } language ? new ReviewFacetSelectors([], [language])
                : null;
            var (matched, what) = selectors is null ? (0, "") : Count(selectors, counted);
            var counts = selectors is null ? "" : $"{matched} of {counted.Count} {noun} match {what}";
            if (context.Exclude.TryGetValue(name, out var excludedBy))
                decisions.Add(new ReviewFacetChoice(name, $"excluded by {excludedBy}{(counts.Length == 0 ? "" : $"; {counts}")}")
                    { Selected = false, Files = selectors is null ? null : matched, Of = selectors is null ? null : counted.Count });
            else if (context.Force.TryGetValue(name, out var forcedBy))
                decisions.Add(new ReviewFacetChoice(name, $"forced by {forcedBy}{(counts.Length == 0 ? "" : $"; {counts}")}")
                    { Files = selectors is null ? null : matched, Of = selectors is null ? null : counted.Count });
            else if (selectors is null)
                decisions.Add(new ReviewFacetChoice(name, "declares no selectors (layer.yaml selectors: globs or languages) and is not a known language")
                    { Selected = false });
            else
                decisions.Add(new ReviewFacetChoice(name, counts) { Selected = matched > 0, Files = matched, Of = counted.Count });
        }

        var order = context.Order.Select(n => n.Trim()).Distinct(StringComparer.Ordinal).ToList();
        return decisions
            .OrderBy(d => d.Selected ? 0 : 1)
            .ThenBy(d => order.IndexOf(d.Name) is >= 0 and var at ? at : int.MaxValue)
            .ThenBy(d => d.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>How many of <paramref name="paths"/> the selectors match, and the selectors in words.</summary>
    internal static (int Matched, string What) Count(ReviewFacetSelectors selectors, IReadOnlyList<string> paths)
    {
        var globs = new Matcher(StringComparison.Ordinal);
        var known = new Matcher(StringComparison.OrdinalIgnoreCase);
        var userGlobs = selectors.Globs.Where(g => !string.IsNullOrWhiteSpace(g)).Select(g => g.Trim().TrimStart('/')).ToList();
        globs.AddIncludePatterns(userGlobs);
        var languages = new List<string>();
        var unknown = new List<string>();
        foreach (var language in selectors.Languages)
        {
            if (ReviewFacetLanguages.Canonical(language) is { } canonical)
            {
                languages.Add(canonical);
                known.AddIncludePatterns(ReviewFacetLanguages.Globs[canonical]);
            }
            else
            {
                unknown.Add(language);
            }
        }

        var matched = paths.Count(p => (userGlobs.Count > 0 && globs.Match(p).HasMatches) || (languages.Count > 0 && known.Match(p).HasMatches));
        var what = new List<string>();
        if (languages.Count > 0)
            what.Add($"languages {string.Join(", ", languages.Distinct(StringComparer.Ordinal))}");
        if (userGlobs.Count > 0)
            what.Add($"globs {string.Join(", ", userGlobs)}");
        if (unknown.Count > 0)
            what.Add($"unknown languages {string.Join(", ", unknown)}");
        return (matched, string.Join(" or ", what));
    }
}
