using System.Collections.Concurrent;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Checks;
using Antiphon.Server.Application.Review.Layers;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Flows;

/// <summary>
/// GitHub #237: the flows a repo has at one commit, layered lowest first: the instance folder (<c>TeamHome:Flows:Directory</c>), the
/// org bundle's <c>flows/</c>, the repo's layer team's bundle <c>flows/</c> (the bundles <c>Review:Layers</c> configures for review), then
/// the repo's own <c>.antiphon/flows/</c> at the commit. A flow replaces a lower layer's flow of the same name; the highest layer that
/// marks one <c>default: true</c> names the default. With no flow anywhere the built-in one (build, code, merge) applies.
/// </summary>
public sealed class FlowCatalog(
    CodeHostRouter router,
    IOptions<ReviewSettings> review,
    IOptionsMonitor<TeamHomeSettings> teamHome,
    TimeProvider time,
    ILogger<FlowCatalog> logger,
    ReviewTriggerSnapshot? triggers = null)
{
    public const int MaxFilesPerLayer = 50;
    public const int MaxFileChars = 64_000;

    private static readonly ConcurrentDictionary<string, (DateTimeOffset At, FlowSet Set)> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static readonly FlowDefinition BuiltinFlow = new("default", true, "Built in: used when no layer declares a flow.", FlowMatch.None,
    [
        new FlowStage("build", "Build", null, null, null, null, null, null, false, null),
        new FlowStage("code", "Code review", FlowReviewKinds.Code, null, null, null, null, null, false, null),
        new FlowStage("merge", "Merge", null, null, null, null, null, null, false, null),
    ], null) { Layer = FlowLayers.Builtin, Location = "(built in)", Revision = "builtin" };

    /// <summary>Which repo, at which commit (null: its default branch now), and its repository key for the layer team.</summary>
    public sealed record Scope(ReviewHost Host, string Repo, string? Sha, string? RepositoryKey);

    public static void ClearCache() => Cache.Clear();

    public async Task<FlowSet> LoadAsync(Scope scope, CancellationToken ct)
    {
        var settings = teamHome.CurrentValue.Flows;
        var key = $"{scope.Host}|{scope.Repo.Trim()}|{scope.Sha ?? "(default)"}";
        if (Cache.TryGetValue(key, out var cached) && time.GetUtcNow() - cached.At < TimeSpan.FromMinutes(Math.Max(0, settings.CacheMinutes)))
            return cached.Set;

        var problems = new List<FlowProblem>();
        var layers = new List<FlowLayerRead>();
        var byName = new Dictionary<string, FlowDefinition>(StringComparer.OrdinalIgnoreCase);
        string? defaultFlow = null;

        void Apply(string layer, string location, string? sha, IReadOnlyList<(string Path, string Text)> files)
        {
            var defaults = new List<string>();
            foreach (var (path, text) in files)
            {
                var found = new List<string>();
                var flow = text.Length > MaxFileChars ? null : FlowParser.Parse(path, text, found);
                if (text.Length > MaxFileChars)
                    found.Add($"is {text.Length} characters; a flow file is at most {MaxFileChars}.");
                problems.AddRange(found.Select(m => new FlowProblem(layer, path, m)));
                if (flow is null)
                    continue;
                byName[flow.Name] = flow with { Layer = layer, Location = path, Sha = sha };
                if (flow.Default)
                    defaults.Add(flow.Name);
            }

            if (defaults.Count > 1)
                problems.Add(new FlowProblem(layer, location,
                    $"{defaults.Count} flows are marked default: true ({string.Join(", ", defaults)}); '{defaults[0]}' is used."));
            if (defaults.Count > 0)
                defaultFlow = defaults[0];
            layers.Add(new FlowLayerRead(layer, location, sha, files.Count));
        }

        if (!string.IsNullOrWhiteSpace(settings.Directory))
            Apply(FlowLayers.Instance, settings.Directory.Trim(), null, ReadInstance(settings.Directory.Trim(), problems));

        var layerSettings = review.Value.Layers;
        if (layerSettings?.Org is { } org)
        {
            var (location, sha, files) = await ReadBundleAsync(FlowLayers.Org, org, ReviewBundleLayout.Root(org.Path), problems, ct);
            if (location is not null)
                Apply(FlowLayers.Org, location, sha, files);
        }

        if (layerSettings is not null && await LayerTeamAsync(scope, ct) is { } team
            && ReviewLayerResolver.TeamSource(layerSettings, team) is { } teamSource)
        {
            var (location, sha, files) = await ReadBundleAsync(FlowLayers.Team, teamSource, ReviewLayerResolver.Template(teamSource.Path, team), problems, ct);
            if (location is not null)
                Apply(FlowLayers.Team, location, sha, files);
        }

        if (!string.IsNullOrWhiteSpace(scope.Repo))
        {
            var (repoSha, repoFiles) = await ReadRepoAsync(scope, problems, ct);
            if (repoSha is not null)
                Apply(FlowLayers.Repo, FlowLayers.RepoFolder, repoSha, repoFiles);
        }

        if (byName.Count == 0)
            byName[BuiltinFlow.Name] = BuiltinFlow;
        var flows = byName.Values.OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
        if (defaultFlow is null || !byName.ContainsKey(defaultFlow))
        {
            defaultFlow = flows[0].Name;
            if (flows.Count > 1)
                problems.Add(new FlowProblem(FlowLayers.Repo, FlowLayers.RepoFolder,
                    $"No flow is marked default: true; a change the classifier is unsure of uses '{defaultFlow}' (the first by name)."));
        }

        var set = new FlowSet(flows, byName[defaultFlow].Name, problems, layers);
        Cache[key] = (time.GetUtcNow(), set);
        return set;
    }

    private List<(string, string)> ReadInstance(string directory, List<FlowProblem> problems)
    {
        var files = new List<(string, string)>();
        try
        {
            if (!System.IO.Directory.Exists(directory))
            {
                problems.Add(new FlowProblem(FlowLayers.Instance, directory, "TeamHome:Flows:Directory does not exist."));
                return files;
            }

            foreach (var path in System.IO.Directory.EnumerateFiles(directory).Where(IsFlowFile).Order(StringComparer.Ordinal).Take(MaxFilesPerLayer))
                files.Add((Path.GetFileName(path), File.ReadAllText(path)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add(new FlowProblem(FlowLayers.Instance, directory, $"could not be read ({ex.Message})."));
        }

        return files;
    }

    private async Task<(string? Location, string? Sha, IReadOnlyList<(string, string)> Files)> ReadBundleAsync(string layer,
        ReviewBundleSourceSettings source, string root, List<FlowProblem> problems, CancellationToken ct)
    {
        var folder = root.Length == 0 ? FlowLayers.BundleFolder : $"{root}/{FlowLayers.BundleFolder}";
        var location = $"{source.Repo.Trim()}:{folder}";
        var found = new List<string>();
        try
        {
            var resolved = await ReviewSources.ResolveAsync(router, new ReviewSourceSettings
            {
                Name = $"flows:{layer}", Host = source.Host, Repo = source.Repo, Path = folder, Sha = source.Sha, Ref = source.Ref,
                Mode = ReviewLayerWatch.LayerMode,
            }, found, ct);
            problems.AddRange(found.Select(m => new FlowProblem(layer, location, m)));
            if (resolved is null)
                return (null, null, []);
            var binding = router.Resolve(source.Host, source.Repo.Trim(), null, null, null);
            return (location, resolved.Sha, await ReadFolderAsync(binding, resolved.Sha, folder, layer, location, problems, ct));
        }
        catch (CodeHostException ex)
        {
            problems.Add(new FlowProblem(layer, location, $"could not be read ({ex.Message})."));
            return (null, null, []);
        }
    }

    private async Task<(string? Sha, IReadOnlyList<(string, string)> Files)> ReadRepoAsync(Scope scope, List<FlowProblem> problems, CancellationToken ct)
    {
        try
        {
            var binding = router.Resolve(scope.Host, scope.Repo.Trim(), null, null, null);
            if (!binding.Host.Capabilities.CanReadFiles)
                return (null, []);
            var sha = scope.Sha;
            if (string.IsNullOrWhiteSpace(sha))
            {
                // A card with no PR yet: the tip of the repo's default branch as it is now.
                var branches = await binding.Host.ReadTemplateEvidenceAsync(binding.Target, CodeHostTemplateEvidence.DefaultBranch, "", ct);
                if (branches is not { Count: > 0 } || string.IsNullOrWhiteSpace(branches[0]))
                    return (null, []);
                sha = (await binding.Host.GetBranchStateAsync(binding.Target, branches[0], branches[0], ct)).BaseTipSha;
                if (string.IsNullOrWhiteSpace(sha))
                    return (null, []);
            }

            return (sha, await ReadFolderAsync(binding, sha, FlowLayers.RepoFolder, FlowLayers.Repo, FlowLayers.RepoFolder, problems, ct));
        }
        catch (Exception ex) when (ex is CodeHostException or HttpException or InvalidOperationException)
        {
            problems.Add(new FlowProblem(FlowLayers.Repo, FlowLayers.RepoFolder, $"could not be read ({ex.Message})."));
            return (null, []);
        }
    }

    private static async Task<IReadOnlyList<(string, string)>> ReadFolderAsync(CodeHostBinding binding, string sha, string folder, string layer,
        string location, List<FlowProblem> problems, CancellationToken ct)
    {
        IReadOnlyList<string> listed;
        try
        {
            listed = await binding.Host.ListFilesAsync(binding.Target, sha, folder, ct);
        }
        catch (CodeHostException ex) when (ex.Kind is CodeHostFailureKind.NotFound)
        {
            return [];
        }

        var prefix = folder.TrimEnd('/') + "/";
        var direct = listed.Where(p => p.StartsWith(prefix, StringComparison.Ordinal) && !p[prefix.Length..].Contains('/') && IsFlowFile(p))
            .Order(StringComparer.Ordinal).ToList();
        if (direct.Count > MaxFilesPerLayer)
            problems.Add(new FlowProblem(layer, location, $"holds {direct.Count} flow files; the first {MaxFilesPerLayer} by name are read."));
        var files = new List<(string, string)>();
        foreach (var path in direct.Take(MaxFilesPerLayer))
        {
            if (await binding.Host.ReadFileAsync(binding.Target, sha, path, ct) is { } text)
                files.Add((path, text));
        }

        return files;
    }

    private async Task<string?> LayerTeamAsync(Scope scope, CancellationToken ct)
    {
        if (triggers is null || string.IsNullOrWhiteSpace(scope.RepositoryKey))
            return null;
        try
        {
            var snapshot = await triggers.GetAsync(ct);
            var layer = await triggers.LayerTeamAsync(snapshot, new ReviewPollingRepo { Host = scope.Host, Repo = scope.Repo }, scope.RepositoryKey, ct);
            return layer.Team is { } team ? ReviewTriggerSnapshot.NormalizeTeam(team) : null;
        }
        catch (CodeHostException ex)
        {
            logger.LogDebug(ex, "The layer team of {Repo} could not be read for its flows", scope.Repo);
            return null;
        }
    }

    private static bool IsFlowFile(string path) =>
        path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".yml", StringComparison.OrdinalIgnoreCase);
}
