namespace Antiphon.Server.Application.Exceptions;

/// <summary>
/// Thrown when a caller is over its rate limit (GitHub #113: a BYOA key's requests per minute). Maps to HTTP 429 with a
/// <c>Retry-After</c> header.
/// </summary>
public class TooManyRequestsException : HttpException
{
    public int RetryAfterSeconds { get; }

    public TooManyRequestsException(string message, string code, int retryAfterSeconds)
        : base(429, message, code)
    {
        RetryAfterSeconds = Math.Max(1, retryAfterSeconds);
    }
}
