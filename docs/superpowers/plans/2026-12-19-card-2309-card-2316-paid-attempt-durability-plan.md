# CARD-2309 + CARD-2316 plan: every paid review attempt has a durable identity, and a walk commits only while it holds its claim

Cards:
- CARD-2309, "Review verifier: paid attempts not durable across a crash and lease ownership not fenced through the failure commit". Board InProgress.
- CARD-2316, "Direct reviewer: initial launch has no durable handle and a receipt write failure can leave a paid call unbilled". Board Backlog.

Triage round three judged them one Plan. CARD-2316 asks for "one durable attempt-identity design for both the verifier and the direct reviewer".

- Base: `origin/master` 88ca9b71c07f171f93718624eb84505a56a9e514 (2026-12-19). Plan task f17ca99c, branch `feat/card-task-f17ca99c`.
- Lane: server2 (Linux). `GET /api/runner-defaults` says `globalRunnerId=server2`, and `GET /api/session-runners` lists desktop (windows), server2 and server2-temp (linux). Omit `--runner` and `--platform`: nothing here is OS-specific.

## Outcome of the master check

Both cards are **still open on current master**. Neither is a duplicate of the other or of a landed card.

- **The prerequisites landed upstream, not from the Antiphon branches.**
  - CARD-2298 is Done through GitHub #151: `421fa446d2` (the verifier falls back to the next entry) and `85a5c0dac9` (the status text keeps the reason).
  - CARD-2297 is Done through GitHub #152: `b89606af28` (price table) and `cb57675f1d` (CLI calls priced too).
  - The cards' line numbers point at the unlanded branches `feat/card-task-eac5e552` and `feat/card-task-718de084`.
  - Two things those branches carried are **not on master**: the CARD-2298 round-3 "remaining-lease check before dispatching an entry", and the CARD-2297 round-2 "retry reserved before launch with a conditional update". No `reserv*` or lease check exists in `ReviewReviewSteps.cs`, `CliReviewAgentRunner.cs` or `CompletionChain.cs`.
- **The two cards are the same family on different paths.**
  - CARD-2309 is the verifier's completion chain and the executor lease.
  - CARD-2316 is the in-process reviewer runners and the Refresh retirement.
  - They share one idea: a paid attempt is written down under its own identity before the code moves past it. They share no code path, so this plan keeps them as independently landable slice groups (D-1).

## Ground truth (card assumes vs code at 88ca9b71c0)

| # | Card assumes | Code at 88ca9b71c0 |
|---|---|---|
| G-1 | 2309(1): a verifier response stays in memory until the node is saved | True. `VerifyAsync` (`server/Application/Review/Execution/ReviewReviewSteps.cs:1447`) collects every chain call in a local `calls` list (`:1620-1660`). Usage reaches the execution and the run only in `StepAsync` after the node returns (`server/Application/Review/ReviewWorkflowExecutor.cs:564`, `:569`). Nothing is saved between chain calls. |
| G-2 | 2309(1): cancellation loses the paid calls; resume re-asks `primary` | True. `VerifyAsync` catches only `DecisionChainException` (`:1633`). `CompletionChainCanceledException` (it carries the paid calls, `server/Application/Review/Decisions/CompletionChain.cs:22-26`) reaches `StepAsync`'s cancellation catch (`ReviewWorkflowExecutor.cs:491`). `ReleaseAsync` (`:862-875`) saves the node as Pending and the run as Queued, and the calls' cost is dropped. The next walk starts verify at entry 0. On master no test asserts the re-run; the "green test expects `primary` again" was on the unlanded branch (grep found no verify resume test). Prompt nodes (`ReviewPromptSteps.cs:101-106`) and chain reviewers (`ChainReviewAgentRunner.cs:87-103`) already keep cancelled spend. Only verify drops it. |
| G-3 | 2309(1): Units mode loses earlier scorer charges on a later cancellation | True. `ReviewVerifyUnits.BuildAsync` (`server/Application/Review/ReviewVerifyUnits.cs:74`) sums scorer usage in a local (`:145-146`) and returns it only at the end (`:175`). `selectionUsage` is assigned only on return (`ReviewReviewSteps.cs:1508`). |
| G-4 | 2309(2): under stop policy the PR status write runs before the failure commit | True. In the `default:` (Failed) branch of `StepAsync`, `await ReportFailureAsync(...)` (`ReviewWorkflowExecutor.cs:606`) runs before `SaveAndPublishAsync` (`:615`). `ReportFailureAsync` (`:648-659`) awaits `walk.SetStatusAsync`, a code-host HTTP call (`server/Application/Review/Execution/ReviewWalk.cs:966-983`). |
| G-5 | 2309(2): lease ownership is not fenced through the commit | True. The lease is `ReviewRuns.UpdatedAt` alone. `ClaimAsync`, `ClaimQueuedAsync` and `ReclaimRunningAsync` (`server/Infrastructure/Data/ReviewWorkflowExecutorStore.cs:35-46`) take a run whose `UpdatedAt < now - Lease`, and no owner identity is stored. `SaveIfOpenAsync` (`ReviewWalk.cs:204-218`) and `SaveReviewerIfCurrentAsync` (`:187-197`) check only "not terminal" and "iteration current" under `LockRunWriteAsync`. A stale executor can commit after a takeover. So can its `FailRunAsync` (`ReviewWorkflowExecutor.cs:281-310`) and its `SupersededAsync` writes (`:828-858`). |
| G-6 | 2309(2): a forward wall-clock jump opens a takeover while the first executor's relative timer runs | True, as a consequence of G-5: takeover compares wall clocks (`Now() - Lease`). The relative timer the card names was the unlanded remaining-lease check. Master has only the Prompt node's total bound, lease minus 10 s (`ReviewPromptSteps.cs:145-150`). |
| G-7 | 2309(3): an older executor resuming a Pending row replaces its totals and call list | True for any per-attempt state this plan adds. The old `StepAsync` assigns `execution.CostUsd = usage.CostUsd` (`:564`) and replaces `OutputJson` (`StoredOutput`, `NodeDecisionFields.cs:46-55`). `ReviewTraceExport.StoredCalls` (`ReviewTraceExport.cs:448`, `:704`) reads the `decisionCalls` key. |
| G-8 | 2316(1): the first reviewer launch is not durable before it starts | True. `CliReviewAgentRunner.RunAsync` mints the handle, starts `ExecuteAsync` on `Task.Run` and returns `Pending(handle)` (`server/Application/Review/CliReviewAgentRunner.cs:131-147`). The walk makes the handle durable only at the post-call `SaveReviewerIfCurrentAsync` (`ReviewReviewSteps.cs:753`). `ApiReviewAgentRunner` has the same shape (`ApiReviewAgentRunner.cs:104-116`). If that save is lost (an uncertain commit, or a failed save followed by `FailRunAsync`'s fresh scope), the child stays open with no handle. Refresh then has nothing to stop, and the next iteration launches again; the first call's answer is saved under a handle nobody holds. |
| G-9 | 2316(2): a receipt write failure leaves the completed call unbilled | True on the Refresh path. The poll marks the in-memory run `Taken` (`CliReviewAgentRunner.cs:203`, `ApiReviewAgentRunner.cs:222`). Usage is added in memory (`ReviewReviewSteps.cs:2286-2318`). The exception from the save becomes a Failed node (`ReviewWorkflowExecutor.cs:500`). Refresh retires the open child and calls `StopAsync` (`ReviewService.cs:1112`, `:1149`, `:1179-1205`), which returns **null for a `Taken` run** (`CliReviewAgentRunner.cs:221`, `ApiReviewAgentRunner.cs:241`). After a restart the run is unknown, and `StopAsync` returns null (`:216-217`) even though the answer is in `ReviewAgentAnswers` (GitHub #330, `:570-598`). Outside Refresh the gap closes on its own: a re-walk re-polls a `Taken` run and gets the same result again (`:196-205`). |
| G-10 | 2316(2): "the existing witness restores the pending row itself" | Accepted. `ReviewAgentAnswerRecoveryTests` drives the runner directly, not the executor through a failed write. |

## Decisions

The defaults below are the plan. Only **D-2** needs the operator, because it adds a migration.

- **D-1 One design, three slice groups that land independently.**
  - Group A (lease) first: the claim fence (D-2) and the reorder (D-3).
  - Group B (verifier attempts) next, because its per-attempt saves pass through the fence.
  - Group C (direct reviewer) is independent of A and B and can run in parallel with either.
  - Rejected: one big Code task. Its review surface spans the executor, the chain, verify and two runners.
- **D-2 (OPERATOR) Fence with a claim id column. Recommended: option A.**
  - **A (recommended).** Add the additive nullable column `ReviewRuns.ExecutorClaimId uuid`.
    - All three claim updates (`ClaimAsync`, `ClaimQueuedAsync`, `ReclaimRunningAsync`) set it to a `Guid` the executor mints for that claim.
    - The walk carries its claim id (`ReviewWalk.ClaimId`). Every walk commit checks it under the run write lock, through a new `IReviewWalkStore.HoldsClaimAsync(runId, claimId)`: `SaveIfOpenAsync`, `SaveReviewerIfCurrentAsync`, `SupersededAsync`, `FailRunAsync` and `ReleaseAsync` (the last through `SaveIfOpenAsync`).
    - On a mismatch the walk discards its changes and throws `ClaimLostException`. `WalkOnScopeAsync` logs it at Information and does **not** call `FailRunAsync`.
    - Only claims write the column, so the fence has no false positives.
  - **B (rejected).** Compare `UpdatedAt` with the walk's last write. About 33 writer sites in `ReviewService*.cs` set `run.UpdatedAt`, so a benign Refresh or decision write would fence a healthy walk. Its node would then re-run and pay again.
  - **C (rejected).** A Postgres session advisory lock for the walk. It needs a dedicated connection outside EF's unit of work, and a dropped connection releases the lock while later saves on other pooled connections go unfenced.
  - **D (rejected, cheaper).** Reorder only (D-3), plus the per-attempt saves renewing the lease. No migration and no migration check rows, but it does not meet the card's "fence ownership through that commit" acceptance.
  - Tests affected by A: see "Existing tests affected".
- **D-3 Commit the failure before publishing it.** `StepAsync` records `reportFailure = true` in the Failed branch, and after `SaveAndPublishAsync` returns it calls `ReportFailureAsync` (still best effort).
  - Spend and exhaustion are in the same commit (`:556-570`, before the switch).
  - Warnings are unaffected: `execution.Warnings` is built before the switch (`:547-550`), so today's status refusal never reached the summary either.
  - The audited host writes record through their own scopes (`CodeHostRouter.AuditWrites`, `CodeHostRouter.cs:101-118`).
  - Rejected: putting a timeout on the status write while keeping it before the commit. That narrows the window but does not close it.
- **D-4 Spend a fenced walk could not commit is added to the run total.** When a per-attempt verify save (D-5) is refused because the claim was lost, the helper adds the attempt's cost to `ReviewRuns.CostUsd` with one unfenced atomic `ExecuteUpdate` (the shape of `AddStoppedUsageAsync`, `ReviewServiceStore.cs:119-121`). It then logs a warning naming the run and the attempt id. The node row belongs to the new claimant and is left alone. Rejected: dropping the charge.
  - The direct-reviewer equivalent needs no code. A take refused by the fence leaves the child open with its handle. The new claimant re-polls it in the same process, or recovers it from `ReviewAgentAnswers` after a restart (GitHub #330), and bills it.
- **D-5 The verifier's attempt ledger lives in the node row, with no new table.**
  - While verify runs, `execution.OutputJson` holds `{"decisionCalls":[...], "verifyAttempts":[...]}`. Old readers see the ordinary `decisionCalls` shape and ignore `verifyAttempts`.
  - Each attempt holds an id (`Guid`), the asked candidate ids, the chain entry, a state (`started`, `finished` or `interrupted`) and its `DecisionCall`. An admitted answer also stores the parsed per-candidate facts and worth (probability and reason) and its served-by.
  - "Save before advancing" means `CompletionChain.CompleteAsync` (the GitHub #151 overload, `CompletionChain.cs:73`) gains an optional `ICompletionAttemptObserver`, awaited inside the entry loop:
    - `StartingAsync(entry)` runs before the provider call;
    - `FinishedAsync(call, admittedText)` runs after each recorded call (skipped, failed, schema-failed or admitted) and before the next entry.
  - Verify's observer writes the ledger and the cost delta (D-7), then calls `walk.SaveIfOpenAsync`, which is fenced and renews `UpdatedAt` (a heartbeat per attempt).
  - On a step re-run, verify rebuilds `calls`, `answers`, `remaining` and `firstEntry` from the ledger, and asks only what is left.
  - Rejected: an attempts table (a migration, a second schema contract and more check rows for no extra guarantee). Also rejected: saving only when `CompleteAsync` returns, which loses a paid schema failure when a later entry crashes.
- **D-6 An ambiguous in-flight attempt is reconciled as "interrupted" and then retried.**
  - On resume, a `started` attempt with no `finished` becomes a recorded call with outcome `Interrupted`, 0 tokens, `CostUsd` 0 and `CostSource = unpriced`. Its reason reads "interrupted before its answer was recorded; the provider may have charged it".
  - Then the same entry is asked again. The ledger sum is honest: nothing invented, and the unknown charge is flagged on the call and in the node summary.
  - Rejected: estimating the cost from the request size. HTTP providers report no tokens for a dropped call, so an estimate would invent money. Also rejected: skipping the entry, which changes the chain's fallback semantics.
- **D-7 Charges are booked when they happen, and the executor adds only the remainder.**
  - `NodeUsage` gains `PrechargedUsd` (default 0). Each finished paid attempt adds its cost to `execution.CostUsd` and `walk.Run.CostUsd` in its ledger save.
  - At the end verify returns the full total, with `PrechargedUsd` set to the booked part. `StepAsync` keeps assigning `execution.CostUsd = usage.CostUsd` and changes `walk.Run.CostUsd += usage.CostUsd` to `+= usage.CostUsd - usage.PrechargedUsd`.
  - Only verify sets the field, so every other node is byte-for-byte unchanged.
- **D-8 Units scorer charges are booked per scorer call, and the scores are not checkpointed.**
  - `BuildAsync` gains an optional `Func<NodeUsage, Task>? booked`, awaited after each `ScoreAsync` (`ReviewVerifyUnits.cs:145`). Verify books it as a `selection` ledger entry.
  - A resume re-scores, which is a real second payment, recorded as one.
  - Rejected: checkpointing the unit contexts, which would put large file text in the node row.
- **D-9 Rollback is documented, not guarded (2309(3)).**
  - Add to `docs/features/012-review-engine/design.md` §3.4:
    - The executor claim fence and the verify attempt ledger.
    - An older server that resumes a verify started under this change re-runs it from the start, and overwrites that execution's call list and totals. The run total keeps every attempt booked in a committed save.
    - An older server claims without writing `ExecutorClaimId`, so a mixed-version fleet is not fenced.
  - Rejected: a guard. Old code cannot honor it.
- **D-10 The initial reviewer launch is reserved before it starts (2316(1)).**
  - `IReviewAgentRunner` gains `string? ReserveHandle(ReviewAgentRequest request) => null`, and `ReviewAgentRequest` gains `string? ReservedHandle { get; init; }`.
  - The CLI and API runners mint `HandlePrefix + Guid:N`. `SelectedReviewAgentRunner` and the `ReviewModelCache` wrapper delegate. `ChainReviewAgentRunner` returns null when the group runs a completion chain and delegates otherwise.
  - In `ReviewReviewSteps`, when `previous?.Handle is null`, the walk asks for a reservation. It writes the child's `ReviewerOutput` with that handle and the summary "reviewer starting (handle)", saves it (`SaveReviewerIfCurrentAsync`, fenced), and only then calls the runner with `ReservedHandle`.
  - `RunAsync` keys the run by the reserved handle with `_runs.TryAdd`. A handle already present is polled, not launched again.
  - A reservation saved with no launch behind it (a crash in between) polls as unknown, then follows the existing Lost path (`ReviewReviewSteps.cs:566`, `MaxLostRestarts = 1`) with a fresh reservation.
  - The delegation runner is unchanged: its task identity is already reserved (`ReviewPackTaskIdentity`).
  - Rejected: deriving deterministic handles from (execution, attempt). Session-resume fallbacks relaunch at the same attempt number (`:575-620`), so those handles would collide.
- **D-11 Receipts are recovered at retirement, exactly once by the database state (2316(2)).**
  - `StopAsync` in both in-process runners returns a `Taken` run's usage. Drop `|| run.Taken` from the null guard and keep `Stopped` as the once-only guard.
  - CLI `StopAsync` for an unknown handle reads `ReviewAgentAnswers` by handle (same run id) and returns the saved usage.
  - Why this is exactly once:
    - `StopAsync`'s only caller, `ReviewService.StopReviewersAsync`, passes rows that `OpenReviewersAsync` read **under the run write lock** (`ReviewService.cs:1110-1112`, `:1570-1572`).
    - The walk bills a child in the same transaction that closes it (`SaveReviewerIfCurrentAsync` under the same lock, iteration-current check).
    - So a child that is still open has not been billed. A retired child is no longer listed, so a second Refresh cannot bill it again.
  - Rejected: a bounded retry of the receipt write in the walk. After an uncertain commit EF has already accepted the changes, so a retry writes nothing, and a retry loop would hold the run lock longer.
- **D-12 Out of scope.**
  - The unlanded remaining-lease check before a chain entry. With the fence and per-attempt saves it would only save cost.
  - Crash durability for Prompt nodes, chain reviewers and template-context usages. Prompt nodes and chain reviewers already keep cancelled spend.
  - A reviewer process killed by a server stop. Its spend is unknowable by design (in-memory runs, GitHub #247), and the Lost restart relaunches it.
  - The delegation runner.

## Blocker classes

- **Authorization.** No route, permission, credential scope or viewer check changes. The claim id is server-internal and never leaves the database, and the new interface members are internal application seams. Read isolation between signed-in users is untouched.
- **Data integrity.**
  - The fence stops a stale executor from overwriting the new owner's node, run or failure rows (D-2).
  - Billing is exactly once on each path:
    - a verify attempt is booked in its own committed save, or added to the run total when fenced (D-4, D-5, D-7);
    - an interrupted attempt is recorded as unknown, never invented (D-6);
    - a reviewer receipt is billed with the row that closes it, or at retirement when the row is still open (D-11).
  - The migration is additive and nullable, with no backfill, so rollback leaves an ignored column (D-9).
- **Availability.**
  - The fence cannot fire falsely, because only claims write it. A walk that lost its claim stops quietly while the run continues under its new owner.
  - The status write after the commit cannot hold a lease past its expiry (D-3).
  - Costs: one extra save per verifier chain call, one per scorer call, and one per reviewer launch. Each is a single-row update under the existing run lock.
  - A reservation saved without a launch costs at most one Lost restart.
- **Secrets.**
  - The ledger stores `DecisionCall` (already persisted under `decisionCalls`, with redacted diagnostics) and the verifier's probabilities and reasons (already in `VerifyOutput`).
  - Handles are not secrets, and no key, header or credential fingerprint is added.
  - The answer-store read in `StopAsync` reuses the GitHub #330 row, keyed by run id.

## Slices

| Slice | Files | Content |
|---|---|---|
| A1 red | new `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.ClaimFence.cs`; `tests/derived-impact-index.json` (regenerate: `scripts/antiphon build-slot --label c2309-index -- scripts/antiphon regenerate-derived-impact-index`) | V-1, V-2; commit before the fix |
| A2 green | `server/Application/Review/ReviewWorkflowExecutor.cs`, `server/Application/Review/Execution/ReviewWalk.cs`, `server/Application/Interfaces/IReviewWorkflowExecutorStore.cs`, `server/Infrastructure/Data/ReviewWorkflowExecutorStore.cs`, `server/Application/Interfaces/IReviewWalkStore.cs` + its EF store (`server/Infrastructure/Data/ReviewWalkStore.cs`), `ReviewRun` in `server/Domain/Entities/ReviewEngine.cs` and its model config, one migration under `server/Migrations` (scaffold with the documented `dotnet ef migrations add AddReviewRunExecutorClaim` line in [docs/database-migrations.md](../../database-migrations.md); the ID must sort after `20261219170741_RestrictCapabilityScopeDelete`), `docs/features/012-review-engine/design.md` §3.4 | D-2, D-3, D-9 |
| B1 red | new `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.VerifyAttempts.cs`; `tests/Antiphon.Tests/Review/CompletionModelTests.cs`; `tests/Antiphon.Server.Review.Tests/Review/ReviewVerifyUnitsTests.cs`; index regen | V-3..V-6 |
| B2 green | `server/Application/Review/Decisions/CompletionChain.cs`, `server/Application/Review/Execution/ReviewReviewSteps.cs` (VerifyAsync), `server/Application/Review/ReviewVerifyUnits.cs`, `server/Application/Review/Execution/ReviewWalk.cs` (`NodeUsage.PrechargedUsd`), `ReviewWorkflowExecutor.cs:569`, the D-4 helper on `IReviewWorkflowExecutorStore` | D-4..D-8 |
| C1 red | new `tests/Antiphon.Tests/Review/ReviewDirectReviewerReceiptTests.cs` (pg, harness shape of `ReviewCliFailureWorkflowTests`); `tests/Antiphon.Server.Review.Tests/Review/ReviewSupersededUsageTests.cs`, `ReviewAgentAnswerRecoveryTests.cs`, `ApiReviewAgentRunnerTests.cs`; index regen | V-7..V-10 |
| C2 green | `server/Application/Interfaces/IReviewAgentRunner.cs`, `CliReviewAgentRunner.cs`, `ApiReviewAgentRunner.cs`, `SelectedReviewAgentRunner.cs`, `ChainReviewAgentRunner.cs`, `Cache/ReviewModelCache.cs`, `Execution/ReviewReviewSteps.cs` (fan-out launch) | D-10, D-11 |

## Test strategy

All witnesses are red first, with no sleeps. Time moves only through `ControlledTimeProvider` or held `TaskCompletionSource` gates. TestDesign owns the final roster, the exact names and how each red is reached without a compile-only red.

- **V-1** `C2309_L1_pg_a_failed_node_commits_before_its_failure_status_is_posted`. Setup: the scripted host holds `SetCommitStatusAsync` for the `Error` status on a gate, and a stop-policy node fails. While the status write is held, the run reads `Failed` from a fresh scope and the node's cost is committed. Red at base: the run still reads `Running`.
- **V-2** `C2309_L2_pg_a_taken_over_walk_commits_nothing`. Two executors share one `ControlledTimeProvider`, with `LeaseSeconds` at 30, the configurable minimum.
  1. The first executor is held mid-step on a verifier gate.
  2. The clock advances past the lease. That advance is both the forward wall-clock jump and the expiry.
  3. The second executor reclaims the run and walks it to a park.
  4. The gate is released, and the first executor's late save, release and `FailRunAsync` are all refused.
  - Assertions: the persisted run, nodes and `CostUsd` equal the second executor's result, and no second failure or status write happened.
  - Red at base: the first executor's late save overwrites the node or run.
- **V-3** `C2309_V1_pg_a_paid_partial_answer_survives_takeover_and_is_never_asked_again`. A two-entry chain on scripted completions: `primary` answers 1 of 2 findings at $0.0042, and `secondary` answers the rest.
  - A commit cut after `primary`'s ledger save holds the first executor, and the second executor takes over after the lease.
  - Asserts: `primary` invoked 1 time, `secondary` 1, node `CostUsd` = run `CostUsd` = $0.0042 + secondary, and `decisionCalls` holds both calls.
  - Red at base: `primary` runs twice, and/or $0.0042 is missing.
- **V-4** `C2309_V2_pg_two_cancellations_reconcile_in_flight_calls_and_charge_each_paid_call_once`.
  1. `secondary` is held in flight and the executor is cancelled.
  2. On resume, `secondary` is held and cancelled again.
  3. On the third pass it answers.
  - Asserts: `primary` 1 invocation and `secondary` 3; two `Interrupted` calls with $0, `unpriced` and the D-6 reason; the ledger sum equals `primary` plus the final `secondary`, and equals the run total.
  - Red at base: `primary` runs three times, and every charge but the last is lost.
- **V-5** `CompletionModelTests.C2309_observer_sees_each_attempt_before_the_next_entry_starts`. Three entries: skipped (not configured), schema failure (paid) and admitted. The observer receives `Starting(0)`, `Finished(0)`, `Starting(1)`, `Finished(1, null)`, `Starting(2)`, `Finished(2, text)` in that order. A `Finished` that has not completed blocks the next `Starting` (gate).
- **V-6** `ReviewVerifyUnitsTests.C2309_units_scorer_charges_are_booked_before_a_later_batch_is_cancelled`. Units mode with two findings. The second finding's scorer call is cancelled, and the first finding's scorer usage has already been handed to the booking callback. Red at base: no booking, so the usage is lost with the exception.
- **V-7** `ReviewSupersededUsageTests.C2316_a_reserved_launch_runs_once_under_its_reserved_handle`, with 2 cases (CLI and API runner). `RunAsync` with `ReservedHandle` returns `Pending(reserved)`. A second `RunAsync` with the same reservation and no `Handle` polls the same run. The fake CLI or model counts exactly 1 invocation.
- **V-8** `C2316_R1_pg_an_interruption_between_launch_and_acknowledgement_charges_one_invocation`. The real executor, `CliReviewAgentRunner` and an in-process fake `IClaudeCli`. A transaction interceptor makes the post-launch acknowledgement commit **fail after the commit decision is unknown**: the commit is rolled back and an exception is thrown (the uncertain-commit shape). Then Refresh retires the iteration and the walk completes.
  - Asserts: fake CLI invocations 1 for that group before retirement; the retired child's `CostUsd` equals the call's priced cost; the run total adds it exactly once.
  - Red at base: the child has no handle, nothing is stopped, and the cost is missing.
- **V-9** `C2316_R2_pg_a_failed_receipt_write_after_a_paid_completion_is_billed_at_retirement`, with 2 cases. A completed reviewer's receipt save fails, case (a) as a plain failed write and case (b) as an uncertain commit that rolls back. The node fails and Refresh retires the child.
  - Asserts: the original invocation count is unchanged, the child total equals the call's cost, and the run total includes it exactly once.
  - Red at base: `StopAsync` returns null for the `Taken` run, so the cost is missing.
- **V-10** `ReviewAgentAnswerRecoveryTests.C2316_stop_after_a_restart_returns_the_saved_answer_usage`. A new runner instance (the restart) shares the same answer store, and `StopAsync(handle)` returns the saved usage once. A second stop returns null.
- **R-1 (existing, stay green).**
  - `ReviewEndToEndApiTests/(C2110_S1_pg_*)|(C328_*)`: lease resume and interrupted re-run, 14 tests.
  - `CompletionModelTests`, `ReviewCliFailureWorkflowTests`: 25 tests.
  - `ReviewSupersededUsageTests`, `ReviewAgentAnswerRecoveryTests`, `ApiReviewAgentRunnerTests`, `ReviewWorkflowExecutorUnitTests`, `ReviewVerifyUnitsTests`: 96 tests.
  - In the existing `A_call_superseded_mid_stream_*`, the once-only stop assertion stays green: `Stopped` remains the once guard.
  - `ReviewWorkflowExecutorUnitTests.FakeStore` gains the new store members and needs no behavior change.
- **R-2 (migrations, only with D-2 A).** The impacted rows below.

### Positive-control candidates (TestDesign confirms each goes red on exactly its witness)

| PC | Mutation (green source) | Must go red |
|---|---|---|
| PC-1 | Restore `ReportFailureAsync` before `SaveAndPublishAsync` | V-1 |
| PC-2 | `HoldsClaimAsync` always true | V-2 |
| PC-3 | `ReclaimRunningAsync` stops writing `ExecutorClaimId` | V-2 |
| PC-4 | `WalkOnScopeAsync` treats `ClaimLostException` like any error (calls `FailRunAsync`) | V-2 |
| PC-5 | Verify ignores the ledger on resume (starts at entry 0) | V-3 |
| PC-6 | The chain calls `FinishedAsync` after the loop instead of per entry | V-5, V-3 |
| PC-7 | The resume reconciliation drops `started` attempts instead of recording `Interrupted` | V-4 |
| PC-8 | `StepAsync` adds `usage.CostUsd` without subtracting `PrechargedUsd` (double charge) | V-3, V-4 (run total) |
| PC-9 | `BuildAsync` books only on return | V-6 |
| PC-10 | `RunAsync` ignores `ReservedHandle` (mints its own) | V-7, V-8 |
| PC-11 | The walk saves the reservation after the runner call | V-8 |
| PC-12 | `StopAsync` keeps `\|\| run.Taken` in its null guard | V-9 |
| PC-13 | CLI `StopAsync` skips the answer-store read for an unknown handle | V-10 |

## Existing tests affected (CARD-1782 impacted-classes table, `tests/impacted-classes.json`)

- **With D-2 A (the migration), three rows apply:**
  - `migrations`: `WholeMigrationHistoryTests`, `MigrationWindowGuardTests`, `BaselineEquivalenceTests`, `LegacyMigrationChainTests` (all in `tests/Antiphon.Migrations.Tests`), `RunnerDefaultMigrationTests` (`tests/Antiphon.Tests`) and `AppDbContextModelTests` (`tests/Antiphon.Server.Persistence.Tests`);
  - `persistence-model-checks`: `AppDbContextModelTests`, `SessionTranscriptSummaryMigrationInvariantTests` (Persistence.Tests);
  - `contracts` (CARD-2016 made `server/Migrations/**` select it): `ContractSnapshotTests` (`tests/Antiphon.E2E`, 8 methods; CARD-1648 `92e0a33edd` made it Linux-green).
- **Public DTOs and routes:** none. `CostSource` already admits `unpriced`, the node DTO already carries it, and `ReviewAgentRequest` and `IReviewAgentRunner` are internal application seams.
- **Operation labels, remote script functions, statement budgets:** none. No review statement-budget test exists (grep).
- **With D-2 D:** none for group A.

## Checkpoints (draft; TestDesign finalizes counts and filters)

Lane: server2. Each group runs one isolated build per project, and its rows reuse it in the same After group.

Filter roster check: no class shares a prefix with `CompletionModelTests`, `ReviewCliFailureWorkflowTests`, `ReviewSupersededUsageTests`, `ReviewAgentAnswerRecoveryTests`, `ApiReviewAgentRunnerTests`, `ReviewVerifyUnitsTests` or `ReviewWorkflowExecutorUnitTests` (grep `class <Name>\w` is empty). `C2110_S1_pg_*` and `C328_*` match 14 tests. No `C2309_` or `C2316_` method exists yet.

| CP | After | Build | Filter | Covers | Min |
|---|---|---|---|---|---:|
| CP-1 | A2 | `tests/Antiphon.Tests -> bin-c2309-tests/` | `/*/*/ReviewEndToEndApiTests/(C2309_L*)\|(C2110_S1_pg_*)\|(C328_*)` | V-1, V-2, R-1 | 16 |
| CP-2 | A2 | CP-1 | `/*/*/RunnerDefaultMigrationTests/*` | R-2 | TestDesign |
| CP-3 | A2 | `tests/Antiphon.Server.Persistence.Tests -> bin-c2309-persist/` | `/*/*/(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | R-2 | TestDesign |
| CP-4 | A2 | `tests/Antiphon.Migrations.Tests -> bin-c2309-migr/` | `/*/*/(WholeMigrationHistoryTests*)\|(MigrationWindowGuardTests*)\|(BaselineEquivalenceTests*)\|(LegacyMigrationChainTests*)/*` | R-2 | TestDesign |
| CP-5 | A2 | `tests/Antiphon.E2E -> bin-c2309-e2e/` | `/*/*/ContractSnapshotTests/*` | R-2 | 8 |
| CP-6 | B2 | `tests/Antiphon.Tests -> bin-c2309-tests-b/` | `/*/*/ReviewEndToEndApiTests/(C2309_V*)\|(C2110_S1_pg_*)` | V-3, V-4, R-1 | TestDesign |
| CP-7 | B2 | CP-6 | `/*/*/(CompletionModelTests*)\|(ReviewCliFailureWorkflowTests*)/*` | V-5, R-1 | 26 |
| CP-8 | B2 | `tests/Antiphon.Server.Review.Tests -> bin-c2309-review-b/` | `/*/*/(ReviewVerifyUnitsTests*)\|(ReviewWorkflowExecutorUnitTests*)/*` | V-6, R-1 | TestDesign |
| CP-9 | C2 | `tests/Antiphon.Server.Review.Tests -> bin-c2316-review/` | `/*/*/(ReviewSupersededUsageTests*)\|(ReviewAgentAnswerRecoveryTests*)\|(ApiReviewAgentRunnerTests*)/*` | V-7, V-10, R-1 | TestDesign |
| CP-10 | C2 | `tests/Antiphon.Tests -> bin-c2316-tests/` | `/*/*/(ReviewDirectReviewerReceiptTests*)\|(ReviewCliFailureWorkflowTests*)/*` | V-8, V-9, R-1 | TestDesign |
| CP-11 | each group | its Antiphon.Tests build | `/*/*/DerivedImpactIndexInvariantTests/committed_index_matches_the_builder` | the index includes the new files | 1 |

Red rows run in their own run at each red commit with a fresh build (CP-1-red, CP-6/7/8-red, CP-9/10-red). TestDesign sets the expected failed counts.

## Performance budget

Applies [docs/testing-and-build.md#performance-standards](../../testing-and-build.md#performance-standards).

- **Measured on server2 at 88ca9b71c0, 2026-12-19, load average 40-58 on 24 cores.**
  - `Antiphon.Server.Review.Tests` build: 5m00s compile (7m02s wall with the slot wait). The 5-class selection (96 tests) ran in **4.5 s** (83 s wall with the slot wait and host start).
  - `Antiphon.Tests` build: 10m27s compile (11m43s wall).
  - `ReviewEndToEndApiTests/(C2110_S1_pg_*)|(C328_*)` (14 tests): **1m31s**. That includes the per-class shared web host and the Postgres fixture, about 6.5 s per test.
  - `(CompletionModelTests*)|(ReviewCliFailureWorkflowTests*)` (25 tests): **24 s**.
- **Provisional, not measured here (TestDesign measures):**
  - Persistence.Tests (about 5 min build, model checks under 1 min);
  - Migrations.Tests (whole-history replay, several minutes);
  - E2E `ContractSnapshotTests` (the E2E build dominates, about 8-12 min).
- **Per-row estimates.**
  - CP-1 and CP-6 add 2-3 pg two-executor tests at about 7-10 s each, so each row is about 2 min.
  - CP-10 is 3-4 pg executor tests on an isolated schema at about 3-6 s each, plus the 25-test regression, about 1 min.
  - Unit rows are seconds. No row approaches 30 min.
  - The builds dominate: per group, one Antiphon.Tests build (about 10-12 min loaded) plus Review.Tests (about 5 min); group A adds Persistence, Migrations and E2E.
- **Phases and shared setup.**
  - The pg witnesses reuse the class-shared `ReviewEndToEndApiTests.Factory` (one host per class, `[NotInParallel("ReviewEndToEnd")]`). The C2316 class uses `TestDbFixture.CreateIsolatedSchemaAsync` per test, as `ReviewCliFailureWorkflowTests` does.
  - No new container, clone or snapshot. No real `claude` process: fake `IClaudeCli` in-process. The reviewer tests keep the assembly's `ParallelLimiter<ProcessSpawnLimit>` where a fake host process is used.
- **Clock.** Lease expiry and the clock jump move only through `ControlledTimeProvider.Advance`. Provider calls are held on gates, never timed.
- **Timeouts.** The pg witnesses use the class `StepTimeout` (60 s) per wait. That is about 2x a loaded p95 of 25-30 s for a two-executor test; TestDesign confirms with measured p95. The Review.Tests units take no timeout attribute. Row totals are derived by the checkpoint tool.

## Risks

- **R-1 Verify ledger and model cache.** The ledger records calls; the cache (GitHub #118/#150) keys requests. A resumed verify asks only the unanswered findings, so its request differs from the original and cannot be served from a stale cache entry. Unchanged first requests keep their keys.
- **R-2 Mid-step saves write other tracked changes.** The verify observer's `SaveIfOpenAsync` also saves the Running execution and run. The reviewer fan-out already saves mid-step this way. TestDesign checks that `StepAsync`'s pre-step state (`Running`, `WaitingOn=Bot`) is what lands.
- **R-3 Interrupted attempts read as $0.** They carry `unpriced` and a reason, and the node summary appends "k attempts interrupted, cost unknown". An operator reads the flag instead of trusting the sum.
- **R-4 Mixed-version fleet.** D-9: unfenced until every server runs the new code. The restart designation is SERVER on activation for both cards.
- **R-5 Land order.** Group B's fence-refused path (D-4) needs group A. If B lands first, its saves are unfenced, which is today's behavior and no regression.
- **Migration question.** Yes, with D-2 A: one additive nullable column, no data SQL, no index (it is read only under the run's row lock by primary key). No migration with D-2 D.
- **Sessions that wait for input.** None added or changed, so the CARD-1083 checklist does not apply.

## Code floor estimate

| Group | Production | Tests | Floor |
|---|---|---|---|
| A (fence, reorder, migration, doc) | about 120 lines plus a scaffolded migration | 2 pg witnesses, about 200 lines | 1 Code task, about 3-4 h including migration scaffold and the four extra check builds |
| B (chain observer, verify ledger, scorer booking, precharge) | about 220 lines | 4 witnesses, about 350 lines | 1 Code task, about 4-5 h |
| C (reservation, retire receipts) | about 70 lines | 4 witnesses, about 300 lines | 1 Code task, about 3 h |

Total floor is about 10-12 agent-hours across three Code tasks, then Review per group. Group C can start in parallel with A.
