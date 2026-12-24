# CARD-0392: output-distiller ledger not restart-safe (re-investigation, 2026-12-24)

Task 12340114 (Investigate). Tree: `826028d22a` (master). Live server: `ba296189a` on
`antiphon.desktop.codeperf.net`, mode Shadow, `OutputDistillerEnabled=true`
(`docker-compose.server2-server.yml:103`).

## Verdict

The mechanism the card describes is still in the code, but its premise is mostly superseded,
and the measured loss is close to zero. Recommend closing the card. The distiller has a bigger
live problem, which belongs on its own card (see "Not done, noted").

## Current facts (code)

1. **The ledger row is still written only at the end.** `OutputDistillationService.RequestCoreAsync`
   adds the `OutputDistillationRecord` in its `finally` block, and only when
   `!ct.IsCancellationRequested` (`server/Application/Services/OutputDistillationService.cs:155`,
   `:183-202`). A host stop cancels `stoppingToken`, so a request that is running at shutdown
   writes no row.
2. **The queue is still in memory.** `OutputDistillationQueue` is a bounded `Channel`
   (`server/Application/Services/OutputDistillationQueue.cs:18`). `StopAsync` completes it, and the
   cancelled `ReadAllAsync` drops anything still queued
   (`server/Infrastructure/Orchestration/OutputDistillationHostedService.cs:35-79`). There is no
   boot pass.
3. **The duplicate-digest early return still writes nothing.** See `writeLedger = false` at
   `OutputDistillationService.cs:100`.
4. **New since the card was written: the request is now durable at settlement.** CARD-0544 D-9
   (`76d45ed243`) stores `DistillRequested`, `DistillMode`, `DistillRequestedAt` and
   `DistillDeadlineAt` in the TaskCompletion obligation snapshot. That snapshot is committed with the
   terminal task (`server/Application/Services/AgentTaskReplyService.cs:3173-3199`,
   `TaskCompletionNotification.cs:92-94`). So "asked and lost" can now be told apart from "never
   asked": a TaskCompletion note with `DistillRequested=true` and no `OutputDistillations` row means
   asked and lost. The card's main complaint ("no record distinguishing") is met by stored data.
5. **The card's item 1 now contradicts the design.** `DeliverCompletionObligationAsync` hands out
   distillation "only here, only once, and only inside the deadline fixed at settlement", and it
   refuses to enqueue past the deadline (`AgentTaskReplyService.cs:3201-3221`). The deadline is 45 s
   (`DelegationSettings.cs:1077`). A boot pass that re-enqueues after a restart would almost always
   be past the deadline, so it would only produce `DegradedExpired`.
6. **The card's item 2 needs no migration.** `Outcome` is an `integer` column
   (`server/Migrations/AppDbContextModelSnapshot.cs`, `OutputDistillations.Outcome`,
   `HasColumnType("integer")`), so adding an enum value is a code-only change.

## Measured (live API, read-only)

- **Window 2026-12-23 09:30 to 2026-12-24 02:30 UTC.** 198 tasks ended Succeeded or Failed. 197 of
  them have a ledger row (101 `DegradedExpired`, 96 `SkippedShort`). The server was redeployed inside
  this window: the running SHA `ba296189a` was committed at 2026-12-23 15:19 UTC. The one task with
  no row is `83c7395c` (Review, Failed). Its session died ("Runner did not reply to Launch within
  120s") and it has a 315-character failure reason, so it would have been `SkippedShort` and had no
  content to distil. Its timing does not match the restart.
- **Week by day** (ledger rows per day from `/api/distillations/stats` differences, against tasks
  that ended Succeeded or Failed by `completedAt`):

  | Day | 17 | 18 | 19 | 20 | 21 | 22 | 23 |
  |---|---|---|---|---|---|---|---|
  | Tasks minus rows | 12 | 3 | 17 | 40 | 18 | -1 | 2 |

  This is not classified. The gap can include tasks that are not targets (`ReplyTo != Session`,
  `OutboundDeliveryId` set), duplicate-digest returns, and restart losses. The API exposes none of
  these fields, and listing the ledger is capped at the newest 200 rows.
- **Distiller output, past 7 days:** 1149 rows, with zero `Applied` or `Shadowed`. Every row is
  `SkippedShort` (471), `DegradedExpired` (457), `RejectedUnderCompressed` (202) or
  `DegradedTimeout` (19). In the last 200 rows, all 103 `DegradedExpired` rows are
  `reason=deadline expiryPhase=dispatch-queue`: the Distill run is created but is not dispatched
  within 45 s. The queue wait itself is small (p50 376 ms).

## Remaining uncertainties

- The 12-19 to 12-21 gaps (75 tasks) are unexplained. One read-only SQL query against the
  production database (on the server2 host; this mirror has no credentials) would settle them: for
  tasks that ended in that range with `ReplyTo=Session`, a non-specialist role and no
  `OutputDistillations` row, split them by (a) a TaskCompletion note with `DistillRequested=true`,
  (b) `LastPolledResultHash = digest`, and (c) `OutboundDeliveryId` set. A large bucket (a) on
  rollout days would mean restart loss is real.
- Only one restart was observed in the window with full coverage.

## Restart / rollout

None needed for this investigation. Any later fix touches only server code, with no migration, so
it would need the ordinary server deploy and no runner rollout.

## Not done, noted

- Fix idea, if the operator wants a complete ledger anyway: on the existing completion-notification
  scan, write a terminal row (a new `Interrupted` value, int column, no migration) for each
  `DistillRequested` note past its deadline that has no row. Also give line 100 a `SkippedDuplicate`
  row. Verification: one new class in `Antiphon.Tests` covering the scan-written row and the
  duplicate row, red before and green after.
- Separate and more important: since about 12-21, no eligible report has been distilled. Every
  eligible request expires in `dispatch-queue`. This deserves its own Investigate card. It is not
  CARD-0432 (Done), which was about `DegradedTimeout`.
