using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Settings;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>
/// GitHub #204: the scope a bundle file records in its front matter, <c>scope: { repos: [owner/name], teams: [org/team], paths: [glob] }</c>.
/// A learn proposal written into a shared config bundle (<c>Review:Learn:TargetLayer</c>, <c>TargetBundle</c>) records the repos (or teams)
/// and path globs its signals came from. A run reads a scoped prompt patch or check file only when its repo (and team) is in the scope; the
/// paths are named in the change's own text (<c>In `src/**`: ...</c>), so they are recorded, not filtered on. A file without a scope applies
/// to every run of its layer, as before, and a bundle read outside a run (a report, an audit) sees every file.
/// </summary>
public sealed record ReviewFileScope(IReadOnlyList<string> Repos, IReadOnlyList<string> Teams, IReadOnlyList<string> Paths)
{
    public const string Key = "scope";

    public static readonly ReviewFileScope None = new([], [], []);

    public bool IsEmpty => Repos.Count == 0 && Teams.Count == 0 && Paths.Count == 0;

    /// <summary>The scope in <paramref name="text"/>'s front matter (between <c>---</c> lines); <see cref="None"/> without one or when it does not read.</summary>
    public static ReviewFileScope Read(string? text)
    {
        if (string.IsNullOrEmpty(text) || !text.StartsWith("---", StringComparison.Ordinal) || !text.Contains(Key + ":", StringComparison.Ordinal))
            return None;
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        if (lines[0].TrimEnd() != "---" || Array.FindIndex(lines, 1, l => l.TrimEnd() == "---") is not (> 0 and var close))
            return None;
        try
        {
            return ReviewBundleYaml.Root(string.Join('\n', lines[1..close])) is { } front && ReviewBundleYaml.Child(front, Key) is YamlMappingNode scope
                ? new ReviewFileScope(ReviewBundleYaml.List(scope, "repos"), ReviewBundleYaml.List(scope, "teams"), ReviewBundleYaml.List(scope, "paths"))
                : None;
        }
        catch (Exception ex) when (ex is YamlException or FormatException)
        {
            return None;
        }
    }

    /// <summary>
    /// Whether a run of <paramref name="repo"/> (and <paramref name="team"/>) reads the file: no repo (no run) reads every file; a repo must
    /// match one of <see cref="Repos"/> (<c>owner/name</c>, <c>owner/*</c>, <c>*</c>) and a team one of <see cref="Teams"/> when they are set.
    /// </summary>
    public bool Applies(string? repo, string? team)
    {
        if (repo is null)
            return true;
        if (Repos.Count > 0 && ReviewRepoInstructionsSettings.MatchSpecificity(Repos, repo) < 0)
            return false;
        return Teams.Count == 0 || (team is not null && Teams.Any(t => SameTeam(t, team)));
    }

    private static bool SameTeam(string scoped, string team)
    {
        var (a, b) = (ReviewTriggerSnapshot.NormalizeTeam(scoped) ?? scoped.Trim().ToLowerInvariant(), ReviewTriggerSnapshot.NormalizeTeam(team) ?? team.Trim().ToLowerInvariant());
        return a == b || a.EndsWith("/" + b, StringComparison.Ordinal) || b.EndsWith("/" + a, StringComparison.Ordinal);
    }

    /// <summary>The front matter lines (<c>scope:</c> and its lists, each a JSON flow list YAML reads as is); empty for an empty scope.</summary>
    public string Yaml()
    {
        if (IsEmpty)
            return "";
        var text = new StringBuilder(Key).Append(":\n");
        foreach (var (name, values) in new[] { ("repos", Repos), ("teams", Teams), ("paths", Paths) })
        {
            if (values.Count > 0)
                text.Append("  ").Append(name).Append(": ").Append(JsonSerializer.Serialize(values)).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>The scope in words: <c>repos acme/widgets; paths src/**</c>.</summary>
    public string Describe() => string.Join("; ", new[] { ("repos", Repos), ("teams", Teams), ("paths", Paths) }
        .Where(p => p.Item2.Count > 0).Select(p => $"{p.Item1} {string.Join(", ", p.Item2)}"));
}
