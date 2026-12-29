# CARD-2865 review round 4: detail

Subject `671465944a03d878476bc762d7a9de858ca21d72`, base `e937fd4065`, last reviewed `07b13e5cdc`. Merged tree: detached `/work/worktrees/land-f99c008f`, `6b717e55a6` plus the 22 content commits, the one `Recompose` line and a regenerated index (`7a94bb786f`). Nothing pushed to master.

## D-1 (blocks): a caller that master tells is never told

- **Where:** `server/Application/Services/AgentTaskLandNotificationService.cs:181-192` and `:662-694`, with `AgentTaskReplyService.cs:4111-4152`. The reach comes from `TaskCompletionNotification.Applies`, which now stores a snapshot note for every end that replies to a session.
- **Sequence:**
  1. A delegate without a verification profile writes its own `.antiphon/task-<id8>.md` and ends with a report longer than `ReplyInlineMaxChars`.
  2. The canonical report store gives no path: folder without a repository, path refused, or its time budget is used up. `ResolveSpillFileAsync` then returns the delegate's own file, by design.
  3. The snapshot names that file. `EnsureSnapshotReportAsync` demands that its bytes equal the raw result. They never do.
  4. A later store attempt cannot help: even when it succeeds it returns another path.
  5. The note stays `RetryPending / completion_report_unavailable`. No queue row is ever made.
- **Proof:** probe over built bytes, 12 scans each.

| Bytes | No own file | Own file |
|---|---|---|
| Master | 1 prompt | 1 prompt |
| Subject | 1 prompt | **0 prompts**, `enqueueAttempts=13` |

  The committed test `OutputDistillationDeliveryTests.Target_canonical_unavailable_retains_legacy_backstop_without_relabeling_author_file(True)` is red for this reason, also when it runs with few others.
- **Not new for profiled tasks:** master has the same gate for them. This branch widens it to all tasks. By reading, the repair below cures both.
- **Fix (tested):** treat the path in the task folder as accepted. Four lines, first hunk of the patch below.

## D-2 (blocks the landing, tests only): 28 reds that the author's runs did not reach

The plan's own rows name most of these classes. About 48 of the 117 rows were run. Each group below is red on this branch. Master bytes or near-master bytes (`049238318f`, 6 unrelated server files differ) are green where the last column says so.

| Tests | Reds | Cause | State |
|---|---|---|---|
| `LinkedUnattemptedQueueWakeTests` (SessionQueue) | 3 | Fixture calls a `LandRefused` event a task completion | Repaired, green; master green |
| `ReadyGateFailureNoticeDeliveryTests` (SessionQueue) | 1 | Expects recovery to type; it now wakes the flush | Repaired, green; master green |
| `WatchdogServiceTests` C566 | 1 | Cleanup deletes events before notes (23503) | Repaired, green |
| `Card1619ExitConsumerTests` (RunnerSettlement) | 6 | Same cleanup order | Repaired, green |
| `AgentTaskOverdueDeadlineTests` (TaskParking) | 5 | Same cleanup order | Repaired, green |
| `ReviewEvidenceDeliveryTests` C807 | 1 | Asserts that an unprofiled end has no note | Repaired, green |
| `ReceiptFailureDeliveryTests` `attempt-committed` (CapacityAdmission) | 2 | The cut throws at the save; the first attempt now commits with its transaction | Repaired, green (22 of 22 in the class); near-master green |
| `PostLandMutationDeliveryTests` C478 x6, C699 x3 | 9 | See below | **Not repaired**; near-master green |

The nine `PostLandMutationDeliveryTests` start only `CompletionNoteWorkHostedService`. A stored note makes `HasCompletionNoteAsync` true, so that service now leaves the work to the dispatcher's note scan, which these tests never run. Production runs it every 5 s, with a retry delay that starts at 5 s and grows to 300 s. So a failed first insert is retried after about 5 to 10 s, not at once. One case (`C478_CompletionReplayAfterRetention`) keeps its row because the note was never confirmed. One (`DuplicateSkipRepairsStamp`) calls the queue directly without the note id; the only product caller of that form is guarded by the same check. By reading, none of them shows a lost or doubled note. They need an author's decision: drive the note scan, or seed a task that has no note, as before this change.

The names of the nine: `C478_CompletionReplayAfterRetention`, `C478_CompletionNoteInsertStampAtomicity`, `C478_CompletionNoteDuplicateSkipRepairsStamp`, `C478_G150_CompletionEnqueue`, `C478_CompletionReplayAfterPartialEnqueueRetention`, `C478_CompletionNoteScannerRepairsCanceledRow`, `C699_Recovery_error_sweeps_other_missed_events_without_waiting_fifteen_minutes`, `C699_Settlement_event_recovers_failed_publication_without_polling`, `C699_Startup_recovers_a_missed_event_and_restarts_do_not_duplicate`.

The missing `Recompose` line in the C1150 table is the 29th red. With that one line all 252 cases pass.

## Notes that do not block

- **N-1, old tasks are no longer pruned (by reading, not run).** `DataRetentionStore.DeleteTaskTreesAsync:250` keeps every task tree that has a note, and no server code deletes notes. Until now that held for profiled and failed tasks; now it holds for every delegate that replies to a session. `TaskRetentionDays` (180) stops working for them, and each note also stores the raw report. A retired end's queue row is kept too, because its note is `NotRequired`, which `:175-178` does not list. Growth only; worth a card.
- **N-2, spill file of a retired composition.** After a late local retirement the old file stays on disk. No pointer names it and the agent read the live text in every case. No committed test covers it.
- **N-3, old fault, not from this card.** A spill pointer that is refunded and then carried to another session loses its text: on the subject the file is missing, on master (also with CARD-2880) the file names itself. Worth its own card.
- **N-4, new server beside an old one.** The old one still sends an obsolete note, as master does. This ends with the release.

## The five questions

1. **Flush after a retirement: clean.** Each pass retires at least one row, so it ends. 40 retirements took 5.2 s, 5 took 1.9 s. The longest claim transaction was 51 ms and holds only database statements. Another session finished in 637 ms meanwhile.
2. **Live report taken for the obsolete one: clean, by reading.** The end is compared for equality, with one clock value for task and event. A retry raises the attempt. A land conflict keeps the completed event current.
3. **Spill: clean.** 16 crash cases (head or second member, local and remote) and the late retirement: one prompt with the live report each time, nothing left staged.
4. **Two servers: clean, and better than master.** Doubled prompts: master with master 12 of 12 rounds in each set, new with the 2026-12-28 release 2 of 48, new with new 0 of 24. Nothing lost.
5. **Merge by hand: clean.** All 20 changed product files carry the same change after the cherry-pick. Withheld notes, carried receipts, the "Not on GitHub" row and CARD-2880's pointer checks are intact.

## Runs

| Run | Result |
|---|---|
| Checkpoint run `20261229-201825-9bd3` at the subject, clean source | 12 rows green (1,062 tests), 2 red: CP-46 287 of 288, CP-100 121 of 125. `validate` refuses it (`report_failed`) |
| Merged: LandDelivery, ReceiptScan whole | 387 of 387, 197 of 197 |
| Merged: SessionQueue whole | 1,105 passed, 4 failed (D-2), 2 skipped; CARD-2880's tests pass |
| Merged: RunnerSettlement, TaskParking, ReviewEvidence whole | 663 (6 failed), 389 (5 failed), 392 of 393 |
| Merged: 76 caller classes of `Antiphon.Tests` | 1,552: 1,544 passed, 4 failed, 4 skipped |
| Repaired: Expectations, RunnerCapacity, Sessions whole | 122, 510, 1,169 passed and 32 skipped; no failures |
| Repaired: CapacityAdmission, PostLandMutation whole | 183 (2 failed), 286 (9 failed, 4 skipped) |
| Repaired: PhoneHome whole | 599, no failures |
| Repaired: Invariants whole; C1801 | 369 of 370; 4 of 4. The one red is the index check: the repair adds one test edge, so the index needs one more regeneration |
| Repaired: classes of D-1 and D-2 with `TaskCompletionRestartTests`, `VerificationRoundDeliveryTests` and the C527 recovery class | 131, 252, 10, 41, 11, 91; no failures |

The 4 failures of the caller batch: the D-1 case, C566, and two `AgentTaskDispatchBaseGuardTests` cases (`T0442_V21`, `T0442_V22`), which pass when rerun with few others.

**Not run:** the plan's remaining caller rows; the merge onto today's newest master; Windows and headed rows; the PCs, which stay pending for Mutation.

## Tested repair (`git apply` on the merged tree)

```diff
diff --git a/server/Application/Services/AgentTaskLandNotificationService.cs b/server/Application/Services/AgentTaskLandNotificationService.cs
index 5967f02c9c..31670c54e5 100644
--- a/server/Application/Services/AgentTaskLandNotificationService.cs
+++ b/server/Application/Services/AgentTaskLandNotificationService.cs
@@ -670,6 +670,10 @@ public sealed class AgentTaskLandNotificationService(ILandNotificationStore stor
         if (string.IsNullOrWhiteSpace(snapshot.ReportFilePath)
             || !snapshot.RawBody.Contains(snapshot.ReportFilePath, StringComparison.Ordinal))
             return null;
+        // Settlement can name the delegate's own file. It need not repeat the result, and no store can recreate it.
+        if (snapshot.ReportFilePath == Path.Combine(snapshot.WorkingDirectory, ".antiphon",
+                $"task-{DelegationReportFormatter.Short(snapshot.TaskId)}.md"))
+            return null;
         if (reports is null)
             return await FileHasSha256Async(snapshot.ReportFilePath, snapshot.RawSha256, ct) ? null : "completion_report_unavailable";
         if (await reports.IsUsableAsync(snapshot.ReportFilePath, snapshot.RawResult, ct))
diff --git a/tests/Antiphon.Server.CapacityAdmission.Tests/Application/ReceiptFailureDeliveryTests.cs b/tests/Antiphon.Server.CapacityAdmission.Tests/Application/ReceiptFailureDeliveryTests.cs
index 7bb23147cc..018c31f749 100644
--- a/tests/Antiphon.Server.CapacityAdmission.Tests/Application/ReceiptFailureDeliveryTests.cs
+++ b/tests/Antiphon.Server.CapacityAdmission.Tests/Application/ReceiptFailureDeliveryTests.cs
@@ -519,6 +519,9 @@ public class ReceiptFailureDeliveryTests
                 _afterSave |= (cut == "note-committed" && queue.State == EntityState.Added)
                     || (cut == "attempt-committed" && queue.State == EntityState.Modified
                         && queue.Entity.Status == QueuedMessageStatus.Sent && queue.Entity.DeliveryVerdict is null);
+                // The first attempt of a task's end commits together with its task lock (CARD-2865).
+                if (_afterSave && cut == "attempt-committed" && data.Context.Database.CurrentTransaction is not null)
+                    (_afterSave, _afterCommit) = (false, true);
             }
             return ValueTask.FromResult(result);
         }
diff --git a/tests/Antiphon.Server.PhoneHome.Tests/TestHelpers/Card1619ConsumerFixture.cs b/tests/Antiphon.Server.PhoneHome.Tests/TestHelpers/Card1619ConsumerFixture.cs
index d5b233c2fb..167e5092a7 100644
--- a/tests/Antiphon.Server.PhoneHome.Tests/TestHelpers/Card1619ConsumerFixture.cs
+++ b/tests/Antiphon.Server.PhoneHome.Tests/TestHelpers/Card1619ConsumerFixture.cs
@@ -390,6 +390,7 @@ internal static class Card1619ConsumerFixture
         {
             await using var db = CreateContext();
             await db.TranscriptEntries.Where(e => _sessions.Contains(e.AgentSessionId)).ExecuteDeleteAsync();
+            await db.AgentTaskLandNotifications.Where(n => _tasks.Contains(n.TaskId)).ExecuteDeleteAsync();
             await db.AgentTaskEvents.Where(e => _tasks.Contains(e.AgentTaskId)).ExecuteDeleteAsync();
             await db.AgentIncidents.Where(i => i.AgentId != null && _agents.Contains(i.AgentId.Value)).ExecuteDeleteAsync();
             await db.AgentTasks.Where(t => _tasks.Contains(t.Id)).ExecuteDeleteAsync();
diff --git a/tests/Antiphon.Server.ReviewEvidence.Tests/Application/ReviewEvidenceDeliveryTests.cs b/tests/Antiphon.Server.ReviewEvidence.Tests/Application/ReviewEvidenceDeliveryTests.cs
index d04d585b91..1e190fc207 100644
--- a/tests/Antiphon.Server.ReviewEvidence.Tests/Application/ReviewEvidenceDeliveryTests.cs
+++ b/tests/Antiphon.Server.ReviewEvidence.Tests/Application/ReviewEvidenceDeliveryTests.cs
@@ -438,7 +438,7 @@ public sealed class ReviewEvidenceDeliveryTests
                 "Full", found: false), form);
             await rig.World.SeedTurnAsync(session, created.Id, report);
             await rig.World.Services.GetRequiredService<AgentTaskReplyService>().OnTurnEndAsync(session, CancellationToken.None);
-            (await rig.NotificationAsync(created.Id)).ShouldBeNull(row + ": legacy has no completion snapshot");
+            (await rig.NotificationAsync(created.Id)).ShouldNotBeNull(row + ": an unprofiled end is stored too (CARD-2865)");
             var queued = await rig.RowAsync(created.Id);
             queued.NoteHeader.ShouldContain(Warning, Case.Sensitive, row);
             await rig.DeliverAsync(row);
diff --git a/tests/Antiphon.Server.SessionQueue.Tests/Application/LinkedUnattemptedQueueWakeTests.cs b/tests/Antiphon.Server.SessionQueue.Tests/Application/LinkedUnattemptedQueueWakeTests.cs
index 0816d983ac..dd373e1d51 100644
--- a/tests/Antiphon.Server.SessionQueue.Tests/Application/LinkedUnattemptedQueueWakeTests.cs
+++ b/tests/Antiphon.Server.SessionQueue.Tests/Application/LinkedUnattemptedQueueWakeTests.cs
@@ -42,6 +42,10 @@ public sealed class LinkedUnattemptedQueueWakeTests
         var status = shape == "one-attempt" ? QueuedMessageStatus.Sent : QueuedMessageStatus.Pending;
         var linkedThisPass = shape == "same-pass";
         var queueId = Guid.NewGuid();
+        // The note must be of the task's current end. An obsolete end is retired, not woken (CARD-2865).
+        var end = db.AgentTaskEvents.Local.Single(e => e.Id == note.SourceEventId);
+        end.Type = AgentTaskEventType.Completed;
+        db.AgentTasks.Local.Single(t => t.Id == note.TaskId).CompletedAt = end.At;
         note.Kind = LandNotificationKind.TaskCompletion;
         note.State = LandNotificationState.AwaitingReceipt;
         note.CompletionSnapshotJson = "{}";
diff --git a/tests/Antiphon.Server.SessionQueue.Tests/Application/ReadyGateFailureNoticeDeliveryTests.cs b/tests/Antiphon.Server.SessionQueue.Tests/Application/ReadyGateFailureNoticeDeliveryTests.cs
index ec794e6eef..7d8adbee35 100644
--- a/tests/Antiphon.Server.SessionQueue.Tests/Application/ReadyGateFailureNoticeDeliveryTests.cs
+++ b/tests/Antiphon.Server.SessionQueue.Tests/Application/ReadyGateFailureNoticeDeliveryTests.cs
@@ -119,6 +119,15 @@ public class ReadyGateFailureNoticeDeliveryTests
                 fault.Mode = NoticeCut.None;
                 await graph.SweepAsync(ct);
                 var recovered = (await RowsAsync(parent.SessionId)).ShouldHaveSingleItem("recovery inserts the one note");
+                // Recovery goes through the stored note: it wakes the caller's flush and types nothing itself (CARD-2865).
+                recovered.Status.ShouldBe(QueuedMessageStatus.Pending, path);
+                await using (var wakes = graph.Flushes.ReadAllAsync(ct).GetAsyncEnumerator(ct))
+                {
+                    (await wakes.MoveNextAsync()).ShouldBeTrue("recovery wakes the caller");
+                    wakes.Current.ShouldBe(parent.SessionId);
+                }
+                await parent.Queue.FlushIfIdleAsync(parent.SessionId, ct);
+                graph.Flushes.Complete(parent.SessionId);
                 await AssertDeliveredOnceAsync(parent, child.TaskId, recovered.Id, path);
                 await graph.SweepAsync(ct);
                 await parent.Queue.OnTurnEndAsync(parent.SessionId, ct);
@@ -388,6 +397,7 @@ public class ReadyGateFailureNoticeDeliveryTests
         private int _disposed;
 
         public FakeTimeProvider Clock { get; }
+        public CompletionNoteFlushQueue Flushes => _provider.GetRequiredService<CompletionNoteFlushQueue>();
 
         private Graph(ServiceProvider provider, FakeTimeProvider clock, string projectsRoot, string worktreeRoot)
         {
diff --git a/tests/Antiphon.Server.TaskParking.Tests/Application/AgentTaskOverdueDeadlineTests.cs b/tests/Antiphon.Server.TaskParking.Tests/Application/AgentTaskOverdueDeadlineTests.cs
index 131656081d..cd4740e1c5 100644
--- a/tests/Antiphon.Server.TaskParking.Tests/Application/AgentTaskOverdueDeadlineTests.cs
+++ b/tests/Antiphon.Server.TaskParking.Tests/Application/AgentTaskOverdueDeadlineTests.cs
@@ -1551,6 +1551,7 @@ public class AgentTaskOverdueDeadlineTests
             await db.ApiErrorRecoveries.Where(r => _sessions.Contains(r.AgentSessionId)).ExecuteDeleteAsync();
             await db.TranscriptEntries.Where(e => _sessions.Contains(e.AgentSessionId)).ExecuteDeleteAsync();
             await db.SessionQueuedMessages.Where(m => _sessions.Contains(m.AgentSessionId)).ExecuteDeleteAsync();
+            await db.AgentTaskLandNotifications.Where(n => _tasks.Contains(n.TaskId)).ExecuteDeleteAsync();
             await db.AgentTaskEvents.Where(e => _tasks.Contains(e.AgentTaskId)).ExecuteDeleteAsync();
             await db.AgentIncidents.Where(i => i.AgentId != null && _agents.Contains(i.AgentId.Value)).ExecuteDeleteAsync();
             // CARD-0353 S2 writes the boot-stall incident with a NULL AgentId for a pool delegate
diff --git a/tests/Antiphon.Tests/Application/WatchdogServiceTests.cs b/tests/Antiphon.Tests/Application/WatchdogServiceTests.cs
index c65793a265..4174900970 100644
--- a/tests/Antiphon.Tests/Application/WatchdogServiceTests.cs
+++ b/tests/Antiphon.Tests/Application/WatchdogServiceTests.cs
@@ -871,6 +871,7 @@ public class WatchdogServiceTests
             .Select(t => t.Id).ToListAsync();
         await db.SessionQueuedMessages.Where(m => sessionIds.Contains(m.AgentSessionId) ||
             (m.SourceTaskId != null && taskIds.Contains(m.SourceTaskId.Value))).ExecuteDeleteAsync();
+        await db.AgentTaskLandNotifications.Where(n => taskIds.Contains(n.TaskId)).ExecuteDeleteAsync();
         await db.AgentTaskEvents.Where(e => taskIds.Contains(e.AgentTaskId)).ExecuteDeleteAsync();
         await db.AgentTasks.Where(t => taskIds.Contains(t.Id)).ExecuteDeleteAsync();
         await db.TranscriptEntries.Where(e => sessionIds.Contains(e.AgentSessionId)).ExecuteDeleteAsync();
```
