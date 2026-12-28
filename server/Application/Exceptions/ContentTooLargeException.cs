namespace Antiphon.Server.Application.Exceptions;

/// <summary>What the caller sent is too large, now and on any later try (CARD-2815). Maps to HTTP 413.</summary>
public sealed class ContentTooLargeException(string message, string code, Exception innerException)
    : HttpException(413, message, innerException, code);
