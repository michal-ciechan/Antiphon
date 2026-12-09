# Stop re-advertising a cancelled report that was already delivered

Investigate `579316c6` (confirmed) on branch `feat/card-task-d217ca67` at `93be9d3bdbfb1335d33536b16886eb8edfea159e`. File and line references below were re-read on that commit. The production row counts and the three named task ids are from that report; this plan did not re-query server2.

The Stop hook keeps feeding the caller the same October reports because a cancellation advances `CompletedAt` and leaves `Result` in place. The owed-report query then treats the new timestamp as a new unread settlement. The fix is a narrower exclusion on that query. Cancellation itself stays as it is.

This change does not add or change a session that waits for input. Parking stays disabled (`BlockedTaskParking:Enabled` defaults to false, CARD-1083). No release deadline is introduced.

`GET /api/runner-defaults` and `GET /api/session-runners` were not reachable from this mirror (`127.0.0.1:17202` connection refused on 2026-12-09). The plan pins neither `--runner` nor `--platform`. The checkpoint is the existing Integration lane.

## Ground truth

| What the defect assumes | What the code does on this commit |
| --- | --- |
| The hook polls the server and turns a non-empty report list into a model-facing Stop turn. | `.claude/settings.json` registers `scripts/hooks/orchestrator-caller-wake.mjs` on Stop (line 41) and SessionStart (line 66), both `asyncRewake`. The hook POSTs `/api/orchestrators/{agentId}/caller-wake` and, when `reportTaskIds` is non-empty, writes one `delegate status <id>` per id to stderr and exits 2 (`orchestrator-caller-wake.mjs` lines 23 and 52–68). |
| The server selects owed reports at least 10 minutes old, oldest first, cap 16, no maximum age, for this parent session. | `CallerWakeService.ReportInterval` is 10 minutes (line 13). `PollAsync` passes `now - ReportInterval` (line 57). `ListOwedReportsAsync` orders by `CompletedAt`, then `Id`, and takes 16 (`CallerWakeStore.cs` lines 41–43). `OwedReports` (lines 85–107) keeps Succeeded, Failed, Blocked and Canceled rows with a non-empty `Result`, `ReplyTo == Session`, and `CompletedAt <= cutoff`. |
| A parent read or a confirmed completion closes a settlement. A later settlement opens it again. | A row stays owed when `ReceivedReportCompletedAt` is null or differs from `CompletedAt`, or `ReceivedReportSessionId` is not the parent (lines 92–93). It is then removed only when a `TaskCompletion` notification is confirmed (`ConfirmedAt` and `ConfirmingPromptSequence` set) and its source event `At` equals the current `CompletedAt` (lines 101–106). The comment on lines 101–102 is the intended rule: an older confirmation does not close a later settlement. |
| Cancellation of an already confirmed report is not a new report. | `CancelCoreAsync` sets `Status = Canceled` and `CompletedAt = now` (lines 3372–3374) and does not change `Result`. `IsSettled` (lines 4992–4993) includes Canceled, so only an open row, including Blocked, can be canceled. The old confirmation's event time no longer equals `CompletedAt`, and a receipt stamped at the old time no longer matches either. The row is owed again. |
| The authenticated parent read is what records a receipt. A credential-free detail fetch, `delegate watch`, and `POST /read` do not. | `GetAsync` (lines 3035–3055) stamps `ReceivedReportCompletedAt`, `ReceivedReportSessionId` and `LastPolledResultHash` only when `pollingSessionId == ParentSessionId`. `MarkReadAsync` (lines 3263–3271) sets `ReadAt` only. `DelegateWatchDeliveryTests` asserts watch leaves `ReceivedReportCompletedAt` null. |
| The same query feeds the attention unread-report row. | `AttentionService.BuildUnreadReportItemsAsync` (lines 2028–2039) groups `OwedReports`. A predicate change clears both the wake and that count. No second writer. |
| An ordinary later settlement with the same stored text still needs its own receipt. | `BlockedReplyReportRetentionTests.Question_note_receipt_binds_to_its_producer_settlement` requires a later Blocked settlement to stay owed even when the text matches. That rule stays. The exception is Canceled only. |

`TaskCompletionNotification` serializes snapshots with `JsonSerializerDefaults.Web` (`TaskCompletionNotification.cs` line 28), so the raw report property is `rawResult`. `Applies` includes Canceled for a profiled task, but `CancelCoreAsync` does not write a notification. The live shape from the investigation is an earlier confirmed Blocked notification whose frozen text is still `Result`.

## Decisions

- **D-1. Change the owed-report predicate, not the cancel writer.** Existing Canceled rows already have the advanced `CompletedAt`. Stamping a receipt inside `CancelCoreAsync` would not heal them, and a one-off acknowledgement is out of scope. `OwedReports` is the single list behind `ListOwedReportsAsync` and the attention count. `CancelCoreAsync` continues to advance `CompletedAt` and to keep `Result`.
- **D-2. A Canceled row is not owed only when its current `Result` is the text already confirmed.** Two proofs, either one is enough. Both are ordinal, not `DelegationNoteDigest`.
  - **N.** A `TaskCompletion` notification for this task and this parent has `ConfirmedAt` and `ConfirmingPromptSequence` set, and `(CompletionSnapshotJson::jsonb ->> 'rawResult')` equals `Result`. The source event does not need `At == CompletedAt`. This is the live October shape, including `d4452f64`, `109f308b` and `5b5af094`, whose receipts do not match the cancel timestamp. Compare `rawResult` only. `Body` and `ContentDigest` are the rendered note.
  - **P.** `ReceivedReportSessionId == ParentSessionId`, `ReceivedReportCompletedAt` equals a `Blocked`, `Completed` or `Failed` event on this task, and no `Blocked`, `Completed` or `Failed` event sits strictly between that timestamp and the cancel `CompletedAt`. `AgentTaskReplyService` writes `Result` and `CompletedAt` together and adds that settlement event. A `Replied` event alone is not an intervening settlement. This covers a parent `GetAsync` or `CompletionNoteStamp.RecordReceiptsAsync` of the report that cancel then left unchanged, including a receipt with no snapshot.
  - A Canceled row with a non-empty `Result` and neither proof stays owed. An unread report must keep waking.
  - N stays inside the `OwedReports` query so the wake and the attention count cannot diverge. Guard the cast with PostgreSQL 16 `pg_input_is_valid("CompletionSnapshotJson", 'jsonb')` and read `rawResult` only in the true branch of a `CASE`, which does not evaluate the cast when the guard is false. A null, empty or invalid snapshot is not N. Do not client-evaluate the query and do not add a function or extension. The test database and the server are PostgreSQL 16.
- **D-3. No age horizon.** The oldest qualifying rows are about two months old (357 rows for this parent in the sample, 333 from before 2026-11-25). The cap of 16, oldest first, is what let the false Canceled rows crowd out newer ones. After D-2, those false rows leave the list and the oldest genuine unread reports surface first. A horizon would drop unread reports, including the three Succeeded rows that have a completion notification and no confirmation. Lost notifications are worse than noise. V-2 seeds an unread Succeeded row at 60 days and requires it to remain eligible, which is the witness that age does not remove a real report.
- **D-4. Do not bulk-acknowledge the backlog.** After an rc containing S2 is activated, N or P removes a Canceled row whose text was already confirmed. The three Succeeded rows stay, and so does every other qualifying row that was never confirmed. The sanctioned clear is `scripts/antiphon delegate status <id>` from the parent session, which calls `GetAsync` with that session id. One authenticated detail read per remaining id. Direct reads are not limited by the 16-id cap; the hook still offers only the oldest 16 per 10-minute claim. Credential-free task-detail fetches, `delegate watch`, and `POST /read` leave the row owed. No new route.
- **D-5. Defer the native caller extension.** `Adopted_native_recipient_reads_its_report` is `[Explicit]`, needs `ANTIPHON_REAL_CLI_STUB_TESTS=1` and an installed Claude CLI, and the investigation estimated 30–90 seconds. It already checks that the emitted command records a parent receipt. An unattributed `GetAsync` leaving the row owed, and a parent read clearing it, are already in `Ordinary_report_needs_a_settlement_receipt_after_queue_retention`. The 16-id cap and the rename-keeps-the-UUID fact are unchanged by D-2. This plan does not add a native checkpoint.
- **D-6. No migration, no hook edit, no cap or interval change.** `CompletionSnapshotJson` stays `text`. Do not add pgcrypto, a stored digest, or a SQL copy of `DelegationNoteDigest.Normalize`. Do not client-evaluate `OwedReports`. The D-2 guard is what keeps a malformed snapshot from aborting the wake.

Rejected: closing every status on identical text (that reopens the later-Blocked hole); stamping the new `CompletedAt` as already received at cancel time; an age cutoff; a server job that writes receipts for the 357 rows.

## Slices

| Slice | Files | Commit |
| --- | --- | --- |
| S1. Red witness | `tests/Antiphon.Tests/Api/CallerWakeTests.cs` only | The new method fails because the two identical-confirmed Canceled ids are still owed. The unread, different-text, never-read and non-cancel assertions pass on current code. |
| S2. Predicate | `server/Infrastructure/Data/CallerWakeStore.cs` only | Same method is green. Extend the comment on lines 101–102 with the Canceled exception. Do not edit `CancelCoreAsync`, `GetAsync`, the hook, or settings. |

**Existing tests affected.** No migration, public DTO, route, operation label, remote script function or statement budget. `scripts/antiphon impacted-classes --path server/Infrastructure/Data/CallerWakeStore.cs,tests/Antiphon.Tests/Api/CallerWakeTests.cs --json` on this commit names `CallerWakeTests`, `BlockedReplyReportRetentionTests`, `DelegateWatchDeliveryTests`, `Phase9CallerWakeStoreTests`, plus the fixed persistence and lane rows `AppDbContextModelTests`, `SessionTranscriptSummaryMigrationInvariantTests`, `TestFixtureCleanupGuardTests` and `TestLaneCategoryGuardTests`. `windowsFilters` is empty. Standing rule 8 limits this Code task to the new method. The other named classes stay out of the closed list: no schema change, watch and `GetAsync` are untouched, and V-5 guards the non-cancel identical-text case that `BlockedReplyReportRetentionTests` already owns. `Phase9CallerWakeStoreTests` covers reminder-claim concurrency, not this predicate.

## Verification design

Reuse `C544DeliveryRig` and its fake clock. Seed rows through the rig's context the way `Ordinary_report_needs_a_settlement_receipt_after_queue_retention` does. Do not call `SettleReviewAsync` and do not start the hook. One new method, `Canceled_settlement_keeps_a_confirmed_identical_report_out_of_the_wake`, on the existing `[Category("Integration")]` class. No sibling method starts with that name.

Call `CallerWakeStore.OwedReports` with the caller session id and cutoff `clock - CallerWakeService.ReportInterval`. Put every cancel `CompletedAt` at `clock - 11 minutes`, so the row is inside the real wake window. The 60-day row uses the same cutoff.

The identical report text used for N contains a newline and a double quote, serialized with `JsonSerializerDefaults.Web` as a document whose `rawResult` is that exact string. That fails a check that compares the raw JSON rather than the extracted text.

| Id | Seed | Required result |
| --- | --- | --- |
| V-1 N | Canceled, `Result` unchanged, `ReceivedReportCompletedAt` null, confirmed `TaskCompletion` whose `rawResult` equals `Result` and whose source event `At` is the earlier Blocked time | Absent. On S1 it is present. |
| V-1 P | Canceled, `Result` unchanged, no snapshot, `ReceivedReport*` points at the Blocked event, no later Blocked/Completed/Failed event before the cancel | Absent. On S1 it is present. |
| V-2 | Succeeded, non-empty `Result`, `CompletedAt` 60 days ago, completion notification with `ConfirmedAt` null, no receipt | Present. |
| V-3 | Confirmed snapshot of text A, then a later settlement event with text B, then cancel | Present. |
| V-4 | Canceled, non-empty `Result`, no receipt, no confirmed notification | Present. |
| V-5 | Blocked, not Canceled, same text as an older receipt, newer `CompletedAt` | Present. |
| V-6 | Canceled, non-empty `Result`, no receipt, `ConfirmedAt` null, `CompletionSnapshotJson` is not JSON | The query returns, and the id is present, on S1 and on S2. A throw is a failure. |

S1 is red only if V-1 N and V-1 P fail the absence assertions. A fixture error, a zero-test run, or a failure of V-2 through V-6 is not the red witness. Commit S1 before S2. Run the filter at the S1 commit and record it as the required pre-fix run of CP-1's filter (reason: failing witness before the fix). CP-1 then runs the same filter at the S2 commit.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| CP-1 | S2 | `tests/Antiphon.Tests -> bin-wake-cancel/` | cancel-identical-report | `/*/*/CallerWakeTests/Canceled_settlement_keeps_a_confirmed_identical_report_out_of_the_wake` | V-1, V-2, V-3, V-4, V-5, V-6 | that one method, 0 failed, 0 skipped | 1 | 12 |

`Min` is 1 because the seeds are assertions in one TUnit method. The single exact method has no OR and no suffix. Output path has no `ref` substring.

```text
scripts/antiphon checkpoints row --name CP-1 --project tests/Antiphon.Tests --output-path bin-wake-cancel/ --filter '/*/*/CallerWakeTests/Canceled_settlement_keeps_a_confirmed_identical_report_out_of_the_wake' --min-executed 1 --expect Canceled_settlement_keeps_a_confirmed_identical_report_out_of_the_wake --expected-source-sha "<S2 commit>"
```

## Performance budget

Apply [test performance standards](../../test-performance-standards.md). No measured p95 exists for this method. The investigation's 5–15 seconds is the body after the rig exists, and it is provisional. CP-1's 12 minutes is a provisional row budget for one `Antiphon.Tests` build plus that existing rig, in the same band as other single-class Integration rows. It is not a measured p95.

- **R1.** The closed list is one row under 30 minutes. The S1 red run is the same filter and the same provisional 12 minutes, reported separately. A run that exceeds 30 minutes is a Debug task with the selection, SHA and phase times.
- **R3.** Reuse `C544DeliveryRig`. Do not add a container, a migration replay or a second fixture family.
- **R4.** The checkpoint receipt keeps build, slot wait and test time apart. Phases inside the method are rig setup, seed, one `OwedReports` query and assertions. Database time is the query. There is no CLI, HTTP or extra process in CP-1. Record a phase the rig does not expose as unknown.
- **R5.** Do not add a `Timeout` attribute. The class's comparable seed test has none; a new multi-minute timeout would hide a hang. Do not set `totalTimeoutMinutes`. The table sum is 12, so the derived execution allowance is `max(30, 2*12+10) = 34` minutes. Slot wait stays the checkpoint default and is not part of that allowance.
- **R6.** The body talks only to the rig's Postgres. No live API and no Claude process.

Ordinary Code floor for `--expect-about` is the table sum, 12 minutes, plus authoring. The S1 red run is an additional provisional 12 minutes with the reason above.

## Activation

S2 is server code. A master land does not restart AppHost or server2. The running server keeps today's predicate until an rc that contains S2 is activated (post-land server activation check in `docs/orchestration-loop.md`). Until that activation, the same owed ids keep waking on the 10-minute cooldown. This plan does not restart anything and does not choose the rc.

## Backlog after activation

For parent session `b2f1a869-9bc5-4974-b8ae-53686448fd20`, the sample had 16 ids in the hook list (13 Canceled, 3 Succeeded) and 357 qualifying rows. D-2 drops a Canceled row only when N or P matches. The three named Canceled ids match N. Any of the other 10 Canceled ids that has neither proof stays owed on purpose. The 3 Succeeded rows stay owed. The rest of the ~341 rows stay owed until the parent session runs `delegate status` on each id. That is one authenticated GET each, not a hook cycle per id. Nothing in this plan writes those receipts.
