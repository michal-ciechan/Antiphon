using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Keep an unresolved land visible after its merge helper ends.
/// CARD-1729 Phase 9: the owner and request reads and the staged rows go through <see cref="IMergeHelperOutcomeStore"/>;
/// the caller saves.
/// </summary>
internal static class MergeHelperOutcome
{
    public static async Task RecordUnresolvedAsync(IMergeHelperOutcomeStore store, AgentTask helper, DateTime now,
        CancellationToken ct)
    {
        if (helper.Role != AgentTaskRole.Merge || helper.ParentTaskId is not Guid parentId
            || helper.Status is not (AgentTaskStatus.Failed or AgentTaskStatus.Canceled)) return;
        var owner = await store.FindBlockedOwnerAsync(parentId, ct);
        if (owner?.CurrentLandRequestId is not Guid requestId) return;
        var request = await store.FindUnresolvedRequestAsync(requestId, ct);
        if (request is null) return;

        var detail = $"Merge helper {DelegationReportFormatter.Short(helper.Id)} ended {helper.Status}; "
            + $"land request {request.Id:N} stays NeedsResolution. Resolve with land "
            + $"{DelegationReportFormatter.Short(owner.Id)} --expected-source-sha <sha> "
            + "--from-task <task>, retry the helper, or cancel the owner.";
        store.AddEvent(new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = owner.Id, Type = AgentTaskEventType.Warning,
            Detail = detail, At = now,
        });
        var conflict = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = owner.Id, Type = AgentTaskEventType.Conflicted,
            Detail = detail, At = now, LandRequestId = request.Id,
        };
        store.AddEvent(conflict);
        store.AddLandNotification(LandNotificationPayload.Create(request, conflict,
            LandNotificationKind.Conflict));
    }
}
