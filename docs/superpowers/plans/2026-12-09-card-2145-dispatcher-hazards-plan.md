# CARD-2145 inherited dispatcher hazards

## Problem and evidence

CARD-2145 (Backlog, High/Normal, rank 7, platform Any) names four dispatcher hazards inherited from the pre-repair dispatcher `f6eb9fc71b26026bd7008df0c95cae7b1a5e0137`. Investigate `10253e1b` read master `d08f69d9bf5ee493bbaf1db005fdd659c3d6682b` and left the card open. This plan re-read `origin/master` `1088d7c73dad6af042ad409560f5d27faae3c29f` on 2026-12-09. `git log origin/master --grep=CARD-2145` is empty. `git log origin/master -S 53300 -- server/Application/Services/AgentTaskDispatcher.AdmissionFaults.cs` is empty. Card history returns no rows.

Complexity is **medium**. The cause of each hazard is already diagnosed, and each slice stays inside an existing owner. The behaviors are independent and include a pass that can stop admission, a fail that can overwrite a newer attempt, and a caller note that a crash can drop. TestDesign stays a separate stage. The S1 verification design is appended at the end. S2, S3, and S4 still have no verification design.

Source base: `1088d7c73dad6af042ad409560f5d27faae3c29f`.

## Ground truth

| Hazard | Card wording | Current master | Verdict |
|---|---|---|---|
| 1. Stalled handoff | The active launch waits for the brief-queue handoff on the host shutdown token only. `PhoneHomeLiveConnection` starts the reply timer after the send gate and the frame write. A stuck send holds the dispatch pass. | [AgentTaskDispatcher.cs](../../../server/Application/Services/AgentTaskDispatcher.cs) 5966-5969 replaces the pass token with `AdmissionCandidate.ShutdownToken` before the claim. The brief handoff at 6771-6777 calls `EnsureLaunchBriefAsync` on that token. [SessionMessageQueueService.DispatchBrief.cs](../../../server/Application/Services/SessionMessageQueueService.DispatchBrief.cs) 34 waits on the session gate, commits the brief row, then 170-173 calls `DeliverNextLockedAsync` on the same token. [PhoneHomeLiveConnection.cs](../../../server/Infrastructure/Agents/SessionRunner/PhoneHomeLiveConnection.cs) 458 waits on `_send`, 461-463 runs `beforeWrite` and `WriteFrameAsync`, and only 483-485 starts `RequestTimeoutFor`. Launch's reply budget is 2 minutes and does not cover the pre-write wait. | Open |
| 2. Stale watchdog write | The watchdog arm saves Failed without a revision predicate. It writes before it rechecks ownership. | `FailNeverStartedAsync` captures `observedAttempt` at 2604. The non-arm-2 path calls `FailAsync` at 2888. The status, session, and attempt recheck is at 2895-2903, after that save. `FailAsync` at 8572-8583 assigns `Status`, `FailureReason`, and a new `ConcurrencyToken` on the tracked row and calls `SaveChangesAsync` with no status, token, session, or attempt predicate. `ConcurrencyToken` is not an EF concurrency token (8497-8499). Arm 2 already fences in `TryFailArm2ConditionalAsync` at 8501-8518 (status, token, session, `DispatchedAt`, `RepliedAtSequence`). | Open. Arm 2 is not this hazard. |
| 3. Lost post-claim caller note | A committed claim that fails before launch acceptance does not stage an outbox row. Dispatched tasks are excluded. A crash before enqueue loses the caller note. | Claim commit sets `DispatchedAt` at 6650-6651 and `ClaimCommitted` at 6710, before `LaunchAccepted` at 6746. A non-database exception before acceptance calls `TryFailAdmissionCandidateAsync` at 784. A database exception after commit does not (776-777). `FailAdmissionRevisionAsync` at [Admission.cs](../../../server/Application/Services/AgentTaskDispatcher.Admission.cs) 179-209 updates Failed and calls `StageFailureAsync` with a null notification id, then commits. `StageFailureAsync` at 8606-8607 stages `AgentTaskLandNotification` only when a notification id was passed or `DispatchedAt` is null. `NotifyFailedTaskAsync` enqueues at 5018, after that commit. Pre-dispatch failures (`DispatchedAt` null) already stage the notification; [AgentTaskDispatchFailureTests](../../../tests/Antiphon.Tests/Application/AgentTaskDispatchFailureTests.cs) covers that path. | Open for a committed claim. |
| 4. Class 53 fails immediately | Class 08 retries. `53300` (`too_many_connections`) and `53400` (`configuration_limit_exceeded`) go straight to a terminal disposition. | [AgentTaskDispatcher.AdmissionFaults.cs](../../../server/Application/Services/AgentTaskDispatcher.AdmissionFaults.cs) 25-26 retries `55P03`, `40P01`, `40001`, `57014`, `57P01`, `57P02`, `57P03`, and prefix `08`. It does not name `53300` or `53400`. A Postgres exception takes that list before the `NpgsqlException.IsTransient` walk at 27-29, so an `IsTransient` 53300 still falls through as non-transient. `RecordQueuedDatabaseFaultAsync` 56-63 writes `Attempts = 0` and `TerminalReason` on the first non-transient fault, then 91-94 settles the queued task to Failed. The recorder runs only when `ClaimCommitted` is false (776-777). Limit is `AdmissionDatabaseAttemptLimit` 3. Backoff is 5 seconds times the stored attempt count (12, 78). | Open |

Also observed, and not one of the four slices: a database exception after `ClaimCommitted` leaves the task Dispatched and writes neither a retry row nor a Failed event. Retrying that path can dispatch a second launch. It stays out of S1 and S4.

The card's other notes stay out of these slices: the watchdog's one-second margin on the five-minute boundary, and the inherited `AttentionServiceTests`, `StandingRestartEscalationTests`, and `C1410_MeasuredCostGroups` results. This plan does not re-measure them.

## Decisions

- D-1. Land four slices, each with its own red witness. S1 is the class-53 retry and is the first slice. S2, S3, and S4 do not depend on S1's code. Rejected: one combined change, because a handoff hang would wait behind the SQLSTATE change. Rejected: splitting `53300` from `53400`, because they share one predicate and one recorder.
- D-2. S1 adds the two literals `53300` and `53400` to the list at AdmissionFaults.cs:25. They use the existing attempt limit and backoff. `23505`, `23503`, and any code not on the list, including unknown codes, stay immediate (`Attempts = 0`, terminal reason on the first fault). The general read-resilience allowlist is a different owner: `53300` is already there and `53400` is an intentional non-member (`ResiliencePredicateTests`). S1 does not edit it. S1 does not record a retry after `ClaimCommitted`.
- D-3. S2 fences only the non-arm-2 write at 2888. Capture status `Dispatched`, concurrency token, session id, and attempt immediately before the write, then conditional-update on those four. Zero rows rolls back with no Failed event, no notification, and no kill. Arm 2's predicate and `FailAsync`'s other callers stay as they are. The reload at 2895 remains the cleanup gate; it is not the fence. Rejected: making `FailAsync` conditional for every caller, because repair-source and pre-dispatch fails are a different contract.
- D-4. S3 bounds only the post-commit runner send. After the brief row commits, `DeliverNextLockedAsync` (DispatchBrief.cs:172) observes a 60-second deadline created with `CancellationTokenSource(TimeSpan, TimeProvider)`, the same shape as `AdmissionDiagnosticBudget`. The claim transaction and the brief insert stay on the host shutdown token. When the send gate or the frame write does not finish, cancel that send, keep the committed claim, the Starting session, and the persisted brief row, and continue the admission pass. Do not set `LaunchAccepted` from a timed-out send, and do not let the timeout enter the 784 fail path. The constant lives on the dispatcher. There is no new `DelegationSettings` property. PhoneHome's reply timer stays where it is; Launch's 2-minute reply budget is unchanged. Rejected: cancelling all of `EnsureLaunchBriefAsync`, because that can abort the insert and then fail the task. Rejected: starting the PhoneHome reply timer before every operation's send, because that changes callers other than this launch.
- D-5. S4 stages one `AgentTaskLandNotification` inside the transaction `FailAdmissionRevisionAsync` already opens, for a claim that has committed and whose task replies to a parent session. Pass a notification id into `StageFailureAsync` so the existing `deliveryFailureNotificationId is not null` arm writes the row. `EnqueueAsync` stays after commit. A crash before enqueue is recovered by the existing notification path into exactly one complete UserPrompt. The `DispatchedAt is null` arm stays the pre-dispatch path. Rejected: inserting `SessionQueuedMessage` inside the failure transaction. The crash witness assumes enqueue stays outside, and the pre-dispatch owner of the durable record is the land notification.
- D-6. No new business-rule owner. Class 53 stays in `IsTransientAdmissionFailure`. The watchdog fence is a sibling of `TryFailArm2ConditionalAsync`. The handoff clock is a token around the existing deliver call. The caller note uses `StageFailureAsync`. A null test hook may sit beside `DelayBeforeArm2ConditionalWriteAsync` so S2 can change the row before the write. Production leaves it null. Removing the hook would only remove the test's race window.
- D-7. Activation is the server process that hosts the dispatcher. No migration, no client bundle, no runner binary, and no settings change. Landing a slice does not restart anything. This plan does not add a session that waits for input. Parking and the CARD-1083 dormant release rule are unchanged. The 60-second bound is the dispatch pass's send wait.

### Operator defaults

No operator choice is required to dispatch S1 TestDesign. The defaults above are D-1 through D-7. The 60-second handoff bound is the figure the card already proposed.

## Collision with in-flight work

CARD-2121 is already `1088d7c73` ("demote only a result-less inspection gate row"). The order at AgentTaskDispatcher.cs:722-724 is that landed behavior. None of these slices change it.

CARD-2149 and CARD-2152 name `ReviewRoundGuard.cs`, `AgentTaskCardBindingTests.cs`, and `DelegationSettings.cs`. Those paths are not in any slice. S3 uses a dispatcher constant so it does not take a settings field.

CARD-2291 is a separate plan. Its remaining rows are [TaskOwnerGuard.cs](../../../tools/Antiphon.Checkpoints/Execution/TaskOwnerGuard.cs) 117-121 (`not-applicable` still pins `_launchTaskId`) and 143 (the lookup deadline refuses), and [AgentTaskService.cs](../../../server/Application/Services/AgentTaskService.cs) 311-314 (`ReadCurrentAssignmentAsync` returns `ended` for a settled task or a stopped, stopping, or failed session). On the dispatcher it also owns the fresh-launch token replacement at 6976-6995 and the warm-reuse hash move at 9236-9244.

| This card | Can collide with CARD-2291 |
|---|---|
| S1 AdmissionFaults.cs:25-26 | No. Different file and different statements from the token-hash blocks. |
| S2 `FailNeverStartedAsync` 2888 and a new conditional update beside 8501 | No. |
| S3 handoff token 5966-5969, brief call 6771-6777, deliver call DispatchBrief.cs:172 | Same post-claim method as the token replacement at 6976-6995, different statements. Do not edit 6976-6995 or 9236-9244 in S3. Land S3 while CARD-2291 is not editing those lines, and expect a textual merge if both are in flight. |
| S4 `FailAdmissionRevisionAsync` and the notification id passed into `StageFailureAsync` | No, provided S4 does not edit the token-hash blocks. |

## Slices

### S1. Retry 53300 and 53400 before the claim commits

Files: `server/Application/Services/AgentTaskDispatcher.AdmissionFaults.cs` lines 22-30 only. The recorder at 56-94 and the claim exclusion at AgentTaskDispatcher.cs:5988-5989 stay.

Red witnesses, new class `AdmissionClass53RetryTests` in `tests/Antiphon.Tests/Application`. Throw a constructed `PostgresException` from a command interceptor on the claim's `FOR UPDATE` for that task id, before commit. Do not exhaust `max_connections`.

| Witness | Red on this base | Green after S1 |
|---|---|---|
| `Postgres_53300_retries_once_and_stays_queued` | The queued task becomes Failed, or the retry row has `Attempts = 0` and a terminal reason, on the first fault. | Status stays Queued. One retry row, `Attempts = 1`, `TerminalReason` null, next attempt about 5 seconds out. A second tick before that instant does not increment `Attempts`. |
| `Postgres_53400_retries_once_and_stays_queued` | Same immediate terminal disposition. | Same bounded retry as 53300. |
| `Non_retryable_sqlstate_fails_on_the_first_fault` for `23505` and `XX000` | Already green. This guard must stay green. | Still Failed on the first fault, `Attempts = 0`, terminal reason contains the code. |

`ReceiptFailureDeliveryTests.Database_retry_exhaustion_survives_restarts_and_delivers_one_complete_caller_note` stays the 55P03 exhaustion witness. S1 must not change its three-attempt terminal or its single caller note.

Risks: a standing 53400 is a configuration limit. Three attempts then a terminal fail is the bound; do not raise it and do not tighten the backoff. A 53300 retry must not open a new connection per spin beyond the one fault write the recorder already does. Do not retry after the claim commits.

Restart: server process only, after the slice is activated. No migration.

### S2. Fence the non-arm-2 watchdog fail

Files: `AgentTaskDispatcher.cs` call at 2888, a conditional update next to `TryFailArm2ConditionalAsync` (8501-8569), and a null hook next to `DelayBeforeArm2ConditionalWriteAsync` (4396-4400). Do not change `FailAsync` (8572) or arm 2's predicate.

Red witness, new class `DeliveryWatchdogConditionalFailTests`:

| Witness | Red on this base | Green after S2 |
|---|---|---|
| `Arm1_lost_ownership_does_not_overwrite_a_newer_attempt` | The hook runs before 2888 and another context bumps `Attempt` and `ConcurrencyToken` while leaving the row Dispatched. `FailAsync` still saves Failed. | The conditional update matches zero rows. Status stays Dispatched, the racer's attempt and token remain, and this call writes no Failed event and does not kill. |
| `Arm1_current_attempt_still_fails` | Already green when the captured token, session, and attempt still match. | Still one Failed event and status Failed. Cleanup still runs only after the 2895 recheck. |

Risks: a predicate that also demands a field the tick mutates earlier in the same pass would stop every legitimate fail. Capture the four fields immediately before the write, after the evidence reads. Do not kill, notify, or release when the update matches zero.

Restart: server process only. No migration.

### S3. Bound a stuck launch send

Files: the post-commit deliver call in `SessionMessageQueueService.DispatchBrief.cs` 166-173, and the dispatcher catch around 6779-6793 so a deadline cancellation is not a task failure and is not a shutdown cancellation. Do not edit PhoneHomeLiveConnection.cs, DelegationSettings.cs, or the token-hash blocks at 6976-6995 and 9236-9244.

The product deadline is 60 seconds on `TimeProvider`. Tests advance the dispatcher's clock. They must not sleep 60 seconds.

Red witness, new class `LaunchHandoffDeadlineTests`:

| Witness | Red on this base | Green after S3 |
|---|---|---|
| `Stuck_send_keeps_the_committed_claim_and_returns_the_pass` | A send that never releases `_send` keeps `TickAsync` on the shutdown token. The red run fails on the test's own 15-second hang cap, because there is no assertion the pass can reach. Do not raise that cap. | Advancing the fake clock by 60 seconds completes the tick. The task stays Dispatched with its committed session and its persisted brief row. `LaunchAccepted` is false. The task is not Failed. The next queued candidate is still examined. |

Risks: a timeout that escapes as a non-database exception before `LaunchAccepted` hits 784 and fails the task, which destroys the recovery record this slice exists to keep. A timeout around the insert can roll the brief back and then log that the brief was queued. Keep the insert on the shutdown token. A second dispatch of the same committed session is a double launch; the claim's concurrency token and the existing interrupted-launch recovery stay the owners.

Restart: server process only. No runner deploy. No settings change.

### S4. Commit the post-claim caller note with the Failed event

Files: `FailAdmissionRevisionAsync` in `AgentTaskDispatcher.Admission.cs` 176-209, passing a notification id into the `StageFailureAsync` call at 203 when the failed row has `DispatchedAt` set, `ReplyTo` session, and a parent session. `StageFailureAsync`'s condition at 8606-8607 already stores the notification when the id is present. Do not change that condition for other callers. `NotifyFailedTaskAsync` stays after the commit.

Red witness, new class `PostClaimCallerNoteTests`, same service-recreation shape as `ReceiptFailureDeliveryTests`:

| Witness | Red on this base | Green after S4 |
|---|---|---|
| `Crash_before_enqueue_delivers_one_user_prompt` | The claim commits (`DispatchedAt` set), a non-database fault is thrown before `LaunchAccepted`, and the process is dropped before `EnqueueAsync`. After a new provider runs the existing notification recovery, there is no land notification and no UserPrompt. | The Failed event and exactly one `AgentTaskLandNotification` commit together. Recovery delivers exactly one complete UserPrompt through the real queue. A second recovery pass does not insert another. |

`a_dispatch_that_throws_before_a_session_exists_tells_the_caller` stays the pre-dispatch witness (`DispatchedAt` null) and must stay green.

Risks: two notifications if both the new id and the `DispatchedAt is null` arm write. The committed-claim path has `DispatchedAt` set, so only the id arm applies. Do not also fail the post-claim database path at 776; that remains the leave-Dispatched recovery.

Restart: server process only. No migration. The notification table already exists.

## Existing tests affected

No migration, public DTO, route, operation label, remote script, or statement budget changes.

[tests/impacted-classes.json](../../../tests/impacted-classes.json) (CARD-1782):

| Slice files | Row id | Classes owed at Final, not in the slice checkpoint |
|---|---|---|
| `AgentTaskDispatcher.AdmissionFaults.cs` and any `AgentTaskDispatcher.cs` edit (`AgentTaskDispatcher*.cs`) | `dispatcher-ref-only-composition` | `PhoneHomeRollingRunnerTests`, `RefOnlyProductionCompositionTests`, `DelegationTestServicesTests`, `DelegationHarnessCensusTests` |
| `AgentTaskDispatcher.cs` (S2, S3's dispatcher catch, S4 if it touches this file; S4's main edit is `Admission.cs`, which the `*.cs` glob also matches) | `land-notification` | `AgentTaskLandHeldNotificationTests`, `AgentTaskLandNotificationParkFollowUpTests`, `AgentTaskLandNotificationPersistenceTests`, `AgentTaskLandNotificationReconcileLoadTests`, `AgentTaskLandNotificationRecoveryTests`, `AgentTaskLandNotificationRescanTests`, `AgentTaskLandReceiptTests`, `AgentTaskLandReceiptWatermarkSafetyTests`, `AgentTaskLandReceiptWatermarkTests`, `ExpectationDebtTests`, `LandReceiptScanCacheTests`, `PreDispatchFailureDeliveryTests`, `ReceiptScanDestinationIntegrationTests` |
| `SessionMessageQueueService.DispatchBrief.cs` (S3) | `codex-real-cli-boot` | `CodexBootPointerCanaryTests` |

`ResiliencePredicateTests` is not affected. Startup scripts, AppHost, and `scripts/lib` are not affected. No OS branch.

## Performance budget

No test was executed for this plan. The figures below are provisional scheduling ceilings, not a measured p95. TestDesign replaces every estimate with a sample that records SHA, host, platform, load, and p95 before Code treats a row deadline as evidence. A selection, row, batch, or run that is observed over 30 minutes gets a Debug task with that timing. Build time and build-slot wait are reported separately from case time.

Selection for S1, which is the next stage's scope: `AdmissionClass53RetryTests` (16 executed results: nine single methods plus `Named_lock_state_still_retries_once` expanded by the seven named lock SQLSTATEs) and the single existing method `Database_retry_exhaustion_survives_restarts_and_delivers_one_complete_caller_note`. The closed names, assertions, and counts are in Verification design. Project: `tests/Antiphon.Tests`. No downstream app, no AppHost, no runner process, no git. Later slices are separate runs of one new class each and are not part of the S1 selection. TestDesign ran zero builds and zero tests, so the minutes below stay provisional ceilings, not a measured p95.

Phases, all provisional:

| Phase | Owner |
|---|---|
| Container start and readiness | `TestDbFixture`, once per run, not per test |
| Schema | One isolated schema per test from that shared server |
| Seed | Warm agent, queued task, and parent session, same shape as `ReceiptFailureDeliveryTests` |
| Body | Interceptor fault or fake-clock advance. No 60-second sleep. No phone-home process. |
| Teardown | Fixture dispose of that schema |
| Build and slot wait | Outside the case budget. Checkpoint output is the row's `bin-c2145-*/` path. |

Timeouts: the product handoff bound is 60 seconds of `TimeProvider` time (D-4), not a wall sleep. The S3 red run's 15-second test cap exists so a missing deadline fails the run instead of holding the host; it is not a loosened assertion, and the green path must complete on a clock advance without consuming that cap. Case and row timeouts become about twice measured p95 once TestDesign has a sample. Until then the checkpoint importer's derivation from `EstimatedMinutes` is the row ceiling. Do not add an explicit row timeout in excess of that derivation without a measurement.

Recording: each checkpoint row's `report.json` and TRX under its results root (gitignored). Membership is the class or exact method on that row. External calls are the interceptor and the in-memory clock only.

## Checkpoints

Code for a slice runs that slice's rows on the committed implementation, in the assigned worktree, with `--expected-source-sha` set to that commit. Head mode. Native build via the checkpoint row. One build and one filter per row. S1 is CP-1 and CP-2. Do not run CP-3, CP-4, or CP-5 in the S1 dispatch.

The red commit for a slice lands the new test methods first and expects the failures named in that slice. The checkpoint expect column is the green run after the fix. A zero-test TRX is not a red witness. The closed table is the `### Checkpoints` table in Verification design. S1 rows are CP-1 and CP-2. CP-3, CP-4, and CP-5 stay the later slices and are not part of this TestDesign's roster.

Class names are new and do not suffix-collide with an existing class. CP-2 is one exact method, so the rest of `ReceiptFailureDeliveryTests` stays out of this row. Lane is the default portable Linux-capable placement. The card's platform is Any. No `--runner` and no `--platform` pin.

S1 green invocation, after TestDesign has replaced the provisional minutes if the sample differs:

```sh
scripts/antiphon checkpoints row --name CP-1 --project tests/Antiphon.Tests --output-path bin-c2145-s1/ --filter '/*/Antiphon.Tests.Application/AdmissionClass53RetryTests/*' --min-executed 16 --expected-source-sha "$(git rev-parse HEAD)"
scripts/antiphon checkpoints row --name CP-2 --project tests/Antiphon.Tests --output-path bin-c2145-s1/ --filter '/*/Antiphon.Tests.Application/ReceiptFailureDeliveryTests/Database_retry_exhaustion_survives_restarts_and_delivers_one_complete_caller_note' --min-executed 1 --no-build --expected-source-sha "$(git rev-parse HEAD)"
```

## Out of scope

- The post-claim database exception that leaves a Dispatched task with no retry and no Failed event.
- The watchdog's five-minute boundary margin.
- Inherited failures in `AttentionServiceTests`, `StandingRestartEscalationTests`, and `C1410_MeasuredCostGroups`.
- CARD-2291's credential residual, including the token-hash statements at 6976-6995 and 9236-9244.
- CARD-2121's seat order.
- `ResilienceSettings` and class 53 codes other than `53300` and `53400`.
- PhoneHome reply budgets, session parking, and any session that waits for input.

## Verification design

S1 only. Appended by TestDesign `93562f88` on `feat/card-task-93562f88`. The fix design above is unchanged: add the literals `53300` and `53400` to `IsTransientAdmissionFailure`, keep `AdmissionDatabaseAttemptLimit` at 3, and leave the post-claim path unrecorded. The S1 witness table remains the first-fault sketch. This section is the closed roster. `53200` stands in for the plan's `XX000` because a class-53 widen stays green against `XX000`. TestDesign ran zero builds, zero tests, and zero positive controls. Head mode, `--expected-source-sha` the commit under test.

### Inspection

- `IsTransientAdmissionFailure` (`AgentTaskDispatcher.AdmissionFaults.cs:22-30`) returns true for `55P03`, `40P01`, `40001`, `57014`, `57P01`, `57P02`, `57P03`, and prefix `08`. A `PostgresException` returns before the `TimeoutException` / `NpgsqlException.IsTransient` walk, so an `IsTransient` `53300` is still immediate. | V-1, V-2, R-1, R-2, R-3, R-4, R-5
- `RecordQueuedDatabaseFaultAsync` (`:56-94`) writes `Attempts = 1` and a null terminal reason when the predicate is true, and `Attempts = 0` plus a terminal reason when it is false. The conflict update adds the stored attempts and sets the terminal reason once `Attempts + 1` reaches `AdmissionDatabaseAttemptLimit` (3). The insert matches only a Queued row. | V-1..V-4, R-1, R-2, G-4
- The tick catch (`AgentTaskDispatcher.cs:754-777`) calls `RecordAdmissionStorageFailureAsync` only when `!candidate.ClaimCommitted`. `ClaimRevision` is set at `:1181`, before the claim. `ClaimCommitted` is set at `:6710`, after the claim transaction commits. | R-6, G-5
- The claim lock is `SELECT * FROM "AgentTasks" WHERE "Id" = {task.Id} FOR UPDATE SKIP LOCKED` at `:5984-5989`, filtered on Queued, the concurrency token, and no due or terminal retry. | all new methods
- `AgentBundleAttachments.LoadAsync` at `:6729` reads `AgentBundleAttachments` after `ClaimCommitted = true`. | R-6
- Changed tests read: `ReceiptFailureDeliveryTests.Database_retry_exhaustion_survives_restarts_and_delivers_one_complete_caller_note` and its `LockedAdmission` interceptor (`:67-208`); `DispatcherLockedQueueTests.Repeated_real_lock_timeouts_back_off_and_fail_after_the_lock_is_released` and `ClaimTimeout` (`:67-106`, `:550-605`); `WallRerouteDispatchTests.Receipt_throw_in_the_claim_commit_leaves_the_task_queued` and `ThrowOnReceiptSave` (`:275-323`, `:454-478`). Nearest admit fixture is that WallReroute factory. `DispatcherAdmissionFixture` starts `PhoneHomeTestHost` and is the wrong fixture. | V-1..V-4, R-7

### Delivery inventory

No new session-input delivery. S1 does not change the brief, the queue, or the caller note. The changed path is the pre-claim fault record.

Producer: the tick catch, and only when the claim has not committed. Destination: one `AgentTaskAdmissionRetries` row, then a later due tick's claim. Persistence: that row's insert. Recovery: the next tick whose clock is at or past `NextAttemptAt`. Receipt for V-1 and V-2 is the task row at `Dispatched` with one non-null `AgentSessionId`. Receipt for V-3 and V-4 is the task row at `Failed` whose `FailureReason` contains `3 attempts`. A retry row, a tick result, or `StorageFailures` is not admission and is not exhaustion.

Substitute, declared: the SQLSTATE is `new PostgresException("injected", "ERROR", "ERROR", sqlState)`. The test does not exhaust `max_connections` and does not hold a row lock. The clock is the `TimeProvider` the dispatcher factory already takes. There is no phone-home process and no `UserPrompt` in the new class. R-7 keeps the real `55P03` lock and the one complete caller-note transcript.

Busy and already-eligible, for this recorder: the tick inside the backoff (the claim is not taken; `ClaimAttempts` stays 1) and the tick at `NextAttemptAt` (the claim proceeds). Crash and enqueue-failure of a caller note stay on R-7. The new class has no caller-note recipient.

### Proves it works now

New class `AdmissionClass53RetryTests` in `tests/Antiphon.Tests/Application`, `[Category("Integration")]`. Real Postgres is required because the claim and the retry row are durable. Acceptance is Native Linux on the portable lane. No `NativeLinuxOnly`, no `Unit`, no `Slow`. One decisive assertion per result. Reachability checks in the same method are not extra TUnit results.

Shared recipe: isolated schema, the WallReroute opus seed, a granted capacity wait, and `CreateGrantClockDispatcher(schema, time, interceptor)`. The interceptor and the dispatcher share that clock. Product backoff stays 5 seconds. The test advances the fake clock and never sleeps. Pre-claim fault: in `ReaderExecutingAsync`, when the transaction is open and the text contains `FOR UPDATE`, `"ConcurrencyToken"`, and `"Status"`, and a parameter equals the task id, increment `ClaimAttempts` and throw. Do not run `SET LOCAL lock_timeout`.

- V-1: `53300` once, then admitted. Variant `53300`. Layer: tick, retry row, due claim. Classification: Integration, portable, real Postgres. Reachability: first tick `ClaimAttempts == 1`, `Attempts == 1`, `TerminalReason` null, status Queued; the next tick without a clock advance leaves `ClaimAttempts` and `Attempts` at 1. Oracle: after the clock advances to `NextAttemptAt` and the interceptor is disarmed, `stored.Status.ShouldBe(AgentTaskStatus.Dispatched)`. | `Postgres_53300_retries_then_admits` | Red today at `retry.Attempts.ShouldBe(1)` (the row is written with `Attempts = 0` and the task becomes Failed).
- V-2: same recipe, variant `53400`. | `Postgres_53400_retries_then_admits` | Same red assertion.
- V-3: `53300` on three due ticks, interceptor stays armed. Advance `5 * attempt` seconds after attempts 1 and 2, the same steps as the `55P03` exhaustion witness. No competing lock, so the third fault can settle the row. Reachability: `Attempts` equals 1, then 2, then 3. Oracle: `failed.FailureReason.ShouldContain("3 attempts")` and status Failed. | `Postgres_53300_surfaces_after_three_attempts` | Red today at `retry.Attempts.ShouldBe(1)` on the first iteration.
- V-4: same recipe, variant `53400`. | `Postgres_53400_surfaces_after_three_attempts` | Same red assertion.

### Guards the regression

- R-1: variant `23505`, one tick. Oracle: `retry.Attempts.ShouldBe(0)`, status Failed, terminal reason contains `23505`. | `Postgres_23505_fails_on_the_first_fault` | Green today.
- R-2: variant `53200` (`out_of_memory`, class 53, not on the list), one tick. Oracle: `retry.Attempts.ShouldBe(0)`, status Failed, terminal reason contains `53200`. | `Postgres_53200_fails_on_the_first_fault` | Green today. This is the unknown SQLSTATE.
- R-3: variant `08006`, one tick. Oracle: `retry.Attempts.ShouldBe(1)`, `TerminalReason` null, status Queued. | `Postgres_08006_still_retries_once` | Green today. One code pins the `08` prefix.
- R-4: the seven named lock states, one result each: `55P03`, `40P01`, `40001`, `57014`, `57P01`, `57P02`, `57P03`. Same oracle as R-3. | `Named_lock_state_still_retries_once` | Green today. Seven executed results.
- R-5: `throw new TimeoutException("injected-timeout")` from the same pre-claim predicate. Oracle: `retry.Attempts.ShouldBe(1)`, status Queued, `TerminalReason` null. | `Timeout_exception_still_retries_once` | Green today. This is the non-Postgres arm at `AdmissionFaults.cs:27-29`. A `PostgresException` never reaches it.
- R-6: variant `53300` after the claim commits. The interceptor lets the claim `FOR UPDATE` run and sets `ClaimLockSeen`. On the later command whose text contains `AgentBundleAttachments`, it throws once and increments `Throws`. Oracle: `RetryInserts.ShouldBe(0)`, where `RetryInserts` counts `INSERT INTO "AgentTaskAdmissionRetries"`. Reachability: `Throws == 1`, status stays Dispatched, one `AgentSessionId`, and a second tick with the interceptor removed keeps that session and still inserts nothing. | `Postgres_53300_after_claim_commit_is_not_retried` | Green today. A stored-row count stays 0 even if the insert is issued, because the insert matches only a Queued row. The insert counter is the detector.
- R-7: the existing real `55P03` method. Oracle unchanged: three attempts, then Failed, and one complete UserPrompt. | `Database_retry_exhaustion_survives_restarts_and_delivers_one_complete_caller_note` | Green today. CP-2.

On the test-only commit, CP-1 executes 16: the four V methods fail, and the twelve R-1..R-6 results pass (R-4 contributes seven). Exit 1. CP-2 executes 1 and passes. A zero-test TRX is not a red witness. Fix a new method only when it does not compile or does not reach the assertion named above.

Payloads stay binding after Code: the SQLSTATE or exception type, the command-text predicate, `ClaimAttempts` / `RetryInserts` / `Throws`, and the decisive assertion line. Source inspection is not execution evidence.

### Guard inventory

- G-1: D-2, the literal `53300` is transient. | PC-1
- G-2: D-2, the literal `53400` is transient. | PC-2
- G-3: D-2, class 53 is those two literals; `53200` stays immediate. | PC-3
- G-4: the exhaustion arm still fires at `AdmissionDatabaseAttemptLimit` 3. | PC-4
- G-5: a database exception after `ClaimCommitted` does not run `RecordAdmissionStorageFailureAsync` (`AgentTaskDispatcher.cs:776`). | PC-5

R-1, R-3, R-4, R-5, and R-7 pin arms this slice does not edit. Mutants that delete the `08` prefix or one lock literal are outside the S1 mutation set. Justified zero additional positive controls. They are not unmapped guards.

### Positive controls

Post-land Mutation. One method filter each. Break, red, restore, green. Code runs V/R only. Review judges the pre-land tests.

- PC-1: break G-1 by deleting `or "53300"` and leaving `53400` and the existing codes. `Postgres_53300_retries_then_admits` red at `retry.Attempts.ShouldBe(1)`. Filter `/*/*/AdmissionClass53RetryTests/Postgres_53300_retries_then_admits`.
- PC-2: break G-2 by deleting `or "53400"`. `Postgres_53400_retries_then_admits` red at `retry.Attempts.ShouldBe(1)`. Filter `/*/*/AdmissionClass53RetryTests/Postgres_53400_retries_then_admits`.
- PC-3: break G-3 by adding `|| pg.SqlState.StartsWith("53", StringComparison.Ordinal)` beside the existing list. Leave `53300` and `53400` in place. `Postgres_53200_fails_on_the_first_fault` red at `retry.Attempts.ShouldBe(0)`. Filter `/*/*/AdmissionClass53RetryTests/Postgres_53200_fails_on_the_first_fault`.
- PC-4: break G-4 by deleting the CASE arm `WHEN retry."Attempts" + 1 >= {AdmissionDatabaseAttemptLimit} THEN {exhausted}`. The three `Attempts` checks still pass. `Postgres_53300_surfaces_after_three_attempts` red at `failed.FailureReason.ShouldContain("3 attempts")`. Filter `/*/*/AdmissionClass53RetryTests/Postgres_53300_surfaces_after_three_attempts`.
- PC-5: break G-5 by calling `RecordAdmissionStorageFailureAsync` for every database failure, including when `ClaimCommitted` is true. `Postgres_53300_after_claim_commit_is_not_retried` red at `RetryInserts.ShouldBe(0)`. Filter `/*/*/AdmissionClass53RetryTests/Postgres_53300_after_claim_commit_is_not_retried`.

### Out of scope

- S2, S3, and S4.
- Turning the post-claim database exception into a Failed event or a caller note. R-6 pins the absent retry insert. The task stays Dispatched.
- `ResiliencePredicateTests` and the read-resilience allowlist. `53400` stays off that list.
- A live `53300` from `max_connections`, a phone-home process, and a `UserPrompt` in the new class.
- `XX000` as its own result. `53200` is the unknown code that a class-53 widen fails.
- Run `9d694af1` and `C:\Antiphon\releases`.

### Existing tests affected

`AdmissionClass53RetryTests` (new) and `ReceiptFailureDeliveryTests` (R-7, one method). No migration, public DTO, route, operation label, remote script, or statement-budget edit. CARD-1782 `dispatcher-ref-only-composition` still owes `PhoneHomeRollingRunnerTests`, `RefOnlyProductionCompositionTests`, `DelegationTestServicesTests`, and `DelegationHarnessCensusTests` at Final, not in CP-1 or CP-2. `ResiliencePredicateTests` is not affected.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2145-s1/` | admission-class-53 | `/*/Antiphon.Tests.Application/AdmissionClass53RetryTests/*` | V-1, V-2, V-3, V-4, R-1, R-2, R-3, R-4, R-5, R-6 | 16 passed, 0 failed, 0 skipped | 16 | 15 |
| CP-2 | S1 | CP-1 | admission-55p03 | `/*/Antiphon.Tests.Application/ReceiptFailureDeliveryTests/Database_retry_exhaustion_survives_restarts_and_delivers_one_complete_caller_note` | R-7 | 1 passed, 0 failed, 0 skipped | 1 | 15 |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-c2145-s2/` | watchdog-fence | `/*/Antiphon.Tests.Application/DeliveryWatchdogConditionalFailTests/*` | lost attempt stays, current attempt still fails | 2 passed, 0 failed, 0 skipped | 2 | 8 |
| CP-4 | S3 | `tests/Antiphon.Tests -> bin-c2145-s3/` | handoff-deadline | `/*/Antiphon.Tests.Application/LaunchHandoffDeadlineTests/*` | stuck send returns the pass and keeps the claim | 1 passed, 0 failed, 0 skipped | 1 | 8 |
| CP-5 | S4 | `tests/Antiphon.Tests -> bin-c2145-s4/` | post-claim-note | `/*/Antiphon.Tests.Application/PostClaimCallerNoteTests/*` | crash before enqueue, one UserPrompt | 1 passed, 0 failed, 0 skipped | 1 | 12 |

The Expect column is the green run. The red commit's CP-1 expectation is 16 executed, 4 failed, 12 passed, 0 skipped. CP-2 is 1 passed on both commits. CP-2 reuses the CP-1 build. S1 runs CP-1 and CP-2 only.

### Cost

- Ordinary V/R floor for the S1 dispatch = 15 + 15 = 30 minutes. CP-3, CP-4, and CP-5 stay 8 + 8 + 12 = 28 for later dispatches. The full table sums to 58. These are provisional ceilings: no p95 was measured at this SHA, on this host, or under load. CP-1 uses 15 so the derived row kill stays at the 45-minute advisory (`3 * 15`). The plan's earlier CP-1 figure of 8 was for four results.
- Reusing CP-1 for CP-2 removes a second `Antiphon.Tests` build from the S1 dispatch. Build time was not measured here.
- PC floor (Mutation) = 5 cycles x 4 minutes provisional (one method red, restore, the same method green) = 20 minutes. Each filter is the method filter named above.
- S1 total = 30 + 20 = 50 minutes. An S1 run of CP-1 and CP-2 derives `max(30, 2 * 30 + 10)` = 70 minutes. The full five-row table derives `max(30, 2 * 58 + 10)` = 126 minutes. Do not set a lower `--total-timeout` than the rows actually launched.
- R10: each new result starts zero git, dotnet, shell, or phone-home processes. It takes one isolated schema from the shared `TestDbFixture` container. The seven lock-state arguments are seven schemas, one assertion per code. The fake clock keeps the 5-second backoff off the wall clock. No seam or budget gap to send back to Plan.

Handoff: guards=5, mapped=5, missing=0, duplicate PC maps=0; all PCs run; numeric Cost S1 ordinary 30, PC 20, total 50.
