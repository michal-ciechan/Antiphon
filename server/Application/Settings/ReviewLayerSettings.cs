using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #174: layered configuration bundles, section <c>Review:Layers</c>. A bundle is one folder (a team repo, or one folder
/// of a shared prompts repo) at a pinned commit or a floating ref, holding <c>layer.yaml</c>, <c>policy.yaml</c>,
/// <c>workflow.yaml</c> (an overlay), <c>models.yaml</c>, <c>checks/</c>, <c>checks.patch.yaml</c>, <c>prompts/</c>, optional
/// <c>facets/&lt;name&gt;/</c> and <c>sources.lock</c>. Layers, lowest first: system defaults, the org/instance layer (today's instance
/// settings and files, then <see cref="Org"/>), the repo's layer team (<see cref="Teams"/>), the language/framework facets the
/// facet selector picks (none by default), the repo's own <c>.antiphon/review/</c> at the base SHA, then run and eval overrides.
/// Nothing is configured by default, and then every run reads its configuration exactly as before.
/// </summary>
public sealed class ReviewLayerSettings
{
    public const string SectionName = "Review:Layers";

    /// <summary>The <see cref="Teams"/> entry used for a team with no entry of its own; its path takes <c>{team}</c> and <c>{org}</c>.</summary>
    public const string DefaultTeam = "default";

    /// <summary>The completion chain a re-merge uses when <see cref="MergeChain"/> is not set: name the top-tier chain this.</summary>
    public const string DefaultMergeChain = "completions-deep";

    /// <summary>The org layer's bundle, above the instance's own settings and files.</summary>
    public ReviewBundleSourceSettings? Org { get; set; }

    /// <summary>
    /// Team bundles by team (<c>org/team</c> or the team's slug), plus <see cref="DefaultTeam"/> with a path template such as
    /// <c>teams/{team}</c> for every other team. The team is the repo's layer team (GitHub #100, #160).
    /// </summary>
    public Dictionary<string, ReviewBundleSourceSettings> Teams { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Facet bundles: one source whose path holds <c>{facet}</c>, for example <c>facets/{facet}</c>. Selection is GitHub #175.</summary>
    public ReviewBundleSourceSettings? Facets { get; set; }

    /// <summary>
    /// Also read the repo's own bundle files that only layering uses (<c>.antiphon/review/workflow.yaml</c>, <c>models.yaml</c>,
    /// <c>checks.patch.yaml</c>, <c>layer.yaml</c>) when no other bundle is configured. With any bundle configured they are read anyway.
    /// </summary>
    public bool RepoBundle { get; set; }

    /// <summary>The completion chain of the agent re-merge when an upstream bundle moves; null: <see cref="DefaultMergeChain"/>.</summary>
    public string? MergeChain { get; set; }

    /// <summary>A re-merge with no conflict and at least this confidence (0 to 1) is approved without a person.</summary>
    public double MergeMinConfidence { get; set; } = 0.8;

    public bool IsConfigured => Org is not null || Teams.Count > 0 || Facets is not null || RepoBundle;

    public string EffectiveMergeChain => string.IsNullOrWhiteSpace(MergeChain) ? DefaultMergeChain : MergeChain.Trim();

    /// <summary>Why the layer sources cannot work, each naming its key; empty when they can. Refused at startup.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (Org is { } org)
            Check($"{SectionName}:Org", org, null);
        foreach (var (team, source) in Teams)
            Check($"{SectionName}:Teams:{team}", source, string.Equals(team, DefaultTeam, StringComparison.OrdinalIgnoreCase) ? "{team}" : null);
        if (Facets is { } facets)
            Check($"{SectionName}:Facets", facets, "{facet}");
        if (MergeMinConfidence is < 0 or > 1)
            problems.Add($"{SectionName}:MergeMinConfidence is {MergeMinConfidence}; use a value from 0 to 1.");
        return problems;

        void Check(string key, ReviewBundleSourceSettings source, string? template)
        {
            if (string.IsNullOrWhiteSpace(source.Repo))
                problems.Add($"{key} needs a Repo (owner/name).");
            if (string.IsNullOrWhiteSpace(source.Sha) && string.IsNullOrWhiteSpace(source.Ref))
                problems.Add($"{key} needs a Sha (a pin) or a Ref (floating).");
            if (template is not null && (source.Path ?? "").IndexOf(template, StringComparison.Ordinal) < 0)
                problems.Add($"{key}:Path '{source.Path}' needs '{template}' to name each bundle's folder.");
        }
    }
}

/// <summary>GitHub #174: where one bundle lives: a repo and folder on a code host, at a pinned commit or a floating ref.</summary>
public sealed class ReviewBundleSourceSettings
{
    public ReviewHost Host { get; set; } = ReviewHost.GitHub;

    public string Repo { get; set; } = "";

    /// <summary>The bundle's folder in the repo (empty or <c>.</c>: the repo root); may hold <c>{team}</c>, <c>{org}</c> or <c>{facet}</c>.</summary>
    public string? Path { get; set; }

    /// <summary>The pinned commit: a run reads exactly this commit.</summary>
    public string? Sha { get; set; }

    /// <summary>A branch or tag, used without <see cref="Sha"/>: resolved to a commit at intake and stamped on the run.</summary>
    public string? Ref { get; set; }

    public ReviewBundleSourceSettings Clone() => new() { Host = Host, Repo = Repo, Path = Path, Sha = Sha, Ref = Ref };
}
