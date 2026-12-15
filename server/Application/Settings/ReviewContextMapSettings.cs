using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

/// <summary>GitHub #274: a repository reviewed under another name (an eval alias) that shares its context-miss map.</summary>
public sealed class ReviewContextMapAlias
{
    /// <summary>The other name, <c>owner/name</c>.</summary>
    public string Alias { get; set; } = "";

    /// <summary>The repository whose map it shares, <c>owner/name</c>.</summary>
    public string Repo { get; set; } = "";
}

/// <summary>
/// GitHub #274: <c>Review:ContextMap</c>, the per-repository context-miss map: the files, folders and search patterns reviewers of a
/// repository looked up beyond their packs, ranked by distinct pull requests weighted by age. The context plan's history (GitHub #172)
/// reads the same ranking. Read per use, so an override applies at once.
/// </summary>
public sealed class ReviewContextMapSettings
{
    public const string SectionName = "Review:ContextMap";

    /// <summary>A pull request's evidence counts half after this many days, a quarter after twice as many.</summary>
    public double HalfLifeDays { get; set; } = 14;

    /// <summary>The distinct pull requests an item needs before it counts as repo-wide (and the context plan considers it from another pull request).</summary>
    public int MinPullRequests { get; set; } = 2;

    /// <summary>Evidence older than this many days is not read.</summary>
    public int MaxAgeDays { get; set; } = 120;

    /// <summary>The most recent read rows (and, separately, search rows) the map reads, so a busy repository stays a bounded query.</summary>
    public int MaxRows { get; set; } = 50_000;

    /// <summary>Repositories reviewed under another name that share a map (an eval alias of the repository it replays).</summary>
    public List<ReviewContextMapAlias> Aliases { get; set; } = [];

    /// <summary>The repository whose map <paramref name="repo"/> reads, lower-case: its alias target, else itself.</summary>
    public string Canonical(string repo)
    {
        var name = repo.Trim();
        var alias = Aliases.FirstOrDefault(a => string.Equals(a.Alias.Trim(), name, StringComparison.OrdinalIgnoreCase));
        return (alias?.Repo.Trim() ?? name).ToLowerInvariant();
    }

    /// <summary>Every repository name whose evidence goes in <paramref name="canonical"/>'s map, lower-case.</summary>
    public IReadOnlyList<string> Names(string canonical) =>
        Aliases.Where(a => string.Equals(a.Repo.Trim(), canonical, StringComparison.OrdinalIgnoreCase)).Select(a => a.Alias.Trim().ToLowerInvariant())
            .Prepend(canonical.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToList();
}

/// <summary>GitHub #274: a bad <c>Review:ContextMap</c> value stops startup (and refuses an override) with its key.</summary>
public sealed class ReviewContextMapSettingsValidator : IValidateOptions<ReviewContextMapSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewContextMapSettings options)
    {
        var problems = new List<string>();
        var section = ReviewContextMapSettings.SectionName;
        if (!double.IsFinite(options.HalfLifeDays) || options.HalfLifeDays is < 0.5 or > 3650)
            problems.Add($"{section}:HalfLifeDays must be between 0.5 and 3650.");
        if (options.MinPullRequests is < 1 or > 100)
            problems.Add($"{section}:MinPullRequests must be between 1 and 100.");
        if (options.MaxAgeDays is < 1 or > 3650)
            problems.Add($"{section}:MaxAgeDays must be between 1 and 3650.");
        if (options.MaxRows is < 100 or > 1_000_000)
            problems.Add($"{section}:MaxRows must be between 100 and 1000000.");
        foreach (var (alias, i) in options.Aliases.Select((a, i) => (a, i)))
        {
            if (!IsRepo(alias.Alias) || !IsRepo(alias.Repo))
                problems.Add($"{section}:Aliases:{i} needs Alias and Repo as owner/name.");
            else if (string.Equals(alias.Alias.Trim(), alias.Repo.Trim(), StringComparison.OrdinalIgnoreCase))
                problems.Add($"{section}:Aliases:{i} maps {alias.Alias} to itself.");
        }

        var repeated = options.Aliases.GroupBy(a => a.Alias.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (repeated is not null)
            problems.Add($"{section}:Aliases names {repeated.Key} more than once.");
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }

    private static bool IsRepo(string? value) =>
        value?.Trim() is { Length: > 2 } repo && repo.IndexOf('/') is > 0 and var slash && slash < repo.Length - 1 && repo.IndexOf('/', slash + 1) < 0;
}
