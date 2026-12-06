using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>The reviewer instructions in force for a run: the section added to every pack, its layers and their hash (GitHub #72).</summary>
public sealed record ReviewerInstructions(string Section, IReadOnlyList<string> Layers, string? Hash)
{
    public static readonly ReviewerInstructions None = new("", [], null);
}

/// <summary>
/// GitHub #72: a reviewer instructions layer for global rules that would otherwise be copied into every check:
/// "do not flag" rules, the comment shape, severity wording and writing style. The layers, in order, each winning over the
/// ones before it where they conflict: pinned sources in <c>instructions</c> mode (#67), the trust context configured for
/// the repo (<c>Review:TrustContext</c> / <c>Review:RepoTrustContext</c>, #154; none by default), the instance-wide file at
/// <c>Review:ReviewerInstructionsPath</c>, the instance's per-repo files (<c>Review:RepoReviewerInstructions</c>, #119; the
/// broadest match first: a <c>*</c> entry, then <c>owner/*</c>, then the repo by name), and the repo's own
/// <c>.antiphon/review/prompts/reviewer.md</c> at the base SHA. They are added as one section at the end of every
/// reviewer pack, so every runner sees them.
/// </summary>
public static class ReviewReviewerInstructions
{
    public const string RepoPath = ".antiphon/review/prompts/reviewer.md";
    public const string Heading = "# Reviewer instructions";

    /// <summary>The layer name of an instance per-repo entry (GitHub #119): this prefix and the entry's name.</summary>
    public const string InstanceRepoPrefix = "instance for ";

    /// <summary>The layer name of the configured trust context (GitHub #154).</summary>
    public const string TrustContextLayer = "trust context";

    /// <param name="bundleLayers">GitHub #174: each layer bundle's <c>prompts/reviewer.md</c> (org, team, facets, in layer order),
    /// after the instance's layers and before the repo's own file.</param>
    public static async Task<ReviewerInstructions> LoadAsync(string? instancePath, ICodeHost host, CodeHostTarget target, string baseSha,
        CancellationToken ct, IReadOnlyList<(string Name, string Text)>? sourceLayers = null,
        IReadOnlyList<ReviewRepoInstructionsSettings>? repoInstructions = null, string? trustContext = null,
        IReadOnlyList<(string Name, string Text)>? bundleLayers = null)
    {
        // GitHub #67: instructions from pinned external sources come first, under the instance and repo layers.
        var layers = new List<(string Name, string Text)>(sourceLayers ?? []);
        // GitHub #154: the trust context is configuration, never built in: a repo without one gets no threat model.
        if (!string.IsNullOrWhiteSpace(trustContext))
            layers.Add((TrustContextLayer, trustContext));
        if (!string.IsNullOrWhiteSpace(instancePath) && File.Exists(instancePath))
        {
            var text = await File.ReadAllTextAsync(instancePath, ct);
            if (!string.IsNullOrWhiteSpace(text))
                layers.Add(("instance", text));
        }

        // GitHub #119: repo- or team-scoped guidance kept on the instance, after the instance-wide file.
        foreach (var entry in ForRepo(repoInstructions ?? [], target.Repo))
        {
            if (string.IsNullOrWhiteSpace(entry.Path) || !File.Exists(entry.Path))
                continue;
            var text = await File.ReadAllTextAsync(entry.Path, ct);
            if (!string.IsNullOrWhiteSpace(text))
                layers.Add((InstanceRepoPrefix + (string.IsNullOrWhiteSpace(entry.Name) ? target.Repo : entry.Name.Trim()), text));
        }

        // GitHub #174: the org, team and facet bundles' reviewer prompts, appended in layer order (anchored patches are GitHub #176).
        layers.AddRange((bundleLayers ?? []).Where(l => !string.IsNullOrWhiteSpace(l.Text)));

        if (host.Capabilities.CanReadFiles && baseSha.Length > 0)
        {
            try
            {
                if (await host.ReadFileAsync(target, baseSha, RepoPath, ct) is { } repo && !string.IsNullOrWhiteSpace(repo))
                    layers.Add(("repo", repo));
            }
            catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.Unsupported)
            {
                // No repo layer.
            }
        }

        return Compose(layers);
    }

    /// <summary>
    /// GitHub #119: the per-repo entries that apply to <paramref name="repo"/>, broadest first (<c>*</c>, then <c>owner/*</c>,
    /// then the repo by name; configuration order within each), so the most specific comes last and wins on conflict.
    /// </summary>
    public static IReadOnlyList<ReviewRepoInstructionsSettings> ForRepo(IReadOnlyList<ReviewRepoInstructionsSettings> entries, string repo) =>
        entries.Select((entry, index) => (Entry: entry, Index: index, Rank: entry.Specificity(repo)))
            .Where(e => e.Rank >= 0)
            .OrderBy(e => e.Rank).ThenBy(e => e.Index)
            .Select(e => e.Entry).ToList();

    public static ReviewerInstructions Compose(IReadOnlyList<(string Name, string Text)> layers)
    {
        if (layers.Count == 0)
            return ReviewerInstructions.None;
        var section = new StringBuilder().Append('\n').AppendLine(Heading)
            .AppendLine("These apply to every check above. Where they conflict, a later layer wins: the repo layer over the instance layers.");
        foreach (var (name, text) in layers)
            section.AppendLine().Append("## ").Append(Title(name)).AppendLine().AppendLine(text.Trim());
        var content = section.ToString();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        return new ReviewerInstructions(content, layers.Select(l => l.Name).ToList(), hash);
    }

    private static string Title(string name) =>
        name == "repo" ? $"Repo ({RepoPath})"
        : name == "instance" ? "Instance"
        : name == TrustContextLayer ? "Trust context (threat model)"
        : name.StartsWith(InstanceRepoPrefix, StringComparison.Ordinal) ? "Instance, for " + name[InstanceRepoPrefix.Length..]
        : name.StartsWith(BundlePrefix, StringComparison.Ordinal) ? "Layer " + name[BundlePrefix.Length..]
        : name;

    /// <summary>GitHub #174: the layer name of a bundle's reviewer prompt: this prefix and the bundle's label.</summary>
    public const string BundlePrefix = "layer ";
}
