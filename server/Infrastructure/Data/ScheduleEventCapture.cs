using System.Runtime.CompilerServices;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// GitHub #185: the schedule engine's event source for what the database records, like the review outbox's capture: a
/// card's status change, an agent task reaching a terminal status, a review run finishing, a review gate opening and (GitHub
/// #183) an ask being answered or expiring. The
/// events are collected while a save runs and raised to <see cref="IScheduleEventSink"/> only after it succeeded, so a
/// failed save raises nothing. A change written with a bulk update (ExecuteUpdate) bypasses the change tracker and is not
/// seen.
/// </summary>
public sealed class ScheduleEventCapture(IScheduleEventSink sink, TimeProvider time) : SaveChangesInterceptor
{
    private readonly ConditionalWeakTable<DbContext, List<ScheduleEvent>> _pending = new();

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (eventData.Context is { } db)
            Collect(db);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(SavingChanges(eventData, result));

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Flush(eventData.Context);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Flush(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => Discard(eventData.Context);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Discard(eventData.Context);
        return Task.CompletedTask;
    }

    internal void Collect(DbContext db)
    {
        var now = time.GetUtcNow().UtcDateTime;
        List<ScheduleEvent>? events = null;
        foreach (var entry in db.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified))
                continue;
            foreach (var evt in Describe(entry, now))
                (events ??= []).Add(evt);
        }

        if (events is null)
            return;
        var pending = _pending.GetOrCreateValue(db);
        lock (pending)
            pending.AddRange(events);
    }

    /// <summary>The schedule events one tracked change stands for.</summary>
    internal static IEnumerable<ScheduleEvent> Describe(EntityEntry entry, DateTime now)
    {
        var added = entry.State == EntityState.Added;
        bool Changed(string property) => !added && entry.Property(property).IsModified
            && !Equals(entry.OriginalValues[property], entry.CurrentValues[property]);

        switch (entry.Entity)
        {
            case Card card when Changed(nameof(Card.Status)):
                yield return new ScheduleEvent(ScheduleTriggerEvent.CardStatusChanged, card.Id.ToString("D"), new Dictionary<string, string?>
                {
                    ["card.id"] = card.Id.ToString("D"),
                    ["card.identifier"] = card.Identifier,
                    ["card.title"] = card.Title,
                    ["card.status"] = card.Status.ToString(),
                    ["card.previousStatus"] = entry.OriginalValues[nameof(Card.Status)]?.ToString(),
                    ["card.boardId"] = card.BoardId.ToString("D"),
                }, now);
                break;
            case AgentTask task when (added || Changed(nameof(AgentTask.Status)))
                                     && task.Status is AgentTaskStatus.Succeeded or AgentTaskStatus.Failed or AgentTaskStatus.Canceled:
            {
                var fields = new Dictionary<string, string?>
                {
                    ["task.id"] = task.Id.ToString("D"),
                    ["task.title"] = task.Title,
                    ["task.role"] = task.Role.ToString(),
                    ["task.status"] = task.Status.ToString(),
                    ["task.result"] = task.Result,
                    ["task.parentTaskId"] = task.ParentTaskId?.ToString("D"),
                };
                yield return new ScheduleEvent(ScheduleTriggerEvent.TaskFinished, task.Id.ToString("D"), fields, now);
                if (task.Status == AgentTaskStatus.Failed)
                    yield return new ScheduleEvent(ScheduleTriggerEvent.TaskFailed, task.Id.ToString("D"), fields, now);
                break;
            }
            case ReviewRun run when (added || Changed(nameof(ReviewRun.Status)))
                                    && run.Status is ReviewRunStatus.Merged or ReviewRunStatus.Closed or ReviewRunStatus.Failed:
                yield return new ScheduleEvent(ScheduleTriggerEvent.ReviewRunFinished, run.Id.ToString("D"), new Dictionary<string, string?>
                {
                    ["run.id"] = run.Id.ToString("D"),
                    ["run.status"] = run.Status.ToString(),
                    ["run.stage"] = run.Stage.ToString(),
                    ["run.pr"] = run.GitHubPrNumber?.ToString(),
                }, now);
                break;
            case ReviewGate gate when added:
                yield return new ScheduleEvent(ScheduleTriggerEvent.ReviewGateOpened, gate.RunId.ToString("D"), new Dictionary<string, string?>
                {
                    ["run.id"] = gate.RunId.ToString("D"),
                    ["gate.id"] = gate.Id.ToString("D"),
                    ["gate.kind"] = gate.Kind.ToString(),
                    ["gate.node"] = gate.NodeId,
                }, now);
                break;
            // GitHub #183: an ask answered or expired (the ask triggers #185 waited for).
            case Ask ask when Changed(nameof(Ask.State)) && ask.State is AskState.Answered or AskState.Expired:
            {
                var fields = new Dictionary<string, string?>
                {
                    ["ask.id"] = ask.Id.ToString("D"),
                    ["ask.kind"] = ask.Kind,
                    ["ask.question"] = ask.Title,
                    ["ask.subject"] = $"{ask.SubjectKind}:{ask.SubjectId}",
                    ["ask.link"] = ask.SubjectLink,
                };
                if (ask.State == AskState.Answered)
                {
                    fields["ask.answer"] = string.IsNullOrWhiteSpace(ask.AnswerText) ? ask.AnswerActionId : $"{ask.AnswerActionId}: {ask.AnswerText}";
                    fields["ask.answeredBy"] = ask.AnsweredBy;
                    yield return new ScheduleEvent(ScheduleTriggerEvent.AskAnswered, ask.Id.ToString("D"), fields, now);
                }
                else
                {
                    yield return new ScheduleEvent(ScheduleTriggerEvent.AskExpired, ask.Id.ToString("D"), fields, now);
                }

                break;
            }
        }
    }

    private void Flush(DbContext? db)
    {
        if (db is null || !_pending.TryGetValue(db, out var pending))
            return;
        List<ScheduleEvent> events;
        lock (pending)
        {
            events = [.. pending];
            pending.Clear();
        }

        foreach (var evt in events)
            sink.Raise(evt);
    }

    private void Discard(DbContext? db)
    {
        if (db is not null && _pending.TryGetValue(db, out var pending))
        {
            lock (pending)
                pending.Clear();
        }
    }
}
