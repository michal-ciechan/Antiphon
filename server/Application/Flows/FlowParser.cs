using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.FileSystemGlobbing;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Flows;

/// <summary>
/// GitHub #237: reads one <c>.antiphon/flows/&lt;name&gt;.yaml</c>. Every unknown key, wrong type or bad value is a problem, and a flow
/// with any problem is not used (a lower layer's flow of the same name, or the default, applies instead), so a typo is shown rather
/// than silently changing how a change moves.
/// </summary>
public static partial class FlowParser
{
    private static readonly HashSet<string> TopKeys = new(StringComparer.Ordinal) { "name", "default", "description", "match", "stages", "fix" };

    private static readonly HashSet<string> StageKeys = new(StringComparer.Ordinal)
    {
        "id", "name", "review", "when", "require-person", "otherwise", "approvers", "sla", "advisory",
        // Phase 4 and 5 fields: kept as written and read from the pinned revision then.
        "environment", "promote", "rollback", "preview",
    };

    private static readonly HashSet<string> ExtraKeys = new(StringComparer.Ordinal) { "environment", "promote", "rollback", "preview" };
    private static readonly HashSet<string> RuleKeys = new(StringComparer.Ordinal) { "paths", "labels", "branches", "size" };
    private static readonly HashSet<string> MatchKeys = new(StringComparer.Ordinal) { "paths", "labels", "branches", "title" };
    private static readonly HashSet<string> ApproverKeys = new(StringComparer.Ordinal) { "team", "teams", "user", "users" };

    public const int MaxStages = 30;

    /// <summary>
    /// The flow in <paramref name="text"/>, read from <paramref name="fileName"/> (its name without the extension must equal the flow's
    /// <c>name</c>), or null with the reasons in <paramref name="problems"/>.
    /// </summary>
    public static FlowDefinition? Parse(string fileName, string text, List<string> problems)
    {
        var start = problems.Count;
        YamlMappingNode? root;
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(text));
            root = stream.Documents.Count == 0 ? null : stream.Documents[0].RootNode as YamlMappingNode;
        }
        catch (YamlException ex)
        {
            problems.Add($"not valid YAML (line {ex.Start.Line}): {ex.Message}");
            return null;
        }

        if (root is null)
        {
            problems.Add("must be a mapping with name and stages.");
            return null;
        }

        string? name = null, description = null;
        var isDefault = false;
        var match = FlowMatch.None;
        List<FlowStage> stages = [];
        JsonObject? fix = null;
        foreach (var (keyNode, value) in root.Children)
        {
            var key = Key(keyNode);
            switch (key)
            {
                case "name":
                    name = Scalar(value, "name", problems);
                    break;
                case "default":
                    isDefault = Bool(value, "default", problems);
                    break;
                case "description":
                    description = Scalar(value, "description", problems);
                    break;
                case "match":
                    match = Match(value, problems);
                    break;
                case "stages":
                    stages = Stages(value, problems);
                    break;
                case "fix":
                    fix = ToJson(value) as JsonObject;
                    if (fix is null)
                        problems.Add("fix must be a mapping.");
                    break;
                default:
                    problems.Add($"unknown key '{key}' (allowed: {string.Join(", ", TopKeys)}).");
                    break;
            }
        }

        var expected = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(name))
            problems.Add("name is required.");
        else if (!IdPattern().IsMatch(name))
            problems.Add($"name '{name}' must be lowercase letters, digits and dashes.");
        else if (!string.Equals(name, expected, StringComparison.Ordinal))
            problems.Add($"name '{name}' must match the file name '{expected}'.");
        if (stages.Count == 0)
            problems.Add("stages must list at least one stage.");
        else if (stages.Count > MaxStages)
            problems.Add($"stages lists {stages.Count}; at most {MaxStages}.");
        foreach (var duplicate in stages.GroupBy(s => s.Id).Where(g => g.Count() > 1))
            problems.Add($"stage id '{duplicate.Key}' is used {duplicate.Count()} times.");

        if (problems.Count > start)
            return null;
        var definition = new FlowDefinition(name!, isDefault, description, match, stages, fix) { Revision = Revision(text) };

        // GitHub #239: environment, promote and rollback keys validate here, so a bad one shows where flow problems show.
        var specs = EnvironmentSpecs.Of(definition, problems);
        if (specs.Count(s => s.Production && definition.Stages.First(st => st.Id == s.Key).Extras?["environment"] is JsonObject environment
                && environment["production"] is not null) > 1)
            problems.Add("only one environment stage can say production: true.");
        return problems.Count > start ? null : definition;
    }

    /// <summary>The first 12 hex characters of the SHA-256 of <paramref name="text"/> with line endings normalised.</summary>
    public static string Revision(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n"))))[..12].ToLowerInvariant();

    /// <summary>True when <paramref name="path"/> matches the glob (<c>server/Domain/**</c>, <c>*.md</c>), case-insensitively.</summary>
    public static bool Glob(string glob, string path)
    {
        var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
        matcher.AddInclude(glob.Trim().TrimStart('/'));
        return matcher.Match(path.Replace('\\', '/').TrimStart('/')).HasMatches;
    }

    private static List<FlowStage> Stages(YamlNode node, List<string> problems)
    {
        if (node is not YamlSequenceNode sequence)
        {
            problems.Add("stages must be a list.");
            return [];
        }

        var stages = new List<FlowStage>();
        var index = 0;
        foreach (var item in sequence.Children)
        {
            index++;
            // The short form: `stages: [build, code, merge]`.
            if (item is YamlScalarNode scalar)
            {
                var id = scalar.Value?.Trim() ?? "";
                if (!IdPattern().IsMatch(id))
                    problems.Add($"stage {index}: id '{id}' must be lowercase letters, digits and dashes.");
                else
                    stages.Add(KnownStage(id));
                continue;
            }

            if (item is not YamlMappingNode map)
            {
                problems.Add($"stage {index} must be an id or a mapping.");
                continue;
            }

            if (Stage(map, index, problems) is { } stage)
                stages.Add(stage);
        }

        return stages;
    }

    /// <summary>A short-form stage. <c>code</c>, <c>architecture</c> and <c>ui</c> take the review kind of the same name.</summary>
    private static FlowStage KnownStage(string id) => id switch
    {
        FlowReviewKinds.Code => new FlowStage(id, null, FlowReviewKinds.Code, null, null, null, null, null, false, null),
        FlowReviewKinds.Architecture => new FlowStage(id, null, FlowReviewKinds.Architecture, null, null, "agent", null, null, false, null),
        FlowReviewKinds.Ui => new FlowStage(id, null, FlowReviewKinds.Ui, null, null, null, null, null, true, null),
        _ => new FlowStage(id, null, null, null, null, null, null, null, false, null),
    };

    private static FlowStage? Stage(YamlMappingNode map, int index, List<string> problems)
    {
        var start = problems.Count;
        string? id = null, name = null, review = null, otherwise = null;
        FlowRule? when = null, requirePerson = null;
        FlowApprovers? approvers = null;
        TimeSpan? sla = null;
        bool? advisory = null;
        JsonObject? extras = null;
        foreach (var (keyNode, value) in map.Children)
        {
            var key = Key(keyNode);
            var where = $"stage {(id is null ? index.ToString(CultureInfo.InvariantCulture) : $"'{id}'")}";
            switch (key)
            {
                case "id":
                    id = Scalar(value, $"{where} id", problems);
                    break;
                case "name":
                    name = Scalar(value, $"{where} name", problems);
                    break;
                case "review":
                    review = Scalar(value, $"{where} review", problems)?.ToLowerInvariant();
                    if (review is not null && !FlowReviewKinds.All.Contains(review))
                        problems.Add($"{where}: review '{review}' is not one of {string.Join(", ", FlowReviewKinds.All)}.");
                    break;
                case "when":
                    when = Rule(value, $"{where} when", problems);
                    break;
                case "require-person":
                    requirePerson = Rule(value, $"{where} require-person", problems);
                    break;
                case "otherwise":
                    otherwise = Scalar(value, $"{where} otherwise", problems)?.ToLowerInvariant();
                    if (otherwise is not null and not "agent")
                        problems.Add($"{where}: otherwise must be 'agent' (a recorded agent architecture review), not '{otherwise}'.");
                    break;
                case "approvers":
                    approvers = Approvers(value, where, problems);
                    break;
                case "sla":
                    var text = Scalar(value, $"{where} sla", problems);
                    if (text is not null)
                    {
                        sla = Duration(text);
                        if (sla is null)
                            problems.Add($"{where}: sla '{text}' must be a number of minutes, hours or days (30m, 4h, 2d).");
                    }
                    break;
                case "advisory":
                    advisory = Bool(value, $"{where} advisory", problems);
                    break;
                default:
                    if (ExtraKeys.Contains(key))
                    {
                        extras ??= [];
                        extras[key] = ToJson(value);
                    }
                    else
                        problems.Add($"{where}: unknown key '{key}' (allowed: {string.Join(", ", StageKeys)}).");
                    break;
            }
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            problems.Add($"stage {index}: id is required.");
            return null;
        }

        if (!IdPattern().IsMatch(id))
            problems.Add($"stage {index}: id '{id}' must be lowercase letters, digits and dashes.");
        if (requirePerson is not null && review != FlowReviewKinds.Architecture)
            problems.Add($"stage '{id}': require-person applies to an architecture review stage only (review: architecture).");
        if (otherwise is not null && review != FlowReviewKinds.Architecture)
            problems.Add($"stage '{id}': otherwise applies to an architecture review stage only.");
        if (review == FlowReviewKinds.Ui && advisory == false)
            problems.Add($"stage '{id}': a UI review is advisory only and never blocks (D7); remove advisory: false.");
        if (problems.Count > start)
            return null;
        return new FlowStage(id, name, review, when, requirePerson, review == FlowReviewKinds.Architecture ? otherwise ?? "agent" : null, approvers, sla,
            review == FlowReviewKinds.Ui || advisory == true, extras);
    }

    private static FlowRule? Rule(YamlNode node, string where, List<string> problems)
    {
        if (node is not YamlMappingNode map)
        {
            problems.Add($"{where} must be a mapping of paths, labels, branches or size.");
            return null;
        }

        IReadOnlyList<string> paths = [], labels = [], branches = [];
        FlowSize? size = null;
        foreach (var (keyNode, value) in map.Children)
        {
            var key = Key(keyNode);
            switch (key)
            {
                case "paths":
                    paths = List(value, $"{where} paths", problems);
                    break;
                case "labels":
                    labels = List(value, $"{where} labels", problems);
                    break;
                case "branches":
                    branches = List(value, $"{where} branches", problems);
                    break;
                case "size":
                    var text = Scalar(value, $"{where} size", problems);
                    if (text is not null)
                    {
                        size = Size(text);
                        if (size is null)
                            problems.Add($"{where}: size '{text}' must look like '>600 lines' or '<=50 lines'.");
                    }
                    break;
                default:
                    problems.Add($"{where}: unknown key '{key}' (allowed: {string.Join(", ", RuleKeys)}).");
                    break;
            }
        }

        return new FlowRule(paths, labels, branches, size);
    }

    private static FlowMatch Match(YamlNode node, List<string> problems)
    {
        if (node is not YamlMappingNode map)
        {
            problems.Add("match must be a mapping of labels, branches, paths or title.");
            return FlowMatch.None;
        }

        IReadOnlyList<string> labels = [], branches = [], paths = [], title = [];
        foreach (var (keyNode, value) in map.Children)
        {
            var key = Key(keyNode);
            switch (key)
            {
                case "labels":
                    labels = List(value, "match labels", problems);
                    break;
                case "branches":
                    branches = List(value, "match branches", problems);
                    break;
                case "paths":
                    paths = List(value, "match paths", problems);
                    break;
                case "title":
                    title = List(value, "match title", problems);
                    break;
                default:
                    problems.Add($"match: unknown key '{key}' (allowed: {string.Join(", ", MatchKeys)}).");
                    break;
            }
        }

        return new FlowMatch(labels, branches, paths, title);
    }

    private static FlowApprovers? Approvers(YamlNode node, string where, List<string> problems)
    {
        if (node is not YamlMappingNode map)
        {
            problems.Add($"{where}: approvers must be a mapping of team(s) and user(s).");
            return null;
        }

        var teams = new List<string>();
        var users = new List<string>();
        foreach (var (keyNode, value) in map.Children)
        {
            var key = Key(keyNode);
            switch (key)
            {
                case "team" or "teams":
                    teams.AddRange(List(value, $"{where} approvers {key}", problems));
                    break;
                case "user" or "users":
                    users.AddRange(List(value, $"{where} approvers {key}", problems).Select(u => u.TrimStart('@')));
                    break;
                default:
                    problems.Add($"{where}: approvers: unknown key '{key}' (allowed: {string.Join(", ", ApproverKeys)}).");
                    break;
            }
        }

        return new FlowApprovers(teams, users);
    }

    internal static FlowSize? Size(string text)
    {
        var m = SizePattern().Match(text.Trim());
        if (!m.Success || !int.TryParse(m.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var lines))
            return null;
        var op = m.Groups["op"].Value;
        return new FlowSize(op.Length == 0 ? ">=" : op, lines);
    }

    internal static TimeSpan? Duration(string text)
    {
        var m = DurationPattern().Match(text.Trim());
        if (!m.Success || !int.TryParse(m.Groups["n"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0)
            return null;
        return m.Groups["u"].Value switch
        {
            "m" => TimeSpan.FromMinutes(n),
            "h" => TimeSpan.FromHours(n),
            _ => TimeSpan.FromDays(n),
        };
    }

    private static string Key(YamlNode node) => (node as YamlScalarNode)?.Value?.Trim() ?? "";

    private static string? Scalar(YamlNode node, string what, List<string> problems)
    {
        if (node is YamlScalarNode { Value: var value })
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        problems.Add($"{what} must be a single value.");
        return null;
    }

    private static bool Bool(YamlNode node, string what, List<string> problems)
    {
        if (node is YamlScalarNode { Value: { } value } && bool.TryParse(value.Trim(), out var result))
            return result;
        problems.Add($"{what} must be true or false.");
        return false;
    }

    private static IReadOnlyList<string> List(YamlNode node, string what, List<string> problems)
    {
        switch (node)
        {
            case YamlScalarNode { Value: { } value }:
                return string.IsNullOrWhiteSpace(value) ? [] : [value.Trim()];
            case YamlSequenceNode sequence:
                var items = new List<string>();
                foreach (var item in sequence.Children)
                {
                    if (item is YamlScalarNode { Value: { } text } && !string.IsNullOrWhiteSpace(text))
                        items.Add(text.Trim());
                    else
                        problems.Add($"{what} must be a list of values.");
                }
                return items;
            default:
                problems.Add($"{what} must be a value or a list of values.");
                return [];
        }
    }

    private static JsonNode? ToJson(YamlNode node) => node switch
    {
        YamlMappingNode map => new JsonObject(map.Children.Select(c => KeyValuePair.Create(Key(c.Key), ToJson(c.Value)))),
        YamlSequenceNode sequence => new JsonArray(sequence.Children.Select(ToJson).ToArray()),
        YamlScalarNode { Value: var value } => value is null ? null : JsonValue.Create(value),
        _ => null,
    };

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^(?<op>>=|<=|>|<|=)?\s*(?<n>[0-9]{1,7})(\s*lines?)?$", RegexOptions.IgnoreCase)]
    private static partial Regex SizePattern();

    [GeneratedRegex("^(?<n>[0-9]{1,5})\\s*(?<u>[mhd])$")]
    private static partial Regex DurationPattern();
}
