using System.Threading;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>Transport payloads for the current chain call. Headers are excluded.</summary>
public sealed class ReviewModelCallCapture
{
    /// <summary>
    /// GitHub #171: the request header that carries Antiphon's call id to an LLM proxy (LiteLLM logs it as the request's call
    /// id, so its request and spend logs join the run); a response carrying the same header names the proxy's own call id.
    /// </summary>
    public const string CallIdHeader = "x-litellm-call-id";

    public static AsyncLocal<ReviewModelCallCapture?> Slot { get; } = new();
    public static ReviewModelCallCapture? Current => Slot.Value;

    public ReviewArtifactLocation? ArtifactLocation { get; init; }
    public Func<Task<int?>>? ArtifactAttemptAsync { get; init; }
    public string? Input { get; set; }

    /// <summary>
    /// GitHub #162 follow-up: the text a one-shot CLI call appended to its system prompt (the reviewers' shared prefix), ahead of
    /// <see cref="Input"/> on stdin; null when the whole prompt went on stdin.
    /// </summary>
    public string? AppendSystemPrompt { get; set; }
    public string? HttpBody { get; set; }
    public int? HttpStatus { get; set; }
    public ClaudeCliRawOutput? CliOutput { get; set; }
    public Func<string, Task>? CaptureCliEventLineAsync { get; init; }
    public Func<Guid, string, Task>? CaptureNativeCliEventLineAsync { get; init; }
    public string? CliVersion { get; set; }
    public string? Credential { get; set; }

    /// <summary>GitHub #171: the id Antiphon gave this call; sent to the proxy and stored on the call record and its span.</summary>
    public Guid CallId { get; init; }

    /// <summary>
    /// GitHub #171: the provider's (or proxy's) id for this call: the response's <c>x-litellm-call-id</c> header, else the
    /// response body's <c>id</c>, else a delegate task id. Null when the provider named none.
    /// </summary>
    public string? ProviderCallId { get; set; }

    /// <summary>GitHub #171: a one-shot CLI's <c>system</c>/<c>init</c> event (its tools, model and settings), as the CLI wrote it.</summary>
    public string? CliInitEvent { get; set; }

    /// <summary>
    /// GitHub #171: the <c>metadata</c> object a proxy may log with the request: Antiphon's call id and, inside a workflow
    /// execution, its run and execution ids. LiteLLM keeps it in its request and spend logs.
    /// </summary>
    public IReadOnlyDictionary<string, string> ProxyMetadata()
    {
        var metadata = new Dictionary<string, string>(StringComparer.Ordinal) { ["antiphon_call_id"] = CallId.ToString("D") };
        if (ArtifactLocation is { } location)
        {
            metadata["antiphon_run_id"] = location.RunId.ToString("D");
            metadata["antiphon_execution_id"] = location.ExecutionId.ToString("D");
        }
        return metadata;
    }
}
