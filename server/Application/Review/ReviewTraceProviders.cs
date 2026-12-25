using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #131: what Antiphon knows about one configured decision or completion provider (<c>Review:Decisions:Providers</c>,
/// <c>Review:Completions:Providers</c>): its dialect, base URL, CLI profile and agent kind. Never the key.
/// </summary>
public sealed record ReviewTraceProviderHint(string? Dialect, string? BaseUrl = null, string? CliProfile = null, AgentKind? AgentKind = null);

/// <summary>
/// GitHub #131: maps an Antiphon provider alias (a chain entry's provider id, a reviewer CLI profile's provider such as
/// <c>claude-cli</c>, or a delegated reviewer's <c>delegate-{kind}</c>) onto the OpenTelemetry GenAI well-known
/// <c>gen_ai.provider.name</c> value, and that value onto the OpenInference <c>llm.provider</c> value. Pure and deterministic:
/// the inputs are the alias and, when the alias is a configured provider, its <see cref="ReviewTraceProviderHint"/>.
/// It never guesses from free text: an alias it cannot place stays the alias.
/// </summary>
public static class ReviewTraceProviders
{
    public const string Anthropic = "anthropic";
    public const string OpenAi = "openai";
    public const string XAi = "x_ai";
    public const string GcpGemini = "gcp.gemini";
    public const string GcpVertexAi = "gcp.vertex_ai";
    public const string AwsBedrock = "aws.bedrock";
    public const string AzureAiOpenAi = "azure.ai.openai";
    public const string AzureAiInference = "azure.ai.inference";
    public const string MistralAi = "mistral_ai";
    public const string DeepSeek = "deepseek";
    public const string Groq = "groq";
    public const string Cohere = "cohere";
    public const string Perplexity = "perplexity";

    /// <summary>The GenAI semantic conventions' well-known <c>gen_ai.provider.name</c> values.</summary>
    public static readonly IReadOnlySet<string> WellKnown = new HashSet<string>(StringComparer.Ordinal)
    {
        Anthropic, OpenAi, XAi, GcpGemini, "gcp.gen_ai", GcpVertexAi, AwsBedrock, AzureAiOpenAi, AzureAiInference, MistralAi,
        DeepSeek, Groq, Cohere, Perplexity, "ibm.watsonx.ai",
    };

    /// <summary>The model vendor behind each agent program; <c>Raw</c> and <c>OpenCode</c> run any model, so they have none.</summary>
    public static string? ForAgentKind(AgentKind? kind) => kind switch
    {
        AgentKind.ClaudeCode => Anthropic,
        AgentKind.Codex => OpenAi,
        AgentKind.Grok => XAi,
        _ => null,
    };

    /// <summary>The model vendor behind a built-in CLI profile (<see cref="ReviewCliProfiles"/>); no name is <c>claude-code</c>.</summary>
    public static string? ForCliProfile(string? profile) =>
        (string.IsNullOrWhiteSpace(profile) ? ReviewCliProfiles.Default.Name : profile.Trim()).ToLowerInvariant() switch
    {
        ReviewCliProfiles.ClaudeCodeName => Anthropic,
        ReviewCliProfiles.CodexName => OpenAi,
        ReviewCliProfiles.GrokName => XAi,
        _ => null,
    };

    /// <summary>
    /// The vendor whose own API host <paramref name="baseUrl"/> names. A proxy or aggregator host (LiteLLM, OpenRouter, a
    /// private gateway) names no vendor, so it gives null.
    /// </summary>
    public static string? ForBaseUrl(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out var uri) || uri.Host.Length == 0)
            return null;
        var host = uri.Host.ToLowerInvariant();
        if (host.StartsWith("bedrock", StringComparison.Ordinal) && host.EndsWith(".amazonaws.com", StringComparison.Ordinal))
            return AwsBedrock;
        foreach (var (domain, value) in Hosts)
        {
            // Regional Vertex hosts are us-central1-aiplatform.googleapis.com, so '-' counts as a label edge too.
            if (host == domain || host.EndsWith("." + domain, StringComparison.Ordinal) || host.EndsWith("-" + domain, StringComparison.Ordinal))
                return value;
        }
        return null;
    }

    private static readonly (string Domain, string Value)[] Hosts =
    [
        ("api.anthropic.com", Anthropic),
        ("api.openai.com", OpenAi),
        ("api.x.ai", XAi),
        ("generativelanguage.googleapis.com", GcpGemini),
        ("aiplatform.googleapis.com", GcpVertexAi),
        ("openai.azure.com", AzureAiOpenAi),
        ("services.ai.azure.com", AzureAiInference),
        ("models.ai.azure.com", AzureAiInference),
        ("inference.ai.azure.com", AzureAiInference),
        ("api.mistral.ai", MistralAi),
        ("api.deepseek.com", DeepSeek),
        ("api.groq.com", Groq),
        ("api.cohere.com", Cohere),
        ("api.cohere.ai", Cohere),
        ("api.perplexity.ai", Perplexity),
    ];

    /// <summary>
    /// The vendor a configured provider calls: a <c>claude-cli</c> dialect by its CLI profile, a <c>delegation</c> dialect
    /// by its agent kind (absent is Claude Code, as <c>DelegationCompletionModel</c> runs it), an <c>anthropic-messages</c>
    /// dialect by its base URL's host or else Anthropic, and any other dialect (OpenAI chat, the Jev dialects, seats) by
    /// its base URL's host only. Null when the hint names no vendor.
    /// </summary>
    public static string? ForHint(ReviewTraceProviderHint hint)
    {
        var dialect = hint.Dialect?.Trim() ?? "";
        if (dialect.Equals(ReviewCompletionDialects.ClaudeCli, StringComparison.OrdinalIgnoreCase))
            return ForCliProfile(hint.CliProfile);
        if (dialect.Equals(ReviewCompletionDialects.Delegation, StringComparison.OrdinalIgnoreCase))
            return ForAgentKind(hint.AgentKind ?? AgentKind.ClaudeCode);
        if (dialect.Equals(ReviewCompletionDialects.AnthropicMessages, StringComparison.OrdinalIgnoreCase))
            return ForBaseUrl(hint.BaseUrl) ?? Anthropic;
        return ForBaseUrl(hint.BaseUrl);
    }

    /// <summary>
    /// The names the review engine writes itself, not from configuration: each CLI profile's reviewer provider
    /// (<c>claude-cli</c>, <c>codex-cli</c>, <c>grok-cli</c>) and each delegated reviewer's <c>delegate-{kind}</c>.
    /// </summary>
    public static IReadOnlyDictionary<string, string> BuiltIn { get; } = BuildBuiltIn();

    private static Dictionary<string, string> BuildBuiltIn()
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in ReviewCliProfiles.All)
        {
            if (ForCliProfile(profile.Name) is { } value)
                names[profile.Provider] = value;
        }
        foreach (var kind in Enum.GetValues<AgentKind>())
        {
            // DelegationReviewAgentRunner writes $"delegate-{task.Kind}" in lower case.
            if (ForAgentKind(kind) is { } value)
                names[$"delegate-{kind}".ToLowerInvariant()] = value;
        }
        return names;
    }

    /// <summary>
    /// The <c>gen_ai.provider.name</c> for <paramref name="alias"/>, in order: the configured provider's hints (when every hint
    /// for the alias that names a vendor names the same one), the built-in reviewer names, the alias itself when it already is
    /// a well-known value (any case), else the alias unchanged.
    /// </summary>
    public static string Resolve(string alias, IReadOnlyList<ReviewTraceProviderHint>? hints)
    {
        List<string> configured = hints is null ? [] : hints.Select(ForHint).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (configured.Count == 1)
            return configured[0];
        var trimmed = alias.Trim();
        if (BuiltIn.TryGetValue(trimmed, out var builtIn))
            return builtIn;
        var lower = trimmed.ToLowerInvariant();
        return WellKnown.Contains(lower) ? lower : alias;
    }

    /// <summary>
    /// The OpenInference <c>llm.provider</c> value for a <c>gen_ai.provider.name</c> value (its <c>LLMProvider</c> list:
    /// openai, anthropic, mistralai, cohere, google, aws, azure, xai, deepseek); any other value is passed through.
    /// </summary>
    public static string ToOpenInference(string providerName) => providerName switch
    {
        XAi => "xai",
        MistralAi => "mistralai",
        GcpGemini or GcpVertexAi or "gcp.gen_ai" => "google",
        AwsBedrock => "aws",
        AzureAiOpenAi or AzureAiInference => "azure",
        _ => providerName,
    };
}

/// <summary>
/// GitHub #131: the configured decision and completion providers' hints by alias (case-insensitive, as the settings
/// dictionaries are), for <see cref="ReviewTraceProviders.Resolve"/>. A stored run keeps only the alias, so an export
/// reads today's configuration; an alias no longer configured falls back to the built-in names.
/// </summary>
public sealed class ReviewTraceProviderCatalog
{
    public static readonly ReviewTraceProviderCatalog Empty = new(new Dictionary<string, IReadOnlyList<ReviewTraceProviderHint>>());

    private readonly IReadOnlyDictionary<string, IReadOnlyList<ReviewTraceProviderHint>> _hints;

    public ReviewTraceProviderCatalog(IReadOnlyDictionary<string, IReadOnlyList<ReviewTraceProviderHint>> hints) =>
        _hints = new Dictionary<string, IReadOnlyList<ReviewTraceProviderHint>>(hints, StringComparer.OrdinalIgnoreCase);

    public static ReviewTraceProviderCatalog From(ReviewDecisionSettings? decisions, ReviewCompletionSettings? completions)
    {
        var hints = new Dictionary<string, List<ReviewTraceProviderHint>>(StringComparer.OrdinalIgnoreCase);
        void Add(string id, ReviewTraceProviderHint hint)
        {
            if (!hints.TryGetValue(id, out var list))
                hints[id] = list = [];
            list.Add(hint);
        }
        if (decisions is not null)
        {
            foreach (var (id, p) in decisions.Providers)
                Add(id, new ReviewTraceProviderHint(p.Dialect, p.BaseUrl, p.CliProfile));
        }
        if (completions is not null)
        {
            foreach (var (id, p) in completions.Providers)
                Add(id, new ReviewTraceProviderHint(p.Dialect, p.BaseUrl, p.CliProfile, p.AgentKind));
        }
        return new ReviewTraceProviderCatalog(hints.ToDictionary(h => h.Key, h => (IReadOnlyList<ReviewTraceProviderHint>)h.Value,
            StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The <c>gen_ai.provider.name</c> value for <paramref name="alias"/>.</summary>
    public string Resolve(string alias) => ReviewTraceProviders.Resolve(alias, _hints.GetValueOrDefault(alias.Trim()));
}
