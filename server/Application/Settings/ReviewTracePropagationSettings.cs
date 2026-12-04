using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #129: trace context for reviewers, section <c>Review:Trace:Propagation</c>. With <see cref="Enabled"/>, a reviewer
/// is launched with <c>TRACEPARENT</c> set to its <c>invoke_agent</c> span in the run's trace (the ids of the GitHub #112
/// export), so whatever the CLI exports nests under the run. With <see cref="CliTelemetry"/> and <see cref="OtlpEndpoint"/>,
/// a Claude Code reviewer also exports its own beta trace spans to that endpoint. Off (the default), the launched argv and
/// environment are exactly what they were before.
/// </summary>
public sealed class ReviewTracePropagationSettings
{
    public const string SectionName = "Review:Trace:Propagation";

    /// <summary>Launch reviewers with <c>TRACEPARENT</c>. Default false.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The OTLP/HTTP receiver (for example an OpenTelemetry Collector, <c>http://collector:4318</c>) that a CLI's own trace
    /// export is pointed at. An absolute http or https URL without user information; null for none.
    /// </summary>
    public string? OtlpEndpoint { get; set; }

    /// <summary>Also turn on the reviewer CLI's own trace export to <see cref="OtlpEndpoint"/> (Claude Code only). Default false.</summary>
    public bool CliTelemetry { get; set; }

    /// <summary>Let the CLI's own telemetry carry prompts and tool details. Default false: those flags are cleared.</summary>
    public bool IncludeContent { get; set; }

    /// <summary>The trimmed endpoint, or null when none is set.</summary>
    public string? NormalizedOtlpEndpoint => string.IsNullOrWhiteSpace(OtlpEndpoint) ? null : OtlpEndpoint.Trim();
}

/// <summary>
/// GitHub #129: a <c>Review:Trace:Propagation:OtlpEndpoint</c> that is not an absolute http(s) URL, that carries user
/// information (a credential would then reach every reviewer's environment), or <c>CliTelemetry</c> on without an endpoint,
/// stops startup with its key.
/// </summary>
public sealed class ReviewTracePropagationSettingsValidator : IValidateOptions<ReviewTracePropagationSettings>
{
    public ValidateOptionsResult Validate(string? name, ReviewTracePropagationSettings options)
    {
        var problems = new List<string>();
        var endpoint = options.NormalizedOtlpEndpoint;
        if (endpoint is not null)
        {
            if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                problems.Add($"{ReviewTracePropagationSettings.SectionName}:OtlpEndpoint must be an absolute http or https URL.");
            else if (uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
                problems.Add($"{ReviewTracePropagationSettings.SectionName}:OtlpEndpoint must not carry user information, a query " +
                    "or a fragment, which can hold a credential; point it at a collector that needs no credential.");
        }
        if (options.CliTelemetry && endpoint is null)
            problems.Add($"{ReviewTracePropagationSettings.SectionName}:CliTelemetry needs {ReviewTracePropagationSettings.SectionName}:OtlpEndpoint.");
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
    // The value is never echoed: a malformed one may still hold a credential (user:secret@host, ?token=, a pasted header).
}
