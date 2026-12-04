using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #125: the OTLP trace exporter for review runs, section <c>Review:Trace:Otlp</c>. With <see cref="Enabled"/>, every
/// node execution that completes is exported, after its completion commits, as the spans of the GitHub #112 trace export
/// (<c>ReviewTraceMapper</c>, the same deterministic ids), to <see cref="Endpoint"/>; a finished run adds its root and iteration
/// spans. Off (the default), nothing is read and no request is made.
/// <para>
/// Separate from <see cref="ReviewTracePropagationSettings.OtlpEndpoint"/> (GitHub #129), which only points a reviewer CLI's own
/// export somewhere: both may name the same collector, but this exporter never reads that key, and its headers never reach a
/// reviewer's environment.
/// </para>
/// </summary>
public sealed class ReviewTraceOtlpSettings
{
    public const string SectionName = "Review:Trace:Otlp";

    /// <summary>OTLP/HTTP with the JSON encoding (<c>application/json</c>). The default.</summary>
    public const string HttpJson = "http/json";

    /// <summary>OTLP/HTTP with the binary protobuf encoding (<c>application/x-protobuf</c>), written without a protobuf package.</summary>
    public const string HttpProtobuf = "http/protobuf";

    /// <summary>OTLP/gRPC: refused at startup (it needs HTTP/2 gRPC framing and trailers, which the exporter does not implement).</summary>
    public const string Grpc = "grpc";

    /// <summary>The signal path appended to <see cref="Endpoint"/>, as for <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>.</summary>
    public const string TracesPath = "v1/traces";

    /// <summary>Export review run spans. Default false.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The OTLP/HTTP base URL, as <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>: <c>/v1/traces</c> is appended (for example
    /// <c>http://collector:4318</c>, <c>http://phoenix:6006</c>, <c>https://cloud.langfuse.com/api/public/otel</c>). An absolute
    /// http or https URL without user information, a query or a fragment. Required when <see cref="Enabled"/>.
    /// </summary>
    public string? Endpoint { get; set; }

    /// <summary><c>http/json</c> (default) or <c>http/protobuf</c>; <c>grpc</c> and anything else stop startup.</summary>
    public string Protocol { get; set; } = HttpJson;

    /// <summary>
    /// The configuration key that holds the request headers, in the <c>OTEL_EXPORTER_OTLP_HEADERS</c> form
    /// <c>name=value,name2=value2</c> (values may be percent-encoded), for example <c>Review:Secrets:OtlpHeaders</c>. Null: no
    /// headers. The value is read at startup, never logged, and never sent anywhere but <see cref="Endpoint"/>.
    /// </summary>
    public string? HeadersConfigKey { get; set; }

    /// <summary>Resolved from <see cref="HeadersConfigKey"/> at startup. Never bound from configuration directly, serialised or logged.</summary>
    [JsonIgnore]
    public string? ResolvedHeaders { get; internal set; }

    /// <summary>
    /// Export free text: node summaries (<c>antiphon.summary</c>), a failed node's status message, warning messages and session
    /// tool arguments. Default false: those are removed and only ids, kinds, times, outcomes, models, usage and counts leave.
    /// </summary>
    public bool IncludeContent { get; set; }

    /// <summary>Also export each delegated reviewer's session spans (GitHub #127) under its <c>invoke_agent</c> span. Default false.</summary>
    public bool IncludeSessions { get; set; }

    /// <summary>
    /// When a run finishes, send its whole trace again (every completed node too), as a reconcile for anything a failed export
    /// or a long outage lost. Spans keep their ids, so a backend that keys spans by id keeps one copy. Default false: a finish
    /// sends only the root, the iterations and the executions that never completed.
    /// </summary>
    public bool ReconcileOnFinish { get; set; }

    /// <summary>Seconds between scans for completed nodes and finished runs (1 to 300). Default 5.</summary>
    public int PollSeconds { get; set; } = 5;

    /// <summary>
    /// On startup, completions this many minutes old are exported again (0 to 1440), so a restart loses nothing it was down
    /// for less than this. Spans keep their ids, so a backend that keys spans by id keeps one copy. Default 60.
    /// </summary>
    public int StartupLookbackMinutes { get; set; } = 60;

    /// <summary>Per request timeout in seconds (1 to 120). Default 10.</summary>
    public int TimeoutSeconds { get; set; } = 10;

    /// <summary>Attempts per request, the first included (1 to 10). Default 5.</summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>The first retry's delay in milliseconds (10 to 60000); each later delay doubles. Default 500.</summary>
    public int InitialBackoffMilliseconds { get; set; } = 500;

    /// <summary>The longest delay between attempts, a <c>Retry-After</c> hint included, in seconds (1 to 300). Default 30.</summary>
    public int MaxBackoffSeconds { get; set; } = 30;

    /// <summary>The most spans in one request (1 to 10000); a larger set is sent in several. Default 512.</summary>
    public int MaxSpansPerRequest { get; set; } = 512;

    /// <summary>The most node completions one scan exports (1 to 10000); the rest wait for the next scan. Default 500.</summary>
    public int MaxNodesPerPass { get; set; } = 500;

    /// <summary>The trimmed, lower-case protocol.</summary>
    public string NormalizedProtocol => string.IsNullOrWhiteSpace(Protocol) ? HttpJson : Protocol.Trim().ToLowerInvariant();

    /// <summary>The traces URL (<see cref="Endpoint"/> plus <c>/v1/traces</c>), or null when the endpoint is missing or not valid.</summary>
    public Uri? TracesUri()
    {
        if (string.IsNullOrWhiteSpace(Endpoint) || !Uri.TryCreate(Endpoint.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            return null;
        var text = uri.GetLeftPart(UriPartial.Path);
        return new Uri(text.EndsWith('/') ? text + TracesPath : $"{text}/{TracesPath}", UriKind.Absolute);
    }

    /// <summary>
    /// Parses <see cref="ResolvedHeaders"/> (<c>name=value,...</c>, percent-decoded values). False, with no detail, when an entry has
    /// no <c>=</c>, an empty or non-token name, or a value with a line break; the caller never repeats the text.
    /// </summary>
    public static bool TryParseHeaders(string? text, out IReadOnlyList<KeyValuePair<string, string>> headers)
    {
        var parsed = new List<KeyValuePair<string, string>>();
        headers = parsed;
        if (string.IsNullOrWhiteSpace(text))
            return true;
        foreach (var entry in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = entry.IndexOf('=');
            if (equals <= 0)
                return false;
            var name = entry[..equals].Trim();
            string value;
            try
            {
                value = Uri.UnescapeDataString(entry[(equals + 1)..].Trim());
            }
            catch (UriFormatException)
            {
                return false;
            }
            if (!IsToken(name) || value.IndexOfAny(['\r', '\n', '\0']) >= 0)
                return false;
            parsed.Add(new(name, value));
        }
        return true;
    }

    private static bool IsToken(string name) =>
        name.Length > 0 && name.All(c => c is > ' ' and < (char)127 && "()<>@,;:\\\"/[]?={}".IndexOf(c) < 0);
}

/// <summary>
/// GitHub #125: with <c>Enabled</c>, a missing or bad <c>Endpoint</c>, an unsupported <c>Protocol</c>, a <c>HeadersConfigKey</c>
/// with no value or a malformed value, or a limit out of range stops startup with its key. A value is never echoed: an endpoint
/// may hold a credential (<c>user:secret@host</c>, <c>?token=</c>), and a header value is one. Off, only the limits are checked.
/// </summary>
public sealed class ReviewTraceOtlpSettingsValidator : IValidateOptions<ReviewTraceOtlpSettings>
{
    private const string Section = ReviewTraceOtlpSettings.SectionName;

    public ValidateOptionsResult Validate(string? name, ReviewTraceOtlpSettings options)
    {
        var problems = new List<string>();
        Range(problems, nameof(options.PollSeconds), options.PollSeconds, 1, 300);
        Range(problems, nameof(options.StartupLookbackMinutes), options.StartupLookbackMinutes, 0, 1440);
        Range(problems, nameof(options.TimeoutSeconds), options.TimeoutSeconds, 1, 120);
        Range(problems, nameof(options.MaxAttempts), options.MaxAttempts, 1, 10);
        Range(problems, nameof(options.InitialBackoffMilliseconds), options.InitialBackoffMilliseconds, 10, 60_000);
        Range(problems, nameof(options.MaxBackoffSeconds), options.MaxBackoffSeconds, 1, 300);
        Range(problems, nameof(options.MaxSpansPerRequest), options.MaxSpansPerRequest, 1, 10_000);
        Range(problems, nameof(options.MaxNodesPerPass), options.MaxNodesPerPass, 1, 10_000);

        var protocol = options.NormalizedProtocol;
        if (protocol == ReviewTraceOtlpSettings.Grpc)
            problems.Add($"{Section}:Protocol grpc is not supported; use http/protobuf or http/json (a collector can relay to a gRPC-only backend).");
        else if (protocol is not (ReviewTraceOtlpSettings.HttpJson or ReviewTraceOtlpSettings.HttpProtobuf))
            problems.Add($"{Section}:Protocol must be http/json or http/protobuf.");

        if (options.Enabled)
        {
            if (string.IsNullOrWhiteSpace(options.Endpoint))
                problems.Add($"{Section}:Endpoint is required when {Section}:Enabled is true.");
            else if (!Uri.TryCreate(options.Endpoint.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                problems.Add($"{Section}:Endpoint must be an absolute http or https URL.");
            else if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
                problems.Add($"{Section}:Endpoint must not carry user information, a query or a fragment, which can hold a credential; " +
                    $"put credentials in the headers named by {Section}:HeadersConfigKey.");

            if (!string.IsNullOrWhiteSpace(options.HeadersConfigKey))
            {
                // The key's name is configuration, not a secret, so it may be named; its value never is.
                if (string.IsNullOrWhiteSpace(options.ResolvedHeaders))
                    problems.Add($"{Section}:HeadersConfigKey names a configuration key ({options.HeadersConfigKey.Trim()}) that has no value.");
                else if (!ReviewTraceOtlpSettings.TryParseHeaders(options.ResolvedHeaders, out _))
                    problems.Add($"{Section}:HeadersConfigKey: the headers value is not in the form name=value,name2=value2 " +
                        "(token names, percent-encoded values, no line breaks).");
            }
        }
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }

    private static void Range(List<string> problems, string key, int value, int min, int max)
    {
        if (value < min || value > max)
            problems.Add($"{Section}:{key} must be between {min} and {max}.");
    }
}
