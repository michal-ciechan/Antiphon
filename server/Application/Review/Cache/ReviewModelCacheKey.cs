using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review.Cache;

/// <summary>
/// GitHub #118: the one place a model-call cache key is built. A key is the SHA-256 (lower-case hex) of a canonical
/// JSON document (object keys sorted ordinally, no whitespace) holding everything that can change the answer:
/// the call kind, <see cref="SchemaVersion"/>, the instance epoch, the provider (id, dialect, endpoint, requested model,
/// transport), for a CLI its profile, version, flags, tools and settings isolation, the sampling parameters, and the
/// exact request (decision state and questions, completion instructions and inputs, reviewer brief and pack with the
/// repository commit). Run ids, iterations, rounds, attempts, handles, timestamps, timeouts, prices and credentials
/// never enter it: the same call in another run has the same key, and no secret is hashed or stored.
/// </summary>
public static class ReviewModelCacheKey
{
    /// <summary>
    /// The version of Antiphon's request builders (prompt templates, CLI argument templates, answer mapping). Bump it
    /// whenever a change to them can change an answer: every earlier entry then misses and is pruned.
    /// </summary>
    public const int SchemaVersion = 1;

    public const string DecisionKind = "decision";
    public const string CompletionKind = "completion";
    public const string ReviewerKind = "reviewer";

    /// <summary>The SHA-256 of <paramref name="material"/>'s canonical form, lower-case hex.</summary>
    public static string Hash(JsonObject material) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(material)))).ToLowerInvariant();

    /// <summary>The canonical JSON: object keys sorted ordinally at every depth, arrays in order, no whitespace.</summary>
    public static string Canonical(JsonNode? node)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false }))
            Write(writer, node);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>A decision call: the provider entry, the CLI version for a <c>claude-cli</c> provider, and the state and questions.</summary>
    public static JsonObject Decision(string epoch, string providerId, ReviewDecisionProvider provider, string? requestedModel, string? cliVersion,
        DecisionRequest request)
    {
        var material = Envelope(DecisionKind, epoch);
        var isCli = provider.Dialect.Equals(ReviewDecisionSettings.ClaudeCliDialect, StringComparison.OrdinalIgnoreCase);
        material["provider"] = new JsonObject
        {
            ["id"] = providerId,
            ["dialect"] = provider.Dialect.Trim().ToLowerInvariant(),
            ["transport"] = TransportOf(provider.Dialect),
            ["endpoint"] = Trimmed(provider.BaseUrl),
            ["model"] = ModelOf(requestedModel, provider.Model),
        };
        if (isCli)
            material["cli"] = Cli(provider.CliProfile, cliVersion, tools: []);
        // GitHub #388 follow-up: the cap is per answer now, so an answer stored under the old whole-response cap is not served again.
        if (provider.UseTokenLogprobs && provider.Dialect.Equals(ReviewCompletionDialects.OpenAiChat, StringComparison.OrdinalIgnoreCase))
            material["logprobs"] = "per-answer";
        // GitHub #388 follow-up: an HTTP provider's reasoning effort changes the answer; unset keeps the key it always had.
        if (!isCli && Trimmed(provider.ReasoningEffort) is { } reasoning)
            material["reasoningEffort"] = reasoning.ToLowerInvariant();
        // GitHub #156: an extra sample of a question is its own entry; the first call (sample 0) keeps the key it always had.
        if (request.Sample > 0)
            material["sample"] = request.Sample;
        material["request"] = new JsonObject
        {
            ["state"] = request.State,
            ["questions"] = new JsonArray(request.Questions.Select(q => (JsonNode)new JsonObject
            {
                ["name"] = q.Name,
                ["kind"] = q.Kind.ToString(),
                ["instructions"] = q.Instructions,
                ["options"] = new JsonArray(q.Options.Select(o => (JsonNode)new JsonObject
                {
                    ["value"] = o.Value,
                    ["description"] = o.Description,
                }).ToArray()),
            }).ToArray()),
        };
        return material;
    }

    /// <summary>A completion call: the provider entry and its sampling parameters, the CLI version for <c>claude-cli</c>, and the request.</summary>
    public static JsonObject Completion(string epoch, string providerId, ReviewCompletionProvider provider, string? requestedModel, string? cliVersion,
        CompletionRequest request)
    {
        var material = Envelope(CompletionKind, epoch);
        var isCli = provider.Dialect.Equals(ReviewCompletionDialects.ClaudeCli, StringComparison.OrdinalIgnoreCase);
        material["provider"] = new JsonObject
        {
            ["id"] = providerId,
            ["dialect"] = provider.Dialect.Trim().ToLowerInvariant(),
            ["transport"] = TransportOf(provider.Dialect),
            ["endpoint"] = Trimmed(provider.BaseUrl),
            ["model"] = ModelOf(requestedModel, provider.Model),
            ["apiVersion"] = Trimmed(provider.ApiVersion),
            ["agentKind"] = provider.AgentKind?.ToString(),
            ["modelLevel"] = provider.ModelLevel?.ToString(),
        };
        material["sampling"] = new JsonObject
        {
            ["maxOutputTokens"] = provider.MaxOutputTokens,
            ["effort"] = Trimmed(provider.Effort),
        };
        // GitHub #388 follow-up: openai-chat's reasoning effort; unset keeps the key it always had.
        if (Trimmed(provider.ReasoningEffort) is { } reasoningEffort)
            material["sampling"]!["reasoningEffort"] = reasoningEffort.ToLowerInvariant();
        if (isCli)
            material["cli"] = Cli(provider.CliProfile, cliVersion, tools: []);
        material["request"] = new JsonObject
        {
            ["instructions"] = request.Instructions,
            ["expect"] = request.Expect,
            ["inputs"] = new JsonArray(request.Inputs.Select(i => (JsonNode)new JsonObject
            {
                ["name"] = i.Name,
                ["title"] = i.Title,
                ["body"] = i.Body,
            }).ToArray()),
        };
        // GitHub #240: pictures change the answer, so they key it; a request without any keeps its old key.
        if (request.Images.Count > 0)
            material["request"]!["images"] = new JsonArray(request.Images.Select(i => (JsonNode)$"{i.MediaType}:{i.Sha256}").ToArray());
        return material;
    }

    /// <summary>
    /// A whole reviewer session, keyed on its initial input: the transport and its agent (CLI profile, version, model and
    /// tools, or the delegate's kind, level and role), the brief as it would be sent with the run identity blanked, the
    /// pack and its hash, the assigned checks with each one's prompt hash (GitHub #390), and the repository commit the reviewer reads (with
    /// whether it has a checkout).
    /// </summary>
    public static JsonObject Reviewer(string epoch, ReviewAgentSettings settings, ReviewAgentRequest request, ReviewerAgent agent)
    {
        var material = Envelope(ReviewerKind, epoch);
        var neutral = Neutral(request);
        material["agent"] = agent.Api is { } api
            ? new JsonObject
            {
                ["transport"] = ReviewAgentTransports.Api,
                ["dialect"] = api.Dialect,
                ["provider"] = api.Provider,
                ["model"] = api.Model,
                ["effort"] = Trimmed(api.Effort),
                ["maxOutputTokens"] = api.MaxOutputTokens,
                ["tools"] = api.Tools ? new JsonArray(ReviewApiTools.Definitions.Select(t => (JsonNode)JsonValue.Create(t.Name)!).ToArray()) : new JsonArray(),
            }
            : agent.Cli is { } cli
            ? new JsonObject
            {
                ["transport"] = ReviewAgentTransports.Cli,
                ["cli"] = Cli(cli.Profile, cli.Version, CliReviewAgentRunner.ReviewerTools),
                ["model"] = cli.Model,
            }
            : new JsonObject
            {
                ["transport"] = ReviewAgentTransports.Delegation,
                ["agentKind"] = settings.KindFor(request.ModelProfile).ToString(),
                ["modelLevel"] = settings.LevelFor(request.Tier).ToString(),
                ["role"] = settings.Role.ToString(),
                ["runner"] = Trimmed(settings.Runner),
            };
        var brief = agent.Cli is not null || agent.Api is not null
            ? DelegationReviewAgentRunner.Brief(neutral, settings, inlineLimit: int.MaxValue, hasCheckout: agent.HasCheckout)
            : DelegationReviewAgentRunner.BuildCreateRequest(neutral, settings).Goal;
        material["request"] = new JsonObject
        {
            ["group"] = request.GroupKey,
            ["tier"] = request.Tier,
            ["checks"] = new JsonArray(request.AssignedChecks.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
            ["checkHashes"] = CheckHashesOf(request),
            ["brief"] = brief,
            ["pack"] = request.Pack,
            ["packHash"] = request.PackHash,
        };
        material["repository"] = new JsonObject
        {
            ["host"] = request.Host.ToString(),
            ["repo"] = request.Repo,
            ["prNumber"] = request.PrNumber,
            ["commit"] = request.HeadSha,
            // The reviewer reads a clean detached checkout of the commit, so the commit's tree is the worktree content.
            ["checkout"] = agent.HasCheckout,
        };
        return material;
    }

    /// <summary>GitHub #177: the layer kinds a decision or completion call reads (its state templates and prompts).</summary>
    public static readonly IReadOnlyList<string> PromptKinds = ["prompts"];

    /// <summary>
    /// GitHub #177: the layer kinds a reviewer session reads (its brief and instructions). GitHub #390: not <c>checks</c>, the hash of the
    /// whole checks layer, which changed every reviewer key when any check file changed; the key carries each assigned check's prompt
    /// hash (<c>request.checkHashes</c>) in its place.
    /// </summary>
    public static readonly IReadOnlyList<string> ReviewerKinds = ["prompts"];

    /// <summary>
    /// GitHub #177 point 5: <paramref name="material"/> with <c>config</c>: the run's layer hash of each of <paramref name="kinds"/>
    /// (<c>config.prompts</c>), so a layer change to what the call reads is a miss even where the request text
    /// would not show it, and a change to another kind (the workflow, the models) still hits. A run with no bundles adds nothing.
    /// </summary>
    public static JsonObject WithConfig(JsonObject material, IReadOnlyDictionary<string, string>? hashes, IReadOnlyList<string> kinds)
    {
        if (hashes is not { Count: > 0 })
            return material;
        var config = new JsonObject();
        foreach (var kind in kinds)
        {
            if (hashes.TryGetValue(kind, out var hash))
                config[kind] = hash;
        }

        if (config.Count > 0)
            material["config"] = config;
        return material;
    }

    /// <summary>
    /// GitHub #294 (CARD-2525): <paramref name="material"/> with <c>evalRepeat</c> for an eval repeat past the first, so each repeat is
    /// its own entry the way a decision sample is (<see cref="DecisionRequest.Sample"/>). Repeat 1 and a run outside an eval keep the key
    /// they always had: under <c>use</c> an eval pays for each repeat once and a later run of the same eval replays every repeat.
    /// </summary>
    public static JsonObject WithEvalRepeat(JsonObject material, int? repeat)
    {
        if (repeat > 1)
            material["evalRepeat"] = repeat.Value;
        return material;
    }

    /// <summary>The request with its run identity blanked: the brief names the run, but the answer does not depend on it.</summary>
    public static ReviewAgentRequest Neutral(ReviewAgentRequest request) => request with
    {
        RunId = Guid.Empty,
        Iteration = 0,
        Round = 0,
        Attempt = 1,
        Handle = null,
        NodeExecutionId = null,
    };

    /// <summary>
    /// GitHub #390: the prompt hash of each check in <paramref name="ids"/> that <paramref name="catalogue"/> holds, for
    /// <see cref="ReviewAgentRequest.CheckHashes"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, string> CheckHashes(IEnumerable<string> ids, IReadOnlyDictionary<string, Checks.ReviewCheck> catalogue)
    {
        var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            if (catalogue.TryGetValue(id, out var check))
                hashes.TryAdd(id, check.PromptHash);
        }

        return hashes;
    }

    /// <summary>GitHub #390: the assigned checks' prompt hashes by id; a check the request has no hash for is keyed on its id alone.</summary>
    private static JsonObject CheckHashesOf(ReviewAgentRequest request)
    {
        var hashes = new JsonObject();
        foreach (var id in request.AssignedChecks.Distinct(StringComparer.OrdinalIgnoreCase))
            hashes[id] = request.CheckHashes?.GetValueOrDefault(id);
        return hashes;
    }

    private static JsonObject Envelope(string kind, string epoch) => new()
    {
        ["kind"] = kind,
        ["schema"] = SchemaVersion,
        ["epoch"] = epoch,
    };

    /// <summary>
    /// The one-shot CLI: profile, executable version, tools, and the fixed isolation every call uses (no setting sources,
    /// no session persistence, strict MCP config, read-only enforcement). A change to the argument template bumps <see cref="SchemaVersion"/>.
    /// </summary>
    private static JsonObject Cli(string? profileName, string? version, IReadOnlyList<string> tools)
    {
        var profile = ReviewCliProfiles.Find(profileName) ?? ReviewCliProfiles.Default;
        return new JsonObject
        {
            ["profile"] = profile.Name,
            ["version"] = version,
            ["outputMode"] = profile.OutputMode.ToString(),
            ["readOnly"] = profile.ReadOnly.ToString(),
            ["tools"] = new JsonArray(tools.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
            ["settingSources"] = "",
            ["sessionPersistence"] = false,
            ["strictMcpConfig"] = true,
        };
    }

    private static string TransportOf(string dialect) => dialect.Trim().ToLowerInvariant() switch
    {
        ReviewDecisionSettings.ClaudeCliDialect => ReviewDecisionChainEntry.OneShotTransport,
        ReviewDecisionSettings.SeatDialect or ReviewCompletionDialects.Delegation => "Seat",
        _ => "Http",
    };

    private static string? ModelOf(string? requested, string? configured) =>
        Trimmed(string.IsNullOrWhiteSpace(requested) ? configured : requested);

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static void Write(Utf8JsonWriter writer, JsonNode? node)
    {
        switch (node)
        {
            case null:
                writer.WriteNullValue();
                break;
            case JsonObject obj:
                writer.WriteStartObject();
                foreach (var (name, value) in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(name);
                    Write(writer, value);
                }

                writer.WriteEndObject();
                break;
            case JsonArray array:
                writer.WriteStartArray();
                foreach (var item in array)
                    Write(writer, item);
                writer.WriteEndArray();
                break;
            default:
                node.WriteTo(writer);
                break;
        }
    }
}

/// <summary>
/// The reviewer agent a request will run on, as the cache keys it: <see cref="Cli"/> for the <c>cli</c> transport (null
/// for delegation), and whether the reviewer gets a checkout of the repository.
/// </summary>
public sealed record ReviewerAgent(ReviewerCliAgent? Cli, bool HasCheckout)
{
    /// <summary>GitHub #173: the <c>api</c> reviewer's endpoint, model and tool loop; null for the other transports.</summary>
    public ReviewerApiAgent? Api { get; init; }
}

/// <summary>GitHub #173: the <c>api</c> reviewer as the cache keys it.</summary>
public sealed record ReviewerApiAgent(string Dialect, string Provider, string Model, string? Effort, int MaxOutputTokens, bool Tools);

/// <summary>The <c>cli</c> reviewer's resolved profile, its executable's version and the model for the group's tier.</summary>
public sealed record ReviewerCliAgent(string Profile, string? Version, string Model);
