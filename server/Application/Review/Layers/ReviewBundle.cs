using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>GitHub #174: the layer kinds of the resolution stack, lowest first (system defaults and the instance sit below them).</summary>
public static class ReviewLayerKinds
{
    public const string Org = "org";
    public const string Team = "team";
    public const string Facet = "facet";
    public const string Repo = "repo";

    /// <summary>CARD-2337: one glob-selected bundle under the reviewed repo, applied after the repo root.</summary>
    public const string Path = "path";

    public static readonly IReadOnlyList<string> All = [Org, Team, Facet, Repo, Path];

    /// <summary>The layers an eval variant may point at a candidate ref (the repo layer is the case's own base SHA).</summary>
    public static readonly IReadOnlyList<string> Overridable = [Org, Team, Facet];

    /// <summary>Org, team and facet. A path bundle is applied after the repo root, not with these.</summary>
    public static bool AboveRepo(string? kind) => kind is Org or Team or Facet;
}

/// <summary>GitHub #174: one bundle's layout: the files a bundle folder may hold, relative to the folder.</summary>
public static class ReviewBundleLayout
{
    public const string LayerFile = "layer.yaml";
    public const string PolicyFile = "policy.yaml";
    public const string WorkflowFile = "workflow.yaml";
    public const string ModelsFile = "models.yaml";
    public const string ChecksPatchFile = "checks.patch.yaml";
    public const string LockFile = "sources.lock";
    public const string ChecksFolder = "checks/";
    public const string PromptsFolder = "prompts/";
    public const string FacetsFolder = "facets/";
    public const string ReviewerPrompt = "prompts/reviewer.md";

    /// <summary>The repo layer's folder at the base SHA.</summary>
    public const string RepoRoot = ".antiphon/review";

    /// <summary>CARD-2337: path bundles live at <c>.antiphon/review/paths/&lt;name&gt;/</c>.</summary>
    public const string PathsFolder = "paths/";

    public static readonly IReadOnlyList<string> RootFiles = [LayerFile, PolicyFile, WorkflowFile, ModelsFile, ChecksPatchFile, LockFile];

    /// <summary>
    /// The repo layer's files that only layering reads: its checks, <c>prompts/reviewer.md</c> and <c>policy.yaml</c> are read by
    /// the catalogue (#73), the reviewer instructions (#72) and the policy resolver (#160) as before.
    /// </summary>
    public static readonly IReadOnlyList<string> RepoOnlyFiles = [LayerFile, WorkflowFile, ModelsFile, ChecksPatchFile, LockFile];

    public static bool InLayout(string relative) =>
        RootFiles.Contains(relative, StringComparer.Ordinal)
        || (relative.StartsWith(ChecksFolder, StringComparison.Ordinal) && relative.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        || (relative.StartsWith(PromptsFolder, StringComparison.Ordinal)
            && (relative.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || relative.EndsWith(".tpl", StringComparison.OrdinalIgnoreCase)));

    /// <summary>A bundle folder as given in settings: no surrounding slashes; <c>.</c> is the repo root.</summary>
    public static string Root(string? path)
    {
        var root = (path ?? "").Trim().Trim('/');
        return root == "." ? "" : root;
    }
}

/// <summary>GitHub #174: a parent pin in <c>layer.yaml</c> or <c>sources.lock</c>: where the upstream lives and the commit this layer was written against.</summary>
public sealed record ReviewBundlePin(string? Repo, string? Path, string? Ref, string? Sha)
{
    /// <summary>GitHub #177: the <c>system</c> parent's Antiphon version (<c>parents.system.version</c>); null for a repo pin.</summary>
    public string? Version { get; init; }
}

/// <summary>CARD-2337: one <c>paths:</c> entry in the repo <c>layer.yaml</c>: the bundle name and the globs that select it.</summary>
public sealed record ReviewBundlePathEntry(string Name, IReadOnlyList<string> Match);

/// <summary>
/// GitHub #174: a bundle's <c>layer.yaml</c>: its name, the layer it overrides (<c>parent</c>), its selectors (globs and languages,
/// read by facet selection in GitHub #175), its guards (GitHub #179: <see cref="Guards"/>), and its parent pins. GitHub #175:
/// an org or team bundle's <c>facetOrder</c>, the order its facets apply in. CARD-2337: the repo file's <c>paths:</c> list.
/// </summary>
public sealed record ReviewBundleLayerFile(string? Name, string? Parent, IReadOnlyList<string> Globs, IReadOnlyList<string> Languages,
    IReadOnlyDictionary<string, ReviewBundlePin> Pins, bool HasGuards)
{
    public static readonly ReviewBundleLayerFile Empty = new(null, null, [], [], new Dictionary<string, ReviewBundlePin>(), false);

    /// <summary>GitHub #175: the facets in the order they apply when several do; empty when the file declares none.</summary>
    public IReadOnlyList<string> FacetOrder { get; init; } = [];

    /// <summary>GitHub #175: the selectors a facet declares (empty for none).</summary>
    public ReviewFacetSelectors Selectors => new(Globs, Languages);

    /// <summary>
    /// GitHub #176 point 6: <c>guards: { lockAnchors: [...] }</c>: anchors (<c>do-not-flag</c>, or <c>reviewer-brief#answer-format</c>
    /// for one prompt) the layers below this one may append or prepend to but not replace or remove.
    /// </summary>
    public IReadOnlyList<string> LockAnchors => Guards.LockAnchors;

    /// <summary>GitHub #179: every guard this layer sets for the layers below it (checks, workflow nodes, model tiers, anchors, policy).</summary>
    public ReviewLayerGuards Guards { get; init; } = ReviewLayerGuards.Empty;

    /// <summary>GitHub #68 (owner steer 2026-12-08): <c>merge: { minConfidence, maxDiffLines }</c>, this layer's re-merge gate over the instance's.</summary>
    public ReviewLayerMergeOverrides Merge { get; init; } = ReviewLayerMergeOverrides.None;

    /// <summary>CARD-2337: the repo <c>layer.yaml</c> <c>paths:</c> entries that parsed. Empty when the key is absent or not a sequence.</summary>
    public IReadOnlyList<ReviewBundlePathEntry> Paths { get; init; } = [];

    public static ReviewBundleLayerFile Parse(string? text, string label, List<string>? problems)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Empty;
        try
        {
            if (ReviewBundleYaml.Root(text) is not { } root)
                return Empty;
            var selectors = ReviewBundleYaml.Child(root, "selectors") as YamlMappingNode;
            return new ReviewBundleLayerFile(ReviewBundleYaml.Scalar(root, "name"), ReviewBundleYaml.Scalar(root, "parent"),
                selectors is null ? [] : ReviewBundleYaml.List(selectors, "globs"), selectors is null ? [] : ReviewBundleYaml.List(selectors, "languages"),
                ReviewBundleYaml.Pins(ReviewBundleYaml.Child(root, "pins")), ReviewBundleYaml.Child(root, "guards") is not null)
            {
                FacetOrder = ReviewBundleYaml.List(root, "facetOrder"),
                Guards = ReviewLayerGuards.Parse(ReviewBundleYaml.Child(root, "guards"), label, problems),
                Merge = ReviewLayerMergeOverrides.Parse(root, label, problems),
                Paths = ReadPaths(root, label, problems),
            };
        }
        catch (Exception ex) when (ex is YamlException or FormatException)
        {
            problems?.Add($"{label}: {ReviewBundleLayout.LayerFile} was left out: {ex.Message}");
            return Empty;
        }
    }

    /// <summary>
    /// CARD-2337: <c>paths:</c> as a sequence of <c>name</c> plus <c>match</c>. A value that is not a sequence is one problem and no
    /// entries. An entry whose name is not a facet name, or whose match glob is blank, contains <c>\</c> or starts with <c>/</c>, is a
    /// problem and is skipped.
    /// </summary>
    private static IReadOnlyList<ReviewBundlePathEntry> ReadPaths(YamlMappingNode root, string label, List<string>? problems)
    {
        if (ReviewBundleYaml.Child(root, "paths") is not { } node)
            return [];
        if (node is not YamlSequenceNode sequence)
        {
            problems?.Add($"{label}: {ReviewBundleLayout.LayerFile} paths is not a sequence; no path bundle was read.");
            return [];
        }

        var entries = new List<ReviewBundlePathEntry>();
        var index = 0;
        foreach (var child in sequence.Children)
        {
            index++;
            if (child is not YamlMappingNode map)
            {
                problems?.Add($"{label}: {ReviewBundleLayout.LayerFile} paths:{index} is not a mapping; it was left out.");
                continue;
            }

            var name = ReviewBundleYaml.Scalar(map, "name");
            var match = MatchGlobs(ReviewBundleYaml.Child(map, "match"));
            if (name is not { } pathName || !ReviewLayerSettings.IsFacetName(pathName) || match.Count == 0
                || match.Any(glob => glob.Length == 0 || glob.Contains('\\') || glob.StartsWith('/')))
            {
                problems?.Add($"{label}: {ReviewBundleLayout.LayerFile} paths:{index} '{name}' was left out"
                    + " (the name must be a facet name, and each match glob must be a non-blank repo-relative path with no '\\').");
                continue;
            }

            entries.Add(new ReviewBundlePathEntry(pathName, match));
        }

        return entries;
    }

    /// <summary>CARD-2337: <c>match</c> globs, including blanks. <see cref="ReviewBundleYaml.List"/> drops blanks, and a blank glob is a problem.</summary>
    private static List<string> MatchGlobs(YamlNode? node) => node switch
    {
        YamlSequenceNode sequence => sequence.Children.OfType<YamlScalarNode>().Select(scalar => (scalar.Value ?? "").Trim()).ToList(),
        YamlScalarNode { Value: { } single } => [single.Trim()],
        _ => [],
    };
}

/// <summary>
/// GitHub #68 (owner steer 2026-12-08): a layer's own re-merge gate in its <c>layer.yaml</c>, <c>merge: { minConfidence: 0.9, maxDiffLines: 0 }</c>:
/// the confidence bar (0 to 1) and the changed-line limit (0: no limit) of this layer's re-merge, over the instance's and the bundle settings'.
/// A value out of range is a problem and is left out.
/// </summary>
public sealed record ReviewLayerMergeOverrides(double? MinConfidence, int? MaxDiffLines)
{
    public static readonly ReviewLayerMergeOverrides None = new(null, null);

    public static ReviewLayerMergeOverrides Parse(YamlMappingNode root, string label, List<string>? problems)
    {
        if (ReviewBundleYaml.Child(root, "merge") is not YamlMappingNode merge)
            return None;
        double? confidence = null;
        int? lines = null;
        if (ReviewBundleYaml.Scalar(merge, "minConfidence") is { Length: > 0 } c)
        {
            if (double.TryParse(c, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) && value is >= 0 and <= 1)
                confidence = value;
            else
                problems?.Add($"{label}: {ReviewBundleLayout.LayerFile} merge.minConfidence '{c}' is not a number from 0 to 1; it was left out.");
        }

        if (ReviewBundleYaml.Scalar(merge, "maxDiffLines") is { Length: > 0 } l)
        {
            if (int.TryParse(l, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) && value >= 0)
                lines = value;
            else
                problems?.Add($"{label}: {ReviewBundleLayout.LayerFile} merge.maxDiffLines '{l}' is not 0 (no limit) or more; it was left out.");
        }

        return new ReviewLayerMergeOverrides(confidence, lines);
    }

    /// <summary>The overrides of one <c>layer.yaml</c> text (none when it is empty or unreadable).</summary>
    public static ReviewLayerMergeOverrides Of(string? layerYaml, string label, List<string>? problems)
    {
        if (string.IsNullOrWhiteSpace(layerYaml))
            return None;
        try
        {
            return ReviewBundleYaml.Root(layerYaml) is { } root ? Parse(root, label, problems) : None;
        }
        catch (Exception ex) when (ex is YamlException or FormatException)
        {
            return None;
        }
    }
}

/// <summary>
/// GitHub #174: <c>sources.lock</c>, written by Antiphon (the re-merge proposal) and never by hand: per parent, where it lives and
/// the commit the layer was written against, plus the merges recorded so far. GitHub #177: the per-item lock and its last merged
/// texts are read and written by <see cref="ReviewLayerLock"/>; this writer delegates to it.
/// </summary>
public static class ReviewBundleLock
{
    public static IReadOnlyDictionary<string, ReviewBundlePin> Parents(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new Dictionary<string, ReviewBundlePin>();
        try
        {
            return ReviewBundleYaml.Root(text) is { } root ? ReviewBundleYaml.Pins(ReviewBundleYaml.Child(root, "parents")) : new Dictionary<string, ReviewBundlePin>();
        }
        catch (Exception ex) when (ex is YamlException or FormatException)
        {
            return new Dictionary<string, ReviewBundlePin>();
        }
    }

    /// <summary>
    /// GitHub #176 point 5: the per-anchor hashes (<c>anchors: { "reviewer#do-not-flag": &lt;sha256&gt; }</c>): for each anchor the
    /// layer's patches name, the hash of that section in the parent the layer was last merged onto. Empty when none are recorded.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Anchors(string? text)
    {
        var anchors = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text))
            return anchors;
        try
        {
            if (ReviewBundleYaml.Root(text) is { } root && ReviewBundleYaml.Child(root, "anchors") is YamlMappingNode mapping)
            {
                foreach (var (key, value) in mapping.Children)
                {
                    if (key is YamlScalarNode { Value: { Length: > 0 } anchor } && value is YamlScalarNode { Value: { Length: > 0 } hash })
                        anchors[anchor.Trim()] = hash.Trim().ToLowerInvariant();
                }
            }
        }
        catch (Exception ex) when (ex is YamlException or FormatException)
        {
            // An unreadable lock records no anchors.
        }

        return anchors;
    }

    /// <summary>
    /// The lock after a merge: <paramref name="parent"/> moved to <paramref name="toSha"/> and the merge appended to <c>merges</c>.
    /// GitHub #176: with <paramref name="anchors"/>, the per-anchor hashes of the layer's patches against the new parent.
    /// GitHub #177: with <paramref name="items"/>, the per-item lock of every override (anchors, nodes, checks) against the new parent,
    /// the last merged texts of their touched parts, the Antiphon version as the <c>system</c> parent, and the merges recorded in
    /// <paramref name="previous"/> before this one.
    /// </summary>
    public static string Write(IReadOnlyDictionary<string, ReviewBundlePin> parents, string parent, string fromSha, string toSha, string method,
        string? model, double confidence, string approvedBy, IReadOnlyDictionary<string, string>? anchors = null, ReviewLayerLock? previous = null,
        IReadOnlyDictionary<string, ReviewLockItem>? items = null, IReadOnlyDictionary<string, string>? texts = null)
    {
        var pins = new Dictionary<string, ReviewBundlePin>(StringComparer.Ordinal);
        foreach (var (name, pin) in parents)
            pins[name] = name == parent ? pin with { Sha = toSha } : pin;
        if (items is { Count: > 0 })
            pins[ReviewLayerLock.SystemParent] = new ReviewBundlePin(null, null, null, null) { Version = Services.AntiphonVersion.Sha };
        var merges = new List<ReviewLockMerge>(previous?.Merges ?? [])
        {
            new(parent, fromSha, toSha, method, model, confidence, approvedBy),
        };
        return new ReviewLayerLock(pins, items ?? new Dictionary<string, ReviewLockItem>(), merges,
            anchors ?? new Dictionary<string, string>(), texts ?? new Dictionary<string, string>()).Write();
    }
}

/// <summary>GitHub #174: one bundle read at one commit: its layer, where it came from, and its files by path inside the bundle.</summary>
public sealed record ReviewBundle(
    string Kind,
    string Name,
    ReviewHost Host,
    string Repo,
    string Root,
    string Sha,
    bool Pinned,
    string? Ref,
    IReadOnlyDictionary<string, string> Files,
    IReadOnlyList<string> FacetNames)
{
    /// <summary>An eval variant pointed this layer at a candidate ref (GitHub #174 point 8).</summary>
    public bool Candidate { get; init; }

    /// <summary>Why this bundle applies to the run (the repo's layer team, a facet choice, the org layer).</summary>
    public string? Selected { get; init; }

    /// <summary>
    /// GitHub #175: the <c>layer.yaml</c> of each nested facet (<c>facets/&lt;name&gt;/layer.yaml</c>), read at intake so facet
    /// selection sees the facets' selectors; not part of <see cref="Files"/> or the hash (a chosen facet is read as its own bundle).
    /// </summary>
    public IReadOnlyDictionary<string, string> FacetLayers { get; init; } = new Dictionary<string, string>();

    /// <summary><c>team acme/payments@0123456789ab</c>; the repo layer is <c>repo@sha12</c>.</summary>
    public string Label => Kind == ReviewLayerKinds.Repo ? $"repo@{Short(Sha)}" : $"{Kind} {Name}@{Short(Sha)}";

    public string? File(string relative) => Files.TryGetValue(relative, out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;

    /// <summary>
    /// GitHub #204: the run this bundle was read for (its repo and team): a check or prompt patch file whose front matter records a
    /// <see cref="ReviewFileScope"/> is read only by runs in that scope. Null (a bundle read outside a run): every file.
    /// </summary>
    public string? ScopeRepo { get; init; }

    public string? ScopeTeam { get; init; }

    /// <summary>GitHub #204: this bundle as read for a run of <paramref name="repo"/> and <paramref name="team"/>.</summary>
    public ReviewBundle For(string? repo, string? team) =>
        string.Equals(ScopeRepo, repo, StringComparison.Ordinal) && string.Equals(ScopeTeam, team, StringComparison.Ordinal) ? this
            : this with { ScopeRepo = repo, ScopeTeam = team };

    private bool InScope(string text) => ScopeRepo is null || ReviewFileScope.Read(text).Applies(ScopeRepo, ScopeTeam);

    /// <summary>The bundle's check files (<c>checks/**/*.md</c>), by path inside <c>checks/</c>; GitHub #204: those in the run's scope.</summary>
    public IEnumerable<(string Relative, string Text)> CheckFiles => Files
        .Where(f => f.Key.StartsWith(ReviewBundleLayout.ChecksFolder, StringComparison.Ordinal) && f.Key.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        .Where(f => InScope(f.Value))
        .OrderBy(f => f.Key, StringComparer.Ordinal)
        .Select(f => (f.Key[ReviewBundleLayout.ChecksFolder.Length..], f.Value));

    /// <summary>
    /// GitHub #176: the bundle's anchored prompt patches (<c>prompts/**/*.patch.md</c>), by path inside the bundle, in path order; GitHub
    /// #204: those in the run's scope.
    /// </summary>
    public IEnumerable<(string Relative, string Text)> PatchFiles => Files
        .Where(f => ReviewPromptPatchFile.IsPatch(f.Key))
        .Where(f => InScope(f.Value))
        .OrderBy(f => f.Key, StringComparer.Ordinal)
        .Select(f => (f.Key, f.Value));

    /// <summary>GitHub #176: the bundle's own copy of a state template (<c>prompts/&lt;name&gt;.tpl</c>), or null.</summary>
    public string? TemplateFile(string name) => File($"{ReviewBundleLayout.PromptsFolder}{name}.tpl");

    private string? _hash;

    /// <summary>SHA-256 over the bundle's files (path and text, in path order): what the run read from it.</summary>
    public string Hash => _hash ??= HashOf(Files);

    public static string HashOf(IReadOnlyDictionary<string, string> files)
    {
        var canonical = new StringBuilder();
        foreach (var (path, text) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
            canonical.Append(path).Append('\0').Append(text.ReplaceLineEndings("\n")).Append('\0');
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    }

    public ReviewBundleLayerFile Layer(List<string>? problems = null) => ReviewBundleLayerFile.Parse(File(ReviewBundleLayout.LayerFile), Label, problems);

    private ReviewLayerLock? _lock;

    /// <summary>
    /// GitHub #177: the bundle's <c>sources.lock</c> (per-item hashes, parents, merges); empty when it has none. CARD-2338 S4: a lock that
    /// records a context (<see cref="ReviewLayerLock.Context"/>) other than <see cref="LockContext"/> is no lock: it was written against
    /// other layers below this one, so it supplies no history.
    /// </summary>
    public ReviewLayerLock Lock => (_lock ??= ReviewLayerLock.Parse(File(ReviewBundleLayout.LockFile))) is { Context: { } recorded } parsed
        && LockContext is { } wanted && !string.Equals(recorded, wanted, StringComparison.OrdinalIgnoreCase) ? ReviewLayerLock.Empty : _lock;

    /// <summary>
    /// CARD-2338 S4: for the repo root, the context of the layers the run reads below it (<see cref="ReviewLayerLock.ContextOf"/>); null where no
    /// context applies (an org, team or facet bundle, or a bundle read outside a run).
    /// </summary>
    public string? LockContext { get; init; }

    /// <summary>CARD-2338 S4: <see cref="Files"/> without a check or prompt patch file scoped to another repo or team (GitHub #204).</summary>
    public IReadOnlyDictionary<string, string> ScopedFiles => ScopeRepo is null ? Files
        : Files.Where(f => !(f.Key.StartsWith(ReviewBundleLayout.ChecksFolder, StringComparison.Ordinal) || ReviewPromptPatchFile.IsPatch(f.Key)) || InScope(f.Value))
            .ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);

    public ReviewConfigBundleEntry Entry() =>
        new(Kind, Name, Host, Repo, Root, Sha, Pinned, Ref, Hash, Files.Count, Candidate ? true : null, Selected);

    internal static string Short(string sha) => sha.Length > 12 ? sha[..12] : sha;
}

/// <summary>GitHub #174: reads bundle folders through the code host's file reads (fakes in tests).</summary>
public static class ReviewBundleReader
{
    public const int MaxFiles = 400;
    public const int MaxFileChars = 200_000;

    /// <summary>Lists <paramref name="root"/> at <paramref name="sha"/> and reads every file of the layout; nested facet folders are named, not read.</summary>
    public static async Task<(IReadOnlyDictionary<string, string> Files, IReadOnlyList<string> Facets)> ReadAsync(ICodeHost host, CodeHostTarget target,
        string sha, string root, string label, List<string> problems, CancellationToken ct)
    {
        var listed = await host.ListFilesAsync(target, sha, root, ct);
        var prefix = root.Length == 0 ? "" : root + "/";
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var facets = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var path in listed.Order(StringComparer.Ordinal))
        {
            if (!path.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            var relative = path[prefix.Length..];
            if (relative.StartsWith(ReviewBundleLayout.FacetsFolder, StringComparison.Ordinal))
            {
                var rest = relative[ReviewBundleLayout.FacetsFolder.Length..];
                if (rest.IndexOf('/') is > 0 and var slash)
                    facets.Add(rest[..slash]);
                continue;
            }

            if (!ReviewBundleLayout.InLayout(relative))
                continue;
            if (files.Count >= MaxFiles)
            {
                problems.Add($"{label}: more than {MaxFiles} bundle files; the rest were left out.");
                break;
            }

            var text = await ReadOrNullAsync(host, target, sha, path, ct);
            if (text is null)
                continue;
            if (text.Length > MaxFileChars)
            {
                problems.Add($"{label}: {relative} is over {MaxFileChars} characters and was left out.");
                continue;
            }

            files[relative] = text;
        }

        return (files, facets.ToList());
    }

    /// <summary>Reads the named files under <paramref name="root"/> directly, with no listing (the repo layer); a missing file is left out.</summary>
    public static async Task<IReadOnlyDictionary<string, string>> ReadNamedAsync(ICodeHost host, CodeHostTarget target, string sha, string root,
        IEnumerable<string> names, CancellationToken ct)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (await ReadOrNullAsync(host, target, sha, root.Length == 0 ? name : $"{root}/{name}", ct) is { } text && text.Length <= MaxFileChars)
                files[name] = text;
        }

        return files;
    }

    /// <summary>
    /// The repo layer's bundle files at <paramref name="sha"/>: the named files only layering reads, and GitHub #176: its anchored
    /// prompt patches (<c>.antiphon/review/prompts/**/*.patch.md</c>), listed. A folder that cannot be listed holds no patches.
    /// </summary>
    public static async Task<IReadOnlyDictionary<string, string>> ReadRepoAsync(ICodeHost host, CodeHostTarget target, string sha, CancellationToken ct)
    {
        var files = new SortedDictionary<string, string>(
            (await ReadNamedAsync(host, target, sha, ReviewBundleLayout.RepoRoot, ReviewBundleLayout.RepoOnlyFiles, ct)).ToDictionary(), StringComparer.Ordinal);
        var prefix = ReviewBundleLayout.RepoRoot + "/";
        IReadOnlyList<string> listed;
        try
        {
            listed = await host.ListFilesAsync(target, sha, prefix + ReviewBundleLayout.PromptsFolder.TrimEnd('/'), ct);
        }
        catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.Unsupported)
        {
            return files;
        }

        foreach (var path in listed.Where(p => p.StartsWith(prefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).Take(MaxFiles))
        {
            var relative = path[prefix.Length..];
            if ((ReviewPromptPatchFile.IsPatch(relative) || ReviewDeckPrompts.IsDeckPromptFile(relative))
                && await ReadOrNullAsync(host, target, sha, path, ct) is { } text && text.Length <= MaxFileChars)
                files[relative] = text;
        }

        return files;
    }

    private static async Task<string?> ReadOrNullAsync(ICodeHost host, CodeHostTarget target, string sha, string path, CancellationToken ct)
    {
        try
        {
            return await host.ReadFileAsync(target, sha, path, ct);
        }
        catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound or CodeHostFailureKind.Unsupported or CodeHostFailureKind.TooLarge)
        {
            return null;
        }
    }
}

/// <summary>GitHub #174: one bundle a run read: its layer, source, commit (pinned or the floating ref it resolved), content hash and file count.</summary>
public sealed record ReviewConfigBundleEntry(
    string Kind,
    string Name,
    ReviewHost Host,
    string Repo,
    string Path,
    string Sha,
    bool Pinned,
    string? Ref,
    string Hash,
    int Files,
    bool? Candidate = null,
    string? Selected = null);

/// <summary>
/// GitHub #174: the resolved bundle set stamped on a run (<c>ReviewRuns.ConfigBundles</c>): every bundle read, in layer order, the
/// team and facets chosen and why, what was left out, and one hash over the bundles' hashes. The run reads its bundles at these
/// commits for its whole life. GitHub #175: why the team is the run's (<see cref="TeamReason"/>), and the facets considered that
/// do not apply (<see cref="SkippedFacets"/>), each with its file counts, so the run shows both decisions.
/// </summary>
public sealed record ReviewConfigBundleStamp(
    IReadOnlyList<ReviewConfigBundleEntry> Bundles,
    string? Team,
    IReadOnlyList<ReviewFacetChoice> Facets,
    IReadOnlyList<string> Problems,
    string Hash)
{
    /// <summary>What happened to the layers' workflow overlays at intake (applied, conflicted, or not used under a saved revision).</summary>
    public IReadOnlyList<string> Workflow { get; init; } = [];

    /// <summary>
    /// GitHub #81 follow-up: the workflow nodes the run's overlays skipped (<c>skip</c>, a soft remove: the node's incoming edges go to its
    /// successor), each with the layer that skipped it (<c>instance</c>, a bundle label, or <c>run</c>); null when none was skipped.
    /// </summary>
    public IReadOnlyList<Workflows.WorkflowSkippedNode>? SkippedNodes { get; init; }

    /// <summary>GitHub #81 follow-up: one line for the intake step naming each skipped node and its layer; empty when none.</summary>
    public string SkippedLine() =>
        SkippedNodes is { Count: > 0 } skipped ? $"Skipped nodes: {string.Join("; ", skipped.Select(s => s.Describe()))}." : "";

    /// <summary>GitHub #175: how the team was chosen (the run, a path or repo entry of <c>Review:Layers:RepoTeams</c>, the layer team).</summary>
    public string? TeamReason { get; init; }

    /// <summary>GitHub #175: the facets considered for the run that do not apply, and why (no matching file, excluded by the run).</summary>
    public IReadOnlyList<ReviewFacetChoice> SkippedFacets { get; init; } = [];

    /// <summary>
    /// GitHub #176: each prompt the layers patched or whose upstream declares anchors (the reviewer brief, the reviewer instructions,
    /// a check, a state template), as the run resolved it: every anchored or patched section with the layer that wrote it and who
    /// patched it (point 4), and each patch operation with the anchor and the hash of the section it was applied to (point 5).
    /// Recorded by the steps that resolve them; null when no prompt was patched.
    /// </summary>
    public IReadOnlyList<ReviewPromptStampEntry>? Prompts { get; init; }

    /// <summary>
    /// GitHub #176: the run's prompt patch conflicts (a missing or locked anchor, an unreadable patch): the run used the last good
    /// resolved prompt for each. Null when there are none: a run with one is flagged here and in its step summaries.
    /// </summary>
    public IReadOnlyList<string>? PromptConflicts { get; init; }

    /// <summary>
    /// GitHub #177 point 5: one hash per kind of configuration the bundles hold (<c>prompts</c>, <c>checks</c>, <c>workflow</c>,
    /// <c>models</c>, <c>policy</c>, <c>layers</c>), over each bundle's files of that kind by path and content, in layer order. The
    /// model-call cache keys take the kinds a call reads, so a change to a prompt misses and a change to the workflow still hits.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Kinds { get; init; }

    /// <summary>GitHub #177 point 5: one hash of all the resolved inputs: the per-kind hashes together.</summary>
    public string? ConfigHash { get; init; }

    /// <summary>
    /// GitHub #177 point 5: the lock state of every override the run used: each prompt patch, workflow overlay and checks patch of every
    /// bundle, its drift state against the upstream the run read, its touched parts, and what the run did about it. Recorded by the
    /// steps that resolve each kind (intake for the workflow, the catalogue for checks, the steps that resolve prompts); null for none.
    /// </summary>
    public IReadOnlyList<ReviewLayerItemState>? Items { get; init; }

    /// <summary>GitHub #177: one line per item the run flags (<c>drifted-touched</c>, <c>conflict</c>); null when there are none.</summary>
    public IReadOnlyList<string>? Drift { get; init; }

    /// <summary>
    /// GitHub #179: every change a guard refused (or a model route it raised, or a pull request's own review configuration change it would
    /// refuse), with the guard, the layer that set it and the layer that tried; null when no guard acted. The run used the guarded value
    /// for each and the layers' other changes.
    /// </summary>
    public IReadOnlyList<ReviewGuardDecision>? Guards { get; init; }

    /// <summary>GitHub #179: the stamp with <paramref name="decisions"/> added (one per kind, layer, target, change and outcome).</summary>
    public ReviewConfigBundleStamp WithGuards(IEnumerable<ReviewGuardDecision> decisions)
    {
        var added = decisions.ToList();
        if (added.Count == 0)
            return this;
        var keys = added.Select(d => d.Key).ToHashSet(StringComparer.Ordinal);
        var merged = (Guards ?? []).Where(g => !keys.Contains(g.Key)).Concat(added).ToList();
        return this with { Guards = merged };
    }

    /// <summary>GitHub #179: one line for a step's summary naming each change a guard refused or raised; empty when none.</summary>
    public string GuardLine(params string[] kinds)
    {
        var lines = (Guards ?? []).Where(g => kinds.Length == 0 || kinds.Contains(g.Kind)).Select(g => g.Describe()).ToList();
        return lines.Count == 0 ? "" : $"Guards: {string.Join(" | ", lines)}";
    }

    /// <summary>GitHub #179: an empty stamp to carry guard decisions for a run with no layer bundle (its cache keys and bundles are unchanged).</summary>
    public static ReviewConfigBundleStamp ForGuards() => new([], null, [], [], "");

    /// <summary>The stamp with <paramref name="entry"/> in place of the prompt's earlier entry, and the conflicts recomputed.</summary>
    public ReviewConfigBundleStamp WithPrompt(ReviewPromptStampEntry entry)
    {
        var prompts = (Prompts ?? []).Where(p => p.Target != entry.Target).Append(entry).OrderBy(p => p.Target, StringComparer.Ordinal).ToList();
        var conflicts = prompts.SelectMany(p => p.Conflicts()).ToList();
        return (this with { Prompts = prompts, PromptConflicts = conflicts.Count == 0 ? null : conflicts }).WithItems(entry.Items)
            .WithGuards(entry.GuardDecisions());
    }

    /// <summary>
    /// GitHub #177: the stamp with <paramref name="items"/> in place of the same items' earlier states, the flagged lines recomputed, and
    /// each flagged item of an org or team bundle naming the watched upstream whose re-merge it requests (GitHub #68, #174).
    /// </summary>
    public ReviewConfigBundleStamp WithItems(IEnumerable<ReviewLayerItemState> items)
    {
        var added = items.Select(WithReMerge).ToList();
        if (added.Count == 0)
            return this;
        var keys = added.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
        var merged = (Items ?? []).Where(i => !keys.Contains(i.Key)).Concat(added)
            .OrderBy(i => Bundles.ToList().FindIndex(b => Label(b) == i.Layer)).ThenBy(i => i.File, StringComparer.Ordinal)
            .ThenBy(i => i.Target, StringComparer.Ordinal).ToList();
        var drift = merged.Where(i => ReviewDriftStates.Flags(i.State)).Select(i => i.Describe()).ToList();
        return this with { Items = merged, Drift = drift.Count == 0 ? null : drift };
    }

    /// <summary>GitHub #177: one line for a step's summary naming each flagged item and what the run did; empty when none is flagged.</summary>
    public string DriftLine() => Drift is { Count: > 0 } drift ? $"Layer drift: {string.Join("; ", drift)}." : "";

    /// <summary>The label a bundle entry's items carry (<see cref="ReviewBundle.Label"/>).</summary>
    public static string Label(ReviewConfigBundleEntry entry) =>
        entry.Kind == ReviewLayerKinds.Repo ? $"repo@{ReviewBundle.Short(entry.Sha)}" : $"{entry.Kind} {entry.Name}@{ReviewBundle.Short(entry.Sha)}";

    private ReviewLayerItemState WithReMerge(ReviewLayerItemState item)
    {
        if (!ReviewDriftStates.Flags(item.State) || item.ReMerge is not null
            || Bundles.FirstOrDefault(b => Label(b) == item.Layer) is not { Kind: ReviewLayerKinds.Org or ReviewLayerKinds.Team } bundle
            || ReviewLayerDrift.ParentKind(item.BaseLayer) is not { } parent || parent == bundle.Kind)
            return item;
        return item with { ReMerge = $"{ReviewLayerWatch.NamePrefix}{bundle.Kind}-{ReviewLayerWatch.Slug(bundle.Name)}-from-{ReviewLayerWatch.Slug(parent)}" };
    }

    /// <summary>The stamp of <paramref name="bundles"/>; <paramref name="facets"/> holds every facet decision, selected or not.</summary>
    public static ReviewConfigBundleStamp Of(IReadOnlyList<ReviewBundle> bundles, string? team, IReadOnlyList<ReviewFacetChoice> facets,
        IReadOnlyList<string> problems, string? teamReason = null)
    {
        var entries = bundles.Select(b => b.Entry()).ToList();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join("\n", entries.Select(e => $"{e.Kind}|{e.Name}|{e.Repo}|{e.Path}|{e.Sha}|{e.Hash}")))));
        var kinds = KindHashes(bundles);
        return new ReviewConfigBundleStamp(entries, team, facets.Where(f => f.Selected).ToList(), problems, hash)
        {
            TeamReason = teamReason,
            SkippedFacets = facets.Where(f => !f.Selected).ToList(),
            Kinds = kinds,
            ConfigHash = Sha(string.Join("\n", kinds.Select(k => $"{k.Key}={k.Value}"))),
        };
    }

    /// <summary>GitHub #177: the kinds of configuration <see cref="Kinds"/> hashes.</summary>
    public static readonly IReadOnlyList<string> KindNames = ["checks", "layers", "models", "policy", "prompts", "workflow"];

    /// <summary>The kind a bundle file configures.</summary>
    public static string KindOf(string path) =>
        path.StartsWith(ReviewBundleLayout.PromptsFolder, StringComparison.Ordinal) ? "prompts"
        : path.StartsWith(ReviewBundleLayout.ChecksFolder, StringComparison.Ordinal) || path == ReviewBundleLayout.ChecksPatchFile ? "checks"
        : path == ReviewBundleLayout.WorkflowFile ? "workflow"
        : path == ReviewBundleLayout.ModelsFile ? "models"
        : path == ReviewBundleLayout.PolicyFile ? "policy"
        : "layers";

    /// <summary>Per kind, the hash of every bundle's files of that kind (bundle kind and name, path, content), in layer order.</summary>
    public static IReadOnlyDictionary<string, string> KindHashes(IReadOnlyList<ReviewBundle> bundles)
    {
        var lines = KindNames.ToDictionary(k => k, _ => new StringBuilder(), StringComparer.Ordinal);
        foreach (var bundle in bundles)
        {
            foreach (var (path, text) in bundle.Files.OrderBy(f => f.Key, StringComparer.Ordinal))
                lines[KindOf(path)].Append(bundle.Kind).Append(' ').Append(bundle.Name).Append('|').Append(path).Append('|')
                    .Append(Sha(text.ReplaceLineEndings("\n"))).Append('\n');
        }

        return new SortedDictionary<string, string>(lines.ToDictionary(l => l.Key, l => Sha(l.Value.ToString())), StringComparer.Ordinal);
    }

    private static string Sha(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// GitHub #175: one line for the intake step: the team and why, each facet that applies and each that does not, and why;
    /// for example <c>Layers: team acme/payments (Review:Layers:RepoTeams acme/widgets); facet csharp (3 of 3 production files
    /// match languages csharp); not k8s (0 of 3 production files match globs **/kustomization.yaml).</c>
    /// </summary>
    public string Explain()
    {
        var parts = new List<string>();
        if (Team is { } team)
            parts.Add(TeamReason is { } why ? $"team {team} ({why})" : $"team {team}");
        parts.AddRange(Facets.Select(f => $"facet {f.Name} ({f.Reason})"));
        parts.AddRange(SkippedFacets.Select(f => $"not {f.Name} ({f.Reason})"));
        if (Bundles.FirstOrDefault(b => b.Kind == ReviewLayerKinds.Path)?.Selected is { Length: > 0 } selected)
            parts.Add(selected);
        return parts.Count == 0 ? "" : $"Layers: {string.Join("; ", parts)}.";
    }

    public string ToJson() => JsonSerializer.Serialize(this, ReviewWalk.Json);

    /// <summary>The stamp stored on a run, or null (no stamp, or one that no longer reads).</summary>
    public static ReviewConfigBundleStamp? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<ReviewConfigBundleStamp>(json, ReviewWalk.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>GitHub #174: small YAML readers shared by the bundle files.</summary>
internal static class ReviewBundleYaml
{
    public static YamlMappingNode? Root(string text)
    {
        var docs = SafeYaml.Load(text, maxDepth: 32, maxNodes: 10_000).Documents;
        if (docs.Count == 0 || docs[0].RootNode is YamlScalarNode { Value: null or "" })
            return null;
        return docs.Count == 1 && docs[0].RootNode is YamlMappingNode root ? root : throw new FormatException("The file must be one YAML mapping.");
    }

    public static YamlNode? Child(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    public static string? Scalar(YamlMappingNode node, string key) => Child(node, key) is YamlScalarNode { Value: { } value } ? value.Trim() : null;

    public static IReadOnlyList<string> List(YamlMappingNode node, string key) => Child(node, key) switch
    {
        YamlSequenceNode sequence => sequence.Children.OfType<YamlScalarNode>().Select(s => (s.Value ?? "").Trim()).Where(v => v.Length > 0).ToList(),
        YamlScalarNode { Value: { Length: > 0 } single } => [single.Trim()],
        _ => [],
    };

    public static IReadOnlyDictionary<string, ReviewBundlePin> Pins(YamlNode? node)
    {
        var pins = new Dictionary<string, ReviewBundlePin>(StringComparer.Ordinal);
        if (node is not YamlMappingNode mapping)
            return pins;
        foreach (var (key, value) in mapping.Children)
        {
            if (key is not YamlScalarNode { Value: { Length: > 0 } name } || value is not YamlMappingNode pin)
                continue;
            pins[name.Trim()] = new ReviewBundlePin(Scalar(pin, "repo"), Scalar(pin, "path"), Scalar(pin, "ref"), Scalar(pin, "sha"))
                { Version = Scalar(pin, "version") };
        }

        return pins;
    }
}
