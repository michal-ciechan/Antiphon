using System.Globalization;
using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Infrastructure.Data;
using ValidationException = Antiphon.Server.Application.Exceptions.ValidationException;

namespace Antiphon.Server.Api.Middleware;

/// <summary>
/// Global exception handler that catches all unhandled exceptions and returns
/// sanitized RFC 9457 Problem Details JSON responses with correlation IDs and stable codes.
/// </summary>
public class ExceptionMiddleware
{
    /// <summary>CARD-0570: the code and Retry-After of a request whose database connection could not be opened.</summary>
    public const string DatabaseUnavailableCode = "database_unavailable";
    public const int DatabaseRetryAfterSeconds = 10;

    private readonly RequestDelegate _next;
    private readonly ILogger<ExceptionMiddleware> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    public ExceptionMiddleware(RequestDelegate next, ILogger<ExceptionMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var database = DatabaseReachability.BeginRequest();
        try
        {
            await _next(context);
        }
        catch (Exception ex)
        {
            // CARD-0570: only a failure to open the request's first connection is "try again"; see DatabaseReachability.
            await HandleExceptionAsync(context, database.IsUnreachable(ex)
                ? new ServiceUnavailableException("The database is not reachable. Try again shortly.",
                    DatabaseUnavailableCode, ex, DatabaseRetryAfterSeconds)
                : ex);
        }
    }

    private async Task HandleExceptionAsync(HttpContext context, Exception exception)
    {
        var (statusCode, detail) = Classify(exception);
        var traceId = context.TraceIdentifier;
        var retryAfterSeconds = (exception as ServiceUnavailableException)?.RetryAfterSeconds
            ?? (exception as TooManyRequestsException)?.RetryAfterSeconds;

        // Log at appropriate level. GitHub #203: an unknown route is a client's mistake (or a scraper's), not a fault: one
        // information line with the method and path, no stack trace. The 404 body is unchanged (#180).
        if (exception is RouteNotFoundException { StatusCode: StatusCodes.Status404NotFound } notFound)
        {
            _logger.LogInformation("No route {Method} {Path}: 404 route_not_found. TraceId: {TraceId}",
                notFound.Method, notFound.Path, traceId);
        }
        else if (statusCode >= 500 && retryAfterSeconds is null)
        {
            _logger.LogError(exception, "Unhandled exception. TraceId: {TraceId}", traceId);
        }
        else
        {
            _logger.LogWarning(exception, "HTTP {StatusCode} exception. TraceId: {TraceId}", statusCode, traceId);
        }

        var problemDetails = new Dictionary<string, object?>
        {
            ["type"] = GetProblemType(statusCode),
            ["title"] = GetProblemTitle(statusCode),
            ["status"] = statusCode,
            ["detail"] = detail,
        };

        // A masked read has a fixed body. The correlation ID remains in the response header.
        if (exception is not MaskedNotFoundException)
            problemDetails["traceId"] = traceId;

        if (exception is HttpException { Code: not null } codedException)
            problemDetails["code"] = codedException.Code;

        if (exception is HttpException { Extensions: { Count: > 0 } extensions })
        {
            foreach (var (key, value) in extensions)
                problemDetails[key] = value;
        }

        // Add structured validation errors for ValidationException
        if (exception is ValidationException validationEx)
        {
            problemDetails["errors"] = validationEx.Errors;
        }

        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/problem+json";
        if (retryAfterSeconds is int seconds)
            context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);

        await context.Response.WriteAsync(JsonSerializer.Serialize(problemDetails, JsonOptions));
    }

    /// <summary>
    /// Body-bind failures (unknown enum name, numeric enum token with integers disallowed) arrive
    /// as <see cref="BadHttpRequestException"/> wrapping a <see cref="JsonException"/>. Without
    /// this mapping they used to become a generic 500. A raw <see cref="JsonException"/> is
    /// treated the same only when it is the body-bind escape — a service parsing a stored file
    /// should still 500 if it lets one out.
    /// </summary>
    private static (int StatusCode, string Detail) Classify(Exception exception) => exception switch
    {
        HttpException http => (http.StatusCode, http.Message),
        BadHttpRequestException bad => (bad.StatusCode, BindFailureDetail(bad)),
        JsonException json when IsRequestBodyBindFailure(json) => (StatusCodes.Status400BadRequest, json.Message),
        _ => (StatusCodes.Status500InternalServerError, "An unexpected error occurred.")
    };

    private static string BindFailureDetail(BadHttpRequestException exception) =>
        FindJsonException(exception)?.Message ?? exception.Message;

    private static JsonException? FindJsonException(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is JsonException json)
                return json;
        }

        return null;
    }

    /// <summary>
    /// STJ names the failing token with a JSON pointer (<c>$.modelLevel</c>). Used only as the
    /// body-bind escape when Minimal APIs do not wrap the throw in
    /// <see cref="BadHttpRequestException"/>.
    /// </summary>
    private static bool IsRequestBodyBindFailure(JsonException exception) =>
        exception.Path is { Length: > 0 } path && path.StartsWith('$');

    private static string GetProblemType(int statusCode) => statusCode switch
    {
        400 => "https://tools.ietf.org/html/rfc9110#section-15.5.1",
        401 => "https://tools.ietf.org/html/rfc9110#section-15.5.2",
        403 => "https://tools.ietf.org/html/rfc9110#section-15.5.4",
        404 => "https://tools.ietf.org/html/rfc9110#section-15.5.5",
        409 => "https://tools.ietf.org/html/rfc9110#section-15.5.10",
        413 => "https://tools.ietf.org/html/rfc9110#section-15.5.14",
        422 => "https://tools.ietf.org/html/rfc4918#section-11.2",
        429 => "https://tools.ietf.org/html/rfc6585#section-4",
        503 => "https://tools.ietf.org/html/rfc9110#section-15.6.4",
        _ => "https://tools.ietf.org/html/rfc9110#section-15.6.1"
    };

    private static string GetProblemTitle(int statusCode) => statusCode switch
    {
        400 => "Bad Request",
        401 => "Unauthorized",
        403 => "Forbidden",
        404 => "Not Found",
        409 => "Conflict",
        413 => "Content Too Large",
        422 => "Unprocessable Entity",
        429 => "Too Many Requests",
        503 => "Service Unavailable",
        _ => "Internal Server Error"
    };
}
