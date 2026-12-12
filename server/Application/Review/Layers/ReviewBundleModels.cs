using Antiphon.Server.Application.Settings;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review.Layers;

internal sealed record ReviewTierAlias(string Tier, string Layer, int LayerIndex);

internal sealed record ReviewBundleModelResolution(
    ReviewReviewerSettings? Settings,
    IReadOnlyDictionary<string, ReviewTierAlias> Aliases,
    IReadOnlyDictionary<string, int> ReviewerCounts,
    IReadOnlyDictionary<(string Section, string Key), string> Origins,
    IReadOnlyList<string> Problems)
{
    public string? CanonicalTier(string? tier, int throughIndex = ReviewGuardSet.RunIndex) =>
        tier is not null && Aliases.TryGetValue(tier.Trim(), out var alias) && alias.LayerIndex <= throughIndex ? alias.Tier : tier;
}

/// <summary>
/// Resolves a layer's <c>models.yaml</c> in stack order (instance, bundles, then run overrides).
/// <c>tiers: { audit: deep }</c> defines a name backed by an operator-configured tier.
/// </summary>
internal static class ReviewBundleModels
{
    internal const string ReviewerCountsSection = "reviewerCounts";
    internal const int MaxReviewerCount = 3;

    public static ReviewBundleModelResolution Resolve(ReviewReviewerSettings? instance, IReadOnlyList<ReviewBundle> bundles,
        ReviewAgentSettings agents, ReviewRunReviewerOverrides? run = null)
    {
        var settings = instance;
        var aliases = new Dictionary<string, ReviewTierAlias>(StringComparer.OrdinalIgnoreCase);
        var reviewerCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var origins = new Dictionary<(string Section, string Key), string>();
        var problems = new List<string>();
        if (instance is not null)
            Mark(instance.Categories.Keys, instance.Paths.Keys, instance.ChainFallback, ReviewGuardSet.InstanceLayer);

        for (var index = 0; index < bundles.Count; index++)
        {
            var bundle = bundles[index];
            if (bundle.File(ReviewBundleLayout.ModelsFile) is not { } text || string.IsNullOrWhiteSpace(text))
                continue;
            var source = $"{bundle.Label}: {ReviewBundleLayout.ModelsFile}";
            try
            {
                if (ReviewBundleYaml.Root(text) is not { } root)
                    continue;
                if (root.Children.Keys.Any(k => k is not YamlScalarNode { Value: "tiers" or ReviewerCountsSection or "categories" or "paths" or "chainFallback" }))
                    throw new FormatException("Use tiers, reviewerCounts, categories, paths and chainFallback.");

                var additions = ReadAliases(ReviewBundleYaml.Child(root, "tiers"), aliases, bundle.Label, index, agents);
                string? CanonicalTier(string? tier) => tier is not null
                    && (additions.TryGetValue(tier.Trim(), out var alias) || aliases.TryGetValue(tier.Trim(), out alias))
                        ? alias.Tier : tier;

                var counts = ReadReviewerCounts(ReviewBundleYaml.Child(root, ReviewerCountsSection), CanonicalTier, agents);
                var routes = new ReviewRunReviewerOverrides();
                if (ReviewBundleYaml.Child(root, "chainFallback") is { } fallback)
                    routes.ChainFallback = TierScalar(fallback, "'chainFallback' must name a tier.");
                Routes(ReviewBundleYaml.Child(root, "categories"), routes.Categories, "categories");
                Routes(ReviewBundleYaml.Child(root, "paths"), routes.Paths, "paths");
                routes = Normalize(routes, CanonicalTier);
                var invalid = ReviewReviewerSettingsValidator.Problems(new ReviewReviewerSettings
                {
                    Categories = routes.Categories,
                    Paths = routes.Paths,
                    ChainFallback = routes.ChainFallback,
                }, agents);
                if (invalid.Count > 0)
                {
                    problems.Add($"{source} was left out: {string.Join(" ", invalid)}");
                    continue;
                }

                foreach (var (name, alias) in additions)
                    aliases.Add(name, alias);
                foreach (var (tier, count) in counts)
                {
                    if (reviewerCounts.TryGetValue(tier, out var earlier) && earlier >= count)
                        continue;
                    reviewerCounts[tier] = count;
                    origins[(ReviewerCountsSection, tier)] = bundle.Label;
                }
                AddRoutes(routes, bundle.Label);
            }
            catch (YamlException)
            {
                problems.Add($"{source} was left out: invalid YAML.");
            }
            catch (FormatException ex)
            {
                problems.Add($"{source} was left out: {ex.Message}");
            }
        }

        if (run is { IsEmpty: false })
            AddRoutes(aliases.Count == 0 ? run : Normalize(run,
                tier => tier is not null && aliases.TryGetValue(tier.Trim(), out var alias) ? alias.Tier : tier),
                ReviewGuardSet.RunLayer);
        return new(settings, aliases, reviewerCounts, origins, problems);

        void AddRoutes(ReviewRunReviewerOverrides routes, string layer)
        {
            if (routes.IsEmpty)
                return;
            settings = new ReviewRunOverrides { Reviewers = routes }.ReviewersOver(settings);
            Mark(routes.Categories.Keys, routes.Paths.Keys, routes.ChainFallback, layer);
        }

        void Mark(IEnumerable<string> categories, IEnumerable<string> paths, string? fallback, string layer)
        {
            foreach (var category in categories)
                origins[("categories", category.ToLowerInvariant())] = layer;
            foreach (var path in paths)
                origins[("paths", path)] = layer;
            if (!string.IsNullOrWhiteSpace(fallback))
                origins[("chainFallback", "")] = layer;
        }
    }

    private static Dictionary<string, ReviewTierAlias> ReadAliases(YamlNode? node, IReadOnlyDictionary<string, ReviewTierAlias> inherited,
        string layer, int index, ReviewAgentSettings agents)
    {
        var additions = new Dictionary<string, ReviewTierAlias>(StringComparer.OrdinalIgnoreCase);
        if (node is null)
            return additions;
        if (node is not YamlMappingNode mapping)
            throw new FormatException("'tiers' must map alias names to configured tiers.");

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in mapping.Children)
        {
            const string nameProblem = "'tiers' keys must start with a letter or digit and contain only ASCII letters, digits, '.', '_' or '-'.";
            var name = TierScalar(key, nameProblem).ToLowerInvariant();
            if (!char.IsAsciiLetterOrDigit(name[0]) || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-')))
                throw new FormatException(nameProblem);
            if (!names.Add(name))
                throw new FormatException($"'tiers' declares alias '{name}' more than once.");
            if (agents.IsKnownTier(name))
                throw new FormatException($"'tiers' alias '{name}' collides with a configured tier.");

            var target = TierScalar(value, $"'tiers' alias '{name}' must name a configured tier directly.").ToLowerInvariant();
            if (!agents.IsKnownTier(target))
                throw new FormatException($"'tiers' alias '{name}' must name a configured tier directly.");
            if (inherited.TryGetValue(name, out var prior))
            {
                if (prior.Tier != target)
                    throw new FormatException($"'tiers' alias '{name}' cannot rebind the tier from {prior.Layer}.");
                continue;
            }

            additions.Add(name, new ReviewTierAlias(target, layer, index));
        }

        return additions;
    }

    private static Dictionary<string, int> ReadReviewerCounts(YamlNode? node, Func<string?, string?> canonicalTier,
        ReviewAgentSettings agents)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (node is null)
            return counts;
        if (node is not YamlMappingNode mapping)
            throw new FormatException("'reviewerCounts' must map tier names to reviewer counts.");

        foreach (var (key, value) in mapping.Children)
        {
            var name = TierScalar(key, "'reviewerCounts' keys must name configured tiers or tier aliases.");
            var tier = canonicalTier(name)!.ToLowerInvariant();
            if (!agents.IsKnownTier(tier))
                throw new FormatException($"'reviewerCounts' names unknown tier '{name}'.");
            var countText = TierScalar(value, $"'reviewerCounts' for '{name}' must be an integer from 1 to {MaxReviewerCount}.");
            if (!int.TryParse(countText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
                    out var count) || count is < 1 or > MaxReviewerCount)
                throw new FormatException($"'reviewerCounts' for '{name}' has '{countText}'. Use an integer from 1 to {MaxReviewerCount}.");
            if (!counts.TryAdd(tier, count))
                throw new FormatException($"'reviewerCounts' declares tier '{tier}' more than once.");
        }

        return counts;
    }

    private static string TierScalar(YamlNode node, string problem) =>
        node is YamlScalarNode { Value: { } value } && !string.IsNullOrWhiteSpace(value)
            ? value.Trim() : throw new FormatException(problem);

    private static ReviewRunReviewerOverrides Normalize(ReviewRunReviewerOverrides routes, Func<string?, string?> canonicalTier)
    {
        return new ReviewRunReviewerOverrides
        {
            Categories = routes.Categories.ToDictionary(row => row.Key, row => NormalizeRoute(row.Value), routes.Categories.Comparer),
            Paths = routes.Paths.ToDictionary(row => row.Key, row => NormalizeRoute(row.Value), routes.Paths.Comparer),
            ChainFallback = canonicalTier(routes.ChainFallback),
        };

        ReviewModelRouteSettings NormalizeRoute(ReviewModelRouteSettings route) => new()
        {
            Tier = canonicalTier(route.Tier),
            Chain = route.Chain,
            Profile = route.Profile,
            Fallback = canonicalTier(route.Fallback),
        };
    }

    private static void Routes(YamlNode? node, Dictionary<string, ReviewModelRouteSettings> into, string section)
    {
        if (node is null)
            return;
        if (node is not YamlMappingNode mapping)
            throw new FormatException($"'{section}' must map keys to a model route ({{ tier | chain | profile }}).");
        foreach (var (key, value) in mapping.Children)
        {
            if (key is not YamlScalarNode { Value: { Length: > 0 } name })
                throw new FormatException($"'{section}' keys must be plain names or globs.");
            into[name.Trim()] = value switch
            {
                YamlScalarNode { Value: { Length: > 0 } tier } => new ReviewModelRouteSettings { Tier = tier.Trim() },
                YamlMappingNode route => new ReviewModelRouteSettings
                {
                    Tier = ReviewBundleYaml.Scalar(route, "tier"),
                    Chain = ReviewBundleYaml.Scalar(route, "chain"),
                    Profile = ReviewBundleYaml.Scalar(route, "profile"),
                    Fallback = ReviewBundleYaml.Scalar(route, "fallback"),
                },
                _ => throw new FormatException($"'{section}' values must be a tier name or a mapping {{ tier | chain | profile }}."),
            };
        }
    }
}
