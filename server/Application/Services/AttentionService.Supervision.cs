using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

public sealed partial class AttentionService
{
    internal async Task<List<AttentionItemDto>> BuildSupervisionNoticeItemsAsync(CancellationToken ct)
    {
        var rows = await _store.ListLateFailedNoticesAsync(ct);
        return rows.Select(n => new AttentionItemDto(AttentionKind.CallerNoteUndelivered, AlertSeverity.Warning,
            n.TaskId, n.RecipientSessionId, null, null, "Late Failed report awaits caller triage", n.State.ToString(),
            $"notice={n.Id:D}; task={n.TaskId:D}; attempt={n.Attempt}; reason={n.ReasonCode ?? "awaiting complete UserPrompt"}; "
                + $"report=/api/sessions/{n.SessionId:D}/transcript?since={Math.Max(0, (n.ReportFromSequence ?? 1) - 1)}; "
                + $"sha256={n.ReportDigest}; next=decide. The task remains Failed.",
            n.CreatedAt, null, [AttentionAction.OpenDrawer])).ToList();
    }
}
