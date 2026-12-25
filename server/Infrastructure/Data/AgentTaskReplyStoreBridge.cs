using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Server.Application.Services;

/// <summary>The blocked-reply insert saves the reply tracker. The context stays off the reply service.</summary>
internal static class AgentTaskReplyStoreBridge
{
    internal static ISessionMessageQueueStore QueueOnSameContext(this IAgentTaskReplyStore store) =>
        store is AgentTaskReplyStore concrete
            ? new SessionMessageQueueStore(concrete.Context)
            : throw new InvalidOperationException("The reply store is not the EF store.");
}
