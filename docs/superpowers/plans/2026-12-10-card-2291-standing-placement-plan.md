# CARD-2291 standing placement credential and busy check

## Problem and evidence

CARD-2291 (InProgress, High/Normal, rank 7, platform Any, id `524be25d-92ea-4e46-8afb-b6760edc8907`) still has two open standing-session rows. The warm-worker handoff and the checkpoint owner guard are already specified in [the warm handoff plan](2026-12-05-card-2291-warm-handoff-repair.md) and [the checkpoint owner plan](2026-12-05-card-2291-checkpoint-owner.md). This plan is only the two standing rows.

Re-read on 2026-12-10 against `origin/master` `1c15bd3f9021326e1d4cbc0c60a9b110366e5baa`. That commit is a descendant of `37da64127`. `git diff 4170e7165a64ec1c6509231a3ff36ecd42f94fd1 1c15bd3f9021326e1d4cbc0c60a9b110366e5baa` is empty for `AgentTaskDispatcher.cs` and `AgentTaskService.cs`. The line numbers below are that tree.

Both gaps are open. Neither is already fixed.

Complexity is **small**. One method decides both outcomes. No new type, project, migration, route, or settings field. This is not a structural change.

`GET /api/runner-defaults` answered revision 2 with a global runner preference. `GET /api/session-runners` answered 200. Checkpoints omit `--runner` and `--platform`. The witnesses are portable: one cloned PostgreSQL schema and an in-process checkpoint tool. Lane is the default portable placement.

## Ground truth

| Gap | Card wording | Current master | Verdict |
|---|---|---|---|
| Standing credential | A standing worker started for task A keeps A's task credential after placement hands the seat to B. The assignment endpoint finds settled A and returns `ended`, so B exits 7. Cited near dispatcher 6966 and 9479, and `AgentTaskService.cs` 313. | Fresh launch mints or retains `ANTIPHON_TASK_TOKEN` in `FinishDispatchedLaunchSpecAsync` at 6979-6997, and that comment says attaching or reusing a live session must keep the existing credential. Warm reuse moves the hash at 9239-9247 through `LockPreviousTokenOwnerAsync` (8693-8705). `PlaceOnStandingAgentAsync` (9387-9518) does not. At 9495 it assigns `claimed.ConcurrencyToken = Guid.NewGuid()`, the same revision bump warm reuse does at 9236. The comment at 9498-9502 discards the **bearer**, not that revision: "The task's own bearer token is discarded rather than rebound." `ReadCurrentAssignmentAsync` (298-318) resolves one `TokenHash`. A settled row, or a Stopped, Stopping, or Failed session, returns `ended` at 313-314. `IX_AgentTasks_TokenHash` (snapshot 1654-1655) is not unique. The post-reuse commit already drops B's unused raw token at 6205-6213 for every `Reused` outcome, including standing. | Open. The revision bump at 9495 is not the defect. The missing bearer rebind is. Do not edit 6979-6997 or 9236-9247. |
| Standing busy check | Placement permits B while A is Blocked. After B settles, the endpoint no longer answers with B and answers with A again. Cited near dispatcher 9439 and `AgentTaskService.cs` 332. | The live-composer check at 9458-9462 counts only `Dispatched` and `Working`. `DescribeAgentWaitAsync` repeats that pair for a standing agent at 1858-1862, and a miss returns `StandingAgentNoSession` (1866-1867). The pool arm of the same method already includes `Blocked` at 1839-1844. `ReadCurrentAssignmentAsync` returns a live `Blocked` row at 315-317. `AgentTaskStatus` has no other open non-terminal value that still owns the composer: `Queued` has no session yet, and Succeeded, Failed, and Canceled are settled. Reuse runs only for `WorkspaceMode.Shared` (6160). A ReadOnly occupant does not take the shared-writer hold; `a_busy_standing_agent_writes_one_held_event` says so at its occupant setup. | Open. Blocked is still a live composer. The service method is the reader; this slice does not edit it. |

## Decisions

- D-1. One slice, one land, both gaps. They meet in `PlaceOnStandingAgentAsync`, and the credential witness is meaningful only once a settled occupant is allowed through the busy check. Rejected: two Code tasks. Rejected: folding this into CARD-2145, CARD-2400, or CARD-2399.
- D-2. Rebind the live bearer the way warm reuse does. After the placement has decided to deliver, call `LockPreviousTokenOwnerAsync`. When that row exists, set `claimed.TokenHash` from it and set the previous row's `TokenHash` to null in the same save. Keep `claimed.ConcurrencyToken = Guid.NewGuid()` at 9495. Replace the 9498-9502 comment so it describes the rebind. Do not add another `RawTokens.TryRemove`; 6213 already discards B's unused raw token after the reuse commit. If the locked previous row is `Dispatched`, `Working`, or `Blocked`, return `WaitForAgent` and do not move the hash. Rejected: stopping the revision bump. Rejected: editing the fresh-launch mint. Rejected: leaving two rows on the same hash.
- D-3. Add `AgentTaskStatus.Blocked` to the standing occupancy pair at 9458-9462 and to the standing arm of `DescribeAgentWaitAsync` at 1858-1862. Leave the pool arm as it is. Do not treat `Queued` as session occupancy. A Blocked standing occupant then produces `DispatchHoldDetails.StandingAgentBusy` with status `Blocked`, and the follow-up stays `Queued`. Rejected: a second occupancy helper. Two copies are the existing shape; this slice edits both and does not refactor them.
- D-4. The witnesses are two new methods on `AgentTaskPoolTests`, which already owns the standing hold fixture and the warm exit-7 witness. Each test uses `TestDbFixture.CreateIsolatedSchemaAsync` and `CreateHarness(connectionString:)`, then `SeedWarmAgentAsync`, then sets `IsPoolDelegate = false`, `AlwaysOn = true`, `Status = Running`, and `PoolIdleSince = null`, matching `a_busy_standing_agent_writes_one_held_event`. The occupant is `WorkspaceMode.ReadOnly`. The follow-up comes from `SeedQueuedTaskAsync` with no worktree path, so it is `Shared` and enters reuse. No `[Arguments]`. Rejected: a new test class. The seed helpers are private to this class. Rejected: a class-wide filter. That class is the pool suite.
- D-5. Red commit first, then the production fix. CP-1 runs on the test commit and both methods fail. CP-2 runs on the fix commit and both pass. A green CP-1 is a stub. Code commits the tests, runs CP-1, commits the fix, and runs CP-2. Rejected: a production change in the red commit.
- D-6. Code stays on its own task branch and pushes it fast-forward only. Landing rebases onto the target. This plan does not tell Code to rebase or to merge `origin/master` into that branch. A merge commit is a land-gate refusal.
- D-7. No migration, public DTO, route, operation label, remote script, or statement budget. `GET /api/agent-tasks/current-assignment` keeps its shape; the standing handoff resolves that bearer to B. Activation is the server process that hosts the dispatcher. This plan does not restart it, and a master land is not activation. The slice adds no session that waits for input. An existing Blocked row still waits for a reply. Parking stays dormant (CARD-1083), with no new release deadline.

### Operator defaults

No operator choice is required to dispatch TestDesign. The defaults above are D-1 through D-7.

## Slices

### S1. Standing placement

Files:

- `server/Application/Services/AgentTaskDispatcher.cs`: standing arm of `DescribeAgentWaitAsync` (1858-1862); `PlaceOnStandingAgentAsync` busy check (9458-9462), previous-owner lock, bearer move, and the comment at 9498-9502. The revision assignment at 9495 stays.
- `tests/Antiphon.Tests/Application/AgentTaskPoolTests.cs`: the two methods below.

`blocked_read_only_occupant_keeps_the_shared_follow_up_queued`

Arrange a standing agent and a live session as in D-4. The occupant is ReadOnly, `Blocked`, `AgentId` and `AgentSessionId` set to that agent and session. Dispatch the Shared follow-up with one `TickAsync` or `DispatchQueuedAsync`, the same entry the busy-standing test uses. On the red commit the follow-up becomes `Dispatched` and a Dispatched event starts with `Delivered into standing agent`. The intended failure is `Status` equal to `Queued`, then one `Held` event whose detail is `DispatchHoldDetails.StandingAgentBusy(agentName, short id, AgentTaskStatus.Blocked)`. A throw before that status assertion is a fixture fault and does not count as the red witness. A hold whose detail is the shared-writer lease also does not count: the occupant must be ReadOnly so the witness reaches standing occupancy.

`settled_credential_is_rebound_before_the_follow_up_starts`

Same standing agent and live session. Occupant is ReadOnly, `Succeeded`, with `TokenHash` from `AgentTaskService.NewToken()`, and `DispatchedAt` in the past. Dispatch the Shared follow-up. These assertions are already true on master and must stay true: follow-up `Dispatched`, `AgentSessionId` equal to the live session, one Dispatched event starting with `Delivered into standing agent`. The assertions that fail on current master, and so make the red commit red, require the occupant's `TokenHash` to be null, the follow-up's `TokenHash` to equal that hash, and exactly one `AgentTasks` row to carry the hash. Then start the checkpoint tool the way `a_checkpoint_starter_uses_the_new_task_after_a_warm_handoff` does for transport `answered`: slots off, environment `ANTIPHON_TASK_TOKEN` equal to the raw token, `ANTIPHON_TASK_ID` equal to the occupant's id, `ANTIPHON_SESSION_ID` equal to the live session, and an in-process handler that calls `AgentTaskEndpoints.ReadCurrentAssignmentAsync`. The `Launch` delegate returns `Environment.ProcessId` and starts no process. On the red commit the run exits `CheckpointTool.ExitCodes.OwnerEnded` (7) and the output contains `CHECKPOINT owner owner-ended`. On the fix commit the exit is `CheckpointTool.ExitCodes.Green`, `request.json` `OwnerTaskId` is the follow-up, and `OwnerAttempt` is the follow-up's attempt. A failure of the already-green `Dispatched` assertion means the witness treated a settled occupant as busy. That is the wrong fault.

Positive controls, for SourceLanding Mutation, not for Code or these rows. One method each, then restore the source before the next:

| PC | Mutation | Filter | Expected red |
|---|---|---|---|
| PC-1 | Remove `Blocked` from the 9458 predicate only | `/*/*/AgentTaskPoolTests/blocked_read_only_occupant_keeps_the_shared_follow_up_queued` | follow-up becomes `Dispatched` |
| PC-2 | Remove `Blocked` from the 1858 predicate only | `/*/*/AgentTaskPoolTests/blocked_read_only_occupant_keeps_the_shared_follow_up_queued` | follow-up stays `Queued` and the hold detail is not `StandingAgentBusy` with `Blocked` |
| PC-3 | Skip the `TokenHash` move and the null-out | `/*/*/AgentTaskPoolTests/settled_credential_is_rebound_before_the_follow_up_starts` | hash remains on the settled occupant and the tool exits 7 |

Zero executed tests, or a build or fixture error, is not a red control.

## Ordering against in-flight dispatcher work

| Work | Files it owns | Overlap with S1 |
|---|---|---|
| CARD-2145 S4 | `AgentTaskDispatcher.Admission.cs` | None. |
| CARD-2145 S3 | `AgentTaskDispatcher.cs` around 2888, 4403, and 8504 (`FailNeverStartedAsync`, the arm-2 delay hook, `TryFailArm2ConditionalAsync`) | Same file, different methods. S1 does not edit those statements. |
| CARD-2400 | Watchdog loop in `AgentTaskDispatcher.cs`, plus `RunnerTerminalSession.cs` and `GrokStartupReadiness.cs` | Same file for the watchdog only. S1 does not edit the watchdog, and it does not edit the other two files. |
| CARD-2399 | `SessionMessageQueueService.cs` | None. |

S1 is its own land. It does not wait on those cards, and it is not combined with them. The hunks do not share statements, so a later land rebase is a line shift rather than a behavior merge. Code does not rebase this work and does not merge `origin/master` into its branch (D-6). Landing performs that rebase.

## Existing tests affected

No migration, public DTO, route, operation label, remote script, or statement budget changes.

[tests/impacted-classes.json](../../../tests/impacted-classes.json) (CARD-1782):

| Slice file | Row id | Classes owed at Final, not in the slice checkpoint |
|---|---|---|
| `AgentTaskDispatcher.cs` matches `AgentTaskDispatcher*.cs` | `dispatcher-ref-only-composition` | `PhoneHomeRollingRunnerTests`, `RefOnlyProductionCompositionTests`, `DelegationTestServicesTests`, `DelegationHarnessCensusTests` |
| `AgentTaskDispatcher.cs` is named exactly | `land-notification` | `AgentTaskLandHeldNotificationTests`, `AgentTaskLandNotificationParkFollowUpTests`, `AgentTaskLandNotificationPersistenceTests`, `AgentTaskLandNotificationReconcileLoadTests`, `AgentTaskLandNotificationRecoveryTests`, `AgentTaskLandNotificationRescanTests`, `AgentTaskLandReceiptTests`, `AgentTaskLandReceiptWatermarkSafetyTests`, `AgentTaskLandReceiptWatermarkTests`, `ExpectationDebtTests`, `LandReceiptScanCacheTests`, `PreDispatchFailureDeliveryTests`, `ReceiptScanDestinationIntegrationTests` |

`AgentTaskService.cs` is not edited, so the assignment route's contract tests stay neighbors. `a_busy_standing_agent_writes_one_held_event` keeps a `Working` occupant and a null `TokenHash`, so the new `Blocked` arm and the hash move leave it green. `a_follow_up_behind_a_blocked_task_writes_one_held_event_naming_it` uses a pool delegate; its `PinnedAgentParkedOn` detail stays on the pool arm. No OS branch.

## Performance budget

No test was executed for this plan. The reading is `origin/master` `1c15bd3f9021326e1d4cbc0c60a9b110366e5baa` on this Linux worktree. The two methods do not exist yet, so there is no measured p95. The figures are provisional. `docs/investigations/2026-11-30-dev-loop-speed.md` measured granted `Antiphon.Tests` checkpoint builds at median 507 seconds and p90 784 seconds (n=105), flat from load 15 through 45+. That census is not this SHA and is not a p95 of these methods. Each closed row uses `EstimatedMinutes` 14, which covers 784 seconds plus that census's 12-second startup median for a row of two tests. Two times 784 seconds is 26.2 minutes. The importer's row ceiling is `max(15, 3 * EstimatedMinutes)` = 42 minutes. The product `3 * 14` is 42, which stays under the 45-minute advisory, so the row does not warn. Do not add an explicit row timeout above that derivation. Do not set `totalTimeoutMinutes`. No `totalTimeoutOverrideReason`.

A selection, row, batch, or run observed over 30 minutes gets a Debug task with that timing. Each checkpoint invocation is one row of two methods. Fourteen minutes is under that line, so no Debug task is owed yet. The two rows are two commits. Code runs one `--after` per invocation. A whole-table invocation would sum to 28 minutes and stays under 30; Code still runs them on their own commits because the red tree and the fix tree are not one tree.

Selection: the two new `AgentTaskPoolTests` methods. Project: `tests/Antiphon.Tests`. Category: the class's existing `Integration` category, real Postgres, no downstream app, no AppHost, no runner process, no git, no phone-home process. The class carries `[NotInParallel]`. These methods add no limiter and no new process.

Phases, all provisional:

| Phase | Owner |
|---|---|
| Container start and readiness | `TestDbFixture`, once per run, not per test |
| Schema | One cloned database per test from `TestDbFixture.CreateIsolatedSchemaAsync` |
| Seed | One standing agent, one live session, one occupant, one queued Shared follow-up. The credential test also copies the already-loaded checkpoint assembly into a temp directory |
| Body | One dispatch tick. The credential test adds one in-process `CheckpointApp.StartAsync` with slots off, a fake clock, and a handler that calls the assignment endpoint in process. No sleep and no 10-minute watchdog |
| Teardown | Fixture dispose of that schema and the temp directory |
| Build and slot wait | Outside the case budget. The checkpoint row reports them separately (CARD-1531) |

Recording: the checkpoint row's `report.json` and TRX under its results root (gitignored). Membership is the two methods on that row. External calls are Postgres through the shared fixture. The assignment HTTP call is in process. Unavailable phases stay unknown. Build time and build-slot wait are reported apart from case time.

The same census reports `Antiphon.Tests` slot-wait median 45 seconds and p90 421 seconds. Slot wait stays outside `EstimatedMinutes`. Exit 4 is reported and is not retried unleased.

R10. Every new test starts zero git, dotnet, shell, or phone-home processes. Setup is one cloned database from the container the run started once. The checkpoint `Launch` delegate returns `Environment.ProcessId` and does not start a process. Assert status, the hold detail, the single hash owner, the exit code, and `OwnerTaskId`. Do not assert command text.

## Checkpoints

The closed rows are the one `### Checkpoints` table. TestDesign adds the verification design around this table and does not add a second `### Checkpoints` heading. Red and green are different commits, so they do not share a build. `Min` is the executed count. Failed tests count as executed. There are no `[Arguments]` rows. The method segment is a parenthesized OR with a trailing `*` on each operand and no slash inside the parentheses.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Tests -> bin-c2291-standing-red/` | standing-red | `/*/Antiphon.Tests.Application/AgentTaskPoolTests/(blocked_read_only_occupant_keeps_the_shared_follow_up_queued*)\|(settled_credential_is_rebound_before_the_follow_up_starts*)` | both witnesses red | 2 executed, 0 passed, 2 failed, 0 skipped, exit 1 | 2 | 14 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2291-standing/` | standing-placement | `/*/Antiphon.Tests.Application/AgentTaskPoolTests/(blocked_read_only_occupant_keeps_the_shared_follow_up_queued*)\|(settled_credential_is_rebound_before_the_follow_up_starts*)` | both witnesses | 2 executed, 2 passed, 0 failed, 0 skipped, exit 0 | 2 | 14 |

A green CP-1 is a stub and does not count. CP-1's failed tests are the two methods above. The blocked method's first broken assertion is `Queued`. The credential method's first broken assertion is the hash still on the settled occupant, or exit 7 when the hash assertion is ordered after the already-green dispatch assertion. A zero-test TRX is not a red witness.

Code runs one invocation per commit:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-10-card-2291-standing-placement-plan.md --after S1-red --expected-source-sha <test-commit sha>`

and the same command with `--after S1` on the fix commit. Head mode. Omit `--runner` and `--platform`. Start a row only when the one-minute load is below 16. The tool takes its own build slot. A row already admitted keeps running if the load later rises. Exit 75 means wait. Exit 4 means the row did not run: report it, and do not retry unleased or with `--no-slot`.

Direct `dotnet build` stays on native `bin/` and `obj/` and does not pass `OutputPath`. The paths above are the row outputs, each ending in a forward slash.

## Out of scope

- The warm-pool hash move at 9236-9247 and the fresh-launch mint at 6979-6997.
- The `ConcurrencyToken` revision bump at 9495.
- `AgentTaskService.ReadCurrentAssignmentAsync`, the checkpoint tool, and `TaskOwnerGuard`.
- The pool arm of `DescribeAgentWaitAsync`.
- CARD-2145 S3 and S4, CARD-2400, and CARD-2399.
- `Queued` as standing session occupancy.
- Session parking, and any new session that waits for input.
- A server restart. Activation is a separate check after land.
