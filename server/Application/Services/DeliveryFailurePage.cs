using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2746: one decision for whether a failed delivery pages the operator.
/// A first miss that goes back on the queue does not. The last try, a parked
/// message, and a message whose session has ended do. A supervision compact never pages.
/// </summary>
internal static class DeliveryFailurePage
{
    internal readonly record struct Decision(bool Raise, string? Title);

    internal static bool SessionEnded(AgentSession? session) =>
        session is null
        || session.Status is SessionStatus.Stopping or SessionStatus.Stopped or SessionStatus.Failed;

    internal static Decision Decide(
        string? agentOrTask,
        QueuedMessageOrigin origin,
        bool supervisionCompact,
        bool lastTry,
        bool sessionEnded)
    {
        if (supervisionCompact || (!lastTry && !sessionEnded))
            return new(false, null);

        var who = string.IsNullOrWhiteSpace(agentOrTask) ? "unclaimed" : agentOrTask.Trim();
        var action = lastTry
            ? "parked after the last try. Resend it or drop it."
            : "the session ended with this message undelivered. Resend it.";
        return new(true, $"{who} {origin}: {action}");
    }
}
