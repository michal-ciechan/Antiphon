using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>One transaction owns the episode transition and its immutable caller obligation.</summary>
public sealed class ProviderWaitWarningWriter(IServiceScopeFactory scopes, TaskProviderWaitReader reader,
    IEventBus events, TimeProvider clock, IOptions<DelegationSettings> settings, LandDeliveryBoundary? boundary = null, IOptions<SupervisionSettings>? supervision = null)
{
    private sealed record Episode(int Version, long Revision, Guid Id, string State,
        TaskProviderWaitBinding Binding, Guid Epoch, long? Prompt, string Call, string Dialog,
        DateTime ObservedAt, long OutputSequence, long InputRevision);
    private const string Prefix = "ProviderInputWait ";
    private static Episode? Parse(string? detail)
    {
        if (detail is null || !detail.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        try { return JsonSerializer.Deserialize<Episode>(detail[Prefix.Length..]) is { Version: 1, Binding: not null } value ? value : null; }
        catch (JsonException) { return null; }
    }

    internal async Task<bool> RecordAsync(Guid taskId, TaskProviderWaitFacts? facts, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IProviderWaitWarningStore>();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await using var tx = await unitOfWork.BeginAsync(ct, joinExisting: false);
        var task = await store.LockTaskAsync(taskId, ct);
        if (task is null || task.Status is not (AgentTaskStatus.Dispatched or AgentTaskStatus.Working)
            || task.AgentSessionId is not Guid sessionId) return false;
        var session = await store.TryShareLockSessionAsync(sessionId, ct);
        if (session is null) return false;
        if (facts is not null && (!facts.Binding.Matches(task, session)
            || !facts.Fresh(clock.GetUtcNow().UtcDateTime) || await reader.CachedAsync(taskId, ct) != facts)) return false;
        var details = await store.ReadWarningDetailsAsync(taskId, Prefix, ct);
        var episodes = details.Select(Parse).OfType<Episode>().ToList();
        var revision = episodes.Select(e => e.Revision).DefaultIfEmpty().Max();
        var prior = episodes.OrderByDescending(e => e.Revision).FirstOrDefault();
        var prompt = await store.ReadLatestPromptAsync(sessionId, ct);
        var call = await store.ReadLatestUnfinishedCallAsync(sessionId, prompt, ct);
        var callKey = call is null ? "unknown" : string.IsNullOrEmpty(call.ToolUseId)
            ? "sequence:" + call.Sequence : "tool:" + DelegationNoteDigest.Compute(call.ToolUseId);
        var now = clock.GetUtcNow().UtcDateTime;
        void Add(Episode episode) => store.AddWarning(new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = taskId, Type = AgentTaskEventType.Warning,
            At = now, Detail = Prefix + JsonSerializer.Serialize(episode),
        });
        if (prior is { State: "open" })
        {
            var same = prior.Binding.Matches(task, session) && prior.Prompt == prompt && prior.Call == callKey
                && (facts is null || (prior.Epoch == facts.Observation.RuntimeEpoch && prior.Dialog == facts.DialogLabel));
            if (same && facts?.Observation.State != ProviderDialogState.Clear) return false;
            Add(prior with { State = "resolved", Revision = ++revision });
        }
        if (facts is { IsWait: true })
        {
            var episode = new Episode(1, ++revision, Guid.NewGuid(), "open", facts.Binding,
                facts.Observation.RuntimeEpoch, prompt, callKey, facts.DialogLabel, facts.CompletedAt,
                facts.Observation.OutputSequence, facts.Observation.InputRevision);
            var warningId = Guid.NewGuid();
            store.AddWarning(new AgentTaskEvent { Id = warningId, AgentTaskId = taskId,
                Type = AgentTaskEventType.Warning, At = now, Detail = Prefix + JsonSerializer.Serialize(episode) });
            var shortId = DelegationReportFormatter.Short(taskId);
            var cardLabel = task.CardId is Guid cardId
                ? await store.ReadCardLabelAsync(cardId, ct) : null;
            cardLabel ??= "task " + shortId;
            var messages = await store.ReadRefinementsAsync(sessionId, facts.Binding.DispatchedAt, ct);
            var pending = messages.Count(m => m.Status == QueuedMessageStatus.Pending);
            var confirmed = messages.Count > 0;
            foreach (var message in messages)
            {
                var tolerance = (supervision?.Value ?? new SupervisionSettings())
                    .DeliveryVerification.UnobservableBaselineConfirmClockToleranceSeconds;
                if (!await store.HasReceiptAsync(session, message, tolerance, ct))
                    confirmed = false;
            }
            var receipt = messages.Count == 0 ? "none queued" : confirmed ? "confirmed" : "not confirmed";
            var local = await store.ReadLastEntryKindAsync(sessionId, ct) == TranscriptKinds.ToolCall;
            var phase = local ? settings.Value.LocalExecutionDeadlineMinutes : settings.Value.ModelWaitDeadlineMinutes;
            var ceiling = TaskDeadlinePolicy.CeilingMinutes(settings.Value, task.Role);
            var limit = ceiling > 0 && (phase <= 0 || ceiling < phase) ? ceiling : phase;
            var clockLabel = limit == ceiling && ceiling > 0 && (phase <= 0 || ceiling < phase) ? "role-ceiling" : local ? "local-tool" : "model-wait";
            var body = $"[antiphon-permission-wait:{shortId}] Decision needed for {cardLabel}: Claude {facts.DialogLabel} observed at {facts.CompletedAt:O} in session {sessionId}.\n"
                + $"The task remains {task.Status}. " + (call is null ? "Tool execution attribution is unknown." : "The outstanding ToolCall does not prove that execution started.")
                + $" Pending refinements: {pending}; receipt: {receipt}.\n"
                + "Inspect the current session and choose an authorized answer or cancellation. Antiphon has sent no approval or cancellation key. Refine may remain queued while the dialog is open; only a complete UserPrompt confirms delivery.\n"
                + $"The existing {limit}-minute {clockLabel} deadline remains in force. Check current task and session state before acting on this note.";
            store.AddNotification(new AgentTaskLandNotification
            {
                Id = Guid.NewGuid(), TaskId = taskId, SourceEventId = warningId,
                Kind = LandNotificationKind.ProviderInputWait, ReplyTo = task.ReplyTo, ParentSessionId = task.ParentSessionId,
                Body = body, ContentDigest = DispatchBaseNotificationPayload.Digest(task.ReplyTo, task.ParentSessionId, body),
                CreatedAt = now, NextAttemptAt = now,
                State = task.ReplyTo == AgentTaskReplyTo.None ? LandNotificationState.NotRequired
                    : task.ReplyTo != AgentTaskReplyTo.Session || task.ParentSessionId is null || task.ParentSessionId == Guid.Empty
                        ? LandNotificationState.DestinationUnavailable : LandNotificationState.Queued,
            });
        }
        if (!store.HasChanges) return false;
        if (boundary is not null) await boundary.ReachedAsync("provider-wait-before-save", taskId, taskId, ct);
        await unitOfWork.SaveAsync(ct);
        await tx.CommitAsync(ct);
        await events.PublishToAllAsync("AgentTaskChanged", new { taskId, rootId = task.RootTaskId }, ct);
        return true;
    }
}
