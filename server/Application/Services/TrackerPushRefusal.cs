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

    /// <summary>
    /// The issue is known to be "open" or "closed" now. A refusal is about the opposite of the state it was met in, so it
    /// ends when that state changes, and a refusal in the other direction starts anew. Returns whether the state changed.
    /// </summary>
    public static bool SetState(ExternalIssueRef issueRef, string state)
    {
        if (issueRef.LastKnownExternalState == state)
            return false;
        if (IsClosed(issueRef.LastKnownExternalState) != IsClosed(state))
            Clear(issueRef);
        issueRef.LastKnownExternalState = state;
        return true;
    }

    public static bool IsClosed(string? state) => string.Equals(state, "closed", StringComparison.OrdinalIgnoreCase);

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
