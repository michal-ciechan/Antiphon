using Antiphon.Server.Application.Settings;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Review.Layers;

/// <summary>
/// GitHub #174: a layer's <c>models.yaml</c>: reviewer routing in the shape of <c>Review:Reviewers</c> (#143, #153), merged by key
/// over the layers below it (the instance first, then org, team, facets and repo; a run's or eval variant's own routes last).
/// <code>
/// categories: { security: { tier: deep } }
/// paths: { "style/**": { chain: completions-cheap, fallback: deep } }
/// chainFallback: deep
/// </code>
/// Tier definitions and reviewer counts stay instance settings (<c>Review:Agents</c>) in this first cut.
/// </summary>
public static class ReviewBundleModels
{
    public static ReviewRunReviewerOverrides? Parse(string? text, string label, List<string> problems)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var source = $"{label}: {ReviewBundleLayout.ModelsFile}";
        try
        {
            if (ReviewBundleYaml.Root(text) is not { } root)
                return null;
            var routes = new ReviewRunReviewerOverrides { ChainFallback = ReviewBundleYaml.Scalar(root, "chainFallback") };
            Routes(ReviewBundleYaml.Child(root, "categories"), routes.Categories, "categories");
            Routes(ReviewBundleYaml.Child(root, "paths"), routes.Paths, "paths");
            foreach (var unknown in root.Children.Keys.OfType<YamlScalarNode>().Select(k => k.Value ?? "")
                         .Where(k => k is not ("categories" or "paths" or "chainFallback")))
                throw new FormatException($"unknown key '{unknown}'; use categories, paths and chainFallback.");
            return routes.IsEmpty ? null : routes;
        }
        catch (Exception ex) when (ex is YamlException or FormatException)
        {
            problems.Add($"{source} was left out: {ex.Message}");
            return null;
        }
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
                _ => throw new FormatException($"'{section}.{name}' must be a tier name or a mapping {{ tier | chain | profile }}."),
            };
        }
    }

    /// <summary>
    /// <paramref name="instance"/> with each bundle's routes laid over it in layer order. A bundle whose routes fail the
    /// <c>Review:Reviewers</c> checks (one model each, a known tier, a safe CLI profile) is left out and reported.
    /// </summary>
    public static ReviewReviewerSettings? Over(ReviewReviewerSettings? instance, IReadOnlyList<ReviewBundle> bundles, ReviewAgentSettings agents,
        List<string> problems)
    {
        var merged = instance;
        foreach (var bundle in bundles)
        {
            if (Parse(bundle.File(ReviewBundleLayout.ModelsFile), bundle.Label, problems) is not { } routes)
                continue;
            var invalid = ReviewReviewerSettingsValidator.Problems(new ReviewReviewerSettings
            {
                Categories = new(routes.Categories, StringComparer.OrdinalIgnoreCase),
                Paths = new(routes.Paths, StringComparer.Ordinal),
                ChainFallback = routes.ChainFallback,
            }, agents);
            if (invalid.Count > 0)
            {
                problems.Add($"{bundle.Label}: {ReviewBundleLayout.ModelsFile} was left out: {string.Join(" ", invalid)}");
                continue;
            }

            merged = new ReviewRunOverrides { Reviewers = routes }.ReviewersOver(merged);
        }

        return merged;
    }
}
