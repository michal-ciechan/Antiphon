using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>The reviewer instructions in force for a run: the section added to every pack, its layers and their hash (GitHub #72).</summary>
public sealed record ReviewerInstructions(string Section, IReadOnlyList<string> Layers, string? Hash)
{
    public static readonly ReviewerInstructions None = new("", [], null);

    /// <summary>
    /// GitHub #176 point 4: where each anchored or patched section sits in <see cref="Section"/> and who wrote it (the source names
    /// the anchor, its layer and the layers that patched it), for the pack's spans; null when no layer declares anchors or patches them.
    /// </summary>
    public IReadOnlyList<ReviewPromptSpan>? SectionSpans { get; init; }

    /// <summary>GitHub #176: the resolved prompt for the run's stamp (provenance and patch records); null when nothing was anchored or patched.</summary>
    public ReviewPromptStampEntry? Prompt { get; init; }

    /// <summary>
    /// GitHub #178: <see cref="Section"/> cut into the pieces each layer wrote (the heading, each layer's text, each anchored or
    /// patched section with who patched it), in order; they join to <see cref="Section"/>. Empty without instructions.
    /// </summary>
    public IReadOnlyList<ReviewPromptSegment> Segments { get; init; } = [];
}

/// <summary>
/// GitHub #72: a reviewer instructions layer for global rules that would otherwise be copied into every check:
/// "do not flag" rules, the comment shape, severity wording and writing style. The layers, in order, each winning over the
/// ones before it where they conflict: pinned sources in <c>instructions</c> mode (#67), the trust context configured for
/// the repo (<c>Review:TrustContext</c> / <c>Review:RepoTrustContext</c>, #154; none by default), the instance-wide file at
/// <c>Review:ReviewerInstructionsPath</c>, the instance's per-repo files (<c>Review:RepoReviewerInstructions</c>, #119; the
/// broadest match first: a <c>*</c> entry, then <c>owner/*</c>, then the repo by name), and the repo's own
/// <c>.antiphon/review/prompts/reviewer.md</c> at the base SHA. They are added as one section at the end of every
/// reviewer pack, so every runner sees them. GitHub #176: a layer bundle's anchored patches of <c>reviewer</c> change a named
/// section of a layer below it in place (append, prepend, replace, remove), in layer order; anchor markers are never rendered.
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
    /// after the instance's layers and before the repo's own file. GitHub #176: with <paramref name="patches"/>, a bundle with no
    /// reviewer prompt may be listed with empty text, so its patches apply at its place in the layer order.</param>
    /// <param name="patches">GitHub #176: the run's layer patches; those of <c>reviewer</c> apply after their layer's own text.</param>
    /// <param name="repoLayer">GitHub #176: the repo bundle's label: its patches apply after the repo's own file.</param>
    /// <param name="afterRepo">CARD-2337: path-bundle reviewer prompts, inserted after the repo file and before composition.</param>
    public static async Task<ReviewerInstructions> LoadAsync(string? instancePath, ICodeHost host, CodeHostTarget target, string baseSha,
        CancellationToken ct, IReadOnlyList<(string Name, string Text)>? sourceLayers = null,
        IReadOnlyList<ReviewRepoInstructionsSettings>? repoInstructions = null, string? trustContext = null,
        IReadOnlyList<(string Name, string Text)>? bundleLayers = null, ReviewPromptPatchSet? patches = null, string? repoLayer = null,
        IReadOnlyList<(string Name, string Text)>? afterRepo = null)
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

        // GitHub #174: the org, team and facet bundles' reviewer prompts, appended in layer order. GitHub #176: with patches, every
        // bundle keeps its place (empty text when it has no prompt of its own) so its patches apply after the layers above it.
        var patched = patches is { IsEmpty: false };
        layers.AddRange((bundleLayers ?? []).Where(l => patched || !string.IsNullOrWhiteSpace(l.Text)));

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

        layers.AddRange((afterRepo ?? []).Where(l => patched || !string.IsNullOrWhiteSpace(l.Text)));

        return Compose(layers, patches, repoLayer);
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

    public static ReviewerInstructions Compose(IReadOnlyList<(string Name, string Text)> layers, ReviewPromptPatchSet? patches = null,
        string? repoLayer = null)
    {
        var anchored = layers.Any(l => ReviewPromptAnchors.HasMarkers(l.Text));
        var hasPatches = patches is not null && patches.For(ReviewPromptTargets.Reviewer).Any();
        if (!anchored && !hasPatches)
            return ComposePlain(layers.Where(l => !(string.IsNullOrWhiteSpace(l.Text) && l.Name.StartsWith(BundlePrefix, StringComparison.Ordinal))).ToList());

        // GitHub #176: each layer's text as anchored sections; each bundle's patches of `reviewer` apply after its own text.
        var resolution = new ReviewPromptResolution(ReviewPromptTargets.Reviewer, patches ?? ReviewPromptPatchSet.Empty);
        foreach (var (name, text) in layers)
        {
            if (!string.IsNullOrWhiteSpace(text))
                resolution.Add(name, ReviewPromptAnchors.Parse(text, LayerOf(name)));
            resolution.ApplyLayer(name.StartsWith(BundlePrefix, StringComparison.Ordinal) ? name[BundlePrefix.Length..] : name == "repo" ? repoLayer : null);
        }

        resolution.ApplyRemaining();

        var section = new StringBuilder();
        var spans = new List<ReviewPromptSpan>();
        var names = new List<string>();
        // GitHub #178: where each layer's piece starts, for the effective configuration view.
        var marks = new List<(int At, ReviewPromptSegment Segment)> { (0, new ReviewPromptSegment("", ReviewPromptAnchors.BuiltIn)) };
        foreach (var (name, document) in resolution.Documents)
        {
            var rendered = document.Render();
            var trimmed = rendered.Trim();
            if (trimmed.Length == 0)
                continue;
            if (names.Count == 0)
                section.Append('\n').AppendLine(Heading)
                    .AppendLine("These apply to every check above. Where they conflict, a later layer wins: the repo layer over the instance layers.");
            names.Add(name);
            marks.Add((section.Length, new ReviewPromptSegment("", LayerOf(name))));
            section.AppendLine().Append("## ").Append(Title(name)).AppendLine();
            var at = section.Length;
            var lead = rendered.Length - rendered.TrimStart().Length;
            var offset = 0;
            foreach (var part in document.Sections)
            {
                var start = Math.Clamp(offset - lead, 0, trimmed.Length);
                offset += part.Rendered.Length;
                var end = Math.Clamp(offset - lead, 0, trimmed.Length);
                if (end > start && (part.Anchor is not null || part.PatchedBy.Count > 0))
                    spans.Add(new ReviewPromptSpan(SpanSource(part), at + start, end - start));
                if (end > start)
                    marks.Add((at + start, new ReviewPromptSegment("", part.Layer, part.Anchor) { PatchedBy = part.PatchedBy }));
            }

            section.AppendLine(trimmed);
        }

        if (names.Count == 0)
            return ReviewerInstructions.None with { Prompt = resolution.Touched ? resolution.Entry() : null };
        var content = section.ToString();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        return new ReviewerInstructions(content, names, hash)
        {
            SectionSpans = spans.Count == 0 ? null : spans,
            Prompt = resolution.Entry(),
            Segments = ReviewPromptSegment.Slice(content, marks),
        };
    }

    /// <summary>The section exactly as before GitHub #176: no layer declares anchors and no patch applies.</summary>
    private static ReviewerInstructions ComposePlain(IReadOnlyList<(string Name, string Text)> layers)
    {
        if (layers.Count == 0)
            return ReviewerInstructions.None;
        var section = new StringBuilder().Append('\n').AppendLine(Heading)
            .AppendLine("These apply to every check above. Where they conflict, a later layer wins: the repo layer over the instance layers.");
        var marks = new List<(int At, ReviewPromptSegment Segment)> { (0, new ReviewPromptSegment("", ReviewPromptAnchors.BuiltIn)) };
        foreach (var (name, text) in layers)
        {
            marks.Add((section.Length, new ReviewPromptSegment("", LayerOf(name))));
            section.AppendLine().Append("## ").Append(Title(name)).AppendLine().AppendLine(text.Trim());
        }

        var content = section.ToString();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        return new ReviewerInstructions(content, layers.Select(l => l.Name).ToList(), hash) { Segments = ReviewPromptSegment.Slice(content, marks) };
    }

    /// <summary>GitHub #176: a pack span's source for an anchored section: <c>policy#do-not-flag org org@sha12; append by team ...@sha12</c>.</summary>
    private static string SpanSource(ReviewPromptSection part) =>
        $"policy#{part.Anchor ?? "extends"} {part.Layer}{(part.PatchedBy.Count > 0 ? "; " + string.Join("; ", part.PatchedBy) : "")}";

    /// <summary>The layer a section's provenance names: a bundle's label, or the instructions layer's own name.</summary>
    private static string LayerOf(string name) => name.StartsWith(BundlePrefix, StringComparison.Ordinal) ? name[BundlePrefix.Length..] : name;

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
