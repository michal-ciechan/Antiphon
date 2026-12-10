# CARD-2400: exit-watcher false Exited and brief-recovery leak

Task: Plan `1cf592ba`. Branch base: `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`.
`origin/master` at plan time: `568ef96c3480a748dbc1275783bf9e7ac9f4e2fa`.
Evidence: diagnosis `93029717` (Grok launches) and diagnosis `389765ed` (Claude launches, session `5b3bb90d-9451-4d6e-94f5-4a24374aa1c3`, ended 2026-12-10T11:50:13Z).
Line numbers below are that base. Code re-reads the named methods if the line moves.

Four slices, in incident order. The closed verification roster is `## Verification design` below. It does not replace the decisions above.

## Decisions

D-1. A failed `GET /sessions/<id>` in `RunnerTerminalSession.WaitForExitAsync` does not complete the exit signal. The watcher logs and keeps polling. It completes only when the runner reports `Status == "Exited"` (the existing generation check stays), when the accepted generation changes, or when this watcher's cancellation token is cancelled. Reason: diagnosis `389765ed` killed two healthy Claude launches (08:27:18.054Z and 11:20:33.394Z) because the bare `catch` at lines 493-497 treats every exception as exit, and `ClaudeStartupReadiness.cs` line 108 then returns `Exited`. The same catch is what killed the Grok launches in `93029717` at 07:47:26Z. Rejected: treat only the 32-permit rejection as non-exit. The brief says any failed read, including runner-down and 404.

D-2. On a read failure the delay backs off and then resets after a successful `Get`. Failure 1 waits 250 ms, then 500 ms, 1 s, 2 s, and 4 s from the fifth failure on. A successful poll stays at 250 ms so a real exit is still prompt. `TimeProvider.System` keeps `Task.Delay(span, ct)`. An injected clock uses `Task.Delay(span, time, ct)` for both the success poll and the failure backoff, so a test advances the clock instead of sleeping and `StopWatching` still cancels the delay. `Card1761RunnerReadPollTests` starts a session and then calls `StopWatching` (lines 263 and 412); that cancel must still complete the watcher. Rejected: sleep on the system clock inside the new unit test.

D-3. The watcher logs through an optional `ILogger?`. The first failure of a streak is Warning and includes the exception. Repeats are Debug. A null logger still backs off. The log does not include a response body. `RunnerTerminalSession`'s constructor gains that logger as a third optional parameter after `TimeProvider`, so `new RunnerTerminalSession(client)` and `new RunnerTerminalSession(client, time)` keep compiling. Pass the logger from `RunnerGrokAdapter` line 61, which already has one. Leave `RunnerClaudeAdapter.cs` unchanged (CARD-2402 owns that adapter and its dialog guard). Leave `RunnerCodexAdapter.cs` unchanged (its construction line sits on the `codex-real-cli-boot` impacted-classes glob). Leave `RunnerRawAdapter` and `RunnerOpenCodeAdapter` unchanged; they have no logger today. Claude, Codex, Raw, and OpenCode still pick up the behavior fix because they construct the same session type.

D-4. `RecoverRunningDispatchBriefAsync` disposes the attached adapter on every path that created one, exactly once, after ensure and flush. `DisposeAsync` on the runner adapters calls `StopWatching` only. It does not kill the process. The adapter is not registered: `AgentSessionRuntime.Register` is the test-adapter path, and the queue flush types through the runtime, not through this recovery instance. The comment at lines 1399-1400 is wrong and is replaced with that fact. A second `StopWatching` throws from the watcher `CancellationTokenSource`, so the existing catch at 1377-1397 must not dispose as well once a `finally` does. Rejected: register the adapter on the runtime. Nothing in production reads it after the flush.

D-5. `ClaudeReadinessResult.Ready` continues to include `NotAnswerable` (`ClaudeStartupReadiness.cs` lines 5-9 and the return at 83-86). `AgentSessionService` only sees `WaitForReadyAsync`'s bool, so a NotAnswerable recovery is the success path. Changing Ready to exclude NotAnswerable would fight CARD-2402's dialog handling. The integration witness uses the fake's default `ReadyResult = true` as that bool.

D-6. Both handoff producers share one process-local gate, `DispatchBriefRecoveryAdmission`, registered as a singleton beside `AgentSessionLaunchQueue` in `AntiphonComposition.cs` (after line 909). The key is `(sessionId, taskId, dispatchedAt)`. Spacing is 60 seconds. The cap is 3 handoffs that did not deliver input. The fourth does not call `ResumeInterrupted`. A delivered brief (`EnsureDispatchBriefAsync` reports `InputDelivered`, or `FlushIfIdleAsync` returns without throwing) clears the key. A null gate keeps today's unconditional handoff, so existing harnesses that `new` the dispatcher or the reconciler stay on current behavior. The gate uses the caller's `TimeProvider`. It is not stored, and there is no new `DelegationSettings` value, no migration, and no change to `SessionReconciliationSettings.IntervalMs` (15000) or `DelegationSettings.PollIntervalSeconds` (5) or `DeliveryFailTimeoutMinutes` (10). A process restart clears the cap; it also drops leaked watchers. Rejected: raise the reconciler interval for every session. Rejected: queue runner reads or raise `Resilience:Http:MaxConcurrentAttempts` (32, `QueueLimit` 0 in `ResiliencePipelineCache.LimiterFor`, lines 341-352). That changes admission for every HTTP read, and the leak refills any finite limit.

D-7. When the watchdog's gate returns capped, it calls the existing `HoldDispatchBriefRecoveryAsync` (Blocked, `DispatchBriefRecoveryHeldReason`, session stays Running, no kill). When the gate returns backoff, the watchdog returns true and does not hold and does not resume, so this tick does not fail the task. The reconciler, on backoff or cap, logs and continues. It does not Block. The delivery deadline stays the watchdog's job. Rejected: holding from the 15-second reconciler, which would Block a task the watchdog is still inside its 10-minute window to deliver.

D-8. Before either producer resumes, a Dispatched task whose role is `StandingSpecialistSeats.Role` (`AgentTaskRole.Check`) is canceled when its `SpecialistAttempt.TaskId` leads to a `SpecialistRequest.CheckedTaskId` whose task is `AgentTaskService.IsSettled` (Succeeded, Failed, or Canceled). The Check task gets `Status = Canceled`, `CompletedAt = now`, and a failure reason whose text says the checked subject is already settled and names that status. That reason is a new constant. It is not `DispatchBriefRecoveryHeldReason`. The attempt and, when it is the only open attempt on the request, the request complete with the existing `SpecialistAttemptOutcome.CallerCanceled` (value 17). Request status becomes `SpecialistRequestStatus.Canceled`. No new enum value and no migration. `ObserveAttempt` already refuses publication when the subject is settled; it does not cancel the Dispatched attempt. The specialist hosted service stamps `CallerPublishedAt` and does not cancel it either. Both producers must settle, because a watchdog-only cancel leaves the reconciler looping every 15 seconds. The predicate is role Check only. Seeded recovery tasks default to `AgentTaskRole.Custom` and stay on the recovery path. Rejected: a new `SpecialistAttemptOutcome` value. Rejected: editing `SessionMessageQueueService` (CARD-2399 owns the queued-message supersession around lines 2817-2853).

D-9. `GrokReadyWait` retries one snapshot fault inside the existing deadline, then continues the wait. A second fault, or a fault once the deadline is exhausted, still returns `SnapshotFailure`. The two fault sites share one retry flag: the `catch (Exception)` at lines 328-330, and the already-faulted completed read at lines 308-309. The exception is logged and then discarded from the public failure record. `GrokReadyWaitOptions` gains `Action<Exception>? OnSnapshotFault`. `RunnerGrokAdapter.WaitForStartupScreenAsync` sets it to Warning on the adapter logger, with the exception object and without the screen text. `GrokStartupFailure` stays a positional record with no `Exception` field, so its equality does not change. `StoreStartupCapture` stays the terminal-failure log. Timeouts (`GrokReadyMaxWaitMs` and the working ceiling) stay as they are. Rejected: dropping this slice. Diagnosis `93029717` recorded SnapshotFailure at 07:51:20Z, and slice 1 does not change `GrokReadyWait`. Rejected: putting the exception on `GrokStartupFailure`.

D-10. The Starting-resume success path (`ResumeInterruptedLaunchAsync`, lines 1089-1255) also leaves its adapter undisposed. That is one adapter per interrupted Starting row, not the 4 Hz leak. This card does not dispose it. `C1150_Running_cut_is_discovered_and_delivered_once` asserts `adapter.Disposed.ShouldBeFalse()` at `DelegationDispatchRecoveryBoundaryTests.RunningRecovery.cs` lines 40 and 75, and those assertions stay. The pre-attach flips assert `Disposed.ShouldBeFalse` at line 306, and those stay because they return before an adapter exists.

## Ground truth

| Assumption | What the code does | What this plan does |
|---|---|---|
| A failed runner read means the process exited | `WaitForExitAsync` lines 493-497 complete `Exited` with -1 on every exception. Line 108 of `ClaudeStartupReadiness` maps a completed exit task to `Exited`, and `AgentNotReadyException` kills the launch | Slice 1. Complete only on Exited, generation change, or this watcher's cancel |
| The 11:00Z hour had no read-limit lines | The text `The read attempt limit was reached.` is on the exception line, which has no timestamp. Counted by the preceding timestamp in `389765ed`: 06Z 8, 07Z 15, 08Z 42, 09Z 24, 10Z 56, 11Z 61 | Record the correction. Do not change the limiter |
| Queuing above 32 concurrent reads would clear the stall | `LimiterFor` uses `PermitLimit` 32 and `QueueLimit` 0. `AdmittedReadHandler` throws `HttpRequestException("The read attempt limit was reached.")`. `appsettings.json` `Resilience:Http:MaxConcurrentAttempts` is 32 | Leave the limiter. Slices 1 and 2 stop the false exit and the leak that keeps the permits full |
| A successful running recovery keeps a registered adapter whose dispose would drop the process | Nothing registers that adapter. `DisposeAsync` is `StopWatching` only. The flush uses the runtime. The comment at 1399-1400 describes a registration that does not happen | Slice 2 disposes once on that success path |
| NotAnswerable is a failed launch | `Ready` is true for `NotAnswerable`. The service cannot tell them apart. `389765ed` counted 100-190 "not auto-answerable" lines an hour on the stuck Choice modal | Leave the Ready mapping. Slice 2 treats that bool as the leak path |
| Only the delivery watchdog re-enters brief recovery | `TryDeferRecoverableDispatchDebtAsync` lines 3052-3069 resume and return true without a cap. `ResumeInterruptedLaunchesAsync` lines 413-422 resume every reconciler pass (`IntervalMs` 15000). `389765ed` counted 35-78 handoffs an hour from both | Slice 3's one gate covers both |
| A Check whose subject is already finished will stop being recovered | `IsSettled` is Succeeded, Failed, or Canceled. Publication is suppressed. The Dispatched Check task is not canceled. Queue supersession of an already-queued Check message is CARD-2399 | Slice 3 cancels that Check in both producers and completes the attempt with `CallerCanceled` |
| One snapshot exception fails a Grok launch, and the exception is visible | `GrokReadyWait` returns `SnapshotFailure` and drops the exception object. `OnFailure` logs outcome, screen, and elapsed, not the exception. `93029717` saw SnapshotFailure at 07:51:20Z | Slice 4 retries once inside the current deadline and logs the exception |
| Runner placement can be read from the live server | `GET /api/runner-defaults` and `GET /api/session-runners` on `127.0.0.1:17202` failed from this mirror (curl exit 7, HTTP 000) | Omit `--runner` and `--platform`. Card platform is already Any. Checkpoints name the Linux runner-mirror lane |

`389765ed` also recorded the stuck session's slow `GET` counts: 781, 631, 915, 273, 2231, 2770 for 06Z through 11Z, and 27-48 "could not attach" lines an hour. The two killed Claude runner sessions were `KilledByRequest` after 9 s (`418f6b08`) and 11 s (`c06cdde9`), with a normal banner and dialog kind None. Remote runners use `RunnerScopedSessionRunnerClient` and do not share the desktop runner's 32-permit limiter. Cancelling the live Check is an operator choice and is not work this card does. Do not restart the server or the runners. Activation is a server restart on the rc line.

## Architecture

Slices 1, 2, and 4 are local. The preserved behavior is: the watcher still completes on a real Exited status, a generation change, and cancellation; dispose still does not kill; a snapshot fault that lasts to the deadline is still `SnapshotFailure`.

Slice 3 adds one shared seam, `DispatchBriefRecoveryAdmission`. Deletion test: without it the watchdog (`PollIntervalSeconds` 5, after `DeliveryFailTimeoutMinutes` 10) and the reconciler (`IntervalMs` 15000) would each keep a counter, and the cap would drift. The contract that keeps the seam is one process-local key for both producers. The Check cancel is one static helper, `SettledSubjectCheck.TryCancelAsync(AppDbContext, ...)`, called from the dispatcher (it already has `_db`) and from a new one-line `ISessionReconciliationStore` method implemented by `SessionReconciliationStore`. Deletion test: a copied cancel would let one producer resume a Check the other had already canceled. The policy-test fake of `ISessionReconciliationStore` in `SessionReconciliationPolicyTests` returns false from the new method. No other new shared seam.

## Slice 1 — exit watcher

Touch:

- `server/Infrastructure/Agents/SessionRunner/RunnerTerminalSession.cs` constructor (lines 25-29) and `WaitForExitAsync` (lines 463-512). Keep the generation-mismatch returns (470-476 and 480-486) and the `Status == "Exited"` completion (478-490). Replace the bare `catch` (493-497). An `OperationCanceledException` completes with -1 only when `ct.IsCancellationRequested`. Every other exception logs, increments the streak, and backs off (D-2). The delay-cancel and loop-exit completions at 499-511 stay, and they observe the same token.
- `server/Infrastructure/Agents/SessionRunner/RunnerGrokAdapter.cs` line 61: pass the existing logger into `RunnerTerminalSession`.

Leave unchanged:

- `RunnerClaudeAdapter.cs`, including its `new RunnerTerminalSession(client)` at line 36, `DisposeAsync` at 254-258, and any dialog or bypass-permissions guard (CARD-2402).
- `src/Antiphon.Server.Codex/RunnerCodexAdapter.cs` line 39.
- `RunnerRawAdapter.cs` line 20 and `RunnerOpenCodeAdapter.cs` line 19.
- `ClaudeStartupReadiness.cs`.
- `ResiliencePipelineCache.cs`, `AdmittedReadHandler.cs`, and `server/appsettings.json`.
- `PollDelayAsync` (lines 517-520). That 50 ms delay is the snapshot poll, not the exit watcher.

Red witness, committed before the production change: new parameterless method `C2400_Read_fault_does_not_complete_the_exit_watcher` on `RunnerTerminalSessionGenerationTests` (`tests/Antiphon.Server.Runners.Tests`, namespace `Antiphon.Tests.Agents`, category Unit). A client whose `GetAsync` throws `HttpRequestException("The read attempt limit was reached.")` must leave `session.Exited.IsCompleted` false. That assertion fails today because the bare catch completes it. The same method then returns `Status == "Exited"` and asserts the watcher completes with that exit, advances a generation and asserts completion, and cancels the watcher and asserts completion. `GetCalls` keep increasing across the fault streak. A capturing logger sees one Warning that contains the exception message and does not contain a sentinel that was never part of the exception. The test injects a `TimeProvider` and advances it. It does not sleep the backoff.

These existing tests stay green and are not extra checkpoint rows: `An_exit_waiter_finishes_as_superseded_when_GET_names_another_generation`, `A_disposed_adapter_stops_its_exit_watcher` (five argument rows), `RunnerTerminalSessionInputEncodingTests`, and `Card1761RunnerReadPollTests`.

## Slice 2 — dispose the running-recovery adapter

Touch only the body of `RecoverRunningDispatchBriefAsync` in `server/Application/Services/AgentSessionService.cs` (lines 1305-1435). After `adapter` is assigned (line 1365), one `finally` disposes it once, after `EnsureDispatchBriefAsync` and `FlushIfIdleAsync`. The catch at 1377-1397 logs and returns without a second dispose. Returns at 1408, 1420, and the end of the method are inside that `finally`. Returns before the adapter exists (1308-1360) do not dispose.

Leave unchanged:

- `ResumeInterruptedLaunchAsync` lines 1049-1255 (D-10).
- `ClaudeStartupReadiness.cs`.
- `FakeAgentProtocolAdapter.DisposeAsync`. It sets `Disposed` and appends `"Dispose"`. It does not complete `Exited`, and `SendInputAsync` does not consult `Disposed`. Do not change that shared fake. Do not host a real `RunnerClaudeAdapter` in the Postgres fixture.

Red witness, committed before the production change: new method `C2400_NotAnswerable_recovery_leaves_no_exit_watcher` on the `RunningRecovery` partial of `DelegationDispatchRecoveryBoundaryTests` (category Integration, not Slow). Reuse `OpenRecoveryAsync` and `WirePrompt`. `ReadyResult` stays true, which is the service's view of NotAnswerable. After a Running recovery that delivers, `adapter.Disposed.ShouldBeTrue("recoverySuccessDisposes")` fails today. Also assert `KillCount == 0`, runner kill count 0, and the session still Running. Do not assert `Exited.IsCompleted` on the fake. The real watcher stop stays the existing `A_disposed_adapter_stops_its_exit_watcher`. Do not flip the `Disposed.ShouldBeFalse` assertions at RunningRecovery.cs lines 40, 75, or 306.

## Slice 3 — shared handoff gate and settled Check

New files:

- `server/Application/Services/DispatchBriefRecoveryAdmission.cs`. Constants `MinimumSpacing = 60s` and `UndeliveredHandoffCap = 3`. `Decide(sessionId, taskId, dispatchedAt, utcNow)` returns Admit, Backoff, or Capped. `RecordDelivered` removes the key. Public admit count is for the witness. The dictionary is the singleton's own state.
- `server/Application/Services/SettledSubjectCheck.cs`. `TryCancelAsync` as D-8. Reason constant text contains `checked subject is already settled`.

Touch:

- `server/Composition/AntiphonComposition.cs` after the `AddSingleton<AgentSessionLaunchQueue>()` at line 909: `AddSingleton<DispatchBriefRecoveryAdmission>()`.
- `AgentTaskDispatcher` constructor: optional `DispatchBriefRecoveryAdmission? admission = null` after the existing last optional parameter (line 243). Null means Admit. In `TryDeferRecoverableDispatchDebtAsync`, only the handoff block at lines 3052-3069 changes: cancel a settled-subject Check first and return true without resuming; then ask the gate; Backoff returns true; Capped calls `HoldDispatchBriefRecoveryAsync`; Admit keeps the current `ResumeInterrupted` and `WaitForIdleAsync(30s)` block. Put any new private method immediately after this method (it ends at line 3076).
- `SessionReconciliationService` constructor: the same optional parameter after line 81. In `ResumeInterruptedLaunchesAsync`, only the handoff at lines 413-422 changes, in the same order. Capped and Backoff log and `continue`. They do not hold.
- `ISessionReconciliationStore`: one method that forwards to `SettledSubjectCheck.TryCancelAsync`. `SessionReconciliationStore` implements it. The fake store in `SessionReconciliationPolicyTests` returns false.
- `AgentSessionService` constructor: optional `DispatchBriefRecoveryAdmission? admission = null` after line 105. After a successful ensure with `InputDelivered`, or a flush that does not throw, call `RecordDelivered`. A null gate skips that call. Direct `ResumeInterruptedLaunchAsync` from older tests therefore does not count handoffs, because the count lives in the producers.

Leave unchanged:

- `AgentTaskDispatcher.cs` Working `withholdKill = true` at lines 2873-2881 (the brief's 2888 neighborhood).
- `DelayBeforeArm2ConditionalWriteAsync` at line 4403.
- `TryFailArm2ConditionalAsync` at line 8504.
- `PlaceOnStandingAgentAsync` through its `return ReuseOutcome.Reused` at lines 9387-9519.
- `SessionMessageQueueService*.cs` (CARD-2399).
- `SpecialistAttemptOutcome.cs` and `SpecialistRequestHostedService`.
- `HoldDispatchBriefRecoveryAsync` (lines 3183-3259) except as the existing method the cap calls.
- `DelegationSettings` and `SessionReconciliationSettings`.

`OpenSweep` (`DelegationDispatchRecoveryBoundaryTests.AbsentLaunch.cs` line 564) and `SessionReconciliationServiceTests.BuildService` (line 2431) gain an optional admission argument defaulting to null. Existing callers stay on unconditional resume. The new cap witness passes one shared instance and the `FakeTimeProvider` OpenSweep already accepts. The red commit asserts against current signatures, so it does not name the new type. The fix commit wires that optional argument and updates the same test method to pass the instance. Registering the gate inside `OpenSweep` for every caller would cap existing multi-sweep tests; do not do that.

Red witnesses, committed before the production change, both on `DelegationDispatchRecoveryBoundaryTests` (Integration, not Slow; do not use `AgentTaskDeliveryWatchdogTests`, which is also Slow):

- `C2400_Recovery_handoff_backs_off_and_caps`. A Running session, Dispatched task older than `DeliveryFailTimeoutMinutes`, runner listing Eligible (Running, matching generation, no pending), brief still unattempted (do not write a UserPrompt). Four `NeverStartedAsync` sweeps with the fake clock advanced by at least 61 seconds between them. Today the task stays Dispatched, so `Status.ShouldBe(AgentTaskStatus.Blocked)` fails. After the fix the fourth sweep does not resume, `FailureReason` is `DispatchBriefRecoveryHeldReason`, the session stays Running, and kill count stays 0. The admission's admit count is 3. A following reconciler `ScanAsync` on that same capped instance does not resume and does not Block a task the watchdog has not capped; once the watchdog has capped it, the reconciler leaves the Blocked row alone. `RecordDelivered` on that key lets a later sweep admit again. No real 60-second sleep.
- `C2400_Settled_subject_check_is_not_recovered`. One method, no `[Arguments]`. A Role Check task whose subject is Succeeded, and the same method repeats the setup for Failed and for Canceled. The sweep cancels the Check, does not attach (`Attached` is false; today recovery attaches, so this fails), and sets the attempt outcome to `CallerCanceled`. Session stays Running. Kill count stays 0. Drive it through the same `NeverStartedAsync` helper and through one reconciler `ScanAsync`, because a watchdog-only cancel leaves the 15-second loop.

## Slice 4 — one Grok snapshot retry

Touch:

- `src/Antiphon.Agents.Pty/GrokStartupReadiness.cs` `GrokReadyWait.WaitAsync` fault sites at lines 308-309 and 328-330, and `GrokReadyWaitOptions` (lines 179-196) with `OnSnapshotFault`.
- `server/Infrastructure/Agents/SessionRunner/RunnerGrokAdapter.cs` `WaitForStartupScreenAsync` (lines 189-221), setting `OnSnapshotFault`. Do not change `StoreStartupCapture` (line 383) except that it must still omit screen text.

Leave `GrokStartupFailure` (lines 171-177) and the ready-wait durations unchanged.

The existing block in `RunnerGrokAdapterReadyTests.Timeout_captures_last_frame_and_io_failure_preserves_failure` (lines 815-828) throws on the second read and asserts `SnapshotFailure` and `snapshotFailureReady == false`. A one-fault retry makes that second throw the retried fault and a later read returns the Ready frame, so the fix commit retargets that block to throw on every read and to advance `failureClock` through the 5-second deadline. `SnapshotFailure` and `ShouldBeFalse` stay. `logSecretSentinel` (lines 786 and 798) stays absent from logs.

Red witness, committed before the production change: new parameterless method `C2400_One_snapshot_fault_still_reaches_Ready` on `RunnerGrokAdapterReadyTests` (category Unit, in `tests/Antiphon.Tests`). First snapshot throws `IOException` with a fixed message, the next snapshot returns a Ready frame. `ready.ShouldBeTrue("oneSnapshotFault")` fails today. The same method asserts the logger contains that exception message and does not contain the screen sentinel. Copy the existing `PollGateClock` `PollInstalled` / `Advance` pattern so a retry cannot hang. Do not sleep the deadline on this success path.

## Performance budget

Standards: `docs/test-performance-standards.md` R1-R5 and `docs/testing-and-build.md` (checkpoint manifest, CARD-0585 / CARD-0617 / CARD-1720).

Durations below are provisional. This plan did not measure a p95. The importer's `max(15, 3 * EstimatedMinutes)` row timeout is that tool's floor, not an R5 budget of about 2x p95. Do not set `totalTimeoutMinutes` or `totalTimeoutOverrideReason`. A row whose wall exceeds 30 minutes triggers a Debug task (R1) instead of a raised estimate. The collection sample is the first green checkpoint receipt for each row (per-test duration, row wall, slot wait). That sample belongs to CARD-2400's Code receipts.

Phases, recorded by the checkpoint receipt and unknown until then: slot wait, build, discovery, test body, teardown. CP-2 and CP-3 also pay one shared Postgres container start per process (existing `TestDbFixture` / schema cache, R3). They do not start that container per test, and they do not start AppHost or the production runner. CP-1 and CP-4 do not need a database of their own; if the `Antiphon.Tests` assembly fixture still starts one for CP-4, record that phase rather than adding a second container. No real 60-second or 250-millisecond sleeps in the new methods: injected clocks only.

Code floor is the sum of `EstimatedMinutes`: 3 + 8 + 8 + 4 = 23 minutes, provisional. Each slice run is one row. A whole-table run derives its total from `max(30, 2 * 23 + 10)` = 56 minutes; do not set a lower explicit total. Do not run the ~25.5 minute `Antiphon.Tests` assembly. Do not co-schedule `Antiphon.Agents.Pty.Tests`.

Mutation floor is separate and also provisional: about 2 minutes per positive control after one build of the owning project, about 16 minutes for the eight controls. Not measured. Not run in this Plan task.

## Checkpoints

Closed list. One row per slice. The red witness is committed first and fails the named assertion. The fix commit reruns the same row. `Serial` true keeps each row alone, including its build. Custom output paths end with a forward slash. Lane: Linux runner mirror. These commands do not pass `--runner` or `--platform`.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Server.Runners.Tests -> bin-c2400-s1/` | exit-watcher | `/*/*/RunnerTerminalSessionGenerationTests/C2400_Read_fault_does_not_complete_the_exit_watcher` | V-1, R-1, R-2, R-3 | C2400_Read_fault_does_not_complete_the_exit_watcher, 0 failed | 1 | 3 | true |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2400-s2/` | recovery-dispose | `/*/*/DelegationDispatchRecoveryBoundaryTests/C2400_NotAnswerable_recovery_leaves_no_exit_watcher` | V-2, R-4 | C2400_NotAnswerable_recovery_leaves_no_exit_watcher, 0 failed | 1 | 8 | true |
| CP-3 | S3 | `tests/Antiphon.Tests -> bin-c2400-s3/` | recovery-cap | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C2400_Recovery_handoff_backs_off_and_caps*)\|(C2400_Settled_subject_check_is_not_recovered*)` | V-3, V-4, R-5, R-6 | both methods, 0 failed | 2 | 8 | true |
| CP-4 | S4 | `tests/Antiphon.Tests -> bin-c2400-s4/` | grok-snapshot | `/*/*/RunnerGrokAdapterReadyTests/C2400_One_snapshot_fault_still_reaches_Ready` | V-5, R-7, R-8 | C2400_One_snapshot_fault_still_reaches_Ready, 0 failed | 1 | 4 | true |

CP-3 cannot reuse CP-2's build: `After` differs. The method-segment OR uses a trailing `*` on every operand. The two names do not suffix-match each other, and no current test method uses either prefix. No `[Arguments]` on these methods, so Min is the method count. CP-3's class timeout attribute is the existing 90 seconds; the new methods must finish under it by advancing a fake clock.

Red assertions, which fail on this base before the matching slice:

- CP-1: `session.Exited.IsCompleted.ShouldBeFalse(...)` after a throwing `Get`.
- CP-2: `adapter.Disposed.ShouldBeTrue("recoverySuccessDisposes")`.
- CP-3 cap: `Status.ShouldBe(AgentTaskStatus.Blocked)` (today the task stays Dispatched).
- CP-3 check: the Check task's `Status.ShouldBe(AgentTaskStatus.Canceled)` and `adapter.Attached.ShouldBeFalse` (today recovery attaches and leaves the task Dispatched).
- CP-4: `ready.ShouldBeTrue("oneSnapshotFault")`.

Build and test drivers other than these rows go through `scripts/antiphon build-slot`. A checkpoint row takes its own slot. Run each committed slice with `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-10-card-2400-exit-watcher-brief-recovery-plan.md --expected-source-sha <full HEAD> --rows CP-n`. Native default output for any direct build. Do not pass `-o`, `--output`, or `OutputPath` on a direct build.

## Mutation pack

Pending. SourceLanding runs them method-scoped. A zero-test result or a build error is not red. Filter shape: `--treenode-filter "/*/*/ClassName/ExactTestMethod"`.

- PC-1 (S1): restore the bare catch so a read fault completes `Exited`. Detecting: `C2400_Read_fault_does_not_complete_the_exit_watcher`.
- PC-2 (S1): ignore `Status == "Exited"` and keep polling. Same detecting method. The later exit assertion fails.
- PC-3 (S1): a generation change no longer completes the watcher. Same detecting method. The generation assertion fails.
- PC-4 (S2): skip the success-path dispose. Detecting: `C2400_NotAnswerable_recovery_leaves_no_exit_watcher` (`Disposed` stays false).
- PC-5 (S3): the gate always admits. Detecting: `C2400_Recovery_handoff_backs_off_and_caps` (the fourth sweep is not Blocked).
- PC-6 (S3): skip the settled-subject cancel. Detecting: `C2400_Settled_subject_check_is_not_recovered` (stays Dispatched and attaches).
- PC-7 (S4): the first snapshot exception returns `SnapshotFailure` again. Detecting: `C2400_One_snapshot_fault_still_reaches_Ready` (`oneSnapshotFault` fails).
- PC-8 (S4): drop `OnSnapshotFault`'s log. Same detecting method. Ready stays true and the logger assertion fails.

## Existing tests and CARD-1782

This plan does not change a migration, a public DTO, a route, an operation label, a remote script, or a statement budget. CARD-1782 for this Plan: none.

`tests/impacted-classes.json` matches `AgentTaskDispatcher.cs` (land-notification and dispatcher-ref-only rows) and `RunnerTerminalSession.cs` (`Card1761RunnerReadPollTests`). Code runs `scripts/antiphon impacted-classes --range <base>..HEAD` and reports the match. Those classes are not added to the checkpoint table. Ordinary Code scope is CP-1 through CP-4.

## Platform and sessions that wait for input

Card platform is already Any. This plan does not pin a host and does not embed a fleet location. Checkpoint lane is the Linux runner mirror this task is assigned to.

This plan does not add or change a session that waits for input. No new release rule.

## Verification design

Appended by TestDesign `a12ee8e2` on `feat/card-task-a12ee8e2`. The fix design above is unchanged. Diagnosis `389765ed` was read: Succeeded, session `5b3bb90d-9451-4d6e-94f5-4a24374aa1c3` ended 2026-12-10T11:50:13Z. It confirms the two Claude kills (`418f6b08` at 9 s, `c06cdde9` at 11 s) and the success-path adapter leak at `AgentSessionService.cs:1399`. It says slice 1 alone stops the false-Exited kills, and that a leaked watcher dies only when a later read fails. Slice 1 removes that death, so slice 1 without slice 2 leaves the leaked watcher polling. Ship S1+S2 as the first Code task. This TestDesign ran zero builds, zero tests, and zero positive controls. Head mode, `--expected-source-sha` the commit under test. Payloads below are unbound until Code writes the methods: binding required after Code.

### Inspection

- `WaitForExitAsync` (`RunnerTerminalSession.cs:463-512`) completes `Exited` from the bare `catch` at 493-497 on every exception, then polls with `Task.Delay(250, ct)` at 499-501. That delay ignores `_time`. `PollDelayAsync` (517-520) is the 50 ms snapshot poll and already takes the clock. `StopWatching` (461) is `_watcher.Cancel()` only. A second `Cancel()` returns; it does not throw (probed: `second-cancel=ok`). The plan's "second StopWatching throws" sentence is not what this runtime does. | V-1, R-1, R-2, R-3, G-1..G-4
- `ClaudeStartupReadiness.cs:34-39` cancels the startup budget when `exited` completes. Line 108 then returns `Exited` only inside the `OperationCanceledException` catch when `exited.IsCompleted`. `Ready` at lines 5-9 still includes `NotAnswerable`. This card does not edit that file. | exclusion
- `RecoverRunningDispatchBriefAsync` (`AgentSessionService.cs:1305-1435`) disposes in the catch at 1382-1393 and does not dispose after the success comment at 1399-1400. `ResumeInterruptedLaunchAsync` (1049-1071) calls this method for `Running` and returns. The Starting path (1074-1255) is D-10 and stays undisposed. `FakeAgentProtocolAdapter.DisposeAsync` sets `Disposed` and appends `"Dispose"` and does not throw on a second call. | V-2, R-4, G-5, G-6
- `TryDeferRecoverableDispatchDebtAsync` (`AgentTaskDispatcher.cs:3052-3069`) calls `ResumeInterrupted` and `WaitForIdleAsync(TimeSpan.FromSeconds(30), ct)`. That overload uses `TimeProvider.System` (`AgentSessionLaunchQueue.cs:251-252`). `OpenSweep` does not register `AgentSessionService`, so the resume task faults at resolve and idle returns without the 30 s wait. `HoldDispatchBriefRecoveryAsync` (3183-3218) sets `Blocked` and `DispatchBriefRecoveryHeldReason`. `FailNeverStartedAsync` (2567-2578) selects only `Dispatched` rows older than `DeliveryFailTimeoutMinutes`. `UtcNow` is `_timeProvider` (10435). | V-3, R-5, G-7, G-9, G-10, G-14
- `ResumeInterruptedLaunchesAsync` (`SessionReconciliationService.cs:413-422`) resumes every eligible row. `BuildService` (`SessionReconciliationServiceTests.cs:2431-2478`) constructs the service and does not take an admission. The policy fake is `SessionReconciliationPolicyTests.Store` (122). `ISessionReconciliationStore` has no cancel method. `IsSettled` (`AgentTaskService.cs:5003-5004`) is Succeeded, Failed, or Canceled. `StandingSpecialistSeats.Role` is `AgentTaskRole.Check`. `SeedCurrentAsync` sets `Role = Custom`. | V-4, R-6, G-8, G-15
- `GrokReadyWait.WaitAsync` returns `SnapshotFailure` from the catch at `GrokStartupReadiness.cs:328-330` and from the already-faulted completed read at 308-309. `GrokReadyWaitOptions` (179-196) has no `OnSnapshotFault`. `RunnerGrokAdapter` line 61 constructs `RunnerTerminalSession(client)` and does not pass `_logger`. `WaitForStartupScreenAsync` (189-221) does not set a fault callback. `TestLogger.Log` (`RunnerGrokAdapterReadyTests.cs:1036-1038`) appends `exception?.Message`. `PollGateClock` (957-998) signals delays of 1 ms or 50 ms. | V-5, R-7, R-8, G-11..G-13
- Changed tests and nearest fixtures read: `RunnerTerminalSessionGenerationTests` (`RecordingClient`, `Spec`, `GetCalls`); `Card1761RunnerReadPollTests` (`PollStepTimeProvider`, `StopWatching` at 263 and 412); `DelegationDispatchRecoveryBoundaryTests.RunningRecovery` (`OpenRecoveryAsync`, `WirePrompt`, `DiscoverAsync`, `C1150_Running_cut_is_discovered_and_delivered_once` lines 40, 75, 88-95); `AbsentLaunch.OpenSweep` and `CountingRunner.Lists`; `Watchdog.AgeDispatchAsync`; `RunnerGrokAdapterReadyTests.Timeout_captures_last_frame_and_io_failure_preserves_failure` (815-828) and `PollGateClock`. Class timeout on the recovery boundary is `[Timeout(90_000)]`. `LoadWallCap` is 30 s. | all new methods

### Touch and avoid

Touch only the ranges in the slice sections above. S1 also adds the optional third constructor parameter `ILogger? logger = null` after `TimeProvider`, stored and unused until the green commit, because the witness passes a logger and the current constructor is `(client, time)`.

Avoid, and do not let a formatting edit land inside them:

- `RunnerClaudeAdapter.cs`, including `new RunnerTerminalSession(client)` at 36 and `DisposeAsync` at 254-258 (CARD-2402).
- `src/Antiphon.Server.Codex/RunnerCodexAdapter.cs` line 39, `RunnerRawAdapter.cs` line 20, `RunnerOpenCodeAdapter.cs` line 19.
- `ClaudeStartupReadiness.cs`. `ResiliencePipelineCache.LimiterFor` (341-352), `AdmittedReadHandler`, and `Resilience:Http:MaxConcurrentAttempts` 32.
- `PollDelayAsync` (517-520). `ResumeInterruptedLaunchAsync` (1049-1255) except the existing call into running recovery.
- `FakeAgentProtocolAdapter.DisposeAsync`.
- CARD-2145 S3 on `AgentTaskDispatcher.cs`: `withholdKill` 2873-2881 (the 2888 neighborhood), `DelayBeforeArm2ConditionalWriteAsync` 4396-4403, `TryFailArm2ConditionalAsync` 8501-8569.
- CARD-2291 `PlaceOnStandingAgentAsync` 9387-9519.
- `SessionMessageQueueService*.cs`, including 2817-2853 (CARD-2399).
- `SpecialistAttemptOutcome.cs`, `SpecialistRequestHostedService`, `HoldDispatchBriefRecoveryAsync` (3183-3259) except as the existing method the cap calls, `DelegationSettings`, `SessionReconciliationSettings`, `GrokStartupFailure` (171-177).

S3's dispatcher edit stays the handoff block at 3052-3069, plus one new private method immediately after 3076. `OpenSweep` and `BuildService` gain an optional admission argument that defaults to null. The red commit does not name `DispatchBriefRecoveryAdmission`. The fix commit passes one shared instance into those two helpers for the new methods only.

### Delivery inventory

No new session-input producer. S1 and S4 are in-process signals. S2's existing producer already types one brief. S3's new behavior is a decision not to hand off.

S1. Producer: `WaitForExitAsync`. Destination: the `Exited` task the adapter already exposes. Persistence: none. Recovery: the next poll. Receipt: `session.Exited` completed or not, plus `GetCalls`. No `UserPrompt`. The kill downstream of line 108 is not a recipient this test hosts. Declared substitute: the in-process task. A queue insert is not the receipt.

S2. Producer: `DiscoverAsync` → `ResumeInterrupted` → `RecoverRunningDispatchBriefAsync` → `EnsureDispatchBriefAsync` and `FlushIfIdleAsync`. Destination: the fake adapter's submit callback. Persistence: one `TranscriptEntries` row, `Kind = UserPrompt`. Recovery: the same discover on a still-Running session. Receipt: `PromptSubmissionMatch.IsCompleteIn(brief.Body, promptText)` is true, the text contains `DelegationReportFormatter.TaskMarker(taskId)`, and the count of `UserPrompt` rows is 1. `Disposed` is the leak witness, not the delivery receipt. No substitute.

S3 cap. Producer: `FailNeverStartedAsync` and `ScanAsync`. Destination: the admission decision, then either `ResumeInterrupted` or `HoldDispatchBriefRecoveryAsync`. Persistence: the `AgentTasks` row. Recovery: a later sweep after `RecordDelivered` clears the key. Receipt for the cap: status `Blocked`, `FailureReason` equal to `DispatchBriefRecoveryHeldReason`, session `Running`, kill count 0, and zero `UserPrompt` rows. The plan's unattempted brief means do not write a prompt. Declared substitute for "no handoff delivered": that zero-prompt row plus `CountingRunner.Lists` increasing, because `OpenSweep` has no adapter and must not gain `AgentSessionService` (a real resume can sit on the 30 s system-clock idle). A queued-message insert is not the receipt.

S3 check. Producer: both of those sweeps, through `SettledSubjectCheck.TryCancelAsync`. Destination: the Check task, its `SpecialistAttempt`, and, when that is the only open attempt, the `SpecialistRequest`. Persistence: those three rows. Recovery: none; a canceled Check is not resumed. Receipt: Check `Status = Canceled`, `CompletedAt` set, `FailureReason` contains `checked subject is already settled` and the subject status name, and is not `DispatchBriefRecoveryHeldReason`; attempt `Outcome = CallerCanceled` (17) and `CompletedAt` set; request `Status = Canceled` and `Outcome = CallerCanceled` when it was the only open attempt. `Attached` is false. Zero `UserPrompt` rows. Session stays `Running`. Kill count 0.

S4. Producer: `GrokReadyWait.WaitAsync` through `RunnerGrokAdapter.WaitForStartupScreenAsync`. Destination: the `bool` and the adapter logger. Persistence: none. Recovery: the single in-budget retry. Receipt: `ready` true, and `TestLogger.Messages` contains the `IOException` message and does not contain the screen sentinel. No `UserPrompt`. Declared substitute: the in-process bool and the logger list. `OnFailure`'s outcome line is not the fault receipt.

### Proves it works now

Classification for CP-1 and CP-4: `Unit`, portable, no `Slow`, no database. Classification for CP-2 and CP-3: `Integration`, not `Slow`, real Postgres, the class's existing 90 s timeout. No `[Arguments]`. One TUnit result per method. No wall sleep of 250 ms, 60 s, or the 5 s Grok deadline. Clocks only. A 5 s `WaitAsync` is the hang cap already used by `An_exit_waiter_finishes_as_superseded_when_GET_names_another_generation` and by `PollInstalled`.

V-1 | `RunnerTerminalSessionGenerationTests.C2400_Read_fault_does_not_complete_the_exit_watcher`. Recipe: `RecordingClient` whose `GetAsync` throws `new HttpRequestException("The read attempt limit was reached.")`, then later returns a scripted `SessionRunnerSessionDto`. Variant: the exception message does not contain `c2400-body-sentinel`. Case: one session, `StartAsync(Spec(...))`, injected clock, capturing `ILogger`. The red commit adds `ILogger? logger = null` as the third constructor parameter and does not change the catch. Oracle, and the first failing assertion on this base: `session.Exited.IsCompleted.ShouldBeFalse("readFault")`. Expected false. Actual true, because the catch at 493-497 completes the task before any delay. Reachability, green after the fix and not reached on this base: do not await a timer before that assertion. Use `Task.WhenAny(session.Exited, clock.FirstDelayRegistered)` with the 5 s hang cap. On this base `Exited` wins. After the fix the delay wins, `IsCompleted` is false, and the registered due times across five faults are 250 ms, 500 ms, 1 s, 2 s, then 4 s. `GetCalls` increases on each advance. The first log is Warning and contains `The read attempt limit was reached` and does not contain `c2400-body-sentinel`. A later fault in the same streak is Debug. A following `Get` that returns `Running` registers a 250 ms delay and leaves `Exited` incomplete. An `OperationCanceledException` thrown by `Get` while `ct.IsCancellationRequested` is false takes the same backoff and does not complete `Exited`. Layer: the watcher task.

R-1 | `RunnerTerminalSessionGenerationTests.C2400_Read_fault_does_not_complete_the_exit_watcher`. Same method, after the fault streak, the next `Get` returns `Status == "Exited"` and `ExitCode` 7. Advance the 250 ms poll. Oracle: the `Exited` result is 7, message realExit. On this base this line is not reached. A mutant that ignores `Status == "Exited"` fails here.

R-2 | `RunnerTerminalSessionGenerationTests.C2400_Read_fault_does_not_complete_the_exit_watcher`. Same method, a second session whose `Get` returns `Running` with a different `AcceptedStartedAt`. Oracle: `Exited` completes and the result is not 7, message generationCompletes. On this base the generation test's shape already completes; this copy is the checkpoint witness.

R-3 | `RunnerTerminalSessionGenerationTests.C2400_Read_fault_does_not_complete_the_exit_watcher`. Same method, a third session whose `Get` returns `Running`. When the poll delay is registered, call `StopWatching`. Oracle: `Exited` completes, message stopWatchingCompletes. On this base the real `Task.Delay(250, ct)` also completes on cancel, so this assertion is green today and is ordered after `readFault`.

V-2 | `DelegationDispatchRecoveryBoundaryTests.C2400_NotAnswerable_recovery_leaves_no_exit_watcher` on the `RunningRecovery` partial. Recipe: `SeedCurrentAsync` (already `Running`, `Role` Custom), `RecoveryRunner.AcceptedStartedAt = seeded.StartedAt`, `OpenRecoveryAsync`, `WirePrompt`, `SetTestAcceptedStartedAt`, `DiscoverAsync`. `ReadyResult` stays the fake default true, which is the service's view of `NotAnswerable`. Do not host `RunnerClaudeAdapter`. Case: one discover that delivers. Reachability, which passes on this base, comes first: one `UserPrompt`, `PromptSubmissionMatch.IsCompleteIn` true against the brief body, the marker present, `KillCount == 0` with message killCountStaysZero, `runner.Kills == 0`, session `Running`, task still `Dispatched`. Oracle, and the first failing assertion: `adapter.Disposed.ShouldBeTrue("recoverySuccessDisposes")`. Expected true. Actual false. Do not assert `Exited.IsCompleted` on the fake.

R-4 | `DelegationDispatchRecoveryBoundaryTests.C2400_NotAnswerable_recovery_leaves_no_exit_watcher`. Same method, a second arrangement whose listed status is not `Running`, so recovery returns before `Create`. Oracle: the call does not throw and `adapter.Disposed` stays false. Ordered after `recoverySuccessDisposes`, so this base does not reach it. The `Disposed.ShouldBeFalse` lines at `RunningRecovery.cs` 40, 75, and 306 stay in their own methods and are not a checkpoint row.

V-3 | `DelegationDispatchRecoveryBoundaryTests.C2400_Recovery_handoff_backs_off_and_caps`. Recipe: `SeedCurrentAsync`, `AgeDispatchAsync(..., 11)`, `CountingRunner` listing `Running` with the same generation and a null pending, no `UserPrompt` and no queued brief. Clock: `new FakeTimeProvider(DateTimeOffset.UtcNow)` passed to `OpenSweep`, matching `AgeDispatchAsync`'s wall clock. A year-2000 default clock never selects the row. Four `NeverStartedAsync` sweeps. Advance at least 61 s of that fake clock between the sweeps that are allowed to admit. Also one sweep 1 s after the first, with no further admit. The red commit calls `OpenSweep` with today's signature and does not name the gate. Oracle, and the first failing assertion on this base: after the fourth sweep, `task.Status.ShouldBe(AgentTaskStatus.Blocked)`, message fourthSweepBlocked. Expected `Blocked`. Actual `Dispatched`. Reachability that passes on this base, before that assertion: `NeverStartedAsync` returns 0, `runner.Lists` increased, `stopper.Killed` is empty, session stays `Running`, and after sweep 1 the status is still `Dispatched` (`customRoleStaysDispatched`). Green-commit lines, absent from the red commit because they name the new type: one shared `DispatchBriefRecoveryAdmission` on the sweep clock; admit count is 1 after the first sweep and still 1 after the +1 s sweep, message spacingStaysOne; admit count is 3 after three spaced sweeps and still 3 after the fourth; `FailureReason` is `DispatchBriefRecoveryHeldReason`. `RecordDelivered` is not observable on a `Blocked` row, because `FailNeverStartedAsync` selects only `Dispatched`. After the Blocked assertion, set that same task back to `Dispatched` with the same `DispatchedAt` and a null failure reason, sweep once, and the admit count stays 3. Then `RecordDelivered` for `(sessionId, taskId, dispatchedAt)`, sweep once, and the admit count is 4 while the status stays `Dispatched`. No 60 s wall sleep.

V-4 | `DelegationDispatchRecoveryBoundaryTests.C2400_Settled_subject_check_is_not_recovered`. One method. Recipe, repeated for subject status Succeeded, then Failed, then Canceled: `SeedCurrentAsync`, set the seeded task's `Role` to `AgentTaskRole.Check`, `AgeDispatchAsync(..., 11)`, add a subject `AgentTask` in that status, a `SpecialistRequest` with `CheckedTaskId` the subject, `Purpose = Check`, `Status = Running`, `Outcome` null, and one `SpecialistAttempt` with `TaskId` the Check, `Outcome` null, `CompletedAt` null. Required non-null fields from the entities: request `AgentId`, `CheckNumber`, `StartedAt`, `DeadlineAt`, `Title`, `Facts`; attempt `CandidateId`, `PhysicalAgentId`, `Ordinal`, `SessionId`, `SessionStartedAt`, `Fingerprint`, `CapabilityFingerprint`, `StartedAt`, `DeadlineAt`, `CostUsd`. Drive `NeverStartedAsync` on `OpenSweep` first, then a fresh seed through `OpenRecoveryAsync` and `DiscoverAsync` (`ScanAsync`). Oracle, and the first failing assertion on this base: the watchdog Check `Status.ShouldBe(AgentTaskStatus.Canceled)`, message settledCheckCanceled. Expected `Canceled`. Actual `Dispatched`. The reconciler assertion is next and is not reached on this base: `adapter.Attached.ShouldBeFalse`. Today `DiscoverAsync` attaches. Also, on the green path: `FailureReason` contains `checked subject is already settled` and the subject status word; attempt `Outcome` is `CallerCanceled`; the single-attempt request becomes `Canceled` with that outcome; session `Running`; kill count 0; zero `UserPrompt` rows.

R-5 | `DelegationDispatchRecoveryBoundaryTests.C2400_Recovery_handoff_backs_off_and_caps`. Inside V-3's method, on the shared gate. Before the fourth sweep, one `ScanAsync` from `BuildService` with that gate and the same clock, 1 s after an admit. Oracle: the task stays `Dispatched`, message reconcilerStaysDispatched, the admit count does not increase, and the reconciler does not call `HoldDispatchBriefRecoveryAsync`. After the watchdog has Blocked the row, another `ScanAsync` leaves `Blocked` and the held reason unchanged. These lines are in the fix commit. On this base the method fails at `Blocked` first.

R-6 | `DelegationDispatchRecoveryBoundaryTests.C2400_Settled_subject_check_is_not_recovered`. Inside V-4's method, one extra Succeeded subject whose request has two open attempts. Oracle: the swept attempt is `CallerCanceled` and the request stays `Running` with `Outcome` null, message requestStaysRunning. Ordered after the single-attempt `Canceled` assertion.

V-5 | `RunnerGrokAdapterReadyTests.C2400_One_snapshot_fault_still_reaches_Ready`. Recipe: `NewAdapter` with `settle: 0`, `max: 5000`, a `PollGateClock`, and `TestLogger`. The client throws `new IOException("c2400-snapshot-fault")` on the first `GetSnapshotAsync` and then returns `GrokStartupFixture.ReadyScreen()`. The screen contains `c2400-screen-sentinel` and the exception message does not. Case: `WhenAny(wait, clock.PollInstalled(1))` with the 5 s hang cap. On this base the wait completes false before a poll timer, because the catch at 328-330 returns immediately. Do not await `PollInstalled` first; that wait would time out and hide the assertion. Oracle, and the first failing assertion: `ready.ShouldBeTrue("oneSnapshotFault")`. Expected true. Actual false. Reachability after that, on the fixed code: the poll timer wins, `Advance` of that 50 ms delay runs, the Ready frame returns true, `logger` text contains `c2400-snapshot-fault` and does not contain `c2400-screen-sentinel`, message snapshotFaultLogged. The test does not set `OnSnapshotFault` itself. The adapter does, so dropping the adapter log fails the logger line while `ready` stays true.

R-7 | `RunnerGrokAdapterReadyTests.C2400_One_snapshot_fault_still_reaches_Ready`. Same method, a second `WaitAsync` whose snapshot throws `IOException` twice and then returns the Ready frame. `Settle` zero, `MaxWait` 5 s, `PollInterval` 1 ms, the same clock pattern. Oracle: `ready` is false and the outcome is `GrokStartupReason.SnapshotFailure`, message snapshotFailureStays. On this base the first throw already returns that outcome, so the assertion passes and is ordered after `oneSnapshotFault`.

R-8 | `RunnerGrokAdapterReadyTests.C2400_One_snapshot_fault_still_reaches_Ready`. Same method, a third `WaitAsync`. The first snapshot returns a non-ready frame. The clock then advances past `MaxWait` before the next read, and that read throws `IOException` once and would return Ready if retried. Oracle: `SnapshotFailure`, `ready` false, message deadlineExhausted. This is the deadline-exhausted arm, including the already-faulted completed read at 308-309. The fix commit also retargets `Timeout_captures_last_frame_and_io_failure_preserves_failure` (815-828) so every read throws and `failureClock` advances through the 5 s deadline. `snapshotFailureReady.ShouldBeFalse` and `logSecretSentinel` stay. That existing method is not a checkpoint row; R-8 in the new method is the ordinary witness.

### Guards the regression

- R-1: a real `Exited` status still completes the watcher with that exit code. | `C2400_Read_fault_does_not_complete_the_exit_watcher`
- R-2: a generation change still completes the watcher. | same method
- R-3: `StopWatching` still completes the watcher. | same method
- R-4: a return before the adapter exists does not dispose and does not throw. | `C2400_NotAnswerable_recovery_leaves_no_exit_watcher`
- R-5: the reconciler does not Block on backoff, and it leaves a watchdog hold alone. | `C2400_Recovery_handoff_backs_off_and_caps`
- R-6: a second open attempt keeps the request `Running`. | `C2400_Settled_subject_check_is_not_recovered`
- R-7: a second in-budget snapshot fault is still `SnapshotFailure`. | `C2400_One_snapshot_fault_still_reaches_Ready`
- R-8: a fault after the deadline is exhausted is still `SnapshotFailure`. | same method

### Guard inventory

| Guard | Plan invariant | Control |
|---|---|---|
| G-1 | D-1. A failed read, including `HttpRequestException` and an `OperationCanceledException` whose token is not this watcher, does not complete `Exited`. | PC-1 |
| G-2 | D-1. `Status == "Exited"` still completes the watcher with that exit code. | PC-2 |
| G-3 | D-1. An accepted-generation change still completes the watcher. | PC-3 |
| G-4 | D-1 and D-2. `StopWatching` still completes the watcher when the delay uses the injected clock. | PC-9 |
| G-5 | D-4. The running-recovery success path disposes the adapter once, after ensure and flush. | PC-4 |
| G-6 | D-4. That dispose does not kill. `KillCount` and `runner.Kills` stay 0. | PC-11 |
| G-7 | D-6 and D-7. The fourth undelivered handoff does not resume. The watchdog holds `Blocked` with `DispatchBriefRecoveryHeldReason`. | PC-5 |
| G-8 | D-8. A Check whose subject is settled is canceled `CallerCanceled` and is not attached. Both producers. | PC-6 |
| G-9 | D-6. A second handoff inside 60 s is backoff, not a second admit. | PC-10 |
| G-10 | D-7. The reconciler does not Block on backoff or on cap. | PC-12 |
| G-11 | D-9. One in-budget snapshot fault still reaches Ready. The catch at 328-330 and the in-budget completed read at 308-309 share one retry flag. | PC-7 |
| G-12 | D-9. That fault is logged with the exception, and the screen text is absent. | PC-8 |
| G-13 | D-9. A second in-budget fault, and a fault once the deadline is exhausted, stay `SnapshotFailure`. | PC-13 |
| G-14 | D-8. The cancel predicate is `Role == Check` only. A `Custom` recovery stays on the handoff path. | PC-14 |
| G-15 | D-8. When another attempt on the request is still open, the request stays open. | PC-15 |

15 guards, 15 controls, missing 0, no control mapped twice. The backoff schedule (250 ms, 500 ms, 1 s, 2 s, 4 s, and 250 ms after a good poll) is reachability inside V-1, not its own guard: a different delay does not restore the false `Exited` kill. The Warning log is the same. A second `StopWatching` is not a guard: `Cancel` is idempotent and the fake's second `DisposeAsync` stays `Disposed` true, so no assertion goes red. A null gate staying unconditional is not a control in this table: `OpenSweep` registers the gate only when the test passes one, which is what keeps the existing multi-sweep methods on today's resume. Justified zero additional controls.

### Positive controls

Post-land Mutation. Code runs V/R only. Review judges the pre-land tests. One method filter each. Break, red, restore, green. A zero-test result, a compile error, or a fixture error is not red. The Break cell is the mutation and is not a promise. The Filter cell is one literal method. The Red cell is the Shouldly message on the assertion that goes red; use that exact message in the method. Every other assertion in that method also takes its own message, so a later target has no unlabeled predecessor. These messages are unbound until Code writes the methods: binding required after Code. The mutation pack above is the sketch. This table is the closed map.

| PC | Break | Filter | Red |
|---|---|---|---|
| PC-1 | break G-1 by restoring the bare catch that completes Exited with -1 | `/*/*/RunnerTerminalSessionGenerationTests/C2400_Read_fault_does_not_complete_the_exit_watcher` | `readFault` |
| PC-2 | break G-2 by ignoring Status == Exited and continuing the poll | `/*/*/RunnerTerminalSessionGenerationTests/C2400_Read_fault_does_not_complete_the_exit_watcher` | `realExit` |
| PC-3 | break G-3 by deleting the generation-mismatch returns at 470-476 and 480-486 | `/*/*/RunnerTerminalSessionGenerationTests/C2400_Read_fault_does_not_complete_the_exit_watcher` | `generationCompletes` |
| PC-4 | break G-5 by skipping the success-path dispose | `/*/*/DelegationDispatchRecoveryBoundaryTests/C2400_NotAnswerable_recovery_leaves_no_exit_watcher` | `recoverySuccessDisposes` |
| PC-5 | break G-7 by making Decide always return Admit | `/*/*/DelegationDispatchRecoveryBoundaryTests/C2400_Recovery_handoff_backs_off_and_caps` | `fourthSweepBlocked` |
| PC-6 | break G-8 by making SettledSubjectCheck.TryCancelAsync return false before any write | `/*/*/DelegationDispatchRecoveryBoundaryTests/C2400_Settled_subject_check_is_not_recovered` | `settledCheckCanceled` |
| PC-7 | break G-11 by returning SnapshotFailure on the first fault at both sites | `/*/*/RunnerGrokAdapterReadyTests/C2400_One_snapshot_fault_still_reaches_Ready` | `oneSnapshotFault` |
| PC-8 | break G-12 by leaving OnSnapshotFault unset in WaitForStartupScreenAsync. oneSnapshotFault stays true | `/*/*/RunnerGrokAdapterReadyTests/C2400_One_snapshot_fault_still_reaches_Ready` | `snapshotFaultLogged` |
| PC-9 | break G-4 by treating OperationCanceledException as backoff even when the watcher token is cancelled, and by not completing after the delay is cancelled | `/*/*/RunnerTerminalSessionGenerationTests/C2400_Read_fault_does_not_complete_the_exit_watcher` | `stopWatchingCompletes` |
| PC-10 | break G-9 by setting MinimumSpacing to TimeSpan.Zero | `/*/*/DelegationDispatchRecoveryBoundaryTests/C2400_Recovery_handoff_backs_off_and_caps` | `spacingStaysOne` |
| PC-11 | break G-6 by calling the runner KillAsync on the success path before dispose. The dispose assertion can still pass | `/*/*/DelegationDispatchRecoveryBoundaryTests/C2400_NotAnswerable_recovery_leaves_no_exit_watcher` | `killCountStaysZero` |
| PC-12 | break G-10 by calling HoldDispatchBriefRecoveryAsync from the reconciler on backoff | `/*/*/DelegationDispatchRecoveryBoundaryTests/C2400_Recovery_handoff_backs_off_and_caps` | `reconcilerStaysDispatched` |
| PC-13 | break G-13 by retrying every snapshot fault, including a second fault and a fault past the deadline | `/*/*/RunnerGrokAdapterReadyTests/C2400_One_snapshot_fault_still_reaches_Ready` | `snapshotFailureStays` |
| PC-14 | break G-14 by removing the Role == Check condition so every Dispatched task is canceled | `/*/*/DelegationDispatchRecoveryBoundaryTests/C2400_Recovery_handoff_backs_off_and_caps` | `customRoleStaysDispatched` |
| PC-15 | break G-15 by completing the request even when another attempt is open | `/*/*/DelegationDispatchRecoveryBoundaryTests/C2400_Settled_subject_check_is_not_recovered` | `requestStaysRunning` |

### Out of scope

- The 32-permit limiter, `QueueLimit` 0, and any change to `Resilience:Http:MaxConcurrentAttempts`.
- CARD-2402's Claude adapter and dialog guard. CARD-2399's queue supersession. CARD-2145 S3 and CARD-2291 ranges named above.
- D-10's Starting-resume adapter, and the existing `Disposed.ShouldBeFalse` assertions.
- Cancelling live Check `7108a644`. No server or runner restart.
- `AgentTaskDeliveryWatchdogTests` (Slow) and a whole-assembly `Antiphon.Tests` run.
- Registering the gate inside every `OpenSweep` call.

### Existing tests affected

`RunnerTerminalSessionGenerationTests` (new method), `DelegationDispatchRecoveryBoundaryTests` (two new methods), `RunnerGrokAdapterReadyTests` (new method, and the fix commit retargets the snapshot-failure block inside `Timeout_captures_last_frame_and_io_failure_preserves_failure`). `SessionReconciliationPolicyTests.Store` gains a method that returns false when the store interface grows; that is a compile fix, not a checkpoint row. No migration, public DTO, route, operation label, remote script, or statement budget. CARD-1782: none.

### Checkpoints

The importer reads the first `### Checkpoints` table in this file. This copy matches it. One row per slice. `Serial` true. Min is the method count. No unlisted build. A checkpoint row takes its own slot. Any other build or test driver is `scripts/antiphon build-slot --label <what> -- <command>`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Server.Runners.Tests -> bin-c2400-s1/` | exit-watcher | `/*/*/RunnerTerminalSessionGenerationTests/C2400_Read_fault_does_not_complete_the_exit_watcher` | V-1, R-1, R-2, R-3 | C2400_Read_fault_does_not_complete_the_exit_watcher, 0 failed | 1 | 3 | true |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2400-s2/` | recovery-dispose | `/*/*/DelegationDispatchRecoveryBoundaryTests/C2400_NotAnswerable_recovery_leaves_no_exit_watcher` | V-2, R-4 | C2400_NotAnswerable_recovery_leaves_no_exit_watcher, 0 failed | 1 | 8 | true |
| CP-3 | S3 | `tests/Antiphon.Tests -> bin-c2400-s3/` | recovery-cap | `/*/*/DelegationDispatchRecoveryBoundaryTests/(C2400_Recovery_handoff_backs_off_and_caps*)\|(C2400_Settled_subject_check_is_not_recovered*)` | V-3, V-4, R-5, R-6 | both methods, 0 failed | 2 | 8 | true |
| CP-4 | S4 | `tests/Antiphon.Tests -> bin-c2400-s4/` | grok-snapshot | `/*/*/RunnerGrokAdapterReadyTests/C2400_One_snapshot_fault_still_reaches_Ready` | V-5, R-7, R-8 | C2400_One_snapshot_fault_still_reaches_Ready, 0 failed | 1 | 4 | true |

Derived row kills, not a budget to raise here: CP-1 15 minutes, CP-2 24, CP-3 24, CP-4 15 (`max(15, 3 * EstimatedMinutes)`). The red commit's expected failure is the single assertion named for that row. Exit 1 with that assertion is the red witness. A zero-test TRX is not. The green Expect column is 0 failed. CP-2 cannot reuse CP-1's build. CP-3 cannot reuse CP-2's build. No `totalTimeoutMinutes` and no `totalTimeoutOverrideReason`. A whole-table run derives `max(30, 2 * 23 + 10)` = 56 minutes.

Run a committed slice with `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-10-card-2400-exit-watcher-brief-recovery-plan.md --expected-source-sha <full HEAD> --rows CP-n`. The first Code task runs CP-1 and CP-2. The second runs CP-3 and CP-4.

### Cost

- Ordinary V/R floor (Code) = 3 + 8 + 8 + 4 = 23 minutes. Provisional. This task did not measure a p95. The first green receipt per row replaces it.
- PC floor (Mutation) = 15 controls × 2 minutes = 30 minutes, after one build of `tests/Antiphon.Server.Runners.Tests` for PC-1, PC-2, PC-3, and PC-9, and one build of `tests/Antiphon.Tests` for the other eleven. Not measured. Not run here.
- Total = 23 + 30 = 53 minutes of V/R plus PC red/restore/green, plus those two builds inside the per-control allowance. The four-row table's derived total is 56 minutes. Do not set a lower `--total-timeout`.
- Savings: CP-1 is a separate project build, so the three `Antiphon.Tests` rows do not rebuild the runner tests. Each slice is one row. No assembly run and no `Antiphon.Agents.Pty.Tests` beside CP-4.
- R10. CP-1 starts zero child processes and does not start Postgres. The runners assembly hook does not boot `TestDbFixture`. CP-4 starts zero child processes. Its method must not call `TestDbFixture`, so the assembly hook leaves the container cold. CP-2 starts one shared Postgres container for the process and one SQL database clone, not one container per test. CP-3 starts that same one container. The cap method uses one clone. The check method uses six clones (three subject statuses, watchdog and reconciler). Clones are SQL on the existing container, not new docker processes. Zero git, dotnet, or shell starts inside the new methods. The fake clock replaces the 60 s spacing and the snapshot deadline. No seam sends this back to Plan: the exit-watcher clock is the change D-2 already specifies, and the cap test relies on `OpenSweep` faulting the resume instead of waiting out `WaitForIdleAsync`.

Handoff: guards=15, mapped=15, missing=0, duplicate PC maps=0; all PCs run post-land; ordinary 23 min, PC 30 min, table total 56 min.
