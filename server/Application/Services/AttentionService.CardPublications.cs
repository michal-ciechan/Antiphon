using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

public sealed partial class AttentionService
{
    private static AttentionItemDto PublicationWarning(CardPublicationDto row) =>
        new(AttentionKind.CardPublicationReview, AlertSeverity.Warning, null, null, null, null,
            row.Identifier, row.Disposition, row.Reason, null, null, [AttentionAction.OpenCard],
            CardId: row.CardId, BoardId: row.BoardId, ConditionKey: $"card-publication:{row.CardId:D}");

    public async Task<List<CardPublicationDto>> CardPublicationsAsync(Guid? boardId, CancellationToken ct)
    {
        var facts = await _store.ReadCardPublicationsAsync(boardId,
            [CardService.TransitionActor, CardService.SystemActor, CardService.SchedulerActor], ct);
        var tasks = facts.Tasks.ToLookup(t => t.CardId);
        var landings = facts.Operations.ToLookup(o => o.TaskId);
        var reviews = facts.Reviews.ToDictionary(r => r.StageTaskId!.Value);
        var state = new AgentTaskLandingState();
        var result = new List<CardPublicationDto>();
        foreach (var card in facts.Cards)
        {
            var work = tasks[card.Id].ToList();
            if (work.Count == 0) continue;
            var operations = new List<CardPublicationOperationDto>();
            var refused = new HashSet<Guid>();
            foreach (var task in work)
            foreach (var op in landings[task.Id])
            {
                if (op.RemoteName != "origin" || op.TargetFullRef != "refs/heads/master") continue;
                if (op.Publication == LandPublicationOutcome.Refused) refused.Add(task.Id);
                if (state.HasPublication(op))
                    operations.Add(new(task.Id, task.Role, op.Id, op.OriginalSourceSha, op.VerifiedSourceSha!,
                        op.RemoteConfirmedAt!.Value, op.Cleanup, op.ReviewEvidenceId));
            }

            var advice = PublicationAdvice(card, work, operations, refused, reviews);
            if (advice != null) result.Add(advice);
        }
        return result;
    }

    private static CardPublicationDto? PublicationAdvice(PublicationCard card, List<PublicationTask> work,
        List<CardPublicationOperationDto> operations, HashSet<Guid> refused, Dictionary<Guid, StageOutcome> reviews)
    {
        CardPublicationDto Row(string disposition, string reason) =>
            new(card.BoardId, card.Id, card.Identifier, card.Status, disposition, reason, operations);
        CardPublicationDto Hold(string reason) => Row("Hold", reason);
        static bool IsDeliverable(AgentTaskRole role) => role is AgentTaskRole.Code or AgentTaskRole.Merge
            or AgentTaskRole.Docs or AgentTaskRole.Custom or AgentTaskRole.Debug or AgentTaskRole.Commit;

        var latest = work.Where(t => AgentTaskService.IsSettled(t.Status) && t.CompletedAt != null)
            .MaxBy(t => (t.CompletedAt, t.Id));
        var busy = work.FirstOrDefault(t => t.Status is AgentTaskStatus.Queued or AgentTaskStatus.Dispatched
            or AgentTaskStatus.Working or AgentTaskStatus.Blocked);
        // Code and Merge warrant a warning on their own. Once a slice is published,
        // every deliverable must be accounted for before proposing Done.
        var published = operations.Select(o => o.TaskId).ToHashSet();
        var missing = work.FirstOrDefault(t => t.Workspace == WorkspaceMode.Worktree
            && t.Status == AgentTaskStatus.Succeeded && !published.Contains(t.Id)
            && (operations.Count == 0 ? t.Role is AgentTaskRole.Code or AgentTaskRole.Merge : IsDeliverable(t.Role)));

        if (operations.Count == 0)
        {
            if (card.Status != CardStatus.Review || card.Owned || busy != null) return null;
            if (missing != null)
            {
                var reason = missing.Pending ? "pending request" : refused.Contains(missing.Id) ? "refused" : "missing confirmation";
                return Row("Publication unconfirmed", $"{missing.Role} {missing.Id:D} has {reason} on origin/master.");
            }
            return latest?.NextStage == PipelineHandoffKind.Land
                ? Row("Publication unconfirmed", $"Land handoff {latest.Id:D} has no confirmed subject on origin/master.")
                : null;
        }

        if (card.Status != CardStatus.Review) return Hold("Card is still InProgress.");
        if (card.Owned) return Hold("A session owns this card. Check the owner before closing.");
        if (busy != null) return Hold($"{busy.Role} {busy.Id:D} is {busy.Status}.");
        if (card.Blocked) return Hold("An open blocker remains.");
        if (latest == null) return Hold("No dated settlement identifies a deliverable.");
        if (latest.Status != AgentTaskStatus.Succeeded) return Hold($"Latest {latest.Role} {latest.Id:D} settled {latest.Status}.");
        if (latest.NextStage is not (null or PipelineHandoffKind.None or PipelineHandoffKind.Land))
            return Hold($"Outstanding handoff to {latest.NextStage}.");
        if (missing != null) return Hold($"Partial publication. {missing.Role} {missing.Id:D} remains unpublished.");

        // A Review can name a different owner. Bind both facts to one operation, even after a rebase.
        var subject = latest.Id;
        string? source = null;
        Guid? evidence = null;
        if (latest.Role == AgentTaskRole.Review && latest.NextStage == PipelineHandoffKind.Land)
        {
            if (!reviews.TryGetValue(latest.Id, out var finding) || finding.Outcome != StageOutcomeKind.Clean
                || finding.SubjectTaskId is not Guid owner || finding.ReviewedSourceSha is not string reviewed)
                return Hold("The latest Review has no active Clean finding with a bound subject and source.");
            subject = owner;
            source = reviewed;
            evidence = finding.Id;
        }

        var match = operations.Where(o => o.TaskId == subject && (source == null || o.SourceSha == source)
                && IsDeliverable(o.Role))
            .MaxBy(o => (o.ConfirmedAt, o.OperationId));
        if (match == null) return Hold($"No confirmed deliverable matches the latest subject {subject:D} and source.");
        if (card.ManualMoveAt > match.ConfirmedAt) return Hold("A manual move or reopen followed publication.");

        var draft = $"Draft close reason for {card.Identifier}. {match.Role} {match.TaskId:D} published to origin/master "
            + $"from C={match.SourceSha} via O={match.OperationId:D} at L={match.VerifiedSha}.";
        if ((evidence ?? match.ReviewEvidenceId) is Guid review) draft += $" Review evidence {review:D}.";
        if (match.Cleanup != LandCleanupStatus.Complete) draft += $" Cleanup {match.Cleanup}.";
        return Row("Consider Done", draft);
    }
}
