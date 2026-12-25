using System.Globalization;
using System.Text.Json.Nodes;

namespace Antiphon.Server.Application.Flows;

/// <summary>GitHub #239: the health watch after a deployment: the URL, the status and text it must answer with, and for how long.</summary>
public sealed record HealthSpec(string Url, int Status, string? Contains, TimeSpan Window);

/// <summary>GitHub #239: the gate into an environment: who approves, which checks the release must have passed, how long it soaks first.</summary>
public sealed record PromoteSpec(FlowApprovers Approvers, IReadOnlyList<string> Checks, TimeSpan? Soak);

/// <summary>
/// GitHub #239 (D8, D9, D10): an environment stage of a flow, read from the stage's <c>environment</c>, <c>promote</c> and
/// <c>rollback</c> keys:
/// <code>
/// - id: production
///   environment: { kind: deploy, deployer: antiphon, command: "deploy-prod", url: https://pay.example.com, watch: 2h }
///   promote: { approvers: { team: payments-core }, checks: [rc], soak: 24h }
///   rollback: propose
/// </code>
/// <c>kind</c> is <c>deploy</c> (a target) or <c>lane</c> (a test profile on a pinned SHA). A deploy target's <c>deployer</c> is
/// <c>ci</c> (Antiphon records what CI did, from GitHub Deployments unless <c>source: api</c>) or <c>antiphon</c> (Antiphon runs
/// <c>command</c>). The flow's last environment is production unless a stage says <c>production: true</c>.
/// </summary>
public sealed record EnvironmentSpec(
    string Key,
    string Label,
    string Kind,
    string? Deployer,
    string? Source,
    string? GitHubEnvironment,
    string? Url,
    string? Command,
    string? RollbackCommand,
    string? Profile,
    IReadOnlyList<string> Checks,
    TimeSpan? Soak,
    HealthSpec? Health,
    PromoteSpec? Promote,
    bool ProposeRollback,
    bool Production);

public static class EnvironmentSpecs
{
    public const string Deploy = "deploy";
    public const string Lane = "lane";
    public const string Ci = "ci";
    public const string Antiphon = "antiphon";
    public const string GitHub = "github";
    public const string Api = "api";

    private static readonly string[] EnvironmentKeys =
        ["kind", "deployer", "source", "github-environment", "url", "command", "rollback-command", "profile", "checks", "soak", "watch", "health", "production"];

    private static readonly string[] PromoteKeys = ["approvers", "checks", "soak"];
    private static readonly string[] HealthKeys = ["url", "status", "contains"];

    public static bool IsEnvironment(FlowStage stage) => stage.Extras?.ContainsKey("environment") == true;

    /// <summary>The flow's environment stages in order, with the production one marked. Problems go to <paramref name="problems"/>.</summary>
    public static IReadOnlyList<EnvironmentSpec> Of(FlowDefinition flow, List<string> problems)
    {
        var specs = flow.Stages.Where(IsEnvironment).Select(s => Parse(s, problems)).OfType<EnvironmentSpec>().ToList();
        if (specs.Count > 0 && !specs.Any(s => s.Production))
            specs[^1] = specs[^1] with { Production = true };
        return specs;
    }

    /// <summary>One stage's environment, or null (with a problem) when it does not validate.</summary>
    public static EnvironmentSpec? Parse(FlowStage stage, List<string> problems)
    {
        var where = $"stage '{stage.Id}'";
        var node = stage.Extras?["environment"];
        // Shorthand: `environment: staging` is a CI deploy environment whose GitHub environment is that name.
        if (node is JsonValue scalar && scalar.TryGetValue<string>(out var named) && !string.IsNullOrWhiteSpace(named))
            node = new JsonObject { ["github-environment"] = named.Trim() };
        if (node is not JsonObject env)
        {
            if (IsEnvironment(stage))
                problems.Add($"{where}: environment must be a name or a mapping (kind, deployer, url, ...).");
            return null;
        }

        var before = problems.Count;
        foreach (var key in env.Select(p => p.Key).Where(k => !EnvironmentKeys.Contains(k)))
            problems.Add($"{where}: environment: unknown key '{key}' (allowed: {string.Join(", ", EnvironmentKeys)}).");

        var kind = Text(env, "kind") ?? Deploy;
        if (kind is not (Deploy or Lane))
            problems.Add($"{where}: environment kind must be deploy or lane, not '{kind}'.");
        string? deployer = null, source = null;
        if (kind == Deploy)
        {
            deployer = Text(env, "deployer") ?? Ci;
            if (deployer is not (Ci or Antiphon))
                problems.Add($"{where}: environment deployer must be ci or antiphon, not '{deployer}'.");
            if (deployer == Ci)
            {
                source = Text(env, "source") ?? GitHub;
                if (source is not (GitHub or Api))
                    problems.Add($"{where}: environment source must be github or api, not '{source}'.");
            }
        }

        var command = Text(env, "command");
        if (deployer == Antiphon && command is null)
            problems.Add($"{where}: an antiphon deployer needs a command.");
        var profile = Text(env, "profile");
        if (kind == Lane && profile is null)
            profile = stage.Id;
        var url = Text(env, "url");
        if (url is not null && !IsHttpUrl(url))
            problems.Add($"{where}: environment url '{url}' must be an http(s) URL.");

        var soak = Duration(env, "soak", where, problems);
        var health = Health(env, url, where, problems);
        var production = Bool(env, "production", where, problems);

        PromoteSpec? promote = null;
        if (stage.Extras["promote"] is { } promoteNode)
            promote = Promote(promoteNode, where, problems);

        var proposeRollback = false;
        if (stage.Extras["rollback"] is { } rollbackNode)
        {
            var value = rollbackNode is JsonValue v && v.TryGetValue<string>(out var text) ? text.Trim() : null;
            if (value is "propose")
                proposeRollback = true;
            else if (value is not ("none" or "off"))
                problems.Add($"{where}: rollback must be propose or none.");
        }

        if (problems.Count > before)
            return null;
        return new EnvironmentSpec(stage.Id, stage.Label, kind, deployer, source, Text(env, "github-environment"), url, command,
            Text(env, "rollback-command"), profile, List(env["checks"], $"{where} environment checks", problems), soak, health, promote,
            proposeRollback, production);
    }

    private static HealthSpec? Health(JsonObject env, string? url, string where, List<string> problems)
    {
        var watch = Duration(env, "watch", where, problems);
        if (env["health"] is null)
        {
            if (watch is null)
                return null;
            if (url is null)
            {
                problems.Add($"{where}: environment watch needs a url or a health url to probe.");
                return null;
            }

            return new HealthSpec(url, 200, null, watch.Value);
        }

        if (env["health"] is not JsonObject health)
        {
            problems.Add($"{where}: environment health must be a mapping (url, status, contains).");
            return null;
        }

        foreach (var key in health.Select(p => p.Key).Where(k => !HealthKeys.Contains(k)))
            problems.Add($"{where}: environment health: unknown key '{key}' (allowed: {string.Join(", ", HealthKeys)}).");
        var probe = Text(health, "url") ?? url;
        if (probe is null || !IsHttpUrl(probe))
        {
            problems.Add($"{where}: environment health needs an http(s) url (or the environment's url).");
            return null;
        }

        var status = 200;
        if (Text(health, "status") is { } statusText && (!int.TryParse(statusText, NumberStyles.None, CultureInfo.InvariantCulture, out status)
            || status is < 100 or > 599))
        {
            problems.Add($"{where}: environment health status '{statusText}' must be an HTTP status code.");
            return null;
        }

        return new HealthSpec(probe, status, Text(health, "contains"), watch ?? TimeSpan.FromHours(1));
    }

    private static PromoteSpec? Promote(JsonNode node, string where, List<string> problems)
    {
        if (node is not JsonObject promote)
        {
            problems.Add($"{where}: promote must be a mapping (approvers, checks, soak).");
            return null;
        }

        foreach (var key in promote.Select(p => p.Key).Where(k => !PromoteKeys.Contains(k)))
            problems.Add($"{where}: promote: unknown key '{key}' (allowed: {string.Join(", ", PromoteKeys)}).");
        var teams = new List<string>();
        var users = new List<string>();
        if (promote["approvers"] is JsonObject approvers)
        {
            foreach (var (key, value) in approvers)
            {
                switch (key)
                {
                    case "team" or "teams":
                        teams.AddRange(List(value, $"{where} promote approvers {key}", problems));
                        break;
                    case "user" or "users":
                        users.AddRange(List(value, $"{where} promote approvers {key}", problems).Select(u => u.TrimStart('@')));
                        break;
                    default:
                        problems.Add($"{where}: promote approvers: unknown key '{key}' (allowed: team, teams, user, users).");
                        break;
                }
            }
        }
        else if (promote["approvers"] is not null)
            problems.Add($"{where}: promote approvers must be a mapping of team(s) and user(s).");

        if (teams.Count == 0 && users.Count == 0)
            problems.Add($"{where}: promote needs approvers (a team or users).");
        return new PromoteSpec(new FlowApprovers(teams, users), List(promote["checks"], $"{where} promote checks", problems),
            Duration(promote, "soak", where, problems));
    }

    private static string? Text(JsonObject map, string key) =>
        map[key] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null;

    private static bool Bool(JsonObject map, string key, string where, List<string> problems)
    {
        var text = Text(map, key);
        if (text is null)
            return false;
        if (bool.TryParse(text, out var value))
            return value;
        problems.Add($"{where}: {key} must be true or false.");
        return false;
    }

    private static TimeSpan? Duration(JsonObject map, string key, string where, List<string> problems)
    {
        if (Text(map, key) is not { } text)
            return null;
        var value = FlowParser.Duration(text);
        if (value is null)
            problems.Add($"{where}: {key} '{text}' must be a number of minutes, hours or days (30m, 4h, 2d).");
        return value;
    }

    private static List<string> List(JsonNode? node, string where, List<string> problems)
    {
        switch (node)
        {
            case null:
                return [];
            case JsonValue value when value.TryGetValue<string>(out var one):
                return string.IsNullOrWhiteSpace(one) ? [] : [one.Trim()];
            case JsonArray array:
                var list = new List<string>();
                foreach (var item in array)
                {
                    if (item is JsonValue v && v.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                        list.Add(text.Trim());
                    else
                        problems.Add($"{where}: every item must be text.");
                }

                return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            default:
                problems.Add($"{where}: must be a list.");
                return [];
        }
    }

    private static bool IsHttpUrl(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
