# CARD-2145 S3 stale watchdog write and S4 lost post-claim note

## Problem and evidence

CARD-2145 (InProgress, High/Normal, rank 7, platform Any) names four inherited dispatcher hazards. Slice 1, the class-53 retry, is on `origin/master` as `4289f18e82`. Slice 2, the stalled handoff, is specified in [the S2 plan](2026-12-10-card-2145-dispatcher-hazards-s2-plan.md) and its reviewed tip is `e38d5268f03326ee040526d5a74424df8dc72d86`. This plan re-read `origin/master` `4170e7165a64ec1c6509231a3ff36ecd42f94fd1` on 2026-12-10. Before publication, `origin/master` advanced to `2a2a7340a9ac69477e07c9dacd28051f7fbbd4b9` (`docs: record the untracked 2026-09-30 Codex patches`). `git diff 4170e7165a64ec1c6509231a3ff36ecd42f94fd1 2a2a7340a9ac69477e07c9dacd28051f7fbbd4b9` is empty for `AgentTaskDispatcher.cs`, `AgentTaskDispatcher.Admission.cs`, `AgentTaskDispatcher.AdmissionFaults.cs`, `SessionMessageQueueService.DispatchBrief.cs`, and `DelegationSettings.cs`. The line numbers below are the lines on `2a2a7340a9`.

S2 is not on `origin/master`. Merge task `6aa6f187` has a local commit `82ae03bd33ed9a386aea4920d1ccc612c9edb10e` whose parents are `4170e7165a` and `e38d5268f0`. `git ls-remote origin refs/heads/feat/card-task-6aa6f187` and `refs/heads/master` are both `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`, so that merge is not published. `git diff 4170e7165a 82ae03bd33` for `AgentTaskDispatcher.cs` and `AgentTaskDispatcher.Admission.cs` is empty. The only dispatcher-area change in that merge is `SessionMessageQueueService.DispatchBrief.cs`. The line numbers below stay the line numbers after S2 lands.

Both remaining hazards are open. This plan specifies S3 (stale watchdog write) and S4 (lost post-claim note). TestDesign is closed in Verification design. Next is code. There is one `### Checkpoints` table.

Complexity is **medium**. Each cause is already diagnosed. Each slice stays inside the existing dispatcher. Neither adds an owner, a migration, or a settings field.

Source base: `2a2a7340a9ac69477e07c9dacd28051f7fbbd4b9`. The cited dispatcher files match `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`.

## Ground truth

| Hazard | Card wording | Current master | Verdict |
|---|---|---|---|
| Stale watchdog write (S3) | The watchdog arm saves Failed without a revision predicate. It writes before it rechecks ownership. Fence with status, revision, and session-attempt. Zero affected rows must not fail the task. | [AgentTaskDispatcher.cs](../../../server/Application/Services/AgentTaskDispatcher.cs) `FailNeverStartedAsync` starts at 2567 and is the sweep named at 460. It copies `observedAttempt` at 2604. The non-arm-2 path calls `FailAsync` at 2888. The status, session, and attempt recheck is at 2895-2903, after that save. `FailAsync` at 8575-8586 assigns `Status`, `FailureReason`, `FailureCode`, `CompletedAt`, and a new `ConcurrencyToken`, then `SaveChangesAsync`, with no status, token, session, or attempt predicate. `ConcurrencyToken` is not an EF concurrency token (8499-8502), so the tracked row overwrites the current database row by primary key. Arm 2 already fences in `TryFailArm2ConditionalAsync` at 8504-8521. | Open. Arm 2 is not this hazard. |
| Lost post-claim caller note (S4) | A committed claim that fails before launch acceptance does not stage an outbox row. Dispatched tasks are excluded from the reminder query. A crash before enqueue loses the caller note. Commit the Failed event and the caller outbox row in one transaction. | `FailAdmissionRevisionAsync` in [Admission.cs](../../../server/Application/Services/AgentTaskDispatcher.Admission.cs) loads the row at 169-172, commits the Failed update at 184-209, and calls `StageFailureAsync` at 203 with a null notification id. `StageFailureAsync` at 8609-8610 stages `AgentTaskLandNotification` only when a notification id was passed or `DispatchedAt` is null. A committed claim already has `DispatchedAt` set (6713 sets `ClaimCommitted` only after that commit; 6749 sets `LaunchAccepted` later). `NotifyFailedTaskAsync` runs after the commit (211-213) and is the enqueue. `RemindUnacknowledgedFailuresAsync` recovers land notifications at 5421, then the reminder query at 5426-5428 keeps only `DispatchedAt == null`. A committed claim that failed with no notification is invisible to both. | Open for a committed claim. Pre-dispatch (`DispatchedAt` null) already stages the notification. |

Also still true, and not a slice here: a database exception after `ClaimCommitted` takes the branch at 770-777 and leaves the task Dispatched, with no retry row and no Failed event. `Postgres_53300_after_claim_commit_is_not_retried` already pins that. A non-database exception before `LaunchAccepted` takes 784-785 and is the S4 path. The window those lines name includes `AgentBundleAttachments.LoadAsync` at 6732, which runs after 6713 and before 6749.

The card's other notes stay out of these slices: the watchdog's one-second margin on the five-minute boundary, and the inherited `AttentionServiceTests`, `StandingRestartEscalationTests`, and `C1410_MeasuredCostGroups` results.

## Decisions

- D-1. Ship S3 and S4 as separate lands, S4 first. They do not share a line. S4 edits `AgentTaskDispatcher.Admission.cs` only. S3 edits `AgentTaskDispatcher.cs` only. A conflict in the watchdog method must not hold the caller note. Rejected: one combined change. Rejected: parallel Code tasks. Both files match the `AgentTaskDispatcher*.cs` area, and that area is hot, so the second Code task waits until the first has landed.
- D-2. S3 replaces only the non-arm-2 call at 2888. Capture status `Dispatched`, concurrency token, session id, and attempt from the tracked row immediately before the write, after the evidence reads, and do not reload those four into the predicate. Conditional-update on those four. Zero rows rolls the transaction back and returns before the cleanup at 2892: no Failed event, no notification, no release, and no kill. One row commits the failure the way `TryFailArm2ConditionalAsync` commits arm 2: detach so the tracked Dispatched snapshot cannot be saved again at 2930, write the Failed event and the notification inside that transaction, then let the existing reload and the 2895 recheck decide the kill. `FailAsync` (8575) and its other callers (4991, 6065, 6294, 6448) stay unconditional. Arm 2's predicate stays as it is. Rejected: making `FailAsync` itself conditional. Rejected: adding `DispatchedAt` or `RepliedAtSequence` to this predicate. The card's fence is status, revision, and session-attempt. Rejected: reloading the row and then failing whatever attempt is current. That would apply the old decision to a newer attempt.
- D-3. The S3 test hook is a null `Func<Guid, CancellationToken, Task>` beside `DelayBeforeArm2ConditionalWriteAsync` (4403). Production leaves it null. The witness sets it and, from a second `DbContext`, bumps `Attempt` and `ConcurrencyToken` while the row stays `Dispatched` and keeps the same `AgentSessionId`. The hook must not reload the sweep's tracked task. The capture then still names the attempt the sweep judged, and the conditional update matches zero. Rejected: reusing the arm 2 hook. That hook runs only inside the arm 2 callback and this path does not enter it.
- D-4. S4 passes one new notification id into the `StageFailureAsync` call at Admission.cs:203 only when the loaded row has `DispatchedAt` set, `ReplyTo` session, and a parent session. `StageFailureAsync`'s condition already stores one notification when the id is present. Do not change that condition, `NotifyFailedTaskAsync`, or the reminder query. `EnqueueAsync` stays after the commit. A crash between `CommitAsync` (209) and that enqueue is recovered by `RecoverDeliveryFailureNotificationsAsync` (5474), which `RemindUnacknowledgedFailuresAsync` runs before the `DispatchedAt == null` filter. The pre-dispatch arm keeps the null id. Rejected: inserting `SessionQueuedMessage` inside the failure transaction. The crash witness assumes enqueue stays outside, and the durable record is the land notification. Rejected: also failing the post-claim database path at 776. That remains leave-Dispatched.
- D-5. The S4 red witness is a non-database fault in the post-claim window, then a drop before enqueue. Decline warm reuse so the cold path reaches `AgentBundleAttachments.LoadAsync` (the warm path sets `LaunchAccepted` at 6210-6211 and never reads attachments). Throw `InvalidOperationException` from a command interceptor on that read, not `PostgresException`. After the claim has committed, throw `InvalidOperationException` from `IDbTransactionInterceptor.TransactionCommitted` on the failure transaction, after `CommitAsync` has succeeded. `TryFailAdmissionCandidateAsync` catches that at 158-162 when the caller token is not cancelled, so `NotifyFailedTaskAsync` does not run. A new provider then runs `RemindUnacknowledgedFailuresAsync`. Rejected: a `PostgresException` on the attachment read. That is the leave-Dispatched path and the test would go green for the wrong reason. Rejected: a production delay hook. The interceptor is the existing test registration.
- D-6. Code and any repair task rebase the task branch onto `origin/master`. They never merge `origin/master` into the branch. A branch that contains a merge commit is refused by the land gate. This plan branch is not rebased: it is fast-forward-only from `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`. Rejected: merging master in to pick up S2. S2 does not change these lines, and the land gate refuses the merge commit.
- D-7. Activation is the server process that hosts the dispatcher. No migration, no client bundle, no runner binary, and no settings change. Landing a slice does not restart anything. Neither slice adds a session that waits for input. Parking and the CARD-1083 dormant release rule are unchanged.

### Operator defaults

No operator choice is required to dispatch TestDesign. The defaults above are D-1 through D-7.

`GET /api/runner-defaults` revision 2 names global runner id `server2`. `GET /api/session-runners` lists `desktop` (windows), `server2` (linux), and `server2-temp` (linux). This plan does not copy either payload into a placement pin. Checkpoints run on the portable lane. Omit `--runner`. Omit `--platform`. The card's platform is Any.

## Source area Code will touch

S4 Code edits `server/Application/Services/AgentTaskDispatcher.Admission.cs` only: the `StageFailureAsync` call at 203, passing an id when the three conditions in D-4 hold.

S3 Code edits `server/Application/Services/AgentTaskDispatcher.cs` only:

- the non-arm-2 call at 2887-2888, plus the null hook invocation immediately before the four-field capture
- the hook property beside 4403
- a private conditional-update method beside `TryFailArm2ConditionalAsync` (8504-8573)

That edit does not include `FailAsync`, arm 2, `SessionMessageQueueService.DispatchBrief.cs`, `RunnerTerminalSession.cs`, or `GrokStartupReadiness.cs`.

The new test classes are `tests/Antiphon.Tests/Application/DeliveryWatchdogConditionalFailTests.cs` and `tests/Antiphon.Tests/Application/PostClaimCallerNoteTests.cs`. No class of either name exists. Each filter uses the full class name, so `DeliveryWatchdogConditionalFailTests` does not select `AgentTaskDeliveryWatchdogTests` or `AgentTaskDeliveryWatchdogC714Tests`, and `PostClaimCallerNoteTests` does not select `PreDispatchFailureDeliveryTests` or `AgentTaskDispatchFailureTests`.

## Collision with in-flight work

Read on 2026-12-10 from the board, then re-checked against `origin/master` `7b6b6123ee9646b2e6cbab14724abacd47757091`. The ranges below are that tip. `AgentTaskDispatcher.cs` and `AgentTaskDispatcher.Admission.cs` match `4170e7165a64ec1c6509231a3ff36ecd42f94fd1` byte for byte.

| Work | Where it is | Files it names | Collision with this plan |
|---|---|---|---|
| CARD-2145 S2, merge task `6aa6f187` | On `origin/master` `7b6b6123ee9646b2e6cbab14724abacd47757091` via merge `37da64127`, subject `e38d5268f03326ee040526d5a74424df8dc72d86`. The earlier local merge `82ae03bd33` is that publication's parent. | `SessionMessageQueueService.DispatchBrief.cs` only | None. `git diff 4170e7165a64ec1c6509231a3ff36ecd42f94fd1 origin/master` is empty for `AgentTaskDispatcher.cs` and `AgentTaskDispatcher.Admission.cs`. |
| CARD-2400 | Backlog, High/Soon, rank 5. Not in Code. | `RunnerTerminalSession.cs` (file lines 1-527), `GrokStartupReadiness.cs` (file lines 1-464), and the delivery-watchdog brief-recovery loop in `AgentTaskDispatcher.cs` | S3's edits stay the non-arm-2 write at 2887-2888, the new hook immediately after `DelayBeforeArm2ConditionalWriteAsync` (4403), and the new method inserted beside `TryFailArm2ConditionalAsync` (8504-8573). The brief-recovery call `TryDeferRecoverableDispatchDebtAsync` at 2723-2741, and the helpers at 2983-3076, 3104-3176, and 3183-3259, stay untouched, as do both collision files. A later CARD-2400 edit inside `FailNeverStartedAsync` (2567-2965) collides with S3. S4 does not edit that method. |
| CARD-2291 S1, task `8ceb0f04` | In flight on the dispatcher file. The brief's approximate windows were 9458-9498 and 1858. | `PlaceOnStandingAgentAsync` and `DescribeAgentWaitAsync` in `AgentTaskDispatcher.cs` | None of S3 or S4's edits. `DescribeAgentWaitAsync` is 1828-1871 (the live-session busy query is 1858-1865). `PlaceOnStandingAgentAsync` is 9387-9519 (the occupancy query and dispatch stamp are 9453-9496). Those two methods stay untouched. |
| CARD-2402 | InProgress, High/Soon, rank 5. | Claude bypass-permissions discovery and accept. The card puts CARD-2400's three files out of scope. | None. S3 and S4 do not touch the dialog classifier or the launch-key path. |

Ordering:

1. Land S4 while CARD-2400 is still out of `FailNeverStartedAsync`. S4 does not wait for S2 or for CARD-2402.
2. Start S3 Code only when no other Code task is in `AgentTaskDispatcher*.cs`. If CARD-2400 Code has entered `FailNeverStartedAsync`, S3 waits. Each Code branch stays fast-forward-only. The land step rebases onto master. Neither branch merges master in (D-6, Verification design).
3. Do not run S3 and S4 Code at the same time.

## Slices

### S1. Retry 53300 and 53400 before the claim commits

Landed. `4289f18e82` on `origin/master`. No further work in this plan.

### S2. Bound a stuck post-commit brief send

Specified and reviewed. Not this plan's code. It does not move the lines S3 or S4 edit.

### S3. Fence the non-arm-2 watchdog fail

Files: the three `AgentTaskDispatcher.cs` sites in Source area. Leave `FailAsync` and arm 2's predicate as they are.

The product behavior is the conditional update. Tests do not sleep the 10-minute `DeliveryFailTimeoutMinutes` (DelegationSettings.cs:492). They seed `DispatchedAt` eleven minutes in the past, the same distance `AgentTaskDeliveryWatchdogTests` uses.

Red witness, new class `DeliveryWatchdogConditionalFailTests` in `tests/Antiphon.Tests/Application`, `[Category("Integration")]`. One isolated schema per test from the shared Postgres container. Do not join the keyless `[NotInParallel]` of `AgentTaskDeliveryWatchdogTests`: that lock exists because the sweep sees every Dispatched row in a shared database. An isolated schema keeps the sweep on this test's rows. One decisive assertion per result.

| Witness | Red on this base | Green after S3 |
|---|---|---|
| `Arm1_lost_ownership_does_not_overwrite_a_newer_attempt` | The hook runs before the write. A second context bumps `Attempt` and `ConcurrencyToken` and leaves status `Dispatched` and the same session. `FailAsync` still saves Failed. The racer's attempt and token are gone. | The conditional update matches zero rows. Status stays `Dispatched`. The racer's attempt and token remain. This call writes no Failed event and does not kill. |
| `Arm1_current_attempt_still_fails` | Already green when the captured token, session, and attempt still match. One Failed event, status Failed, and the kill still waits for the 2895 recheck. | Same. |

If the lost-ownership result fails because the sweep never called the hook, the witness missed 2888. That result is a stub: point the hook at the call that actually writes, and keep the "status stays Dispatched" assertion. Do not weaken it. The matching-attempt test is the proof the fence still fails a current attempt; a red result there on the fix commit means the predicate rejected a row the sweep still owns.

Risks: a predicate that demands a field the same pass mutates would stop every legitimate fail. Capture the four fields from the tracked entity after the evidence reads and after the hook, and do not reload. Detach before the later `SaveChangesAsync` at 2930, or that save puts the Dispatched snapshot back. Do not kill, notify, or release when the update matches zero.

Restart: server process only, after the slice is activated. No migration.

### S4. Commit the post-claim caller note with the Failed event

Files: `FailAdmissionRevisionAsync` in `AgentTaskDispatcher.Admission.cs` 176-209, the id passed at 203. `StageFailureAsync` 8609-8610 already stores the notification when the id is present. `NotifyFailedTaskAsync` stays after the commit.

Red witness, new class `PostClaimCallerNoteTests`, `[Category("Integration")]`, `[NotInParallel("AgentQueue")]`. Real Postgres, isolated schema. `WorkspaceMode.Shared` and a temp directory, so the test starts no git process. Parent session, `ReplyTo` session, `ParentSessionId` set. Decline warm reuse the way `AdmissionClass53RetryTests.DeclineWarmReuseAsync` does, so dispatch takes the cold path and reaches the attachment read after the claim commit. The dispatcher provider is the in-process test provider: the fault fires before 6744, so the launch sink is not called. The queue is the in-process bridge. No phone-home process and no live runner.

The drop is `TransactionCommitted` on the failure transaction, throwing `InvalidOperationException` after the commit has succeeded. The cut arms only once `SavingChanges` has seen this task's Failed event in that transaction, so the claim commit is not the cut. The tick returns. The parent queue has no row. Dispose that provider. A new provider, with a scope factory, calls `RemindUnacknowledgedFailuresAsync`. Recovery that returns immediately because `_scopeFactory` is null is a harness failure, not a red witness.

| Witness | Red on this base | Green after S4 |
|---|---|---|
| `Crash_before_enqueue_delivers_one_user_prompt` | The arrange that is true on this base: status Failed, `DispatchedAt` set, one Failed event, no parent queue row. Recovery then inserts no UserPrompt. The failing assertion is exactly one complete UserPrompt (`PromptSubmissionMatch.IsCompleteIn` against the real transcript row, one submitted body). | The Failed event and exactly one `AgentTaskLandNotification` are both present after the cut, before recovery. Recovery delivers exactly one complete UserPrompt through the real queue, and the queue row's `SourceLandNotificationId` is that notification. A second recovery pass does not insert another. |

`a_dispatch_that_throws_before_a_session_exists_tells_the_caller` stays the pre-dispatch witness (`DispatchedAt` null) and must stay green. It is not a checkpoint row.

A failure whose first broken assertion is "status is Failed" or "`DispatchedAt` is set" is a stub: the fault missed the post-claim non-database window. A `PostgresException` on the attachment read leaves the task Dispatched and is the wrong fault. Do not loosen either assertion.

Risks: two notifications if a second insert is added beside the id arm. The committed-claim path has `DispatchedAt` set, so only the id arm applies, and it applies once. Passing the id when `DispatchedAt` is null would still be one row, but D-4 does not pass it there. Do not clear `NextCheckAt` on the post-claim path; `callerDebt` at 176-177 stays the pre-dispatch arm.

Restart: server process only. No migration. The notification table already exists.

## Existing tests affected

No migration, public DTO, route, operation label, remote script, or statement budget changes.

[tests/impacted-classes.json](../../../tests/impacted-classes.json) (CARD-1782):

| Slice files | Row id | Classes owed at Final, not in the slice checkpoint |
|---|---|---|
| `AgentTaskDispatcher.cs` (S3) matches `AgentTaskDispatcher*.cs` | `dispatcher-ref-only-composition` | `PhoneHomeRollingRunnerTests`, `RefOnlyProductionCompositionTests`, `DelegationTestServicesTests`, `DelegationHarnessCensusTests` |
| `AgentTaskDispatcher.cs` (S3) is named exactly | `land-notification` | `AgentTaskLandHeldNotificationTests`, `AgentTaskLandNotificationParkFollowUpTests`, `AgentTaskLandNotificationPersistenceTests`, `AgentTaskLandNotificationReconcileLoadTests`, `AgentTaskLandNotificationRecoveryTests`, `AgentTaskLandNotificationRescanTests`, `AgentTaskLandReceiptTests`, `AgentTaskLandReceiptWatermarkSafetyTests`, `AgentTaskLandReceiptWatermarkTests`, `ExpectationDebtTests`, `LandReceiptScanCacheTests`, `PreDispatchFailureDeliveryTests`, `ReceiptScanDestinationIntegrationTests` |
| `AgentTaskDispatcher.Admission.cs` (S4) matches `AgentTaskDispatcher*.cs` and does not match the `land-notification` glob, which names `AgentTaskDispatcher.cs` exactly | `dispatcher-ref-only-composition` | The four classes on that row. The behavior writes a land notification through the existing `StageFailureAsync`. `PreDispatchFailureDeliveryTests` is the neighbor and is not selected by the S4 filter. |

`SessionMessageQueueService*.cs` is not edited, so `codex-real-cli-boot` is not owed. `ResiliencePredicateTests` is not affected. Startup scripts, AppHost, and `scripts/lib` are not affected. No OS branch.

## Performance budget

No test was executed for this plan. The reading is source base `2a2a7340a9ac69477e07c9dacd28051f7fbbd4b9` on this Linux worktree. The cited files match `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`. These classes do not exist yet, so there is no measured p95. The figures are provisional. `docs/investigations/2026-11-30-dev-loop-speed.md` measured granted `Antiphon.Tests` checkpoint builds at median 507 seconds and p90 784 seconds (n=105), flat from load 15 through 45+. That census is not this SHA and is not a p95 of either class. Each closed row uses `EstimatedMinutes` 14, which covers 784 seconds plus that census's 12-second startup median for a row of at most 20 tests. Two times 784 seconds is 26.2 minutes. The importer's row ceiling is `max(15, 3 * EstimatedMinutes)` = 42 minutes, wider than the R5 formula. CARD-1404 owns that gap. The product `3 * 14` is 42, which stays under the 45-minute advisory, so the row does not warn. Do not add an explicit row timeout above that derivation. Do not set a lower `--total-timeout`. No `totalTimeoutOverrideReason`.

A selection, row, batch, or run observed over 30 minutes gets a Debug task with that timing. Each checkpoint invocation is one row of one class. Fourteen minutes is under that line, so no Debug task is owed yet. The four rows are four commits. Code runs one `--after` per invocation. A whole-table invocation would sum to 56 minutes and would owe a Debug task; Code does not run that, because the red commit and the fix commit are not one tree, and S3 and S4 are not one land.

Selection: `DeliveryWatchdogConditionalFailTests` (two results) for S3, and `PostClaimCallerNoteTests` (one result) for S4. Project: `tests/Antiphon.Tests`. Category: server integration, real Postgres, no downstream app, no AppHost, no runner process, no git, no phone-home process. `PreDispatchFailureDeliveryTests` carries `[Timeout(120_000)]`. That cap is not a measured p95 of S4 and is not copied onto these rows.

Phases, all provisional:

| Phase | Owner |
|---|---|
| Container start and readiness | `TestDbFixture`, once per run, not per test |
| Schema | One cloned database per test from `TestDbFixture.CreateIsolatedSchemaAsync` |
| Seed | S3: one Dispatched task, `DispatchedAt` eleven minutes ago, one session, no transcript. S4: one queued Shared task, parent session, warm reuse declined. Same server as the rest of the run |
| Body | S3: one sweep, the hook's second context, no sleep. S4: one tick, the interceptor, one recovery pass, one replay pass, in-process queue. No 10-minute wait |
| Teardown | Fixture dispose of that schema |
| Build and slot wait | Outside the case budget. The checkpoint row reports them separately (CARD-1531) |

Recording: the checkpoint row's `report.json` and TRX under its results root (gitignored). Membership is the class on that row. External calls are Postgres through the shared fixture, and the in-process queue on S4. Unavailable phases stay unknown. Build time and build-slot wait are reported apart from case time.

The same census reports `Antiphon.Tests` slot-wait median 45 seconds and p90 421 seconds. Slot wait stays outside `EstimatedMinutes`. Exit 4 is reported and is not retried unleased.

R10. Every new test starts zero git, dotnet, shell, or phone-home processes. Setup is one cloned database from the container the run started once. S3's racer is a second context in process. S4's fault and its queue are in process. The 10-minute watchdog window is a timestamp written in the past, so the result does not depend on host speed. Assert status, attempt, token, the Failed event, the notification id, and the complete UserPrompt. Do not assert command text.

## Checkpoints

The closed rows are the one `### Checkpoints` table. TestDesign adds the verification design around this table and does not add a second `### Checkpoints` heading. Red and green are different commits, so they do not share a build. `Min` is the executed count. Failed tests count as executed. There are no `[Arguments]` rows.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S3-red | `tests/Antiphon.Tests -> bin-c2145-s3-red/` | watchdog-red | `/*/Antiphon.Tests.Application/DeliveryWatchdogConditionalFailTests/*` | V-1 red, V-2 already green | 2 executed, 1 passed, 1 failed, 0 skipped, exit 1 | 2 | 14 |
| CP-2 | S3 | `tests/Antiphon.Tests -> bin-c2145-s3/` | watchdog-fence | `/*/Antiphon.Tests.Application/DeliveryWatchdogConditionalFailTests/*` | V-1, V-2, R-1 | 2 executed, 2 passed, 0 failed, 0 skipped, exit 0 | 2 | 14 |
| CP-3 | S4-red | `tests/Antiphon.Tests -> bin-c2145-s4-red/` | note-red | `/*/Antiphon.Tests.Application/PostClaimCallerNoteTests/*` | V-3 red | 1 executed, 0 passed, 1 failed, 0 skipped, exit 1 | 1 | 14 |
| CP-4 | S4 | `tests/Antiphon.Tests -> bin-c2145-s4/` | post-claim-note | `/*/Antiphon.Tests.Application/PostClaimCallerNoteTests/*` | V-3, R-2, R-3 | 1 executed, 1 passed, 0 failed, 0 skipped, exit 0 | 1 | 14 |

A green CP-1 or CP-3 is a stub and does not count. CP-1's failed test is `Arm1_lost_ownership_does_not_overwrite_a_newer_attempt`. Its first failing assertion is `raced.Status.ShouldBe(AgentTaskStatus.Dispatched)` on the attempt-and-token row. CP-3's failed assertion is `complete.Count.ShouldBe(1)` for the UserPrompt rows `PromptSubmissionMatch.IsCompleteIn` accepts, after the arrange assertions have passed. A zero-test TRX is not a red witness.

Closed rows, all on the portable lane. Omit `--runner`. Omit `--platform`. The card's platform is Any. Project for every row is `tests/Antiphon.Tests`. Output paths end in a forward slash: CP-1 `bin-c2145-s3-red/`, CP-2 `bin-c2145-s3/`, CP-3 `bin-c2145-s4-red/`, CP-4 `bin-c2145-s4/`. Filters and Min are the cells above. Zero `[Arguments]` rows and zero matrix rows. A method with no `[Arguments]` is one executed result. The five stale-write arrangements inside `Arm1_lost_ownership_does_not_overwrite_a_newer_attempt` stay one result, so CP-1 and CP-2 Min stays 2. `Crash_before_enqueue_delivers_one_user_prompt` is one result, so CP-3 and CP-4 Min stays 1. Failed tests count as executed.

Land order is S4 then S3. S4 Code runs CP-3 on the red commit and CP-4 on the fix commit. S3 Code runs CP-1 then CP-2 the same way, after S4 has landed. The four rows are not one invocation. Red and green do not share a build.

Code runs one invocation per commit:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-10-card-2145-dispatcher-hazards-s3-s4-plan.md --after S3-red --expected-source-sha <test-commit sha>`

and the same command with `--after S3`, `--after S4-red`, and `--after S4` on those commits. Head mode. Omit `--runner` and `--platform`. Start a row only when the one-minute load is below 16. The tool takes its own build slot. A row already admitted keeps running if the load later rises. Exit 75 means wait. Exit 4 means the row did not run: report it, and do not retry unleased or with `--no-slot`.

Direct `dotnet build` stays on native `bin/` and `obj/` and does not pass `OutputPath`. The paths above are the row outputs, each ending in a forward slash.

Lane is the default portable Linux-capable placement.

## Out of scope

- S1, already on master.
- S2, except that its land does not move these lines.
- The post-claim database exception that leaves a Dispatched task with no retry and no Failed event (770-777).
- Arm 2's predicate, and `FailAsync`'s other callers.
- `SessionMessageQueueService.DispatchBrief.cs`, `RunnerTerminalSession.cs`, and `GrokStartupReadiness.cs`.
- The watchdog's five-minute boundary margin.
- Inherited failures in `AttentionServiceTests`, `StandingRestartEscalationTests`, and `C1410_MeasuredCostGroups`.
- `ResilienceSettings` and any class-53 change.
- Session parking, and any session that waits for input.
- CARD-2400's read-limit and brief-recovery backoff, and CARD-2402's bypass-permissions dialog.

## Rebase

Code and repair tasks rebase onto `origin/master` and never merge `origin/master` into the task branch (D-6). Do that after S2 is on master if the branch was cut before that land, and again if CARD-2400 lands in `FailNeverStartedAsync` before S3. A merge commit in the branch is a land-gate refusal, not a conflict to resolve in place.

The Code branch stays fast-forward-only from its first push. Code does not rebase, amend, reset, or force-push that branch. The land step is the rebase onto the target. Merging `origin/master` into the Code branch is a land-gate refusal. S2 is already on `origin/master` `7b6b6123ee9646b2e6cbab14724abacd47757091` and does not move the lines S3 or S4 edit.

## Verification design

Appended by TestDesign `66afcfd8`. The fix above is unchanged: S4 passes one notification id at `AgentTaskDispatcher.Admission.cs:203` only when `DispatchedAt` is set, `ReplyTo` is Session, and `ParentSessionId` is set; S3 replaces only the non-arm-2 `FailAsync` at 2887-2888 with a four-field conditional update. This section is the closed roster. The one `### Checkpoints` table above stays the only checkpoint heading. TestDesign ran zero builds, zero tests, and zero positive controls. Head mode, `--expected-source-sha` the commit under test. The parent commit `2e7b7c658cf9f1a2b54f96771cc723378a9ea85e` merged cleanly with `origin/master` `7b6b6123ee9646b2e6cbab14724abacd47757091`.

### Inspection

Re-read on `origin/master` `7b6b6123ee9646b2e6cbab14724abacd47757091`. S2's subject `e38d5268f03326ee040526d5a74424df8dc72d86` is an ancestor. The two dispatcher files are identical to `2a2a7340a9` and to `4170e7165a`.

- `FailNeverStartedAsync` 2567-2965. Sweep name at 460. `observedAttempt` at 2604. Non-arm-2 `FailAsync` at 2887-2888. `BeforeNeverStartedCleanupAsync` at 2892-2893. Recheck at 2895-2903. `SaveChangesAsync` at 2930. Parent enqueue at 2934-2944. | V-1, V-2, R-1, G-1..G-7
- `DelayBeforeArm2ConditionalWriteAsync` 4403. `BeforeNeverStartedCleanupAsync` property 4405-4409. New S3 hook is a null `Func<Guid, CancellationToken, Task>` inserted immediately after 4403. The Guid is the task id. Production leaves it null. The hook runs inside `if (!arm2Committed)`, after the evidence reads, and before the four fields are copied off the tracked row. It must not reload that tracked task. | V-1
- `TryFailArm2ConditionalAsync` 8504-8573, predicate 8511-8516, detach 8531. `FailAsync` 8575-8591 assigns at 8580-8584 and saves at 8586. Callers that stay unconditional: 4991, 6065, 6294, 6448. `StageFailureAsync` 8594-8629, condition 8609-8610. Concurrency comment 8499-8502: `ConcurrencyToken` is not an EF token. | G-7, G-9, exclusion of arm 2 and `FailAsync`
- `FailAdmissionRevisionAsync` 165-214. Load 169-172. `callerDebt` 176-177. Update 184-190. `StageFailureAsync` at 203 with a null id. `CommitAsync` 209. `NotifyFailedTaskAsync` 212-213. Catch 158-162. | V-3, R-2, R-3, G-8, G-10
- Claim: `ClaimCommitted` 6713, `AgentBundleAttachments.LoadAsync` 6732, launch sink 6744-6747, `LaunchAccepted` 6749. Warm reuse sets both flags at 6210-6211. Database-after-claim branch 770-778 records a retry only at 776-777 when the claim has not committed. Non-database path 784-785 calls `TryFailAdmissionCandidateAsync` when `LaunchAccepted` is still false. | V-3
- Recovery: `RemindUnacknowledgedFailuresAsync` 5417 calls `RecoverDeliveryFailureNotificationsAsync` at 5421 before the reminder query 5426-5428 (`DispatchedAt == null`). Recovery returns 0 at 5476-5477 when `_scopeFactory` is null. | V-3, R-3
- CARD-2400 ranges to leave untouched: defer call 2723-2741; `TryDeferRecoverableDispatchDebtAsync` 2983-3076; `ReadDispatchRecoveryListingAsync` 3104-3176; `HoldDispatchBriefRecoveryAsync` 3183-3259; `RunnerTerminalSession.cs` 1-527 (`WriteStartupAsync` 136-194); `GrokStartupReadiness.cs` 1-464. | exclusion
- CARD-2291 S1 task `8ceb0f04`: `DescribeAgentWaitAsync` 1828-1871; `PlaceOnStandingAgentAsync` 9387-9519. | exclusion

Bodies read for the recipe: `AgentTaskDeliveryWatchdogTests.CreateHarness` (2421) and its eleven-minute seed; `AgentTaskDeliveryWatchdogC714Tests` arm-2 hook (249-278); `RecordingSessionStopper.Killed`; `AdmissionClass53RetryTests.DeclineWarmReuseAsync` (193-198); `AgentTaskDispatchFailureTests.a_dispatch_that_throws_before_a_session_exists_tells_the_caller` (51-80) and `a_dispatch_failure_owns_a_durable_obligation` (130-157); `ReceiptFailureDeliveryTests` UserPrompt receipt (148-177); `GitWorkspaceService.IsRepositoryAsync` (101-105) which runs `git rev-parse`; `TryRecoverBindRefusalAsync` (8233-8244) which returns before that git call when recovery or replies is null; `CatchUpTranscriptAsync` (4433-4442) which returns before the runtime when `CatchUpOverride` is set.

### Delivery inventory

S3 adds no new recipient. The stale path's receipt is the task row, keyed by task id: status, attempt, token, and session stay at the racer's values; Failed events for that task are 0; delivery-failure notifications for that task are 0; `BeforeNeverStartedCleanupAsync` is not called; `RecordingSessionStopper.Killed` does not contain that session. The genuine path's receipt is the same row at Failed, one Failed event, the cleanup hook called once, and the stopper containing the session. The in-process stopper is the declared substitute for a live session kill. There is no `UserPrompt` on S3. The enqueue at 2934-2944 stays the existing cleanup and is reached only after the 2895 recheck accepts the failure.

S4's producer is `FailAdmissionRevisionAsync` writing one `AgentTaskLandNotification` in the same transaction as the Failed event. The destination is the parent session's transcript. The persistence boundary is that committed notification. Recovery is `RemindUnacknowledgedFailuresAsync` to `RecoverDeliveryFailureNotificationsAsync` to `ReconcileAsync` to the real queue. The receipt is one transcript `UserPrompt` for which `PromptSubmissionMatch.IsCompleteIn(body, text)` is true, and the queue row's `SourceLandNotificationId` equals that notification id. A queue insert, a Sent row, or an ack without that complete prompt is not the receipt.

Declared substitutes: the command interceptor and the `TransactionCommitted` interceptor stand in for a crash; `FakeAgentProtocolAdapter.OnSubmitted` writes the submitted body as the transcript row through `BridgeQueueHarness.InsertEntryAsync`, the same bridge `ReceiptFailureDeliveryTests` uses. No phone-home process and no live runner. Busy: the parent session is idle, so the bridge can deliver on the recovery pass. Already eligible: a second `RemindUnacknowledgedFailuresAsync` leaves the complete-prompt count at 1. Crash: `TransactionCommitted` throws `InvalidOperationException` after the failure `CommitAsync` has succeeded, and the catch at 158-162 swallows it, so `NotifyFailedTaskAsync` does not run. Enqueue-failure of that cut is the path under test; recovery is the producer-to-recipient leg.

### Test recipe

Both new classes are `[Category("Integration")]`. Real Postgres, one `TestDbFixture.CreateIsolatedSchemaAsync` per test. The container is the run's shared fixture. No AppHost, no runner process, no phone-home process.

S3 class `DeliveryWatchdogConditionalFailTests` does not take the keyless `[NotInParallel]` of `AgentTaskDeliveryWatchdogTests`. The isolated schema keeps the sweep on this test's rows. `DispatchedAt` is eleven minutes before `TimeProvider.System` now, so the test never sleeps `DeliveryFailTimeoutMinutes` (10, `DelegationSettings.cs:492`). Each row is Dispatched, `ReplyTo` Session, a parent session, `WorkspaceMode.Shared`, a temp directory that is not a git checkout, and a title with no `CARD-` number. The session is `Running` with `StartedAt` set and no runner id. There is no transcript and no brief row, so `started` is false and the sweep takes the non-arm-2 path. The harness registers no `ISessionRunnerClient` and no `DelegateBindRefusalRecovery`, and it sets `CatchUpOverride` to a completed task. `TryRecoverBindRefusalAsync` then returns at 8243, and `CatchUpTranscriptAsync` returns at 4436. Copying `CreateHarness` unchanged would start one `git rev-parse` per sweep inside `IsRepositoryAsync`. That copy is outside this recipe. The racer is a second `DbContext` in the hook. Process starts per S3 test: 0 git, 0 dotnet, 0 shell, 0 phone-home.

The lost-ownership hook switches on task id. One sweep sees five seeded rows:

1. Attempt and token bumped, status left `Dispatched`, session left the same. This is D-3.
2. Status set to `Working`, token, session, and attempt left as captured.
3. Token replaced, status left `Dispatched`, session and attempt left as captured.
4. `AgentSessionId` moved to a second seeded session, status left `Dispatched`, token and attempt left as captured.
5. Attempt bumped, status left `Dispatched`, token and session left as captured.

Assertion order after the sweep, each row read from a new context: status (row 1 `ShouldBe(Dispatched)`, row 2 `ShouldBe(Working)`, rows 3-5 `ShouldBe(Dispatched)`), then the racer's attempt, token, or session, then Failed-event count 0, then delivery-failure notification count 0, then `cleanupCalls.ShouldBe(0)`, then `stopper.Killed.ShouldNotContain(sessionId)`. On this base row 1's `raced.Status.ShouldBe(AgentTaskStatus.Dispatched)` fails because `FailAsync` has saved Failed. Later rows and the cleanup count are not reached on that commit. A sweep that never entered the hook is a stub: point the hook at 2888 and keep the status assertion.

`Arm1_current_attempt_still_fails` uses a hook that is null. One row, the same seed. Order: `stored.Status.ShouldBe(AgentTaskStatus.Failed)`, one Failed event, `cleanupCalls.ShouldBe(1)`, `stopper.Killed.ShouldContain(sessionId)`. This is already green. A red result on the fix commit means the predicate rejected a row the sweep still owns.

S4 class `PostClaimCallerNoteTests` takes `[NotInParallel("AgentQueue")]`. `WorkspaceMode.Shared` and a temp directory, so dispatch starts no git process. Parent session, `ReplyTo` Session, `ParentSessionId` set. Decline warm reuse the way `DeclineWarmReuseAsync` does (`LaunchEnvOverrideJson`), so the cold path reaches `AgentBundleAttachments.LoadAsync`. The command interceptor throws `InvalidOperationException` when the command text contains `AgentBundleAttachments`, and only after it has seen the claim `FOR UPDATE`. A `PostgresException` there is the leave-Dispatched path and is the wrong fault. The transaction interceptor sets its flag in `SavingChanges` when that transaction's tracker holds this task's Failed event, then throws `InvalidOperationException` from `TransactionCommitted` after that commit has succeeded. The claim commit has no Failed event, so it is not the cut. The catch at 158-162 swallows the throw when the caller token is not cancelled. Dispose that provider. The recovery provider registers a scope factory and the in-process bridge. A recovery call that returns immediately because `_scopeFactory` is null is a harness failure, not a red witness.

Arrange, which passes on this base and on the fix: `stored.Status.ShouldBe(AgentTaskStatus.Failed)`, `stored.DispatchedAt.ShouldNotBeNull()`, Failed events `ShouldBe(1)`, parent `SessionQueuedMessages` `ShouldBe(0)`. Capture the land-notification count and id before recovery. The decisive line is `complete.Count.ShouldBe(1)`, where `complete` is the parent transcript's `UserPrompt` rows for which `PromptSubmissionMatch.IsCompleteIn` is true against the notification body (an empty body when the count captured before recovery is 0). On this base the count is 0. After that line passes, assert the captured notification count was 1, the queue row's `SourceLandNotificationId` equals that id, and a second `RemindUnacknowledgedFailuresAsync` leaves `complete.Count` at 1. A first failure at status or `DispatchedAt` means the fault missed the post-claim window.

Process starts per S4 test: 0 git, 0 dotnet, 0 shell, 0 phone-home. The interceptors, the second context, and the queue are in process.

### Proves it works now

- V-1 | stale watchdog write. Layer: the new conditional update in `FailNeverStartedAsync`. Five arrangements, one executed result. Oracle: each racer's row survives and cleanup does not run. First red assertion: `raced.Status.ShouldBe(AgentTaskStatus.Dispatched)` on the attempt-and-token row. | `Arm1_lost_ownership_does_not_overwrite_a_newer_attempt` | CP-1 fails here; CP-2 passes.
- V-2 | a current never-started attempt still fails. Layer: the same update when the four captured fields still match, then the 2895 recheck. Oracle: status Failed, one Failed event, cleanup hook once, kill recorded. | `Arm1_current_attempt_still_fails` | Already green on CP-1 and CP-2.
- V-3 | a committed claim that crashes before enqueue still delivers one complete UserPrompt. Layer: notification committed with the Failed event, enqueue after that commit, recovery through the real queue. Oracle: `complete.Count.ShouldBe(1)` and `SourceLandNotificationId` equals the captured notification. | `Crash_before_enqueue_delivers_one_user_prompt` | CP-3 fails at the count; CP-4 passes.

Classification of V-1, V-2, and V-3: Integration, portable, real Postgres. Payloads stay unbound until the methods exist: binding required after Code. Source inspection is not execution evidence.

### Guards the regression

- R-1 | the five stale rows still survive after the fix, including a token-only change the 2895 recheck does not name. The recheck skips a kill when status is not Failed, so the cleanup-hook count is the proof the method returned before 2892. | V-1's method.
- R-2 | the second recovery pass does not insert another complete UserPrompt. | V-3's method, the assertion after `complete.Count.ShouldBe(1)`.
- R-3 | pre-dispatch still stores one land notification when the id argument is null, because `StageFailureAsync` 8609-8610 still has `task.DispatchedAt is null`. | `a_dispatch_failure_owns_a_durable_obligation`, which is not a checkpoint row. `a_dispatch_that_throws_before_a_session_exists_tells_the_caller` stays green and is also outside the checkpoint filter. Its queue assertion still passes when `NotifyFailedTaskAsync` enqueues with a null notification (5014-5027), so it is not the oracle for the land-notification arm.

### Guard inventory

- G-1 | D-2, the predicate includes status `Dispatched`. | PC-1
- G-2 | D-2, the predicate includes the captured concurrency token. | PC-2
- G-3 | D-2, the predicate includes the captured session id. | PC-3
- G-4 | D-2, the predicate includes the captured attempt. | PC-4
- G-5 | D-2, zero rows return before the cleanup at 2892. | PC-5
- G-6 | D-2, a row the sweep still owns still fails. | PC-6
- G-7 | D-2, detach before the in-transaction save, the same shape as 8531, so 2930 cannot write the tracked Dispatched snapshot back. | PC-7
- G-8 | D-4, the id is passed at Admission.cs:203 when `DispatchedAt` is set and the task replies to a parent session. | PC-8
- G-9 | D-4, otherwise the argument stays null, and the `DispatchedAt is null` arm at 8609-8610 still stores one land notification. | PC-9
- G-10 | D-4, `NotifyFailedTaskAsync` stays after `CommitAsync`. | PC-10

10 guards, 10 controls, none missing, no control mapped twice. Arm 2's predicate and `FailAsync`'s other callers are excluded. A passed `Guid.NewGuid()` on the pre-dispatch arm stores one row either way (`Id = deliveryFailureNotificationId ?? Guid.NewGuid()`), so that replacement is not a separate control. PC-9 breaks the arm that makes the null argument store the row.

### Positive controls

Code runs V/R only. Review judges these recipes before land. SourceLanding Mutation runs them after the matching land, method-scoped, one control at a time. S4's land runs PC-8, PC-9, and PC-10. S3's land runs PC-1 through PC-7. The filter is `/*/*/ClassName/ExactTestMethod`. Each control is a baseline, a compiling edit, a red run, a restore, and a green run. Zero executed tests, a compile error, or an extra failed assertion is not a red result. Restore every edit. These payloads are unbound: binding required after Code. Classification of every row is `higher-tier-required` with reason `binding-missing`. Local inherited phases only.

- PC-1 | break G-1 by deleting the status comparison. `Arm1_lost_ownership_does_not_overwrite_a_newer_attempt` red at row 2 `statusOnly.Status.ShouldBe(AgentTaskStatus.Working)`. Row 1 still mismatches on attempt and token.
- PC-2 | break G-2 by deleting the token comparison. Same method, red at row 3's token assertion. Rows 1 and 2 still mismatch.
- PC-3 | break G-3 by deleting the session comparison. Same method, red at row 4's `AgentSessionId` assertion.
- PC-4 | break G-4 by deleting the attempt comparison. Same method, red at row 5's attempt assertion. Row 1 still mismatches on the token.
- PC-5 | break G-5 by deleting the zero-row return. Same method, red at row 1 `cleanupCalls.ShouldBe(0)`. Row 1's status assertion still passes.
- PC-6 | break G-6 by comparing status to `Failed` instead of `Dispatched`, so a current row matches zero. `Arm1_current_attempt_still_fails` red at `stored.Status.ShouldBe(AgentTaskStatus.Failed)`.
- PC-7 | break G-7 by removing the detach before the in-transaction `SaveChanges`. Same method, red at the same status assertion, because the tracked Dispatched snapshot is saved back. Separate cycle from PC-6.
- PC-8 | break G-8 by passing null at Admission.cs:203 on every path. `Crash_before_enqueue_delivers_one_user_prompt` red at `complete.Count.ShouldBe(1)`.
- PC-9 | break G-9 by deleting `|| task.DispatchedAt is null` at 8609-8610. `a_dispatch_failure_owns_a_durable_obligation` red at `AgentTaskLandNotifications.SingleAsync(n => n.TaskId == task.Id)` (count 0). Filter `/*/Antiphon.Tests.Application/AgentTaskDispatchFailureTests/a_dispatch_failure_owns_a_durable_obligation`.
- PC-10 | break G-10 by moving the `NotifyFailedTaskAsync` call at 212-213 to before `CommitAsync` (209), still inside the transaction. `Crash_before_enqueue_delivers_one_user_prompt` red at the arrange `SessionQueuedMessages` count `ShouldBe(0)`.

Each baseline and restored phase: 1 executed, 1 passed, 0 failed, 0 skipped, exit 0. Each mutant phase: 1 executed, 0 passed, 1 failed, 0 skipped, exit 1, at the assertion named above.

### Out of scope

The plan's out-of-scope list. Also the CARD-2400 and CARD-2291 ranges in Inspection, arm 2, `FailAsync`'s other callers, the post-claim database path at 770-777, and a live runner or phone-home process. S3 and S4 Code run as two lands, S4 first.

### Existing tests affected

No migration, public DTO, route, operation label, remote script, or statement budget. The new classes are `DeliveryWatchdogConditionalFailTests` and `PostClaimCallerNoteTests`. The plan's impacted-class table still names the Final roster that is outside these checkpoint rows. PC-9's method is `AgentTaskDispatchFailureTests.a_dispatch_failure_owns_a_durable_obligation`. The neighbour `a_dispatch_that_throws_before_a_session_exists_tells_the_caller` stays green and is not a checkpoint row and not a positive-control filter.

### Cost

Ordinary V/R floor is the sum of `EstimatedMinutes` for the rows that dispatch runs. S4 Code is CP-3 + CP-4 = 28 minutes. S3 Code is CP-1 + CP-2 = 28 minutes. The table sums to 56. A four-row invocation is not a Code run; 56 minutes would owe an R1 Debug task, and these two commits are not one tree. Each dispatch is 28, under 30, so no Debug task is owed. No measured p95 exists for either class. EstimatedMinutes 14 stays the plan's provisional build ceiling (census p90 784 seconds plus 12 seconds startup, not this SHA). Derived row timeout is `max(15, 3 * 14)` = 42 minutes, under the 45-minute advisory, so the row does not warn. Derived total for one dispatch is `max(30, 2 * 28 + 10)` = 66 minutes. The four-row total would be `max(30, 2 * 56 + 10)` = 122 minutes. No `totalTimeoutOverrideReason`. No `--total-timeout` below the rows actually launched. Slot wait stays outside the 14. Exit 4 is not retried unleased.

R3: one container per run, one cloned schema per test. R4: the checkpoint `report.json` and TRX record the row; build and slot wait stay apart from the case (CARD-1531). R5: the 14 is provisional, CARD-1404. R10: 0 git, 0 dotnet, 0 shell, and 0 phone-home starts per new test when the harness above is used. Setup starts are the schema clone on the existing container. The 10-minute window is a past timestamp. Assertions are status, attempt, token, session, the Failed event, the notification id, the cleanup-hook count, and the complete UserPrompt. No command text. No seam to send back to Plan: the git `rev-parse` is avoided by the existing null recovery check, not by a new product seam.

PC floor is 14 minutes per phase, the same provisional build ceiling, times 3 phases (baseline, red, restored green) times 10 controls = 420 minutes. S4's three controls are 126. S3's seven are 294. A method filter leaves the rest of `Antiphon.Tests` unrun (about 25.5 minutes of suite body per phase). Across 30 phases that is about 765 minutes of suite body not run. The build remains inside the 14. One build at a time. Start a build or a checkpoint only when the one-minute load is below 16.

Code floor 28 + 28. PC floor 420. Total verification time 476 minutes before authoring and before slot queue time. All 10 controls run at Mutation. guards=10, mapped=10, missing=0, duplicate PC maps=0.

### Mutation pack

After the S4 land, on that SHA: PC-8, PC-9, PC-10, each with filter `/*/*/PostClaimCallerNoteTests/Crash_before_enqueue_delivers_one_user_prompt` except PC-9, whose filter is `/*/*/AgentTaskDispatchFailureTests/a_dispatch_failure_owns_a_durable_obligation`. After the S3 land, on that SHA: PC-1 through PC-5 on `/*/*/DeliveryWatchdogConditionalFailTests/Arm1_lost_ownership_does_not_overwrite_a_newer_attempt`, then PC-6 and PC-7 on `/*/*/DeliveryWatchdogConditionalFailTests/Arm1_current_attempt_still_fails`. One control at a time. Re-lease every build. Restore every edit before the next control. Code does not run this pack.

