using System.Net;

namespace Antiphon.Server.Application.Exceptions;

/// <summary>
/// CARD-2879: a 403 that means "too many requests", not "you may not". Like a 429 it passes by itself. Still an
/// <see cref="HttpRequestException"/> with its status, so that every other caller treats it as before.
/// </summary>
public sealed class TrackerRateLimitedException(string message)
    : HttpRequestException(message, null, HttpStatusCode.Forbidden);
