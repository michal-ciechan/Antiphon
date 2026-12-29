using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

public sealed partial class AttentionService
{
    internal async Task<List<AttentionItemDto>> BuildSupervisionNoticeItemsAsync(CancellationToken ct)
    {
        var rows = await _store.ListOpenSupervisionNoticesAsync(ct);
        return rows.Select(n => n.Purpose == TaskSupervisionNoticePurpose.LateFailedParent
            ? Item(n, "Late Failed report awaits caller triage",
                $"report=/api/sessions/{n.SessionId:D}/transcript?since={Math.Max(0, (n.ReportFromSequence ?? 1) - 1)}; "
                    + $"sha256={n.ReportDigest}; next=decide. The task remains Failed.")
            : Item(n, "Supervision notice may not have been read",
                $"purpose={n.Purpose}; queue={n.QueueMessageId:D}; next=decide. The recipient was sent to a file that "
                    + "no longer holds this notice. It is not sent again.")).ToList();

        static AttentionItemDto Item(TaskSupervisionNotice n, string title, string detail) =>
            new(AttentionKind.CallerNoteUndelivered, AlertSeverity.Warning, n.TaskId, n.RecipientSessionId, null, null,
                title, n.State.ToString(), $"notice={n.Id:D}; task={n.TaskId:D}; attempt={n.Attempt}; "
                    + $"reason={n.ReasonCode ?? "awaiting complete UserPrompt"}; {detail}",
                n.CreatedAt, null, [AttentionAction.OpenDrawer]);
    }
}
