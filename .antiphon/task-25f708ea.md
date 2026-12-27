# CARD-1529 repair after review round 1

Before the repair, the Claude /compact row reverted to `Pending` with `NoTranscriptRecord` on a reused session. After the repair it reached `Sent` on a matching manual boundary without an echo. The change includes `server/Application/Services/SessionMessageQueueService.cs`.

**Tested repair** `0360936c8e028705501b4ce03d925f48a8b559c5` on `feat/card-task-25f708ea`, starting at `e77ce63318329dd98e331ccd626bbc096c73487e`. The following commit adds this report only. Landing owner remains 1cea2e0e. No rebase or landing.

## Complete production diff

All changed production lines are below. Generate the same text with `git diff --unified=0 e77ce63318329dd98e331ccd626bbc096c73487e..0360936c8e028705501b4ce03d925f48a8b559c5 -- server`. The patch passed `git apply --reverse --check --unidiff-zero` against the tested source.

```diff
diff --git a/server/Application/Core/ProviderContractCatalog.cs b/server/Application/Core/ProviderContractCatalog.cs
index 707431d5c4..42671a2940 100644
--- a/server/Application/Core/ProviderContractCatalog.cs
+++ b/server/Application/Core/ProviderContractCatalog.cs
@@ -83 +83 @@ public static class ProviderContractCatalog
-            "Declared commands are those measured to write (or not write) a UserPrompt row. /compact writes one (CARD-0041); /remote-control writes a local_command wrapper and no UserPrompt (CARD-0354). Absence of a declaration is not a claim of absence.",
+            "Claude confirms /compact with a manual boundary. /remote-control writes only a local_command wrapper (CARD-0354). Absence of a declaration is not a claim of absence.",
@@ -88,2 +88,2 @@ public static class ProviderContractCatalog
-                    WritesUserPrompt: true,
-                    Evidence: "CARD-0041: Claude writes the raw typed /compact text as a plain UserPrompt record in addition to the <command-name> wrapper; CARD-0082 auto-compact depends on that row."),
+                    WritesUserPrompt: false,
+                    Evidence: "Claude 2.1.327 and 2.1.354 write a manual CompactBoundary, continuation, command wrapper and output. The raw /compact echo seen on 2.1.228 is optional (CARD-1529)."),
@@ -98 +98 @@ public static class ProviderContractCatalog
-            "Claude records /compact as <command-name>/<local-command-stdout> wrappers plus a raw echo, all already housekeeping to IsHousekeepingPrompt; a manual CompactBoundary is a turn END that flushes the queue (CARD-0041). Measured 106 s on the CARD-0077 miss.",
+            "Claude's /compact wrappers and optional raw echo are housekeeping. A manual CompactBoundary ends the turn and flushes the queue (CARD-0041). Measured 106 s on the CARD-0077 miss.",
diff --git a/server/Application/Dtos/ProviderContract.cs b/server/Application/Dtos/ProviderContract.cs
index 3f7ff85314..6248525f93 100644
--- a/server/Application/Dtos/ProviderContract.cs
+++ b/server/Application/Dtos/ProviderContract.cs
@@ -148,2 +148,2 @@ public sealed record LocalCommandContract(
-/// <param name="WritesUserPrompt">Does submitting it produce a UserPrompt transcript row carrying
-/// the typed text? This is the ONLY thing that decides whether CARD-0055's confirm can be used.</param>
+/// <param name="WritesUserPrompt">Does submitting it reliably produce a UserPrompt carrying
+/// the typed text? A supported refocus command also has a manual boundary receipt.</param>
diff --git a/server/Application/Interfaces/IAgentSessionStore.cs b/server/Application/Interfaces/IAgentSessionStore.cs
index acf463389d..721c890f5f 100644
--- a/server/Application/Interfaces/IAgentSessionStore.cs
+++ b/server/Application/Interfaces/IAgentSessionStore.cs
@@ -11,2 +10,0 @@ public sealed record ReviewerBriefRow(Guid TaskId, int Attempt, DateTime Dispatc
-public sealed record RefocusTranscriptRow(string Kind, string? Text, DateTime? Timestamp);
-
@@ -194,2 +192,3 @@ public interface IAgentSessionStore : IAsyncDisposable
-    Task<List<RefocusTranscriptRow>> ReadRefocusTranscriptAsync(
-        Guid sessionId, DateTime since, int take, CancellationToken ct);
+    ITranscriptPromptSpanStore PromptSpans { get; }
+
+    Task<bool> HasSingleManualBoundaryAsync(Guid sessionId, DateTime since, long floor, CancellationToken ct);
diff --git a/server/Application/Interfaces/ISessionMessageQueueStore.Queue.cs b/server/Application/Interfaces/ISessionMessageQueueStore.Queue.cs
index d4b4bcc5f4..f23dbd0cb1 100644
--- a/server/Application/Interfaces/ISessionMessageQueueStore.Queue.cs
+++ b/server/Application/Interfaces/ISessionMessageQueueStore.Queue.cs
@@ -63,0 +64,3 @@ public partial interface ISessionMessageQueueStore
+    Task<bool> HasManualCompactReceiptAsync(
+        Guid sessionId, DateTime generation, long floor, DateTime since, CancellationToken ct);
+
diff --git a/server/Application/Services/AgentSessionService.cs b/server/Application/Services/AgentSessionService.cs
index d59cef41f9..897cec85d1 100644
--- a/server/Application/Services/AgentSessionService.cs
+++ b/server/Application/Services/AgentSessionService.cs
@@ -1552,3 +1552,5 @@ public sealed class AgentSessionService : IDelegateSessionStopper
-                var transcript = await _store.ReadRefocusTranscriptAsync(session.Id, dispatchedAt,
-                    DispatchRefocusIdentity.CompletedRowCount + 1, ct);
-                return DispatchRefocusIdentity.IsCompletedRefocusOnly(transcript, compact.Body, session.AgentKind)
+                var span = await TranscriptPromptSpan.LoadAsync(
+                    _store.PromptSpans, _store.UnitOfWork, session.Id, dispatchedAt, ct);
+                return DispatchRefocusIdentity.HasOnlyRefocusPrompts(span, dispatchedAt, compact.Body, session.AgentKind)
+                    && await _store.HasSingleManualBoundaryAsync(session.Id,
+                        compact.LastDeliveryStartedAt ?? dispatchedAt, compact.LastDeliveryBaselineSequence ?? 0, ct)
diff --git a/server/Application/Services/AgentTaskDispatcher.cs b/server/Application/Services/AgentTaskDispatcher.cs
index cc3d01ef01..7a49acf499 100644
--- a/server/Application/Services/AgentTaskDispatcher.cs
+++ b/server/Application/Services/AgentTaskDispatcher.cs
@@ -2629,6 +2629,2 @@ public sealed partial class AgentTaskDispatcher
-            // A non-housekeeping typed or queued prompt after THIS task's dispatch is the proof
-            // the brief landed. "Any transcript entry at all" is the wrong test on a reused
-            // session: it inherited the previous task's history, so this branch was unreachable
-            // (CARD-0077). Slow work with a real prompt still belongs to the stall scan, not here.
-            // HasTurnPromptSinceAsync stays for any other caller; this arm takes the Result so
-            // a queued-only hit can be named in the log (CARD-0135 D6).
+            // With no brief row, only this attempt's marker ties a turn to the task.
+            // An operator can type and get an answer while the brief is missing.
@@ -2637 +2633,22 @@ public sealed partial class AgentTaskDispatcher
-            var started = span.TurnPrompts.Count > 0;
+            var marker = DelegationReportFormatter.TaskMarker(task.Id);
+            var briefRow = await _store.FindDeliveryBriefAsync(sessionId, task.DispatchedAt, marker, ct);
+            var hasTurn = span.TurnPrompts.Count > 0;
+            var started = hasTurn && (briefRow is not null || span.HasMarker(marker));
+            var eligibleIncident = hasTurn && (await _store.ListUncorrelatedIncidentsAsync(sessionId, ct))
+                .Any(i => UncorrelatedReportEvidence.IsEvidenceFor(task, i.SessionId, i.CreatedAt));
+            if (!started && briefRow is null
+                && sessionSnap is { Status: SessionStatus.Running, StartedAt: { } runningSince })
+            {
+                // A missing wrapper can leave either a naked echo or only the synthetic continuation.
+                // Neither permits recovery into an ambiguous session. Preserve arm 2 for an
+                // independently reported attribution failure outside the refocus.
+                var prompts = span.RawPrompts.Where(p => p.Timestamp == null || p.Timestamp > task.DispatchedAt);
+                var compaction = prompts.Any(p => TranscriptKinds.IsCompactionContinuationPrompt(p.Kind, p.Text));
+                var missingWrapper = compaction && !prompts.Any(p =>
+                    TranscriptKinds.TryReadLocalCommandName(p.Kind, p.Text) == ContextCompactionService.CompactCommandName);
+                if (missingWrapper || hasTurn && (compaction || !eligibleIncident))
+                {
+                    await HoldDispatchBriefRecoveryAsync(task, sessionId, runningSince, ct, missingBrief: true);
+                    continue;
+                }
+            }
@@ -2651,2 +2667,0 @@ public sealed partial class AgentTaskDispatcher
-            var marker = DelegationReportFormatter.TaskMarker(task.Id);
-            var briefRow = await _store.FindDeliveryBriefAsync(sessionId, task.DispatchedAt, marker, ct);
@@ -2696 +2711 @@ public sealed partial class AgentTaskDispatcher
-                    started,
+                    hasTurn,
@@ -2705 +2720 @@ public sealed partial class AgentTaskDispatcher
-            if (!started || briefNeverTyped)
+            if (briefNeverTyped || (!started && !eligibleIncident))
@@ -2771,4 +2785,0 @@ public sealed partial class AgentTaskDispatcher
-                var uncorrelated = await _store.ListUncorrelatedIncidentsAsync(sessionId, ct);
-                var eligibleIncident = uncorrelated.Any(i =>
-                    UncorrelatedReportEvidence.IsEvidenceFor(task, i.SessionId, i.CreatedAt));
-
@@ -2968 +2979 @@ public sealed partial class AgentTaskDispatcher
-        bool started,
+        bool hasTurn,
@@ -2997 +3008 @@ public sealed partial class AgentTaskDispatcher
-        var absent = !briefFound && !started;
+        var absent = !briefFound && !hasTurn;
@@ -3168 +3179 @@ public sealed partial class AgentTaskDispatcher
-        AgentTask task, Guid sessionId, DateTime startedAt, CancellationToken ct)
+        AgentTask task, Guid sessionId, DateTime startedAt, CancellationToken ct, bool missingBrief = false)
@@ -3194,0 +3206,11 @@ public sealed partial class AgentTaskDispatcher
+                var reason = DispatchBriefRecoveryHeldReason;
+                if (missingBrief)
+                {
+                    // The queue may have delivered between the sweep and acquiring its gate.
+                    var marker = DelegationReportFormatter.TaskMarker(task.Id);
+                    if (await _store.FindDeliveryBriefAsync(sessionId, expectedDispatchedAt, marker, ct) is not null
+                        || (await TranscriptPromptSpan.LoadAsync(_store.Replies.PromptSpans, _store.UnitOfWork,
+                            sessionId, expectedDispatchedAt, ct)).HasMarker(marker))
+                        return true;
+                    reason += " No brief row or marked prompt was found. Inspect the session before retrying.";
+                }
@@ -3196 +3218 @@ public sealed partial class AgentTaskDispatcher
-                StageBlocked(task, DispatchBriefRecoveryHeldReason);
+                StageBlocked(task, reason);
@@ -3198 +3220 @@ public sealed partial class AgentTaskDispatcher
-                    await _tasks.EnqueueBlockedParentNoteAsync(task, DispatchBriefRecoveryHeldReason, ct);
+                    await _tasks.EnqueueBlockedParentNoteAsync(task, reason, ct);
diff --git a/server/Application/Services/DispatchRefocusIdentity.cs b/server/Application/Services/DispatchRefocusIdentity.cs
index 822a80c295..ac1dd65a67 100644
--- a/server/Application/Services/DispatchRefocusIdentity.cs
+++ b/server/Application/Services/DispatchRefocusIdentity.cs
@@ -1 +0,0 @@
-using Antiphon.Server.Application.Interfaces;
@@ -14,15 +13,12 @@ internal static class DispatchRefocusIdentity
-    // CARD-0041: echo, manual boundary, continuation, command wrapper and output.
-    // Arrival order can vary. One more entry rules out this exception to the prompt gate.
-    public const int CompletedRowCount = 5;
-
-    public static bool IsCompletedRefocusOnly(
-        IReadOnlyList<RefocusTranscriptRow> rows, string body, AgentKind kind) =>
-        rows.Count == CompletedRowCount
-        && ProviderContractCatalog.For(kind).RefocusCompact.Command is { } command
-        && rows.All(r => r.Timestamp is not null)
-        && rows.Any(r => r.Kind == TranscriptKinds.UserPrompt && r.Text == body)
-        && rows.Any(r => TranscriptKinds.IsManualCompactBoundary(r.Kind, r.Text))
-        && rows.Any(r => TranscriptKinds.IsCompactionContinuationPrompt(r.Kind, r.Text))
-        && rows.Any(r => TranscriptKinds.TryReadLocalCommandName(r.Kind, r.Text) == command)
-        && rows.Any(r => r.Kind == TranscriptKinds.UserPrompt
-            && r.Text?.TrimStart().StartsWith(TranscriptKinds.LocalCommandStdoutPrefix, StringComparison.Ordinal) == true);
+    // The command wrapper identifies the invocation. A raw echo is optional, but if
+    // present it must agree with the queued command even though the span skips it.
+    public static bool HasOnlyRefocusPrompts(
+        TranscriptPromptSpan.Result span, DateTime since, string body, AgentKind kind)
+    {
+        if (span.TurnPrompts.Count != 0 || ProviderContractCatalog.For(kind).RefocusCompact.Command is not { } command)
+            return false;
+        var prompts = span.RawPrompts.Where(p => p.Timestamp == null || p.Timestamp >= since);
+        return prompts.Any(p => TranscriptKinds.TryReadLocalCommandName(p.Kind, p.Text) == command)
+            && prompts.All(p => p.Timestamp > since && p.Kind == TranscriptKinds.UserPrompt
+                && (p.Text == body || !TranscriptKinds.IsRawLocalCommandEcho(p.Kind, p.Text, [command])));
+    }
diff --git a/server/Application/Services/SessionMessageQueueService.cs b/server/Application/Services/SessionMessageQueueService.cs
index 88ebf85778..d27c408ac7 100644
--- a/server/Application/Services/SessionMessageQueueService.cs
+++ b/server/Application/Services/SessionMessageQueueService.cs
@@ -732 +732 @@ public sealed partial class SessionMessageQueueService
-                            sessionId, nowBody, nowBaseline, nowConfirmFrom, ct);
+                            sessionId, nowBody, kind, nowBaseline, nowConfirmFrom, ct);
@@ -3504 +3504,5 @@ public sealed partial class SessionMessageQueueService
-            if (!PromptSubmissionMatch.RequiresTextMatch(m.Body) && !StandingResumeNote.IsNote(m))
+            var boundary = IsCompactCommand(kind, m.Body) && m.LastDeliveryGeneration is { } compactGeneration
+                && m.LastDeliveryStartedAt is { } compactStart
+                && await store.HasManualCompactReceiptAsync(
+                    sessionId, compactGeneration, m.LastDeliveryBaselineSequence ?? 0, compactStart, ct);
+            if (!boundary && !PromptSubmissionMatch.RequiresTextMatch(m.Body) && !StandingResumeNote.IsNote(m))
@@ -3513,0 +3518,4 @@ public sealed partial class SessionMessageQueueService
+            else if (boundary)
+            {
+                match = new(true, true, null, TranscriptKinds.CompactBoundary);
+            }
@@ -3937 +3945,2 @@ public sealed partial class SessionMessageQueueService
-        var baseline = new TranscriptBaseline(observable, head.LastDeliveryBaselineSequence ?? 0);
+        var baseline = new TranscriptBaseline(observable, head.LastDeliveryBaselineSequence ?? 0,
+            head.LastDeliveryGeneration, head.LastDeliveryStartedAt);
@@ -4392 +4401,2 @@ public sealed partial class SessionMessageQueueService
-    private readonly record struct TranscriptBaseline(bool Observable, long MaxSequence);
+    private readonly record struct TranscriptBaseline(
+        bool Observable, long MaxSequence, DateTime? Generation = null, DateTime? CapturedAt = null);
@@ -4401 +4411 @@ public sealed partial class SessionMessageQueueService
-    private static async Task<TranscriptBaseline> CaptureTranscriptBaselineAsync(
+    private async Task<TranscriptBaseline> CaptureTranscriptBaselineAsync(
@@ -4409 +4419,16 @@ public sealed partial class SessionMessageQueueService
-        return new TranscriptBaseline(max is not null || resumeNote, max ?? 0);
+        return new TranscriptBaseline(max is not null || resumeNote, max ?? 0, launch.StartedAt, UtcNow());
+    }
+
+    private static bool IsCompactCommand(AgentKind? kind, string body) =>
+        kind == AgentKind.ClaudeCode && body.StartsWith('/')
+        && FirstCommandToken(body) == ProviderContractCatalog.For(kind.Value).RefocusCompact.Command;
+
+    // Unlike an echoed command, a boundary carries no body. Exclude backfill as well as
+    // earlier sequence numbers, and never transfer a receipt between process generations.
+    private async Task<bool> HasCompactReceiptAsync(Guid sessionId, TranscriptBaseline baseline, CancellationToken ct)
+    {
+        if (baseline.Generation is not { } generation || baseline.CapturedAt is not { } since)
+            return false;
+        await using var scope = _scopeFactory.CreateAsyncScope();
+        return await scope.ServiceProvider.GetRequiredService<ISessionMessageQueueStore>()
+            .HasManualCompactReceiptAsync(sessionId, generation, baseline.MaxSequence, since, ct);
@@ -4530,4 +4555,2 @@ public sealed partial class SessionMessageQueueService
-        // CARD-0137 S4 / L1: a declared local command that writes no UserPrompt must not enter
-        // CARD-0055's confirm loop (there is no row coming; the timeout would kill). ONE Enter —
-        // a re-press lands on a picker's highlighted option (CARD-0141). WritesUserPrompt:true
-        // (Claude /compact) and undeclared bodies keep today's path, byte for byte.
+        // Commands with no transcript receipt get one Enter to avoid selecting a picker item.
+        // Claude /compact has a manual boundary receipt even when it omits the typed echo.
@@ -4536 +4559 @@ public sealed partial class SessionMessageQueueService
-            && !localFact.WritesUserPrompt)
+            && !localFact.WritesUserPrompt && !IsCompactCommand(kind, trimmed))
@@ -4812,0 +4836 @@ public sealed partial class SessionMessageQueueService
+        var compact = !fullInline && IsCompactCommand(kind, body);
@@ -4854,0 +4879,2 @@ public sealed partial class SessionMessageQueueService
+            if (compact && await HasCompactReceiptAsync(sessionId, baseline, ct))
+                return DeliveryOutcome.Confirmed(DeliveryConfirmedBy.Transcript, TranscriptKinds.CompactBoundary);
@@ -5123 +5149 @@ public sealed partial class SessionMessageQueueService
-        Guid sessionId, string body, TranscriptBaseline baseline, DateTime? unobservableConfirmFrom,
+        Guid sessionId, string body, AgentKind kind, TranscriptBaseline baseline, DateTime? unobservableConfirmFrom,
@@ -5133,0 +5160,2 @@ public sealed partial class SessionMessageQueueService
+            if (IsCompactCommand(kind, body) && await HasCompactReceiptAsync(sessionId, baseline, ct))
+                return DeliveryOutcome.Confirmed(DeliveryConfirmedBy.Transcript, TranscriptKinds.CompactBoundary);
diff --git a/server/Application/Services/TranscriptPromptSpan.cs b/server/Application/Services/TranscriptPromptSpan.cs
index 291ba19ce9..63e1e646cc 100644
--- a/server/Application/Services/TranscriptPromptSpan.cs
+++ b/server/Application/Services/TranscriptPromptSpan.cs
@@ -40 +40 @@ namespace Antiphon.Server.Application.Services;
-/// a manual compaction writes four USER records that nobody typed as a prompt: the
+/// a manual compaction writes USER records that nobody typed as a prompt: the
@@ -42 +42 @@ namespace Antiphon.Server.Application.Services;
-/// synthetic continuation prompt, and the raw echo of the typed command line (CARD-0041). Skipping
+/// synthetic continuation prompt, and on older versions the raw echo (CARD-0041). Skipping
@@ -79 +79,5 @@ internal static class TranscriptPromptSpan
-        IReadOnlyList<PromptRow> RawPrompts);
+        IReadOnlyList<PromptRow> RawPrompts)
+    {
+        public bool HasMarker(string marker) =>
+            TurnPrompts.Any(p => p.Text?.Contains(marker, StringComparison.Ordinal) == true);
+    }
diff --git a/server/Infrastructure/Data/AgentSessionStore.cs b/server/Infrastructure/Data/AgentSessionStore.cs
index e725e6a9a9..225f9e3853 100644
--- a/server/Infrastructure/Data/AgentSessionStore.cs
+++ b/server/Infrastructure/Data/AgentSessionStore.cs
@@ -283,8 +283,10 @@ public sealed class AgentSessionStore : IAgentSessionStore, IDisposable
-    public Task<List<RefocusTranscriptRow>> ReadRefocusTranscriptAsync(
-        Guid sessionId, DateTime since, int take, CancellationToken ct) =>
-        db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId
-                && (t.Timestamp == null || t.Timestamp >= since)
-                && (t.Kind == TranscriptKinds.UserPrompt || t.Kind == TranscriptKinds.QueuedUserPrompt
-                    || t.Kind == TranscriptKinds.CompactBoundary))
-            .OrderBy(t => t.Sequence).Take(take)
-            .Select(t => new RefocusTranscriptRow(t.Kind, t.Text, t.Timestamp)).ToListAsync(ct);
+    public ITranscriptPromptSpanStore PromptSpans => new TranscriptPromptSpanStore(db);
+
+    public async Task<bool> HasSingleManualBoundaryAsync(Guid sessionId, DateTime since, long floor, CancellationToken ct)
+    {
+        var boundaries = await db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId
+                && (t.Timestamp == null || t.Timestamp >= since) && t.Kind == TranscriptKinds.CompactBoundary)
+            .Select(t => new { t.Sequence, t.Timestamp, t.Text }).Take(2).ToListAsync(ct);
+        return boundaries is [{ Timestamp: not null } boundary] && boundary.Sequence > floor
+            && TranscriptKinds.IsManualCompactBoundary(TranscriptKinds.CompactBoundary, boundary.Text);
+    }
diff --git a/server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs b/server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs
index d6e52241ec..959f57739f 100644
--- a/server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs
+++ b/server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs
@@ -48,0 +49,8 @@ public sealed partial class SessionMessageQueueStore
+    public Task<bool> HasManualCompactReceiptAsync(
+        Guid sessionId, DateTime generation, long floor, DateTime since, CancellationToken ct) =>
+        db.AgentSessions.AnyAsync(s => s.Id == sessionId && s.StartedAt == generation
+            && db.TranscriptEntries.Any(t => t.AgentSessionId == sessionId
+                && t.Sequence > floor && t.Timestamp >= since
+                && t.Kind == TranscriptKinds.CompactBoundary && t.Text != null
+                && t.Text.Contains(TranscriptKinds.ManualCompactMarker)), ct);
+
```

## Behavior and scope

- The queue test replayed synthetic records matching the review's Claude 2.1.327 and 2.1.354 shapes. On the original code the observable baseline reverted to Pending. The empty baseline could reach Sent through a degraded screen verdict. After repair both cases passed with no DeliveryUnverified incident. No real conversations or live Claude sessions were used.
- A manual boundary carries no command body. For Claude's exact /compact token the queue checks session, launch generation, pre-write sequence and attempt time. A matching boundary confirms the command, including during late reconciliation. The existing raw-text receipt still works. The negative tests cover automatic boundaries, stale sequence, historical backfill, other generation, other provider and another command. Existing delivery deadlines are unchanged. A slow compact can outlast immediate confirmation and needs the queue's late pass.
- Recovery uses the existing current-task and generation guards, a single manual boundary and TranscriptPromptSpan. It requires the invocation wrapper and rejects a conflicting echo or another real prompt. A second boundary is ambiguous. The bounded boundary read replaces the original capped prompt projection. The old ReadRefocusTranscriptAsync and RefocusTranscriptRow have no remaining callers. Without the new store reads, application code would have to query the database or infer a boundary from a prompt. The shared prompt store retains ownership of housekeeping classification.
- The watchdog distinguishes an unrelated turn from a delivered task. When the brief row and marker are absent, a missing wrapper or an answered operator prompt goes to the existing blocked state with an event and a reason. The hold is committed under queue and task locks, so a delivery racing the sweep can supersede it. A working session retains the existing deferral. Confirmed uncorrelated-report incidents outside refocus keep their attribution check.
- Three simultaneous recovery scopes produced one brief. A simulated restart with the brief already inserted before delivery kept the row and flushed once. With the brief already in the transcript, recovery typed nothing. The tests check the row, submitted bodies and transcript receipts.
- CARD-0686 at `582367c8cb487b28077fc6f5d1ff14a6193cc88b` keeps same-generation entries from incomplete pulls while requiring a complete read to authorize recovery. CARD-2785 at `63f158bbfbc702006c3960b5c38875d386390c2a` preserves the wait for a receipt after a refused repeated Enter. A read-only merge against batch 34 `8c3f9ffa8b8e7ff4fce98b8184df2cd064b53b70` conflicted only in `tests/derived-impact-index.json`. Regenerate on the combined tree. No tests ran on that combined tree.

## Red and green on Linux

The first test commit was `83f11f2733ec6d03e141ac511b0efc7e67eb7925`. Red ran at `71e7523cffe2123420e414858e8cdd10d44a23f0` against unchanged production code.

| Red class | Passed | Failed | Skipped | Failure |
|---|---:|---:|---:|---|
| RefocusBriefIdentityTests | 38 | 10 | 0 | Live and late receipts stayed Pending. Both CLI shapes, extra output and concurrent recovery left only the compact row. Missing wrapper, other prompt and queued input stayed Dispatched. Missing wrapper with no echo failed instead of holding. |
| ProviderContractCatalogTests | 36 | 1 | 0 | WritesUserPrompt still asserted a guaranteed echo. |

Queue repair `a2510c1d6436678dbde9986e454ac7a0e04f7c31` was followed by the recovery and hold changes at `ee0006142ce547fcfd171dbd150aa377239b742f`. The first build there failed once with CS7036 in the Codex pointer's sequence-only baseline. `0360936c8e028705501b4ce03d925f48a8b559c5` made the two new fields optional and retained both requirements for a manual boundary. All green runs below used that SHA.

| Project and class | Passed |
|---|---:|
| Antiphon.Tests · RefocusBriefIdentityTests | 50 |
| AgentTaskDeliveryWatchdogTests including C714 | 92 |
| DeliveryWatchdogConditionalFailTests | 2 |
| BootStallDetectionTests | 59 |
| DelegationBriefRecoveryTests | 5 |
| DelegationDispatchRecoveryBoundaryTests | 461 |
| TranscriptPromptSpanTests | 16 |
| TranscriptPromptSpanUnitTests | 14 |
| Antiphon.Tests parallel invariants, 59 classes | 347 |
| Antiphon.Server.SessionQueue.Tests · SessionMessageQueueDeliveryVerificationTests | 127 |
| SessionMessageQueueSupervisionTests | 3 |
| SessionMessageQueueInterruptedAttemptTests | 25 |
| SessionMessageQueueServiceTests | 26 |
| SessionMessageQueueCodexPointerTests | 29 |
| Antiphon.Server.ContextCompaction.Tests · ContextCompactionSweepTests | 19 |
| ContextCompactionServiceUnitTests | 16 |
| SessionCompactionTrackerTests | 3 |
| SessionCompactionTrackerStageUnitTests | 3 |
| Antiphon.Server.AgentInstructions.Tests · ProviderContractCatalogTests | 37 |
| **Total, zero failures and zero skips** | **1,334** |

The TRX class membership and counters were checked. The runner held the build slots for 131 s for focus, 138 s for recovery, 223 s for queue, 36 s for compaction, 4 s for catalog and 60 s for invariants. Slot waits were separate. Timing shards and TRX stay in the ignored runner folder `.antiphon/25f708ea/`. Uninstrumented phases are unknown.

The index generator reported unchanged. The final build with analyzers enabled produced 1,937 warnings and 0 errors. ASP.NET RouteHandlerAnalyzer reported AD0001 (IndexOutOfRangeException) in Antiphon.Tests.Support and Antiphon.Tests. The only warning referencing a changed file was CS8629 on the unchanged line 2964 of SessionMessageQueueService.cs, also present in the red build. No analyzer was disabled for the final build.

At the tested SHA, evidence-diff reported 0 violations. After fetching master, `git merge-tree --write-tree origin/master HEAD` was clean against `faa0283402ca184daa57c5c022acfff0b7b8c0f8`, tree `f3e600258e54d54a036c13ea2c42ed6537cfc62c`. The caller summary carries the published report tip and final tree.

## Reproduction

Use a fresh results directory per replay. Each build or run takes its own slot. The following commands use the green source and the same filters and properties.

```sh
scripts/antiphon build-slot --label 25f708ea-focus2-build -- dotnet build tests/Antiphon.Tests -p:UseAppHost=false -p:RunAnalyzers=false --verbosity quiet
scripts/antiphon build-slot --label 25f708ea-focus2 -- dotnet run --project tests/Antiphon.Tests --no-build -p:UseAppHost=false -p:RunAnalyzers=false -- --treenode-filter '/*/*/(RefocusBriefIdentityTests*)|(AgentTaskDeliveryWatchdogTests*)|(DeliveryWatchdogConditionalFailTests*)/*' --timeout 3600s --report-trx --report-trx-filename run.trx --results-directory "$PWD/.antiphon/25f708ea/replay-focus2"
scripts/antiphon build-slot --label 25f708ea-recovery -- dotnet run --project tests/Antiphon.Tests --no-build -p:UseAppHost=false -p:RunAnalyzers=false -- --treenode-filter '/*/*/(BootStallDetectionTests*)|(DelegationBriefRecoveryTests*)|(DelegationDispatchRecoveryBoundaryTests*)|(TranscriptPromptSpanTests*)|(TranscriptPromptSpanUnitTests*)/*' --timeout 3600s --report-trx --report-trx-filename run.trx --results-directory "$PWD/.antiphon/25f708ea/replay-recovery"
scripts/antiphon build-slot --label 25f708ea-parallel-invariants -- dotnet run --project tests/Antiphon.Tests --no-build -p:UseAppHost=false -p:RunAnalyzers=false -- --treenode-filter '/*/*.Invariants/*/*' --timeout 3600s --report-trx --report-trx-filename run.trx --results-directory "$PWD/.antiphon/25f708ea/replay-parallel-invariants"
scripts/antiphon build-slot --label 25f708ea-queue-build -- dotnet build tests/Antiphon.Server.SessionQueue.Tests -p:UseAppHost=false -p:RunAnalyzers=false --verbosity quiet
scripts/antiphon build-slot --label 25f708ea-queue -- dotnet run --project tests/Antiphon.Server.SessionQueue.Tests --no-build -p:UseAppHost=false -p:RunAnalyzers=false -- --treenode-filter '/*/*/(SessionMessageQueueDeliveryVerificationTests*)|(SessionMessageQueueSupervisionTests*)|(SessionMessageQueueInterruptedAttemptTests*)|(SessionMessageQueueServiceTests*)|(SessionMessageQueueCodexPointerTests*)/*' --timeout 3600s --report-trx --report-trx-filename run.trx --results-directory "$PWD/.antiphon/25f708ea/replay-queue"
scripts/antiphon build-slot --label 25f708ea-compact-build -- dotnet build tests/Antiphon.Server.ContextCompaction.Tests -p:UseAppHost=false -p:RunAnalyzers=false --verbosity quiet
scripts/antiphon build-slot --label 25f708ea-compact -- dotnet run --project tests/Antiphon.Server.ContextCompaction.Tests --no-build -p:UseAppHost=false -p:RunAnalyzers=false -- --treenode-filter '/*/*/(ContextCompactionSweepTests*)|(ContextCompactionServiceUnitTests*)|(SessionCompactionTrackerTests*)|(SessionCompactionTrackerStageUnitTests*)/*' --timeout 3600s --report-trx --report-trx-filename run.trx --results-directory "$PWD/.antiphon/25f708ea/replay-compact"
scripts/antiphon build-slot --label 25f708ea-catalog-build -- dotnet build tests/Antiphon.Server.AgentInstructions.Tests -p:UseAppHost=false -p:RunAnalyzers=false --verbosity quiet
scripts/antiphon build-slot --label 25f708ea-catalog -- dotnet run --project tests/Antiphon.Server.AgentInstructions.Tests --no-build -p:UseAppHost=false -p:RunAnalyzers=false -- --treenode-filter '/*/*/ProviderContractCatalogTests/*' --timeout 3600s --report-trx --report-trx-filename run.trx --results-directory "$PWD/.antiphon/25f708ea/replay-catalog"
scripts/antiphon build-slot --label 25f708ea-index -- scripts/antiphon regenerate-derived-impact-index
scripts/antiphon build-slot --label 25f708ea-final-analyzers -- dotnet build tests/Antiphon.Tests -p:UseAppHost=false -p:RunAnalyzers=true --verbosity quiet
scripts/antiphon evidence-diff --base e77ce63318329dd98e331ccd626bbc096c73487e
```

## Windows verification owed

- Windows-specific queue classes in Antiphon.Tests are SessionMessageQueuePtyIntegrationTests, SessionMessageQueueGrokPtyIntegrationTests and SessionQueueReceiptPlumbingTests. The impact selector also lists AgentSessionServiceIntegrationTests, DelegateLaunchArgvIntegrityTests, GrokDelegateEndToEndTests and GrokSignInRuntimeTests.
- Repeat the four original recovery classes, both delivery watchdog classes and the queue, prompt-span, catalog and compaction classes in the green table on Windows. The two watchdog source files for C714 and the original tests share AgentTaskDeliveryWatchdogTests.
- The opt-in headed ClaudeCompactionCanaryTests in Antiphon.Agents.Pty.Tests still pins the older raw-echo shape. Record the actual Windows CLI version and result separately. The Linux replay provides no headed evidence.

--- next stage ---
next: review
handoff: Review round 2 against e77ce63318329dd98e331ccd626bbc096c73487e. Check the manual receipt floors, one-brief guard and visible holds. Windows and combined-batch verification remain open.
artifact: .antiphon/task-25f708ea.md
