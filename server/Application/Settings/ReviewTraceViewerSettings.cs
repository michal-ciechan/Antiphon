using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

/// <summary>
/// GitHub #124: the external trace viewer the review run page's Trace tab links to, section <c>Review:Trace</c>.
/// <see cref="ViewerUrl"/> is a URL template with a <c>{traceId}</c> placeholder (the run id as 32 hex characters, the
/// trace id of the GitHub #112 export), for example <c>https://phoenix.example/projects/review/traces/{traceId}</c> or
/// <c>https://langfuse.example/project/review/traces/{traceId}</c>. The template reaches every review viewer through
/// <c>GET /api/review-me</c> (<c>traceViewerUrl</c>), which substitutes nothing; the client fills the placeholder.
/// Unset (the default), no link is shown.
/// </summary>
public sealed class ReviewTraceViewerSettings
{
    public const string SectionName = "Review:Trace";

    /// <summary>The placeholder the client replaces with the run's trace id.</summary>
    public const string TraceIdPlaceholder = "{traceId}";

    /// <summary>An absolute http or https URL template containing <see cref="TraceIdPlaceholder"/>; null for no link.</summary>
    public string? ViewerUrl { get; set; }

    /// <summary>The trimmed template, or null when none is set.</summary>
    public string? NormalizedViewerUrl => string.IsNullOrWhiteSpace(ViewerUrl) ? null : ViewerUrl.Trim();

    /// <summary>The link for one trace id (escaped), or null when no template is set.</summary>
    public string? ViewerUrlFor(string traceId) =>
        NormalizedViewerUrl?.Replace(TraceIdPlaceholder, Uri.EscapeDataString(traceId), StringComparison.Ordinal);
}

/// <summary>
/// GitHub #124: a <c>Review:Trace:ViewerUrl</c> without the <c>{traceId}</c> placeholder, with another <c>{...}</c>
/// placeholder, that is not an absolute http(s) URL once the placeholder is filled, or that carries user information
/// (it is sent to every review viewer) stops startup with its key. The value is never echoed.
/// </summary>
public sealed class ReviewTraceViewerSettingsValidator : IValidateOptions<ReviewTraceViewerSettings>
{
    /// <summary>A trace id shaped like a real one, used to check the filled template.</summary>
    private const string SampleTraceId = "0123456789abcdef0123456789abcdef";

    private const string Key = $"{ReviewTraceViewerSettings.SectionName}:ViewerUrl";

    public ValidateOptionsResult Validate(string? name, ReviewTraceViewerSettings options)
    {
        var template = options.NormalizedViewerUrl;
        if (template is null)
            return ValidateOptionsResult.Success;
        if (!template.Contains(ReviewTraceViewerSettings.TraceIdPlaceholder, StringComparison.Ordinal))
            return ValidateOptionsResult.Fail($"{Key} must contain the {ReviewTraceViewerSettings.TraceIdPlaceholder} placeholder.");

        var filled = options.ViewerUrlFor(SampleTraceId)!;
        if (filled.Contains('{') || filled.Contains('}'))
            return ValidateOptionsResult.Fail($"{Key} supports only the {ReviewTraceViewerSettings.TraceIdPlaceholder} placeholder.");
        if (!Uri.TryCreate(filled, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
            return ValidateOptionsResult.Fail($"{Key} must be an absolute http or https URL template.");
        if (uri.UserInfo.Length > 0)
            return ValidateOptionsResult.Fail($"{Key} must not carry user information: every review viewer receives it.");
        return ValidateOptionsResult.Success;
    }
}
