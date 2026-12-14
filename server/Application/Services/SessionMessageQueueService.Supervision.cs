using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

public sealed partial class SessionMessageQueueService
{
    private async Task<bool> SupervisionInputCurrentAsync(ISessionMessageQueueStore store, SessionQueuedMessage message, CancellationToken ct)
    {
        if (message.SourceTaskSupervisionNoticeId is not { } id) return true;
        var notice = await store.FindSupervisionNoticeAsync(id, ct);
        if (notice is not null && await TaskSupervisionNoticeService.CanSendAsync(store.SupervisionNotices, notice, ct))
            return !await ReadWorkingAsync(store, message.AgentSessionId, ct);
        if (notice is null || notice.State is TaskSupervisionNoticeState.Superseded or TaskSupervisionNoticeState.NotApplicable)
        {
            message.Status = QueuedMessageStatus.Canceled;
            message.CanceledAt = UtcNow();
        }
        await store.SaveAsync(ct);
        return false;
    }
}
