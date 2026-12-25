using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #135: Antiphon never posts an empty-bodied review, comment or reply. Every <c>ICodeHost</c> write that carries a body
/// checks it here first: a body that is empty or only whitespace is skipped and logged, never sent.
/// </summary>
internal static class ReviewPostGuard
{
    public const string LoggerCategory = "Antiphon.Review.CodeHostPosts";

    public static bool IsEmpty(string? body) => string.IsNullOrWhiteSpace(body);

    /// <summary>True (and a warning logged) when <paramref name="body"/> is empty, so the caller does not post <paramref name="what"/>.</summary>
    public static bool SkipEmpty(string? body, ILogger? logger, Guid? runId, string what)
    {
        if (!IsEmpty(body))
            return false;
        logger?.LogWarning("Review run {RunId}: the {What} has an empty body, so it was not posted to the code host.", runId, what);
        return true;
    }

    public static ILogger? Logger(IServiceProvider? services) =>
        services?.GetService<ILoggerFactory>()?.CreateLogger(LoggerCategory);
}
