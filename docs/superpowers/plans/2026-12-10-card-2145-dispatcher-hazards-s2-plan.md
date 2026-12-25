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

No test was executed for this plan. The reading is source base `f9b8bf16a884a0e0915c8f01f93110477d265cd9` on this Linux worktree. The provisional 15-minute row ceiling is retired. Each closed row uses `EstimatedMinutes` 14, from the measured `Antiphon.Tests` checkpoint build p90 of 784 seconds in `docs/investigations/2026-11-30-dev-loop-speed.md` (n=105, flat from load 15 through 45+). That census is not this SHA and is not a p95 of this class. The phase table below names owners. It is not a measured duration. A selection, row, batch, or run observed over 30 minutes gets a Debug task with that timing. This selection is one class. Its two checkpoint invocations are 14 minutes each, so no Debug task is owed yet.

Selection for S2, which is the next stage's scope: `LaunchHandoffDeadlineTests`, three executed results (V-1, R-1, R-2). Project: `tests/Antiphon.Tests`. Category: server integration, real Postgres, no downstream app, no AppHost, no runner process, no git, no phone-home process. S3 and S4 are separate later runs and are not part of this selection.

Phases, all provisional:

| Phase | Owner |
|---|---|
| Container start and readiness | `TestDbFixture`, once per run, not per test |
| Schema | One cloned database per test from `TestDbFixture.CreateIsolatedSchemaAsync`, not a search-path schema |
| Seed | Warm Grok agent with a `Running` session and `GrokRulesState.Ready`, plus two queued `Shared` tasks for V-1. R-2 seeds a cold launch instead. Same server as the rest of the run |
| Body | Adapter wait cancelled by the fake clock, or by the shutdown token. No 60-second sleep. No phone-home process. No WebSocket |
| Teardown | Fixture dispose of that schema |
| Build and slot wait | Outside the case budget. The checkpoint row reports them separately. Output paths `bin-c2145-s2-red/` and `bin-c2145-s2/` |

Timeouts: the product handoff bound is 60 seconds of `TimeProvider` time (D-2), not a wall sleep. V-1 and R-1 carry a 15-second wall hang cap so a missing deadline fails the test instead of holding the host. That cap is not a loosened assertion, and the green path must complete on a clock advance or a shutdown cancel without consuming it. The provisional 15-minute row ceiling is replaced by Verification design. Each closed row uses `EstimatedMinutes` 14, from the measured `Antiphon.Tests` checkpoint build p90 of 784 seconds. Do not add an explicit row timeout above the importer's derivation. Do not set a lower `--total-timeout`.

Recording: the checkpoint row's `report.json` and TRX under its results root (gitignored). Membership is the class on that row. External calls are the in-memory adapter and the in-memory clock only. Database time is the shared fixture's Postgres. Unavailable phases stay unknown. Build time and build-slot wait are reported apart from case time (CARD-1531).

R10: each new result starts zero git, dotnet, shell, or phone-home processes. It takes one cloned database from the shared container. The adapter answers the send in process. Assert the tick's outcome, the task status, the brief row, and that the adapter was entered. Do not assert command text. The fake clock keeps the 60-second budget off the wall clock, so the result does not depend on host speed.

## Checkpoints

The closed rows are the one `### Checkpoints` table in Verification design. CP-1 is the red witness, run on the test-only commit. CP-2 is the green run, on the fix commit. They are different commits, so Code selects one `--after` value per invocation. Head mode. `--expected-source-sha` is that commit. The checkpoint row builds natively. Do not run an S3 or S4 row from this plan.

The red commit lands the new test methods first and expects V-1 to fail by the 15-second hang cap, with R-1 and R-2 passing. Three executed results, one failed, zero skipped. A zero-test TRX is not a red witness. A green CP-1 is a stub and does not count.

Lane is the default portable Linux-capable placement. No `--runner` and no `--platform` pin.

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

This section replaces the plan-stage sketch. There is one `### Checkpoints` table. S3 and S4 are not rows. Code runs each row in the assigned worktree through the checkpoint tool with `--expected-source-sha` set to that commit. Head mode. Omit `--runner` and `--platform`. Start a row only when the one-minute load is below 16. The tool takes its own build slot. A row already admitted keeps running if the load later rises. Exit 75 means wait. Exit 4 means the row did not run: report it, and do not retry unleased or with `--no-slot`.

CP-1 is the red witness, on the commit that adds `LaunchHandoffDeadlineTests` and does not yet add the deadline. Tool exit 1, with 3 executed, 1 failed, 2 passed, 0 skipped, is the passing witness. V-1 is the failure, at the 15-second wall cap. A green CP-1 is a stub and does not count. Exit 0, a zero count, a compile error, or a V-1 failure whose assertion is "the adapter was not entered" is not red: the stall missed `SendInputAsync`, and that result is the stub the witness table already names. Do not raise the cap. R-1 and R-2 pass on both commits. CP-2 is the same three methods after the fix, all green.

S2 Code edits only `server/Application/Services/SessionMessageQueueService.DispatchBrief.cs`: the post-commit block at lines 166-174, plus a private `TimeSpan` on that partial class. Collision checks use that file and the glob `SessionMessageQueueService*.cs`. An in-flight edit to `AgentSessionRuntime.cs`, the phone-home runner path, or transcript persistence does not share this edit.

Checked `origin/master` `b6b5fa925ef0530f19c9acda07f329fb8cd71f1c`. `git log 4289f18e82..origin/master -- server/Application/Services/SessionMessageQueueService*.cs` is empty. The same range leaves `AgentTaskDispatcher.cs`, `AgentTaskDispatcher.Admission.cs`, `SessionMessageQueueService.cs`, `SessionMessageQueueService.DispatchBrief.cs`, and `PhoneHomeLiveConnection.cs` with an empty diff against plan base `f9b8bf16a884a0e0915c8f01f93110477d265cd9`. The line numbers below still match those files.

### Inspection

| Bodies read | Boundary |
|---|---|
| This plan at `9a72fd3429945dacdf83728b981b35aa8531d748`: D-1 through D-7, slice S2, the witness table | V-1, R-1, R-2, G-1 through G-6. The sketch that stood here is replaced by this section. |
| `SessionMessageQueueService.DispatchBrief.cs` `EnsureDispatchBriefAsync` gate at 33-34, `CommitAsync` at 142, post-commit delivery at 170-173 | The deadline wraps only the `DeliverNextLockedAsync` call. The gate, the insert, and `IsLiveOrUnknownAsync` stay on the caller token. G-1, G-2, G-6. |
| `SessionMessageQueueService.cs` `DeliverNextLockedAsync` 2604-2606 and 2625-2626, `DeliverAsync` send at 4565, `CompletedInput` at 2209 | A non-`Running` session returns before `SendInputAsync`. A `Running` Grok session reaches it. G-5. |
| `AgentTaskDispatcher.cs` 5971-5972, warm reuse 6208-6214, cold launch 6748-6780, admission catch 784-785, `TryEnsureReuseBriefAsync` 9637-9646; `AgentTaskDispatcher.Admission.cs` `RunAdmissionPassAsync` 83-107 | Shutdown token replaces the pass token before the claim. `LaunchAccepted` is set before the brief. A non-shutdown exception is swallowed. The admission budget is 150 seconds and is not this deadline. G-3, G-4. |
| `AgentSessionRuntime.SendInputAsync` 2372-2411, `ListLocalLiveSessionsAsync` 2130-2142, `EmptySessionRunnerClient.SendInputAsync` 3061-3062; `GrokDelegateDispatchTests.SeedWarmAgentAsync` and `BuildHarness` | Test-adapter registration makes the session live. Grok input calls the adapter. An unregistered session's runner send returns immediately, so a cold mutant would stay green without the launch sink below. |
| `docs/investigations/2026-11-30-dev-loop-speed.md` build census; `PlanTableImporter` and `RowTimeout` | Cost provenance. The 784-second figure is a build p90, not a p95 of this row. |

Excluded from V/R: S3, S4, `PrepareAbsenceEvidenceAsync`, the session-gate wait, PhoneHome `_send`, and the admission-pass budget. They stay as shipped.

### Delivery inventory

The new wait is not a new queue. The producer is the dispatch tick's post-commit call to `DeliverNextLockedAsync`. The destination is `IAgentProtocolAdapter.SendInputAsync` on the warm session. The persistence boundary is the committed `SessionQueuedMessage` row, written before that call. Recovery is the existing non-shutdown catch in `TryEnsureReuseBriefAsync`: the task stays `Dispatched`, `LaunchAccepted` stays true, and the next tick can flush the same row. The receipt is the adapter having been entered, the tick having returned, the task row still `Dispatched`, and the brief row still present, matched by task id and session id.

A complete `UserPrompt` is not the receipt. The send is cancelled before it completes, so no transcript line is produced. Request text, a queue insert alone, and `InputDelivered` are not the receipt. `InputDelivered` stays false because `CompletedInput` is true only for `FlushResult.Delivered`.

Declared substitute: the stuck send is a test adapter whose `SendInputAsync` waits on the token it is given. The production `_send.WaitAsync` already honors its caller token and is not edited. There is no WebSocket and no second process. Busy is V-1: the warm session is already `Running` and the adapter does not return. Already eligible is that same warm session: the flush attempts the send on this tick rather than leaving the row for a later one. The crash substitute is the deadline cancellation after the row has committed. The cold `Starting` launch is the not-yet-eligible path and must not wait.

### Test recipe

Class `tests/Antiphon.Tests/Application/LaunchHandoffDeadlineTests.cs`, `[Category("Integration")]`, `[NotInParallel("AgentQueue")]`. Three `[Test]` methods, no `[Arguments]` rows. `Min` is 3. Real Postgres: one cloned database per test from `TestDbFixture.CreateIsolatedSchemaAsync`, container once per run. The harness follows `GrokDelegateDispatchTests.BuildHarness`: Grok credential probe off, a `grok` definition, `MaxConcurrentTasks` 512, no `GrokRulesRefreshService`, no `SessionStateStore`. The shared `TimeProvider` is one `Microsoft.Extensions.Time.Testing.FakeTimeProvider`. Do not register a runner process.

The warm session is `SeedWarmAgentAsync`'s shape: `AgentKind.Grok`, `SessionStatus.Running`, `GrokRulesState.Ready`, an acknowledged launch rules row. Register the stuck adapter on that session id before `TickAsync`. `SendInputAsync` sets an entered flag, then waits on the supplied token (`Task.Delay(Timeout.InfiniteTimeSpan, ct)`). The flag is the entry proof. The adapter completes later calls immediately, so a second send cannot hold the tick.

The cold session does not exist before the tick. Register `IAgentTaskLaunchSink`. Its `Enqueue` calls `AgentSessionRuntime.Register` with the same stuck adapter, and the production launch queue is not used. `Enqueue` runs at 6745, before `LaunchAccepted` and before `EnsureLaunchBriefAsync`, so the new session is live while its status is still `Starting`. Without that registration, `EmptySessionRunnerClient.SendInputAsync` returns immediately and a mutant that deletes the `Running` check stays green.

The 15-second cap is `Task.WhenAny` against a wall delay. It is not a `[Timeout]` and not a sleep of the product deadline. On the cap, a `finally` cancels the shutdown source so the hung tick unwinds. The assertion that already failed is the witness. The green path must complete without consuming the delay.

Do not advance the clock by `AdmissionPassBudgetSeconds` (150). That budget is linked at `RunAdmissionPassAsync` and then replaced at line 5972. Advancing 60 seconds does not exhaust it. A mutant that deletes the new deadline still blocks at a 60-second advance.

Assertion order is the positive-control order. Shouldly fails on the first false assertion.

### Proves it works now

- V-1 | `Stuck_running_send_returns_the_pass`. Two `Shared` Grok tasks. The earlier one reuses the warm `Running` session. The later one is a cold launch in a second temp directory, with the sink registering the adapter. Advance 60 seconds, then apply the 15-second cap. The warm adapter was entered. The tick completed. `TickResult.Dispatched` is 2. The warm task is `Dispatched`, not `Failed`, still on the warm session, and its brief row exists. The cold task is `Dispatched` with a `Starting` session, and `SendInputAsync` was not called for that session. The shutdown source is not cancelled. In `EnsureDispatchBriefUnderLockAsync`, the first `new CancellationTokenSource` is textually after `tx.CommitAsync`. CP-1 is this method red at "the tick completed". CP-2 is the same method green.
- R-1 | `Shutdown_during_the_send_still_stops_the_pass`. The warm task only. Do not advance the clock. Cancel the shutdown source. The adapter was entered. The tick faulted with `OperationCanceledException` inside the 15-second cap. CP-1 and CP-2.
- R-2 | `Cold_starting_launch_does_not_wait_on_the_send`. No warm session. The sink registers the stuck adapter. Do not advance the clock. The tick completed inside the cap. `SendInputAsync` was not called. The task is `Dispatched`, the new session is `Starting`, and the brief row exists. CP-1 and CP-2.

If V-1 fails because the adapter was not entered, CP-1 is a stub. Move the stall to the call the flush actually awaits and keep the "tick does not return" assertion. If R-2 hits the cap, the cold path does await the send and D-4 is wrong; stop and report that.

### Guards the regression

| ID | Decisive assertion |
|---|---|
| V-1 | On a tree with no deadline, a 60-second clock advance leaves the tick incomplete when the 15-second cap fires. After the fix, `TickResult.Dispatched` is 2. Deleting the warm `LaunchAccepted = true` leaves it at 1. The deadline source is constructed after `tx.CommitAsync`. |
| R-1 | The tick faults inside the cap when the shutdown source is cancelled and the clock is not advanced. |
| R-2 | The tick returns inside the cap with no clock advance, and `SendInputAsync` was not called. |

### Guard inventory

| Guard | Plan boundary | PC |
|---|---|---|
| G-1 | D-2 and D-4. After the brief commits, `DeliverNextLockedAsync` observes a 60-second deadline. A stuck `Running` send returns the pass inside the wall cap. | PC-1 |
| G-2 | D-2. That deadline is created with `_timeProvider` and `TimeSpan.FromSeconds(60)`. A wall-clock source, or a longer span, does not return on a 60-second advance. | PC-2 |
| G-3 | D-5. The send token is linked to the caller shutdown token. Cancelling shutdown stops the pass with no clock advance. | PC-3 |
| G-4 | D-3. Warm `LaunchAccepted` is set before `DeliverReuseMessagesAsync`. The timed-out task stays `Dispatched`, is not `Failed`, and counts in `TickResult.Dispatched`. The shutdown token stays uncancelled, so the catch at 784 does not call `TryFailAdmissionCandidateAsync`. | PC-4 |
| G-5 | D-4. Both `Running` checks in `DeliverNextLockedAsync` return before `SendInputAsync` while the session is `Starting`. | PC-5 |
| G-6 | D-2. The deadline source is created after `tx.CommitAsync`. The gate, the insert, and `IsLiveOrUnknownAsync` stay on the caller token. A deadline around the insert can roll the brief back; the three behavioral tests do not stall the insert, so the killing oracle is the source order. | PC-6 |

Six guards, six controls, none missing, no control mapped twice. PC-2 has two variants and one map.

### Positive controls

Code runs V/R only. Review judges these recipes before land. SourceLanding Mutation runs them after land, one variant at a time, on the landed SHA. The filter is `/*/*/LaunchHandoffDeadlineTests/<method>`. Each variant is a baseline, one compiling edit, a red run, a restore, and a green run. Zero executed tests, a compile error, or an extra failed assertion is not a red result. Restore every edit. Local inherited phases only.

The new deadline lines do not exist at `9a72fd3429945dacdf83728b981b35aa8531d748`. PC-2, PC-3, and PC-6 name the intended edit and are **binding required after Code**: classification `higher-tier-required`, reason `binding-missing`, until the binder records file, span, preimage, and the assertion text at the landed sources. PC-1, PC-4, and PC-5 edit source that exists now. Their preimages are bound below.

| PC | Variant | Case | Compiling defect | Oracle and reachability |
|---|---|---|---|---|
| PC-1 | v1 | `Stuck_running_send_returns_the_pass` | Pass `ct` into `DeliverNextLockedAsync`, which is the current call. Delete the linked source. | The adapter was entered. The tick-completed assertion fails at the 15-second cap. Later assertions do not run. |
| PC-2 | v1 | `Stuck_running_send_returns_the_pass` | Construct `new CancellationTokenSource(TimeSpan.FromSeconds(60))` with no `_timeProvider`. | The 60-second `Advance` does not cancel. The same tick-completed assertion fails. |
| PC-2 | v2 | `Stuck_running_send_returns_the_pass` | Change the span from 60 seconds to `TimeSpan.FromMinutes(61)`. | The adapter was entered. A 60-second advance does not cancel. The same tick-completed assertion fails. |
| PC-3 | v1 | `Shutdown_during_the_send_still_stops_the_pass` | Pass `deadline.Token` only. Do not link the caller token. | The adapter was entered. Cancelling shutdown leaves the wait blocked. The tick-faulted assertion fails at the cap. |
| PC-4 | v1 | `Stuck_running_send_returns_the_pass` | Delete `candidate.LaunchAccepted = true` at the warm site, lines 6210-6211. Leave `ClaimCommitted` and the cold assignment at 6748-6749. | Tick-completed stays green because the reuse catch swallows a non-shutdown cancel. `TickResult.Dispatched` is 1, not 2. |
| PC-5 | v1 | `Cold_starting_launch_does_not_wait_on_the_send` | Remove `rulesSession.Status != SessionStatus.Running` from both returns, at 2604-2606 and at 2625-2626. Leave the null, `Failed`, and liveness checks. | The sink has registered the adapter, so the flush waits in `SendInputAsync`. The tick-completed assertion fails at the cap. Removing only the first check stays green: the second check still returns. |
| PC-6 | v1 | `Stuck_running_send_returns_the_pass` | Move the `new CancellationTokenSource` to before `tx.CommitAsync` and pass that token into the insert. | The send still returns on a 60-second advance, so the behavioral assertions stay green. The source-order assertion fails. |

Bound preimages, read at this commit:

- PC-1. `SessionMessageQueueService.DispatchBrief.cs` lines 170-173. The third argument of `DeliverNextLockedAsync` is `ct`, and `InputDelivered` is assigned from `CompletedInput(delivery)` only after that call returns.
- PC-4. `AgentTaskDispatcher.cs` lines 6208-6214. `LaunchAccepted = true` is the line immediately before `DeliverReuseMessagesAsync`. S2 Code does not edit this file. The mutation does, after land.
- PC-5. `SessionMessageQueueService.cs` lines 2604-2606 and 2625-2626. Both conditions require `SessionStatus.Running`. S2 Code does not edit this file. The mutation does, after land.

Seven variants. Each baseline and restored phase: 1 executed, 1 passed, 0 failed, 0 skipped, exit 0. Each mutant phase: 1 executed, 0 passed, 1 failed, 0 skipped, exit 1, and the failed assertion is the one named for that variant.

### Out of scope

S3 and S4. The list under the plan's Out of scope heading. The 150-second admission budget. PhoneHome `_send`. A production delay hook. Editing `AgentTaskDispatcher.cs` or `SessionMessageQueueService.cs` during Code. Those two files are mutation targets only, for PC-4 and PC-5.

### Existing tests affected

No migration, public DTO, route, operation label, remote script function, or statement budget. `tests/impacted-classes.json` row `codex-real-cli-boot` names `CodexBootPointerCanaryTests` for `SessionMessageQueueService*.cs`. That class is owed at Final and is not a checkpoint row. The new class is `LaunchHandoffDeadlineTests`. The filter's full class name does not select `CheckNoteDeliveryHandoffTests`, `LandDispatchHandoffTests`, `PipelineHandoffPilotTests`, or `PipelineHandoffObservationTests`.

### Checkpoints

One table. Red and green are different commits, so they do not share a build. `Min` is the executed count. Failed tests count as executed. There are no `[Arguments]` rows.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2-red | `tests/Antiphon.Tests -> bin-c2145-s2-red/` | handoff-red | `/*/Antiphon.Tests.Application/LaunchHandoffDeadlineTests/*` | V-1, R-1, R-2 | 3 executed, 2 passed, 1 failed, 0 skipped, exit 1 | 3 | 14 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2145-s2/` | handoff-deadline | `/*/Antiphon.Tests.Application/LaunchHandoffDeadlineTests/*` | V-1, R-1, R-2 | 3 executed, 3 passed, 0 failed, 0 skipped, exit 0 | 3 | 14 |

A green CP-1 is a stub and does not count. Code runs one invocation per commit:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-10-card-2145-dispatcher-hazards-s2-plan.md --after S2-red --expected-source-sha <test-commit sha>`

and the same command with `--after S2` on the fix commit. Do not run the whole table in one invocation: the two rows are not one source tree. A direct `dotnet build` stays on native `bin/` and `obj/` and does not pass `OutputPath`. The paths above are the row outputs.

### Cost

Ordinary Code floor is the sum of `EstimatedMinutes`: 14 + 14 = 28 minutes. That is two invocations, not one 28-minute run. One invocation derives `max(30, 2 * 14 + 10)` = 38 minutes, which is tighter than its row ceiling `max(15, 3 * 14)` = 42 minutes. A whole-table invocation would derive `max(30, 2 * 28 + 10)` = 66 minutes. Code does not run that. No `totalTimeoutOverrideReason`. Do not set a lower `--total-timeout`.

`docs/investigations/2026-11-30-dev-loop-speed.md` measured granted `Antiphon.Tests` checkpoint builds at median 507 seconds and p90 784 seconds (n=105), flat from load 15 through 45+. That census is not this SHA and not a p95 of this row. No better sample was found for this class: the class does not exist yet, and the same 784-second p90 is the sample CARD-2398 used. Fourteen minutes covers 784 seconds plus that census's 12-second startup median for a row of at most 20 tests. Two times 784 seconds is 26.2 minutes. The importer's 42-minute row ceiling is wider because `RowTimeout` uses `max(15, 3 * EstimatedMinutes)`. Those importer defaults are not the R5 formula. CARD-1404 owns that gap. The product `3 * 14` is 42, which stays under the 45-minute advisory, so the row does not warn. The provisional 15-minute ceiling is retired: it was chosen so `3 * 15` would land on the advisory, and it was not a measurement.

Slot wait stays outside `EstimatedMinutes`. The same census reports `Antiphon.Tests` slot-wait median 45 seconds and p90 421 seconds. Exit 4 is reported and is not retried unleased. Body time is a clock advance plus, on the red witness only, the 15-second cap. It was not measured. No test `[Timeout]` changes. Record TRX, phase lines, and slot lines under the row results root. Database time is the shared fixture's Postgres. External calls are the in-memory adapter and the in-memory clock. Build time and slot wait are reported apart from case time.

R10. Every new test starts zero git, dotnet, shell, or phone-home processes. Setup is one cloned database from the container that the run started once, the fake clock, and the in-process adapter. The 60-second bound is `FakeTimeProvider` time, so the green result does not depend on host speed. The 15-second cap is the missing-deadline failure, and the green path must not consume it. No command text is asserted. No seam or budget gap to return to Plan. The stub rule above is the gap if CP-1 comes back green.

Mutation floor, after land, is 7 method-scoped variants (PC-2 has two; the other five PCs have one). Each variant is a red run and a green run, 14 phases. The first phase uses the cold row estimate, 14 minutes. Later phases are one-line incremental rebuilds: provisional 8 minutes, between the census incremental p10 of 57 seconds and the cold median of 507 seconds, not a p95. The first PC receipt replaces them. PC floor is 14 + 13 × 8 = 118 minutes. Code plus Mutation is 146 minutes before slot wait. One lease per build. A batch over 30 minutes gets a Debug task with the receipt. All 7 variants run at Mutation. guards=6, mapped=6, missing=0, duplicate PC maps=0.
