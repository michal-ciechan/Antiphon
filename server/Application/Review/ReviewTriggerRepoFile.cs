using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Services;
using Microsoft.Extensions.FileSystemGlobbing;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;
using JsonObjectNode = System.Text.Json.Nodes.JsonObject;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #160: the policy sections of <c>.antiphon/review/policy.yaml</c>; <see cref="Problem"/> when unreadable.</summary>
public sealed record ReviewPolicyRepoFile(JsonObjectNode? Policy, IReadOnlyList<ReviewPolicyRepoPath> Paths, string? Problem)
{
    /// <summary>GitHub #197: what was read past (an unknown key in a <c>policyPaths</c> entry), so a newer file still loads.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>GitHub #196: the file's top-level <c>riskTiers</c> path declarations (<c>{ match, tier, name?, reason?, ref? }</c>).</summary>
    public IReadOnlyList<Settings.ReviewRiskTierPath> RiskTiers { get; init; } = [];
}

/// <summary>
/// GitHub #160: a <c>policyPaths</c> entry: its layer applies when a changed file matches one of <see cref="Match"/>. GitHub #197: its
/// optional <c>name</c>, <c>reason</c> and <c>ref</c> are <see cref="Label"/>. GitHub #196: <see cref="AppliesWhen"/> <c>all</c> applies it
/// only when every changed production file matches (see <see cref="ReviewRiskTiers.CountedFiles"/>); <c>any</c> (the default) as before.
/// </summary>
public sealed record ReviewPolicyRepoPath(IReadOnlyList<string> Match, JsonObjectNode Policy, ReviewLayerLabel? Label = null)
{
    public const string Any = "any";
    public const string All = "all";

    public string AppliesWhen { get; init; } = Any;

    /// <summary>How the layer is named in its source, warnings and guard decisions: <c>{prefix} 'name' (globs)</c>.</summary>
    public string Detail(string prefix) =>
        $"{prefix}{(Label?.Name is { } name ? $" '{name}'" : "")} ({string.Join(", ", Match)}{(AppliesWhen == All ? "; all files" : "")})";

    /// <summary>
    /// Whether the entry applies: <c>any</c>, a changed file matches; <c>all</c>, every one of <paramref name="counted"/> (the changed
    /// production files) matches.
    /// </summary>
    public bool Applies(IReadOnlyList<string> changed, IReadOnlyList<string> counted)
    {
        var matcher = new Matcher(StringComparison.Ordinal);
        matcher.AddIncludePatterns(Match);
        return AppliesWhen == All
            ? counted.Count > 0 && counted.All(path => matcher.Match(path).HasMatches)
            : changed.Count > 0 && matcher.Match(changed).HasMatches;
    }
}

internal static class ReviewTriggerRepoFile
{
    public const string Path = ".antiphon/review/policy.yaml";

    public static ReviewRepoTriggerFile Parse(string head, string? content, DateTimeOffset now, ReviewRepoTriggerFile? prior) =>
        Parse(head, content, now, prior, out _);

    internal static ReviewRepoTriggerFile Parse(string head, string? content, DateTimeOffset now, ReviewRepoTriggerFile? prior,
        out ReviewTriggerPaths.Compiled[]? compiled)
    {
        compiled = null;
        if (content is null)
            return new(now, head, null, null, null, []);

        var length = Encoding.UTF8.GetByteCount(content);
        var sha = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes($"blob {length}\0{content}")));
        if (prior?.FileSha == sha)
            return prior with { HeadSha = head, CheckedAt = now };
        var warnings = new List<string>();
        try
        {
            var docs = SafeYaml.Load(content, maxDepth: 32, maxNodes: 10_000).Documents;
            if (docs.Count == 0 || docs.Count == 1 && docs[0].RootNode is YamlScalarNode { Value: null or "" })
                return new(now, head, sha, null, null, warnings);
            if (docs.Count != 1 || docs[0].RootNode is not YamlMappingNode root)
                throw new FormatException("The policy must be one YAML mapping.");
            if (!root.Children.TryGetValue(new YamlScalarNode("triggers"), out var section))
                return new(now, head, sha, null, null, warnings);
            if (section is not YamlMappingNode mapping)
                throw new FormatException("The triggers section must be a YAML mapping.");

            var settings = new ReviewTriggerRuleSettings();
            foreach (var (key, value) in mapping.Children)
            {
                var field = Scalar(key);
                settings = field switch
                {
                    "paths" => settings with { Paths = Paths(value) },
                    "start" => settings with { Start = EnumValue<ReviewStartMode>(value) },
                    "updates" => settings with { Updates = EnumValue<ReviewUpdateMode>(value) },
                    "baseMoved" => settings with { BaseMoved = EnumValue<ReviewBaseMovedMode>(value) },
                    "includeDrafts" => settings with { IncludeDrafts = bool.Parse(Scalar(value)) },
                    "allowSkipLabel" => settings with { AllowSkipLabel = bool.Parse(Scalar(value)) },
                    "maxRunsPerDay" => settings with { MaxRunsPerDay = Nonnegative(value) },
                    "maxRoundsPerDay" => settings with { MaxRoundsPerDay = Nonnegative(value) },
                    "maxUsdPerDay" => settings with { MaxUsdPerDay = decimal.TryParse(Scalar(value), NumberStyles.AllowDecimalPoint,
                        CultureInfo.InvariantCulture, out var usd) ? usd : throw new FormatException("Expected maxUsdPerDay to be a nonnegative amount.") },
                    "updateDebounceSeconds" => settings with { UpdateDebounceSeconds = Nonnegative(value) },
                    "updateDebounceMaxSeconds" => settings with { UpdateDebounceMaxSeconds = Nonnegative(value) },
                    "baseBranches" => settings with { BaseBranches = List(value) },
                    "maxChangedFiles" => settings with { MaxChangedFiles = Positive(value) },
                    "maxChangedLines" => settings with { MaxChangedLines = Positive(value) },
                    "sizeAction" => settings with { SizeAction = Scalar(value) is var action && ReviewSizeActions.IsKnown(action)
                        ? action : throw new FormatException("Expected sizeAction to be command or label.") },
                    "reRequest" => settings with { ReRequest = Scalar(value) is var mode && ReviewReRequestModes.IsKnown(mode)
                        ? mode : throw new FormatException("Expected reRequest to be nothing or rerun.") },
                    "reviewRequests" => settings with { ReviewRequests = Scalar(value) is var requests && ReviewRequestModes.IsKnown(requests)
                        ? requests : throw new FormatException("Expected reviewRequests to be on or off.") },
                    "reviewRequestSource" => settings with { ReviewRequestSource = Scalar(value) is var source && ReviewRequestSources.IsKnown(source)
                        ? source : throw new FormatException("Expected reviewRequestSource to be any or manual.") },
                    "skipLabels" => settings with { SkipLabels = List(value) },
                    "skipAuthors" => settings with { SkipAuthors = Authors(value, "skipAuthors") },
                    "onlyAuthors" => settings with { OnlyAuthors = Authors(value, "onlyAuthors") },
                    "requireLabel" => settings with { RequireLabel = Scalar(value) },
                    "optInLabel" => settings with { OptInLabel = Scalar(value) },
                    "includePaths" => settings with { IncludePaths = List(value) },
                    "excludePaths" => settings with { ExcludePaths = List(value) },
                    "pathMatch" => settings with { PathMatch = Scalar(value) switch
                        { "any" => "any", "all" => "all", _ => throw new FormatException("Expected pathMatch to be any or all.") } },
                    _ => Warn(field),
                };
            }
            if (settings.Paths is { } paths)
                compiled = ReviewTriggerPaths.Compile(paths);
            return new(now, head, sha, settings, null, warnings, sha);

            ReviewTriggerRuleSettings Warn(string field)
            {
                warnings.Add($"Ignored triggers field {JsonSerializer.Serialize(field)}.");
                return settings;
            }
        }
        catch (Exception ex) when (ex is YamlException or FormatException)
        {
            return new(now, head, sha, prior?.Triggers, ex.Message, warnings, prior?.AppliedFileSha);
        }
    }

    /// <summary>
    /// GitHub #160: the policy sections of the same file. <c>policy:</c> is a policy layer in the shape of
    /// <c>Review:Policy</c> (camelCase keys, as the API takes them); <c>policyPaths:</c> lists
    /// <c>{ match: [globs], policy: {...} }</c> entries, each applied after <c>policy:</c> when a changed file matches one
    /// of its globs. A file that cannot be read as such gives <see cref="ReviewPolicyRepoFile.Problem"/> and no layer.
    /// GitHub #197: an entry may also say what it is (<c>name</c>, <c>reason</c>, <c>ref</c>); any other key is read past with a
    /// warning, so a file written for a newer build still loads.
    /// </summary>
    public static ReviewPolicyRepoFile ParsePolicy(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return new(null, [], null);
        try
        {
            var docs = SafeYaml.Load(content, maxDepth: 32, maxNodes: 10_000).Documents;
            if (docs.Count == 0 || docs.Count == 1 && docs[0].RootNode is YamlScalarNode { Value: null or "" })
                return new(null, [], null);
            if (docs.Count != 1 || docs[0].RootNode is not YamlMappingNode root)
                throw new FormatException("The policy must be one YAML mapping.");
            JsonObjectNode? policy = null;
            if (root.Children.TryGetValue(new YamlScalarNode("policy"), out var section))
                policy = ReviewPolicyLayering.FromYaml(section) as JsonObjectNode ?? throw new FormatException("The policy section must be a YAML mapping.");
            var paths = new List<ReviewPolicyRepoPath>();
            var warnings = new List<string>();
            if (root.Children.TryGetValue(new YamlScalarNode("policyPaths"), out var entries))
            {
                if (entries is not YamlSequenceNode sequence)
                    throw new FormatException("policyPaths must be a list of { match, policy } entries.");
                for (var i = 0; i < sequence.Children.Count; i++)
                {
                    if (sequence.Children[i] is not YamlMappingNode mapping
                        || !mapping.Children.TryGetValue(new YamlScalarNode("match"), out var match)
                        || !mapping.Children.TryGetValue(new YamlScalarNode("policy"), out var entryPolicy))
                        throw new FormatException("Each policyPaths entry needs match (globs) and policy (a mapping).");
                    foreach (var key in mapping.Children.Keys)
                    {
                        var field = key is YamlScalarNode { Value: { } text } ? text : key.ToString();
                        if (field is not ("match" or "policy" or "appliesWhen") && !ReviewLayerLabel.Keys.Contains(field))
                            warnings.Add($"policyPaths[{i}]: ignored the unknown key {JsonSerializer.Serialize(field)}.");
                    }

                    // GitHub #196: appliesWhen all applies the entry only when every changed production file matches; any (the default) as before.
                    var appliesWhen = mapping.Children.TryGetValue(new YamlScalarNode("appliesWhen"), out var when)
                        ? when is YamlScalarNode { Value: ReviewPolicyRepoPath.Any or ReviewPolicyRepoPath.All } scalar ? scalar.Value!
                        : throw new FormatException($"policyPaths[{i}].appliesWhen must be any or all.")
                        : ReviewPolicyRepoPath.Any;
                    string[] globs = match is YamlScalarNode single ? [Scalar(single)] : List(match);
                    paths.Add(new(globs, ReviewPolicyLayering.FromYaml(entryPolicy) as JsonObjectNode
                        ?? throw new FormatException("A policyPaths policy must be a YAML mapping."),
                        ReviewLayerLabel.Read(mapping, $"policyPaths[{i}]")) { AppliesWhen = appliesWhen });
                }
            }

            // GitHub #196: riskTiers declares the risk tier of parts of the tree; each entry is { match, tier } with an optional label.
            var riskTiers = new List<Settings.ReviewRiskTierPath>();
            if (root.Children.TryGetValue(new YamlScalarNode("riskTiers"), out var tierEntries))
            {
                if (tierEntries is not YamlSequenceNode tierList)
                    throw new FormatException("riskTiers must be a list of { match, tier } entries.");
                for (var i = 0; i < tierList.Children.Count; i++)
                {
                    if (tierList.Children[i] is not YamlMappingNode mapping
                        || !mapping.Children.TryGetValue(new YamlScalarNode("match"), out var match)
                        || !mapping.Children.TryGetValue(new YamlScalarNode("tier"), out var tier)
                        || tier is not YamlScalarNode { Value: { Length: > 0 } tierName })
                        throw new FormatException("Each riskTiers entry needs match (globs) and tier (a tier name).");
                    foreach (var key in mapping.Children.Keys)
                    {
                        var field = key is YamlScalarNode { Value: { } text } ? text : key.ToString();
                        if (field is not ("match" or "tier") && !ReviewLayerLabel.Keys.Contains(field))
                            warnings.Add($"riskTiers[{i}]: ignored the unknown key {JsonSerializer.Serialize(field)}.");
                    }

                    var label = ReviewLayerLabel.Read(mapping, $"riskTiers[{i}]");
                    riskTiers.Add(new Settings.ReviewRiskTierPath
                    {
                        Match = (match is YamlScalarNode single ? [Scalar(single)] : List(match)).ToList(),
                        Tier = tierName.Trim(),
                        Name = label?.Name,
                        Reason = label?.Reason,
                        Ref = label?.Ref,
                    });
                }
            }

            return new(policy, paths, null) { Warnings = warnings, RiskTiers = riskTiers };
        }
        catch (Exception ex) when (ex is YamlException or FormatException)
        {
            return new(null, [], ex.Message);
        }
    }

    private static IReadOnlyList<ReviewTriggerPathRule> Paths(YamlNode node)
    {
        if (node is not YamlSequenceNode sequence)
            throw new FormatException("Expected a list for triggers.paths.");
        var entries = new List<ReviewTriggerPathRule>();
        foreach (var child in sequence.Children)
        {
            if (child is not YamlMappingNode mapping)
                throw new FormatException("Expected a mapping in triggers.paths.");
            var entry = new ReviewTriggerPathRule();
            foreach (var (key, value) in mapping.Children)
            {
                var field = Scalar(key);
                entry = field switch
                {
                    "match" => entry with { Match = List(value) },
                    "owners" => entry with { Owners = List(value) },
                    "ownerPosition" => entry with { OwnerPosition = Scalar(value) },
                    "start" => entry with { Start = EnumValue<ReviewStartMode>(value) },
                    "updates" => entry with { Updates = EnumValue<ReviewUpdateMode>(value) },
                    "updateDebounceSeconds" => entry with { UpdateDebounceSeconds = Nonnegative(value) },
                    "baseMoved" => entry with { BaseMoved = EnumValue<ReviewBaseMovedMode>(value) },
                    _ => throw new FormatException($"Unsupported path rule field {JsonSerializer.Serialize(field)}."),
                };
            }
            entries.Add(entry);
        }
        return entries;
    }

    private static string[] Authors(YamlNode node, string field) => List(node) is var authors && ReviewTriggerAuthors.IsValid(authors)
        ? authors : throw new FormatException($"Invalid {field}: use distinct logins, with * and ? as wildcards.");

    private static string Scalar(YamlNode node) => node is YamlScalarNode { Value: { } value }
        ? value : throw new FormatException("Expected a scalar in triggers.");

    private static string[] List(YamlNode node) => node is YamlSequenceNode sequence
        ? sequence.Children.Select(Scalar).ToArray() : throw new FormatException("Expected a list in triggers.");

    private static T EnumValue<T>(YamlNode node) where T : struct, Enum =>
        Enum.GetNames<T>().FirstOrDefault(name => name.Equals(Scalar(node), StringComparison.OrdinalIgnoreCase)) is { } name
            ? Enum.Parse<T>(name) : throw new FormatException($"Expected one of {string.Join(", ", Enum.GetNames<T>())}.");

    private static int Positive(YamlNode node) =>
        Nonnegative(node) is > 0 and var value ? value : throw new FormatException("Expected a positive integer in triggers.");

    private static int Nonnegative(YamlNode node) =>
        int.TryParse(Scalar(node), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value : throw new FormatException("Expected a nonnegative integer in triggers.");
}
