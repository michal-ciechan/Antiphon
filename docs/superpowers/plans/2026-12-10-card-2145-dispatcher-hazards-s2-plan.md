# CARD-2145 S2 stalled handoff

## Problem and evidence

CARD-2145 (InProgress, High/Normal, rank 7, platform Any) names four inherited dispatcher hazards. Slice 1, the class-53 retry, landed on `origin/master` as `4289f18e82` from [the 2026-12-09 plan](2026-12-09-card-2145-dispatcher-hazards-plan.md). This plan re-read `origin/master` `f9b8bf16a884a0e0915c8f01f93110477d265cd9` on 2026-12-10. `git log origin/master --grep=CARD-2145` is that land, its two test commits, and the two plan commits. No later commit touches `AgentTaskDispatcher*.cs`, `SessionMessageQueueService*`, or `server/Infrastructure/Agents/SessionRunner/`.

`53300` and `53400` are already on the transient list in [AgentTaskDispatcher.AdmissionFaults.cs](../../../server/Application/Services/AgentTaskDispatcher.AdmissionFaults.cs) line 26. That hazard is fixed and is not planned again.

The remaining hazards are open. This plan specifies the stalled handoff in full (S2). The stale watchdog write (S3) and the lost post-claim note (S4) are follow-ons at sketch depth. The 2026-12-09 plan numbered the handoff S3 and the watchdog S2. This dispatch renumbers by remaining value: handoff, then watchdog, then caller note. TestDesign stays a separate stage. The S2 checkpoint table below is the only `### Checkpoints` table in this file.

Complexity is **medium**. The hang is already diagnosed. S2 stays inside one existing method. It adds no owner, no migration, and no settings field.

Source base: `f9b8bf16a884a0e0915c8f01f93110477d265cd9`.

## Ground truth

| Hazard | Card wording | Current master | Verdict |
|---|---|---|---|
| Stalled handoff (this S2) | The active launch waits for the brief-queue handoff on the host shutdown token only. `PhoneHomeLiveConnection` starts the reply timer after the send gate and the frame write. A stuck send holds the dispatch pass. The card proposes an independent 60-second deadline that keeps the durable recovery record. | [AgentTaskDispatcher.cs](../../../server/Application/Services/AgentTaskDispatcher.cs) 5971-5972 replaces the pass token with `AdmissionCandidate.ShutdownToken` before the claim. Warm reuse sets `ClaimCommitted` and `LaunchAccepted` at 6208-6211, then awaits `DeliverReuseMessagesAsync` at 6214. The cold launch sets `LaunchAccepted` at 6748-6749, then awaits `EnsureLaunchBriefAsync` at 6780. Both reach [SessionMessageQueueService.DispatchBrief.cs](../../../server/Application/Services/SessionMessageQueueService.DispatchBrief.cs): the session gate waits at 33-34, the brief transaction commits at 142, and 170-173 calls `DeliverNextLockedAsync` on the same token. [SessionMessageQueueService.cs](../../../server/Application/Services/SessionMessageQueueService.cs) 2604-2606 returns before rules reconcile and before any input write when the session is not `Running`. A second check at 2625-2626 repeats that after reconcile. A `Running` flush calls `DeliverAsync` at 3120, which awaits the runtime send on that token. [PhoneHomeLiveConnection.cs](../../../server/Infrastructure/Agents/SessionRunner/PhoneHomeLiveConnection.cs) 458 waits on `_send` with the caller token; the reply timer starts at 483-485, after the write. `RequestTimeoutFor` gives `Launch` 2 minutes and every other unmatched operation, including `Input`, 60 seconds. Neither budget covers the pre-write wait, and neither runs unless the caller token stays uncancelled. | Open |
| Stale watchdog write (follow-on S3) | The watchdog arm saves Failed without a revision predicate. It writes before it rechecks ownership. | `FailNeverStartedAsync` captures `observedAttempt` at 2604. The non-arm-2 path calls `FailAsync` at 2888. The status, session, and attempt recheck is at 2895-2903, after that save. `FailAsync` at 8575-8586 assigns `Status`, `FailureReason`, and a new `ConcurrencyToken` and calls `SaveChangesAsync` with no status, token, session, or attempt predicate. `ConcurrencyToken` is not an EF concurrency token (8499-8502). Arm 2 already fences in `TryFailArm2ConditionalAsync` at 8504-8521. | Open. Arm 2 is not this hazard. |
| Lost post-claim caller note (follow-on S4) | A committed claim that fails before launch acceptance does not stage an outbox row. Dispatched tasks are excluded. A crash before enqueue loses the caller note. | `FailAdmissionRevisionAsync` in [Admission.cs](../../../server/Application/Services/AgentTaskDispatcher.Admission.cs) 203 calls `StageFailureAsync` with a null notification id, then commits, then `NotifyFailedTaskAsync` at 211-213. `StageFailureAsync` at 8609-8610 stages `AgentTaskLandNotification` only when a notification id was passed or `DispatchedAt` is null. A committed claim already has `DispatchedAt` set. Pre-dispatch failures (`DispatchedAt` null) already stage the notification. | Open for a committed claim. |

Also still true, and not a slice here: a database exception after `ClaimCommitted` leaves the task Dispatched and writes neither a retry row nor a Failed event. `PrepareAbsenceEvidenceAsync` at 3765-3781 is a pre-acceptance phone-home request on the same shutdown token. A stuck `_send` there also holds the pass, and a timeout thrown from it can still reach `TryFailAdmissionCandidateAsync` because `LaunchAccepted` is still false. That call is outside S2.

The card's other notes stay out of these slices: the watchdog's one-second margin on the five-minute boundary, and the inherited `AttentionServiceTests`, `StandingRestartEscalationTests`, and `C1410_MeasuredCostGroups` results.

## Decisions

- D-1. This dispatch's S2 is the stalled handoff. S3 is the stale watchdog write and S4 is the lost post-claim note. Each follow-on keeps the behavior the 2026-12-09 plan already decided, at sketch depth, with no checkpoint row. Rejected: planning all three at verification depth in this file. Rejected: keeping the old S2/S3 numbers, because the next Code slice is the handoff.
- D-2. S2 bounds only the post-commit `DeliverNextLockedAsync` call in `SessionMessageQueueService.DispatchBrief.cs` 170-173. After the brief row has committed, that call observes a 60-second deadline created with `new CancellationTokenSource(TimeSpan.FromSeconds(60), _timeProvider)` and linked to the caller token. The session gate, the brief insert, and `IsLiveOrUnknownAsync` stay on the caller token. The constant is a private `TimeSpan` on `SessionMessageQueueService`, beside that call. The queue already holds `_timeProvider`. There is no new `DelegationSettings` property and no edit to `AgentTaskDispatcher.cs`. The fresh-launch catch at 6782-6796, the boot-wedge catch at 7248-7257, and `TryEnsureReuseBriefAsync` at 9637-9646 already continue when the exception is not the shutdown token. A deadline cancellation must leave that shutdown token uncancelled. Rejected: hosting the constant on the dispatcher, because that edits `AgentTaskDispatcher.cs` and changes no behavior. Rejected: cancelling all of `EnsureLaunchBriefAsync`, because that can roll the insert back and then log that the brief was queued. Rejected: starting the PhoneHome reply timer before the write, because that changes every operation and edits the phone-home path.
- D-3. The recovery record stays. Both current send sites set `LaunchAccepted` before the brief: warm reuse at 6208-6214 and the cold launch at 6748-6780. A timed-out send leaves `LaunchAccepted` true, the task `Dispatched`, the committed session, and the persisted brief row, and the tick examines the next queued candidate. The timeout must not enter `TryFailAdmissionCandidateAsync` (784-785). `InputDelivered` stays false when `DeliverNextLockedAsync` throws, which is the existing failed-delivery flag. Rejected: moving `LaunchAccepted` to after the send. The 2026-12-09 witness that required `LaunchAccepted` false does not match current master.
- D-4. The red witness is a warm `Shared` reuse of a `Running` session. `DeliverNextLockedAsync` returns at 2604-2606, before rules reconcile and before any input write, when the status is not `Running`, so a cold `Starting` launch does not await the unbounded send and cannot be the red test. The stall is a test adapter whose `SendInputAsync` waits on the token the flush passes in. Seed `AgentKind.Grok` with `GrokRulesState.Ready`, the shape of `GrokDelegateDispatchTests.SeedWarmAgentAsync`, so the flush awaits `IAgentProtocolAdapter.SendInputAsync` rather than the Claude dialog write. The adapter is entered, and the tick does not return, on this base. The green path advances the dispatcher's `TimeProvider` by 60 seconds and returns without consuming the test's 15-second hang cap. There is no WebSocket and no take of the private `_send` semaphore. Rejected: a production delay hook. The adapter is the existing test registration on `AgentSessionRuntime`.
- D-5. Shutdown stays immediate. The send token is linked to the caller token. Cancelling the host shutdown token stops the pass with no clock advance. The 60-second deadline does not swallow shutdown.
- D-6. S3 fences only the non-arm-2 write at `FailAsync` 2888. Capture status `Dispatched`, concurrency token, session id, and attempt immediately before the write, then conditional-update on those four. Zero rows rolls back with no Failed event, no notification, and no kill. Arm 2's predicate and `FailAsync`'s other callers stay as they are. A null test hook may sit beside `DelayBeforeArm2ConditionalWriteAsync` (4403). Production leaves it null. S4 passes one notification id into the `StageFailureAsync` call at Admission.cs:203 when the failed row has `DispatchedAt` set, `ReplyTo` session, and a parent session. `EnqueueAsync` stays after commit. These two sketches are not this TestDesign's roster.
- D-7. Activation is the server process that hosts the dispatcher. No migration, no client bundle, no runner binary, and no settings change. Landing a slice does not restart anything. S2 does not add a session that waits for input. Parking and the CARD-1083 dormant release rule are unchanged. The 60-second bound is the dispatch pass's post-commit send wait.

### Operator defaults

No operator choice is required to dispatch S2 TestDesign. The defaults above are D-1 through D-7. The 60-second handoff bound is the figure the card already proposed.

`GET /api/runner-defaults` revision 2 names a global runner id, and `GET /api/session-runners` lists desktop, server2, and server2-temp. This plan does not copy either payload into a placement pin. Checkpoints run on the portable lane. Omit `--runner`. Omit `--platform`. The card's platform is Any.

## Source area Code will touch

S2 Code edits `server/Application/Services/SessionMessageQueueService.DispatchBrief.cs` only: the post-commit block at lines 166-174, plus a private `TimeSpan` constant in that partial class.

That edit does not include:

- `server/Application/Services/AgentSessionRuntime.cs`
- the phone-home runner path (`server/Infrastructure/Agents/SessionRunner/PhoneHomeLiveConnection.cs`, `PhoneHomeRunnerClient.cs`, and `src/Antiphon.SessionRunner/**`)
- transcript persistence (`TranscriptWorkingStateQuery`, transcript writers, or the transcript reads already inside the brief insert)

An in-flight Code task on those three areas does not share this edit. A task that is already editing `SessionMessageQueueService*.cs` does.

The new test class is `tests/Antiphon.Tests/Application/LaunchHandoffDeadlineTests.cs`. The 2026-12-09 plan named that class. No class of that name exists. The filter uses the full class name, so it does not select `CheckNoteDeliveryHandoffTests`, `LandDispatchHandoffTests`, `PipelineHandoffPilotTests`, or `PipelineHandoffObservationTests`.

## Collision with in-flight work

| This card | Files | Collision |
|---|---|---|
| S2 | `SessionMessageQueueService.DispatchBrief.cs` 166-174 | Collides with an edit to `SessionMessageQueueService*.cs`. Does not collide with `AgentSessionRuntime.cs`, the phone-home runner path, or transcript persistence. |
| S3 | `AgentTaskDispatcher.cs` 2888, a conditional update beside 8504, a null hook beside 4403 | Dispatcher file. Outside S2. |
| S4 | `AgentTaskDispatcher.Admission.cs` 203, passing an id into `StageFailureAsync` | Dispatcher file. Outside S2. |

S2 does not edit the token replacement at 5971-5972, the warm-reuse commit at 6189-6214, or the cold-launch enqueue at 6744-6749. Those lines are read by the witness and left in place.

## Slices

### S1. Retry 53300 and 53400 before the claim commits

Landed. `4289f18e82` on `origin/master`. `IsTransientAdmissionFailure` names both literals. No further work in this plan.

### S2. Bound a stuck post-commit brief send

Files: `SessionMessageQueueService.DispatchBrief.cs` 166-174 only. After `tx.CommitAsync`, when `probe` is live and the session is not working, create the 60-second source on `_timeProvider`, link it with the caller token, and pass `send.Token` into `DeliverNextLockedAsync`. Assign `InputDelivered` only when that call returns.

The product deadline is 60 seconds of `TimeProvider` time. Tests advance the dispatcher's clock. They must not sleep 60 seconds.

Red witness, new class `LaunchHandoffDeadlineTests` in `tests/Antiphon.Tests/Application`, `[Category("Integration")]`. Real Postgres, because the claim and the brief row are durable. One decisive assertion per result. The hang cap on V-1 and R-1 is 15 seconds of wall time. A red run that reaches that cap is the expected V-1 failure. Do not raise the cap.

| Witness | Red on this base | Green after S2 |
|---|---|---|
| `Stuck_running_send_returns_the_pass` | Warm `Shared` reuse of a `Running` Grok session. The adapter's `SendInputAsync` waits on the supplied token. The tick is still inside `DeliverReuseMessagesAsync` when the 15-second cap fires. The cap is the failure. | Advancing the fake clock by 60 seconds returns the tick. The adapter was entered. The task stays `Dispatched` with its committed session and its persisted brief row. `LaunchAccepted` is true. The task is not `Failed`. A second queued candidate in the same tick is examined. |
| `Shutdown_during_the_send_still_stops_the_pass` | Already green. Cancelling the shutdown token, with no 60-second clock advance, stops the pass inside the 15-second cap. | Same. The deadline link still observes shutdown. |
| `Cold_starting_launch_does_not_wait_on_the_send` | Already green. A cold launch leaves the new session `Starting`. The same stuck adapter is not entered. The tick returns with no clock advance. The task is `Dispatched` and the brief row exists. | Same. The deadline wraps `DeliverNextLockedAsync` only, and that method returns before the send while the session is `Starting`. |

If V-1 returns without entering the adapter, the stall missed the awaited write. That result is a stub: move the stall to the call the flush actually awaits, and keep the "tick does not return" assertion. If R-2 hits the 15-second cap, the cold path does await the send and D-4 is wrong; stop and report that, and do not raise the cap.

Risks: a timeout that escapes as a non-database exception before `LaunchAccepted` reaches 784 and fails the task. The warm-reuse and cold-launch brief awaits are both after `LaunchAccepted` is set, and their existing catches continue on a non-shutdown exception. A deadline around the insert can roll the brief back. Keep the insert on the shutdown token. A second dispatch of the same committed session is a double launch; the claim's concurrency token and the existing interrupted-launch recovery stay the owners.

Restart: server process only, after the slice is activated. No runner deploy. No settings change.

### S3. Fence the non-arm-2 watchdog fail

Follow-on. Not this TestDesign's roster and not a `### Checkpoints` row.

Files, when it is dispatched: the `FailAsync` call at `AgentTaskDispatcher.cs` 2888, a conditional update next to `TryFailArm2ConditionalAsync` (8504-8573), and a null hook next to `DelayBeforeArm2ConditionalWriteAsync` (4403). Leave `FailAsync` (8575) and arm 2's predicate as they are.

Sketch witness, class `DeliveryWatchdogConditionalFailTests`: a hook before 2888 bumps `Attempt` and `ConcurrencyToken` while the row stays `Dispatched`; the conditional update matches zero rows; status stays `Dispatched`; no Failed event and no kill. The matching attempt still fails once. Capture the four fields immediately before the write.

### S4. Commit the post-claim caller note with the Failed event

Follow-on. Not this TestDesign's roster and not a `### Checkpoints` row.

Files, when it is dispatched: `FailAdmissionRevisionAsync` in `AgentTaskDispatcher.Admission.cs` 176-209, passing a notification id into `StageFailureAsync` at 203 when the failed row has `DispatchedAt` set, `ReplyTo` session, and a parent session. `StageFailureAsync` 8609-8610 already stores the notification when the id is present. `NotifyFailedTaskAsync` stays after the commit.

Sketch witness, class `PostClaimCallerNoteTests`: the claim commits, a non-database fault is thrown before `LaunchAccepted`, and the process is dropped before `EnqueueAsync`. Recovery then delivers exactly one complete `UserPrompt`. `a_dispatch_that_throws_before_a_session_exists_tells_the_caller` stays the pre-dispatch witness.

## Existing tests affected

No migration, public DTO, route, operation label, remote script, or statement budget changes.

[tests/impacted-classes.json](../../../tests/impacted-classes.json) (CARD-1782):

| Slice files | Row id | Classes owed at Final, not in the slice checkpoint |
|---|---|---|
| `SessionMessageQueueService.DispatchBrief.cs` matches `SessionMessageQueueService*.cs` | `codex-real-cli-boot` | `CodexBootPointerCanaryTests` |

`SessionMessageQueueService.DispatchBrief.cs` does not match the `input-delivery-uncertainty` glob, which names `SessionMessageQueueService.cs` exactly, and it does not match `dispatcher-ref-only-composition` (`AgentTaskDispatcher*.cs`). S3 and S4 will owe the dispatcher rows when they edit those files. They are not owed for S2.

`ResiliencePredicateTests` is not affected. Startup scripts, AppHost, and `scripts/lib` are not affected. No OS branch.

## Performance budget

No test was executed for this plan. The figures below are provisional scheduling ceilings, not a measured p95. The reading is source base `f9b8bf16a884a0e0915c8f01f93110477d265cd9` on this Linux worktree. There is no sample, no host load, and no duration to call a p95. TestDesign replaces the ceiling with a sample that records SHA, host, platform, load, and p95 before Code treats a row deadline as evidence. A selection, row, batch, or run observed over 30 minutes gets a Debug task with that timing. This selection is one class and is budgeted under 30 minutes, so no Debug task is owed yet.

Selection for S2, which is the next stage's scope: `LaunchHandoffDeadlineTests`, three executed results (V-1, R-1, R-2). Project: `tests/Antiphon.Tests`. Category: server integration, real Postgres, no downstream app, no AppHost, no runner process, no git, no phone-home process. S3 and S4 are separate later runs and are not part of this selection.

Phases, all provisional:

| Phase | Owner |
|---|---|
| Container start and readiness | `TestDbFixture`, once per run, not per test |
| Schema | One isolated schema per test from that shared server |
| Seed | Warm Grok agent with a `Running` session and `GrokRulesState.Ready`, plus two queued `Shared` tasks for V-1. R-2 seeds a cold launch instead. Same server as the rest of the run |
| Body | Adapter wait cancelled by the fake clock, or by the shutdown token. No 60-second sleep. No phone-home process. No WebSocket |
| Teardown | Fixture dispose of that schema |
| Build and slot wait | Outside the case budget. The checkpoint row reports them separately. Output path `bin-c2145-s2/` |

Timeouts: the product handoff bound is 60 seconds of `TimeProvider` time (D-2), not a wall sleep. V-1 and R-1 carry a 15-second wall hang cap so a missing deadline fails the test instead of holding the host. That cap is not a loosened assertion, and the green path must complete on a clock advance or a shutdown cancel without consuming it. Case and row timeouts become about twice a measured p95 once TestDesign has a sample. Until then the checkpoint importer's derivation from `EstimatedMinutes` is the row ceiling. `EstimatedMinutes` is 15 so the derived row kill stays at the 45-minute advisory (`3 * 15`) and does not warn. Do not add an explicit row timeout above that derivation without a measurement. The derived total for this one row is `max(30, 2 * 15 + 10)` = 40 minutes. Do not set a lower `--total-timeout`.

Recording: the checkpoint row's `report.json` and TRX under its results root (gitignored). Membership is the class on that row. External calls are the in-memory adapter and the in-memory clock only. Database time is the shared fixture's Postgres. Unavailable phases stay unknown. Build time and build-slot wait are reported apart from case time (CARD-1531).

R10: each new result starts zero git, dotnet, shell, or phone-home processes. It takes one isolated schema from the shared container. The adapter answers the send in process. Assert the tick's outcome, the task status, the brief row, and that the adapter was entered. Do not assert command text. The fake clock keeps the 60-second budget off the wall clock, so the result does not depend on host speed.

## Checkpoints

Code for S2 runs CP-1 on the committed implementation, in the assigned worktree, with `--expected-source-sha` set to that commit. Head mode. Native build via the checkpoint row. One build and one filter. Do not run an S3 or S4 row from this plan.

The red commit lands the new test methods first and expects V-1 to fail by the 15-second hang cap, with R-1 and R-2 passing. Three executed results, one failed, zero skipped. A zero-test TRX is not a red witness. The checkpoint expect column is the green run after the fix.

Lane is the default portable Linux-capable placement. No `--runner` and no `--platform` pin.

```sh
scripts/antiphon checkpoints row --name CP-1 --project tests/Antiphon.Tests --output-path bin-c2145-s2/ --filter '/*/Antiphon.Tests.Application/LaunchHandoffDeadlineTests/*' --min-executed 3 --expected-source-sha "$(git rev-parse HEAD)"
```

## Out of scope

- S1, already on master.
- S3 and S4, beyond the sketches above.
- The post-claim database exception that leaves a Dispatched task with no retry and no Failed event.
- `PrepareAbsenceEvidenceAsync` (3765-3781) and any other pre-acceptance phone-home wait.
- The session-gate wait before the brief insert.
- Moving PhoneHome's reply timer to before `_send.WaitAsync` or `WriteFrameAsync`.
- `AgentSessionRuntime.cs`, the phone-home runner sources, and transcript persistence.
- The watchdog's five-minute boundary margin.
- Inherited failures in `AttentionServiceTests`, `StandingRestartEscalationTests`, and `C1410_MeasuredCostGroups`.
- `ResilienceSettings` and any class-53 change.
- Session parking, and any session that waits for input.

## Verification design

S2 only. The closed roster is the witness table in slice S2. TestDesign confirms that a `Running` Grok flush awaits `IAgentProtocolAdapter.SendInputAsync`, replaces the provisional 15-minute ceiling with a measured sample, and writes the positive-control map. It does not add a second `### Checkpoints` table and it does not add S3 or S4 rows. Plan ran zero builds, zero tests, and zero positive controls. Head mode, `--expected-source-sha` the commit under test.

Substitute, declared: the stuck send is the test adapter waiting on the `CancellationToken` it is given. The production `_send.WaitAsync(ct)` already honors the caller token and is not edited. The clock is the `TimeProvider` the dispatcher and the queue already share.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests -> bin-c2145-s2/` | handoff-deadline | `/*/Antiphon.Tests.Application/LaunchHandoffDeadlineTests/*` | V-1 stuck Running send returns the pass, R-1 shutdown still stops it, R-2 cold Starting launch does not wait | 3 passed, 0 failed, 0 skipped | 3 | 15 |

The Expect column is the green run. The red commit's CP-1 expectation is 3 executed, 1 failed, 2 passed, 0 skipped. V-1 is the failure. R-1 and R-2 pass on both commits.

### Cost

- Ordinary floor for the S2 dispatch = 15 minutes. This is a provisional ceiling: no p95 was measured at this SHA, on this host, or under load.
- One `Antiphon.Tests` build is inside that 15. Build time was not measured here and is reported separately when the row runs.
- Positive controls are TestDesign's map. They are not in this ordinary floor.
- The one-row table derives `max(30, 2 * 15 + 10)` = 40 minutes. Do not set a lower `--total-timeout`. The derived row kill is `max(15, 3 * 15)` = 45 minutes, at the advisory and not above it.
- R10: each result starts zero git, dotnet, shell, or phone-home processes and uses one schema from the shared fixture. No seam to send back is known. If TestDesign finds the flush never awaits the adapter, that gap comes back to Plan.
