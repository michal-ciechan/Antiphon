using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>Identifies a remote resume whose cancellation fence is still pending.</summary>
internal static class DirectResumeCancellation
{
    internal const string PendingReason = "Waiting for the session runner to fence the canceled resume generation.";
    internal const string DeferredReason = "Waiting for the deferred kill of a canceled launch.";

    internal static bool IsPending(AgentSession session) =>
        session.Status == SessionStatus.Stopping && session.FailureReason is PendingReason or DeferredReason;
}
