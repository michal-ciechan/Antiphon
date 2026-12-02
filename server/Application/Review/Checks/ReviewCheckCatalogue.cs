using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Checks;

/// <summary>The checks a run selects from, where they came from, and the files that did not parse.</summary>
public sealed record ReviewCheckSet(IReadOnlyList<ReviewCheck> Checks, string Sources, IReadOnlyList<string> Problems);

/// <summary>
/// Loads the check catalogue (design 9, 10): the instance folder (<c>Review:InstanceChecksPath</c>),
/// then the repo's <c>.antiphon/review/checks/</c> at the base SHA through the code host when it can
/// read files (D-8: never the head's). Layers (GitHub #73): the built-in seeds (with Review:IncludeSeeds, the default,
/// else only when there are no other checks), then instance checks, then repo checks, each replacing a check below it
/// with the same id. A file that does not parse is skipped and reported.
/// </summary>
public sealed class ReviewCheckCatalogue(IOptions<ReviewSettings> settings, ILogger<ReviewCheckCatalogue> logger, CodeHostRouter? router = null,
    Interfaces.IReviewSourcePinStore? pins = null)
{
    public const string RepoChecksDirectory = ".antiphon/review/checks";
    public const string SeedResourcePrefix = "Antiphon.Server.Review.Checks.Seed/";

    public async Task<ReviewCheckSet> LoadAsync(CodeHostBinding binding, string baseSha, CancellationToken ct)
    {
        var problems = new List<string>();
        var instance = LoadInstance(problems);

        var repo = new List<ReviewCheck>();
        if (binding.Host.Capabilities.CanReadFiles)
        {
            var paths = await binding.Host.ListFilesAsync(binding.Target, baseSha, RepoChecksDirectory, ct);
            foreach (var path in paths.Where(p => p.EndsWith(".md", StringComparison.OrdinalIgnoreCase)).Order(StringComparer.Ordinal))
            {
                var text = await binding.Host.ReadFileAsync(binding.Target, baseSha, path, ct);
                if (text is null)
                    continue;
                var relative = path[(RepoChecksDirectory.Length + 1)..];
                if (Add(ReviewCheckParser.Parse(text, path, CategoryOf(relative)), problems) is { } check)
                    repo.Add(check);
            }
        }

        // GitHub #67: checks from pinned external sources, a layer between the seeds and the instance.
        var external = router is not null && settings.Value.Sources is { Count: > 0 } configured
            ? await ReviewSources.LoadChecksAsync(router, configured, problems, Add, ct,
                pins is null ? null : await ReviewSourcePins.EffectiveAsync(pins, configured, ct))
            : [];
        var includeSeeds = settings.Value.IncludeSeeds;
        var seeds = includeSeeds || instance.Count + repo.Count + external.Count == 0 ? LoadSeeds(problems) : [];
        var (checks, sources) = Layer(seeds, external, instance, repo);
        return new ReviewCheckSet(checks, sources, problems);
    }

    /// <summary>
    /// The catalogue in layers (GitHub #73): seeds, then instance checks, then repo checks, each replacing the one below
    /// with the same id. The sources line counts what each layer contributes after the replacements.
    /// </summary>
    internal static (IReadOnlyList<ReviewCheck> Checks, string Sources) Layer(IReadOnlyList<ReviewCheck> seeds, IReadOnlyList<ReviewCheck> instance,
        IReadOnlyList<ReviewCheck> repo) =>
        Layer(seeds, [], instance, repo);

    /// <summary>The layers with external sources (GitHub #67) between the seeds and the instance.</summary>
    internal static (IReadOnlyList<ReviewCheck> Checks, string Sources) Layer(IReadOnlyList<ReviewCheck> seeds, IReadOnlyList<ReviewCheck> external,
        IReadOnlyList<ReviewCheck> instance, IReadOnlyList<ReviewCheck> repo)
    {
        var byId = new Dictionary<string, ReviewCheck>(StringComparer.OrdinalIgnoreCase);
        foreach (var check in seeds.Concat(external).Concat(instance).Concat(repo))
            byId[check.Id] = check;
        var checks = byId.Values.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
        var sources = string.Join(", ", new[] { ("seed", "built-in seed"), ("instance", "instance"), ("repo", "repo") }
            .Select(l => (Count: checks.Count(c => c.Layer == l.Item1), Label: l.Item2))
            .Where(l => l.Count > 0)
            .Select(l => $"{l.Count} {l.Label}"));
        foreach (var source in checks.Where(c => c.Layer.StartsWith("source ", StringComparison.Ordinal)).GroupBy(c => c.Layer))
            sources += (sources.Length > 0 ? ", " : "") + $"{source.Count()} from {source.Key}";
        return (checks, sources.Length == 0 ? "no checks" : sources);
    }

    private List<ReviewCheck> LoadInstance(List<string> problems)
    {
        var root = settings.Value.InstanceChecksPath;
        if (string.IsNullOrWhiteSpace(root))
            return [];
        if (!Directory.Exists(root))
        {
            problems.Add($"Review:InstanceChecksPath '{root}' does not exist.");
            return [];
        }

        var checks = new List<ReviewCheck>();
        foreach (var file in InstanceFiles(root))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (Add(ReviewCheckParser.Parse(File.ReadAllText(file), $"instance:{relative}", CategoryOf(relative)), problems) is { } check)
                checks.Add(check);
        }

        return checks;
    }

    /// <summary>
    /// The instance folder's <c>*.md</c> files, recursively, skipping every entry whose name starts with
    /// <c>..</c> (GitHub #82): a Kubernetes ConfigMap or Secret volume holds each file as a link into
    /// <c>..data</c>, which links to a timestamped <c>..2026_...</c> folder, so a plain recursive walk
    /// reads every check two or three times. The links at the top are read; the hidden folders are not.
    /// </summary>
    internal static IReadOnlyList<string> InstanceFiles(string root)
    {
        var files = new List<string>();
        var pending = new Stack<string>([root]);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            files.AddRange(Directory.EnumerateFiles(directory, "*.md").Where(f => !Hidden(f)));
            foreach (var child in Directory.EnumerateDirectories(directory).Where(d => !Hidden(d)))
                pending.Push(child);
        }

        return files.Order(StringComparer.Ordinal).ToList();

        static bool Hidden(string path) => Path.GetFileName(path).StartsWith("..", StringComparison.Ordinal);
    }

    /// <summary>The embedded seed set (<c>Application/Review/Checks/Seed/&lt;category&gt;/&lt;id&gt;.md</c>).</summary>
    public List<ReviewCheck> LoadSeeds(List<string> problems)
    {
        var assembly = typeof(ReviewCheckCatalogue).Assembly;
        var checks = new List<ReviewCheck>();
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.StartsWith(SeedResourcePrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(name)!;
            using var reader = new StreamReader(stream);
            var relative = name[SeedResourcePrefix.Length..].Replace('\\', '/');
            if (Add(ReviewCheckParser.Parse(reader.ReadToEnd(), $"seed:{relative}", CategoryOf(relative)), problems) is { } check)
                checks.Add(check);
        }

        return checks.OrderBy(c => c.Id, StringComparer.Ordinal).ToList();
    }

    private ReviewCheck? Add(ReviewCheckParseResult result, List<string> problems)
    {
        problems.AddRange(result.Errors);
        foreach (var warning in result.Warnings)
            logger.LogDebug("Review check: {Warning}", warning);
        return result.Check;
    }

    /// <summary>The first folder of <c>&lt;category&gt;/&lt;id&gt;.md</c>, or <c>general</c> for a file at the root.</summary>
    private static string CategoryOf(string relative) => relative.Contains('/') ? relative[..relative.IndexOf('/')] : "general";
}
