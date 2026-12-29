using System.Net;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Services;

/// <summary>CARD-2879: a tracker that will not close or open an issue, and will not at the next try either.</summary>
public static class TrackerPushRefusal
{
    /// <summary>
    /// Our own words for a lasting refusal. Null for everything that can pass by itself: a rate limit, an outage, no answer.
    /// </summary>
    public static string? ReasonOf(Exception ex) => ex is TrackerRateLimitedException
        ? null
        : (ex as HttpRequestException)?.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "not signed in",
            HttpStatusCode.Forbidden => "no permission",
            HttpStatusCode.NotFound => "not found",
            HttpStatusCode.Gone => "no longer there",
            HttpStatusCode.UnprocessableEntity => "not valid",
            _ => null,
        };

    /// <summary>Keeps the time of the first refusal. Returns whether anything changed.</summary>
    public static bool Set(ExternalIssueRef issueRef, string reason, DateTime utcNow)
    {
        if (issueRef.PushRefusedAt is not null && issueRef.PushRefusal == reason)
            return false;
        issueRef.PushRefusedAt ??= utcNow;
        issueRef.PushRefusal = reason;
        return true;
    }

    /// <summary>There is nothing left to push, or it went through. Returns whether anything changed.</summary>
    public static bool Clear(ExternalIssueRef issueRef)
    {
        if (issueRef.PushRefusedAt is null)
            return false;
        issueRef.PushRefusedAt = null;
        issueRef.PushRefusal = null;
        return true;
    }
}
