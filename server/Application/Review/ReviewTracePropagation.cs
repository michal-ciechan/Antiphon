using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #129: the environment a reviewer is launched with so its own spans join the run's trace. With
/// <c>Review:Trace:Propagation:Enabled</c> off, or no node execution to point at, there is none (null), and the launch is
/// exactly what it was before. Otherwise <c>TRACEPARENT</c> is the reviewer's <c>invoke_agent</c> span
/// (<see cref="ReviewTraceIds.TraceParent"/>, the ids the GitHub #112 export writes). With <c>CliTelemetry</c> and an
/// <c>OtlpEndpoint</c>, a Claude Code reviewer also gets its beta trace export pointed at that endpoint over OTLP/HTTP
/// JSON, with metrics and log events left to the CLI's defaults. A null value means "unset": an inherited value is
/// removed (a one-shot child) or blanked (a delegate's launch overlay, where OpenTelemetry reads an empty value as unset).
/// The inherited OTLP headers are cleared so the server's own collector credential never reaches this endpoint, and the
/// prompt and tool-detail flags are cleared unless <c>IncludeContent</c> is on. Codex reads its trace exporter only from
/// an <c>[otel]</c> section in its <c>config.toml</c>, which Antiphon does not write, so a Codex reviewer gets
/// <c>TRACEPARENT</c> alone.
/// </summary>
public static class ReviewTracePropagation
{
    public const string TraceParent = "TRACEPARENT";

    /// <summary>The Claude Code variables set when its own trace export is on (values for the endpoint and content flags vary).</summary>
    public static readonly IReadOnlyList<string> ClaudeCodeTelemetryVariables;

    /// <summary>
    /// Inherited OTel settings cleared when Claude Code's own trace export is on, so a collector credential, a
    /// per-signal endpoint or TLS client material from the server's environment never reaches the reviewer's endpoint.
    /// </summary>
    public static readonly IReadOnlyList<string> InheritedOtlpSettings =
    [
        "OTEL_EXPORTER_OTLP_HEADERS",
        "OTEL_EXPORTER_OTLP_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_CLIENT_KEY",
        "OTEL_EXPORTER_OTLP_CLIENT_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_TRACES_ENDPOINT",
        "OTEL_EXPORTER_OTLP_TRACES_HEADERS",
        "OTEL_EXPORTER_OTLP_TRACES_PROTOCOL",
        "OTEL_EXPORTER_OTLP_TRACES_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_TRACES_CLIENT_KEY",
        "OTEL_EXPORTER_OTLP_TRACES_CLIENT_CERTIFICATE",
        "OTEL_EXPORTER_OTLP_METRICS_ENDPOINT",
        "OTEL_EXPORTER_OTLP_METRICS_HEADERS",
        "OTEL_EXPORTER_OTLP_LOGS_ENDPOINT",
        "OTEL_EXPORTER_OTLP_LOGS_HEADERS",
    ];

    static ReviewTracePropagation()
    {
        ClaudeCodeTelemetryVariables =
        [
            "CLAUDE_CODE_ENABLE_TELEMETRY",
            "CLAUDE_CODE_ENHANCED_TELEMETRY_BETA",
            "OTEL_TRACES_EXPORTER",
            "OTEL_METRICS_EXPORTER",
            "OTEL_LOGS_EXPORTER",
            "OTEL_EXPORTER_OTLP_ENDPOINT",
            "OTEL_EXPORTER_OTLP_PROTOCOL",
            .. InheritedOtlpSettings,
            "OTEL_LOG_USER_PROMPTS",
            "OTEL_LOG_TOOL_DETAILS",
        ];
    }

    /// <summary>
    /// The variables for a reviewer of run <paramref name="runId"/> started by node execution <paramref name="nodeExecutionId"/>;
    /// null when propagation is off or there is no node. <paramref name="claudeCode"/>: the reviewer is Claude Code, the
    /// only CLI whose trace export is set through its environment.
    /// </summary>
    public static IReadOnlyDictionary<string, string?>? ForReviewer(ReviewTracePropagationSettings? settings, Guid runId, Guid? nodeExecutionId,
        bool claudeCode)
    {
        if (settings is not { Enabled: true } || runId == Guid.Empty || nodeExecutionId is not { } node || node == Guid.Empty)
            return null;

        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [TraceParent] = ReviewTraceIds.TraceParent(runId, node),
        };
        if (claudeCode && settings.CliTelemetry && settings.NormalizedOtlpEndpoint is { } endpoint)
        {
            var content = settings.IncludeContent ? "1" : null;
            environment["CLAUDE_CODE_ENABLE_TELEMETRY"] = "1";
            environment["CLAUDE_CODE_ENHANCED_TELEMETRY_BETA"] = "1";
            environment["OTEL_TRACES_EXPORTER"] = "otlp";
            environment["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint;
            environment["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/json";
            // Only traces go to the reviewer endpoint. Inherited OTel settings (a collector credential, per-signal
            // endpoints, TLS client material, a logs or metrics exporter) must not ride along or redirect it.
            environment["OTEL_METRICS_EXPORTER"] = "none";
            environment["OTEL_LOGS_EXPORTER"] = "none";
            foreach (var inherited in InheritedOtlpSettings)
                environment[inherited] = null;
            environment["OTEL_LOG_USER_PROMPTS"] = content;
            environment["OTEL_LOG_TOOL_DETAILS"] = content;
        }
        return environment;
    }

    /// <summary>
    /// The same variables as a delegate task's launch overlay (<c>LaunchEnvOverride</c>), whose values cannot be null: an
    /// unset variable is sent empty. Null when <see cref="ForReviewer"/> is.
    /// </summary>
    public static IReadOnlyDictionary<string, string>? ForDelegate(ReviewTracePropagationSettings? settings, Guid runId, Guid? nodeExecutionId,
        bool claudeCode) =>
        ForReviewer(settings, runId, nodeExecutionId, claudeCode)?.ToDictionary(e => e.Key, e => e.Value ?? "", StringComparer.Ordinal);
}
