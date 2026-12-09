using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

public sealed partial class AttentionService
{
    private async Task<List<AttentionItemDto>> BuildTaskInputUnreadableItemsAsync(
        IReadOnlyList<AgentTask> tasks, CancellationToken ct)
    {
        var bound = tasks.Where(t => t.AgentSessionId is not null).ToList();
        if (bound.Count == 0)
            return [];
        var sessionIds = bound.Select(t => t.AgentSessionId!.Value).Distinct().ToArray();
        var taskIds = bound.Select(t => t.Id).ToArray();
        var inputEvents = await _store.LoadTaskInputEventsAsync(taskIds, ct);
        var inputKeys = inputEvents.Values
            .Select(e => AgentTaskInputService.ConversationKey(e.AgentTaskId, e.Id)).ToArray();
        var rows = await _store.ListTaskInputQueueRowsAsync(sessionIds, inputKeys, ct);
        var inputs = new Dictionary<Guid, List<TaskInputUnreadableInput>>();
        foreach (var task in bound)
        {
            var sessionId = task.AgentSessionId!.Value;
            var marker = DelegationReportFormatter.TaskMarker(task.Id);
            var taskRows = rows.Where(r => r.AgentSessionId == sessionId).Select(r =>
            {
                var owned = AgentTaskInputService.TryParseConversationKey(
                    r.ConversationKey, out var keyedTaskId, out var eventId)
                    && keyedTaskId == task.Id
                    && inputEvents.TryGetValue(eventId, out var e)
                    && e.AgentTaskId == task.Id && e.AgentSessionId == sessionId;
                var legacy = !owned && r.ConversationKey is null
                    && r.Body.Contains(marker, StringComparison.Ordinal)
                    && r.Body.Contains("REFINEMENT", StringComparison.Ordinal)
                    && TaskInputReadFailure.LegacyLocation(r.Body) is not null;
                var location = owned
                    ? r.RemoteSpillRelativePath ?? AgentTaskInputService.Route(task.Id, eventId)
                    : legacy ? TaskInputReadFailure.LegacyLocation(r.Body) : null;
                return new TaskInputUnreadableInput(r, location,
                    owned && inputEvents[eventId].Type == AgentTaskEventType.Replied);
            }).Where(x => x.Location is not null).ToList();
            if (taskRows.Count > 0)
                inputs[task.Id] = taskRows;
        }
        if (inputs.Count == 0)
            return [];

        // The queue stores only the latest retry baseline, not the first attempt. Find the
        // earliest complete delivered input with the existing matcher. LIKE is a necessary
        // subsequence filter, not a receipt: ANSI and whitespace normalization remove raw
        // characters, so a literal Contains(body) would silently lose complete prompts.
        var transcripts = new Dictionary<Guid, List<AttentionTranscriptRow>>();
        var closedWeakSessions = new HashSet<Guid>();
        foreach (var group in inputs.Values.SelectMany(x => x).GroupBy(x => x.Row.AgentSessionId))
        {
            var sessionId = group.Key;
            var sessionInputs = group.ToList();
            // A short body matches every prompt, so it must not contribute "%" to this floor.
            // The latest delivery baseline is only the latest retry, not the first attempt.
            var strongInputs = sessionInputs.Where(x => PromptSubmissionMatch.RequiresTextMatch(x.Row.Body)).ToList();
            var weakInputs = sessionInputs.Where(x => !PromptSubmissionMatch.RequiresTextMatch(x.Row.Body)).ToList();
            if (strongInputs.Count > 0)
            {
                var patterns = strongInputs.Select(x => TaskInputPromptPattern(x.Row.Body)).Distinct().ToArray();
                // The store keeps the LIKE floor inside one statement (a scalar LIMIT 1 subquery).
                // LIKE remains necessary evidence only. A partial candidate may precede the
                // first complete receipt, so discard that prefix after applying the matcher.
                var entries = await _store.ListStrongInputWindowAsync(sessionId, patterns, ct);
                var firstPromptSequence = entries.FirstOrDefault(t => t.Kind == TranscriptKinds.UserPrompt
                    && t.Text is not null && strongInputs.Any(input =>
                        PromptSubmissionMatch.IsCompleteIn(input.Row.Body, t.Text)))?.Sequence;
                if (firstPromptSequence is long floor)
                {
                    entries.RemoveAll(t => t.Sequence < floor);
                    transcripts[sessionId] = entries;
                }
            }

            if (weakInputs.Count == 0)
                continue;
            var taskLists = inputs.Values
                .Select(list => (IReadOnlyList<TaskInputUnreadableInput>)list
                    .Where(x => x.Row.AgentSessionId == sessionId).ToList())
                .Where(list => list.Count > 0)
                .ToList();
            var weakWindow = await LoadWeakArmWindowAsync(sessionId, taskLists, ct);
            // A second prompt closes the weak episode. Those inputs stay in the list so a later
            // strong input's soleInput count is the original cardinality, and they are not judged
            // on a strong floor that starts later.
            if (weakWindow is null)
                closedWeakSessions.Add(sessionId);
            else if (!transcripts.ContainsKey(sessionId))
                transcripts[sessionId] = weakWindow;
        }
        if (transcripts.Count == 0)
            return [];

        // Any Delegation body can supersede an episode, including a canceled ordinary brief.
        // Retain that rule while fetching only bodies for sessions with complete input receipts.
        var relevantSessionIds = transcripts.Keys.ToArray();
        var delegationBodies = await _store.ListDelegationBodiesAsync(relevantSessionIds, ct);
        var items = new List<AttentionItemDto>();
        foreach (var task in bound)
        {
            var sessionId = task.AgentSessionId!.Value;
            if (!inputs.TryGetValue(task.Id, out var taskRows)
                || !transcripts.TryGetValue(sessionId, out var sessionEntries))
                continue;
            var prompts = sessionEntries.Where(t => t.Kind == TranscriptKinds.UserPrompt
                && t.Text is not null).ToList();

            foreach (var input in taskRows)
            {
                if (closedWeakSessions.Contains(sessionId)
                    && !PromptSubmissionMatch.RequiresTextMatch(input.Row.Body))
                    continue;
                var prompt = prompts.FirstOrDefault(p =>
                    PromptSubmissionMatch.IsCompleteIn(input.Row.Body, p.Text));
                if (prompt is null)
                    continue;
                var nextPrompt = prompts.FirstOrDefault(p => p.Sequence > prompt.Sequence);
                var end = nextPrompt?.Sequence ?? long.MaxValue;
                var soleInput = taskRows.Count(x => x.Row.Sequence <= input.Row.Sequence) == 1;
                var complaint = sessionEntries.FirstOrDefault(t => t.Kind == TranscriptKinds.AssistantText
                    && t.Sequence > prompt.Sequence && t.Sequence < end
                    && TaskInputReadFailure.Matches(t.Text, input.Location!, input.IsReply, soleInput));
                if (complaint is null)
                    continue;

                // A later complete caller input begins a new turn and supersedes this episode.
                if (prompts.Any(p => p.Sequence > complaint.Sequence && delegationBodies.Any(r =>
                        r.AgentSessionId == sessionId
                        && PromptSubmissionMatch.IsCompleteIn(r.Body, p.Text))))
                    continue;

                items.Add(new AttentionItemDto(
                    AttentionKind.TaskInputUnreadable, AlertSeverity.Warning,
                    task.Id, sessionId, task.AgentId, input.Row.Id,
                    $"Input unreadable: {DelegationReportFormatter.Short(task.Id)}",
                    "Delegate says it cannot read a caller input",
                    $"Assistant transcript #{complaint.Sequence}: {(complaint.Text ?? string.Empty)[..Math.Min(240, complaint.Text?.Length ?? 0)]}",
                    complaint.At, null,
                    [AttentionAction.OpenDrawer], task.CardId,
                    ConditionKey: $"task-input-unreadable:{task.Id:D}:{input.Row.Id:D}"));
            }
        }
        return items;
    }

    private sealed record TaskInputUnreadableInput(AttentionTaskInputQueueRow Row, string? Location, bool IsReply);

    // Two prompt headers decide a weak episode: the earliest non-null user prompt is the
    // receipt, and a second one supersedes it because the short body matches every prompt.
    // Assistant text is read only when that second prompt does not exist. A complaint for
    // one weak input does not stop the probe while another weak input is still unresolved.
    // The page sizes are IAttentionStore's WeakArm* constants.
    private async Task<List<AttentionTranscriptRow>?> LoadWeakArmWindowAsync(
        Guid sessionId, IReadOnlyList<IReadOnlyList<TaskInputUnreadableInput>> taskLists, CancellationToken ct)
    {
        var prompts = await _store.ListWeakArmPromptsAsync(sessionId, ct);
        if (prompts.Count != 1)
            return null;

        var receipt = new AttentionTranscriptRow(prompts[0].Sequence, prompts[0].Kind, "", prompts[0].At);
        var assistants = await _store.ListWeakArmAssistantsAsync(sessionId, receipt, ct);
        var rows = new List<AttentionTranscriptRow>(assistants.Count + 1) { receipt };
        rows.AddRange(assistants);
        // One resolved weak input does not settle the others. Stop only when every weak input
        // already has its complaint, or this window did not fill.
        if (assistants.Count < IAttentionStore.WeakArmAssistantRowBound || EveryWeakInputResolved(rows, taskLists))
            return rows;

        var after = assistants[^1].Sequence;
        var phrases = TaskInputReadFailure.FailurePhrases;
        var phraseRows = await _store.ListWeakArmPhraseRowsAsync(sessionId, after, phrases, ct);
        foreach (var candidate in phraseRows)
        {
            rows.Add(candidate);
            if (EveryWeakInputResolved(rows, taskLists))
                return rows;
        }

        if (phraseRows.Count < IAttentionStore.WeakArmPhraseProbeRows)
            return rows;

        // The phrase page is saturated with non-matches. A later true complaint can still exist.
        return await _store.ListWeakArmFullWindowAsync(sessionId, receipt, ct);
    }

    private static bool EveryWeakInputResolved(
        List<AttentionTranscriptRow> rows, IReadOnlyList<IReadOnlyList<TaskInputUnreadableInput>> taskLists)
    {
        var sawWeak = false;
        var prompts = rows.Where(t => t.Kind == TranscriptKinds.UserPrompt && t.Text is not null).ToList();
        foreach (var taskInputs in taskLists)
        {
            foreach (var input in taskInputs)
            {
                if (input.Location is null || PromptSubmissionMatch.RequiresTextMatch(input.Row.Body))
                    continue;
                sawWeak = true;
                var prompt = prompts.FirstOrDefault(p => PromptSubmissionMatch.IsCompleteIn(input.Row.Body, p.Text));
                if (prompt is null)
                    return false;
                var next = prompts.FirstOrDefault(p => p.Sequence > prompt.Sequence);
                var end = next?.Sequence ?? long.MaxValue;
                var sole = taskInputs.Count(x => x.Row.Sequence <= input.Row.Sequence) == 1;
                if (!rows.Any(t => t.Kind == TranscriptKinds.AssistantText
                    && t.Sequence > prompt.Sequence && t.Sequence < end
                    && TaskInputReadFailure.Matches(t.Text, input.Location, input.IsReply, sole)))
                    return false;
            }
        }

        return sawWeak;
    }

    private static string TaskInputPromptPattern(string body)
    {
        if (!PromptSubmissionMatch.RequiresTextMatch(body))
            return "%"; // Not a session floor. The weak-arm probe owns short bodies.
        var characters = PromptSubmissionMatch.Normalize(body).Replace(" ", "", StringComparison.Ordinal)
            .EnumerateRunes().Take(32).Select(rune => rune.ToString()
                .Replace("!", "!!", StringComparison.Ordinal)
                .Replace("%", "!%", StringComparison.Ordinal)
                .Replace("_", "!_", StringComparison.Ordinal));
        return "%" + string.Join("%", characters) + "%";
    }
}
