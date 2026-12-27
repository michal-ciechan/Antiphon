using System.Linq.Expressions;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2800: the queue row in which a launch tells its own conversation how to begin. It belongs to that conversation
/// only. A start that leaves the conversation writes its own note, so it cancels an open one instead of waiting for it
/// or taking it along.
/// </summary>
public static class LaunchNote
{
    public const string KeyPrefix = "launch-note:";

    public static string NewKey() => KeyPrefix + Guid.NewGuid().ToString("N");

    public static bool IsNote(SessionQueuedMessage row) => row.Origin == QueuedMessageOrigin.System
        && row.RuntimeActionKey?.StartsWith(KeyPrefix, StringComparison.Ordinal) == true;

    /// <summary>Still waiting, or sent with an unknown result.</summary>
    public static Expression<Func<SessionQueuedMessage, bool>> IsOpenOn(Guid sessionId) =>
        m => m.AgentSessionId == sessionId && m.Origin == QueuedMessageOrigin.System
            && m.RuntimeActionKey != null && m.RuntimeActionKey.StartsWith(KeyPrefix)
            && (m.Status == QueuedMessageStatus.Pending
                || m.Status == QueuedMessageStatus.Sent && m.DeliveryVerdict == null);
}
