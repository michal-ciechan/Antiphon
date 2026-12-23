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
  - B-1 repair. Under the run write lock, both owner save paths take the committed total from the matching claim row and add only the owner's pending cost (tracked current minus tracked original).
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
  - `BuildAsync` passes its optional `Func<NodeUsage, Task>? booked` to `ScoreAsync`. For each batch, `AskAsync` awaits booking after `DecideAsync` returns or reports calls in a `DecisionChainException`, before another batch or split retry. Verify books it as a `selection` ledger entry.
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

## Verification design (TestDesign, task 2c035070)

Appended by TestDesign. The fix design above is unchanged. Where this section and the draft "Test strategy" or "Checkpoints (draft)" disagree, this section wins.

### Decisions taken for this design

Taken under the orchestrator's standing rule to take the recommended option without stopping to ask:

- **D-2 = option A** (`ReviewRuns.ExecutorClaimId uuid NULL`, one additive migration). **The operator may veto this before Code of group A starts.** The design survives a veto:
  - Groups A, B and C are separate slices with separate checkpoint rows.
  - No B or C witness depends on the fence. V-11 (D-4) is the exception, and it runs only when group A has landed.
  - If the operator picks D-2 D, group A keeps V-1, PC-1 and the CP-A1 row (with the filter reduced to `(C2309_L1*)|(C2110_S1_pg_*)|(C328_*)`, Min 15). V-2, V-2b, V-2c, V-2d, R-3, G-2..G-11, rows CP-A4..CP-A7, D-4 and V-11 all drop.
- All other D-n take the Plan's recommendation: D-1 (three independent groups), D-3 (commit, then post the status), D-4 (fenced spend is added to the run total; it lives in group B and only when A has landed), D-5 (the ledger lives in the node row), D-6 (interrupted attempts are recorded at $0, `unpriced`, then retried), D-7 (`PrechargedUsd`), D-8 (scorer calls are booked per call and not checkpointed), D-9 (rollback is documented), D-10 (reserve before launch), D-11 (receipt recovered at retirement), D-12 (out of scope as listed).

### Anchor check on current master

- `origin/master` is `ad9d8781de`, 6 commits past the Plan base `88ca9b71c0`. All six are CARD-2308 (code-host bounded reads).
- The other cards the brief named (CARD-2397, 2451, 2584, 2618, 2315) are ancestors of the Plan base, so they were already in the Plan's view.
- CARD-2308 touched none of the Plan's production files.
  - It did touch `ICodeHost` and `ScriptedCodeHost` (`tests/Antiphon.Tests/Review/ReviewEndToEndFakes.cs`), adding `ReadBoundedFileAsync`. That does not collide with the `BeforeStatus` hook V-1 adds.
- The newest migration is still `20261219170741_RestrictCapabilityScopeDelete`.
- The Plan's line anchors hold, with one offset: `ReportFailureAsync` is declared at `ReviewWorkflowExecutor.cs:654`, not `:648`. Its call is at `:606` and `SaveAndPublishAsync` is at `:615`, as the Plan says.
- **Changed V/PC (each reason is in the inspection notes below):**
  - V-2 was not red at base as drafted. It now releases the stale executor while the new owner is still Running.
  - PC-3 is split into PC-4, PC-5 and PC-6, and the events-off `ClaimAsync` is the one V-2 reaches.
  - PC-4 (now PC-9) is observed through the executor log.
  - V-3 holds at the provider gate, because the ledger-save cut was unreachable at base.
  - V-4 moves to the unit seam.
  - V-8 and V-9 move into the shared host (`ReviewEndToEndApiTests`) instead of a new class with its own wiring.
  - V-9 keeps only the uncertain-commit case. The plain failed write is green at base, because the next step save writes the receipt.
  - V-7 and the Taken-stop witnesses split into CLI (`ReviewSupersededUsageTests`) and API (`ApiReviewAgentRunnerTests`).
  - New: V-2b, V-2c, V-2d, V-11, V-12 and R-3.

### Inspection

Bodies read, then each boundary mapped to a V/R ID or an exclusion:

- `ReviewWorkflowExecutor.cs`:
  - `WalkOnScopeAsync`, `FailRunAsync`, `ClaimAsync`, `WalkAsync`, `WalkStepsAsync`, `StepAsync`, `ReportFailureAsync`, `SupersededAsync`, `ReleaseAsync` and `SaveAndPublishAsync` -> V-1, V-2, V-2d, V-3, V-11.
  - **Finding (V-2):** after the new owner parks the run (`AwaitingFixes`), the stale executor's `SupersededAsync` (`:523`) sees a non-Running status and returns true. The stale walk stops **without saving**, so the drafted V-2 order (park first, then release) is green at base.
  - The overwrite window is "stale executor released while the new owner is still Running". V-2 now targets that window.
  - `SupersededAsync`'s own writes (`ResumeRunningNodesAsync` and `RetireNodesAsync`) only touch Running nodes of an iteration the new owner has already parked or retired. Fencing them is defence in depth (G-X1 below).
- `ReviewWorkflowExecutorStore.cs`: `Claimable`, `ClaimAsync`, `ClaimQueuedAsync` and `ReclaimRunningAsync` -> V-2b.
  - The test host has `ReviewKafkaEventSettings.Enabled=false`, so both executors in V-2 claim through `ClaimAsync`. `ClaimQueuedAsync` and `ReclaimRunningAsync` (events on) are reached only by V-2b.
- `ReviewWalk.cs`: `SaveIfOpenAsync`, `SaveReviewerIfCurrentAsync` and `NodeUsage` -> V-2c, V-3, V-4.
  - `ReviewWalkUnitTests` already drives both saves over an in-memory store and unit of work (cheap seam).
- `ReviewReviewSteps.cs`:
  - Reviewer fan-out `:422`-`:753` (`MaxLostRestarts`, Lost path `:566`, the post-call save `:753`) -> V-8.
  - `VerifyAsync` `:1447`-`:1670`: the `calls` loop, the `DecisionChainException` catch and the `Unverified` ending at `:1670` -> V-3, V-4.
  - **Finding (V-1):** a verifier chain failure degrades to Unverified and does not fail the node. An exception that is not a `CompletionProviderException` escapes `CompletionChain.CompleteAsync` (its catches at `:115`-`:150`) and fails the node in `StepAsync`. V-1 uses that.
- `CompletionChain.cs`: `CompleteAsync` (`:73`) and `CompletionChainCanceledException` -> V-5, V-4.
- `CliReviewAgentRunner.cs`: `RunAsync` `:120`-`:147`, `PollAsync` `:185`-`:206` and `StopAsync` `:213`-`:255` -> V-7a, V-9a, V-10. `ApiReviewAgentRunner` has the same shape -> V-7b, V-9b.
- `SelectedReviewAgentRunner`, and the walk's own composition `new ChainReviewAgentRunner(ReviewModelCache.Wrap(IReviewAgentRunner, cache))` (`ReviewReviewSteps.cs:448-449`):
  - The test host replaces only `IReviewAgentRunner`, so V-8 runs through the real Chain and Cache wrappers.
  - The Selected wrapper is covered by V-12.
- `ReviewService.cs`: Refresh `:1095`-`:1150` (`OpenReviewersAsync` under the write lock) and `StopReviewersAsync` `:1167`-`:1200` -> V-8, V-9 (through the API push, the C279 shape).
- `ReviewServiceStore.OpenReviewersAsync`: open means Pending, Running or Waiting Agent items -> V-8, V-9 (the reservation row must be one of those).
- Fixtures read:
  - `ReviewEndToEndApiTests.PublishRecovery.cs`: `SeedRunningVerifyAsync`, `OnlyFixtureRun`, the `VerifyCommitCut` interceptor and `ControlledTimeProvider`.
  - `ReviewEndToEndApiTests.cs`: `Factory`, `StepTimeout` 60 s and `[NotInParallel("ReviewEndToEnd")]`.
  - `ReviewEndToEndApiTests.SupersededUsage.cs` (C279).
  - `ReviewEndToEndFakes.cs`: `ScriptedCodeHost.SetCommitStatusAsync`, `ScriptedReviewer` and `ScriptedCompletions.Prompted`.
  - `OnlyRunsExecutorScopes.cs` (a `DispatchProxy`, so new store members pass through).
  - `ReviewCliFailureWorkflowTests.cs`, `ReviewVerifyUnitsTests.VerifyWorld`, `ReviewWalkUnitTests`, `ReviewWorkflowExecutorUnitTests.FakeStore`, `Phase9ReviewWorkflowExecutorStoreTests`, `ReviewSupersededUsageTests` (`FakeCli`, `Runner`), `ReviewAgentAnswerRecoveryTests` and `RestrictCapabilityScopeDeleteMigrationTests`.
- **Finding (V-4):** after a cancellation, `ReleaseAsync` leaves the run Queued. In the shared host the background executor (`PollSeconds=1`, real clock) claims any Queued run, so a pg cancel-and-resume witness would race it. V-4 therefore runs at the unit seam. V-3 keeps the run Running throughout, so the background executor never sees it as stale.
- **Finding (fixture):** `ReviewVerifyUnitsTests.VerifyWorld.CreateWalk` passes `null!` for the store and the unit of work. After B2, verify saves per attempt, so all 45 methods of that class would hit a null reference.
  - B1 gives `VerifyWorld` an in-memory recording store and unit of work, following the `ReviewWalkUnitTests` fakes. The run status is Running, and each save snapshots the execution's `OutputJson`, `CostUsd` and the run's `CostUsd`.
  - The 45 existing methods stay green at B1, because nothing calls the store yet.

### Delivery inventory

- No queue, outbox, session-input or event delivery is added or changed. The executor's outbox capture (`CaptureNodeEffects`) is unchanged.
- The status write that D-3 moves (`ReportFailureAsync` -> `walk.SetStatusAsync` -> `ICodeHost.SetCommitStatusAsync`):
  - It is a best-effort, synchronous code-host call, not a durable delivery.
  - Producer `StepAsync` (Failed branch), destination the PR commit status, no persistence boundary, no retry. Recovery is the operator's Refresh/recheck, which re-walks and posts again.
  - Observable receipt: `ScriptedPr.Statuses` (context and state) for the PR's head SHA.
  - After the reorder, a crash between the commit and the post leaves a Failed run whose PR status stays pending. The plan accepts that (D-3). Before, a crash left an Error status on a run that then resumed. V-1 pins the order, and G-1/PC-1 guard it. No substitute is declared.

### Proves it works now

Group A (lease fence + reorder). Red commit A1, green A2:

- **V-1** `ReviewEndToEndApiTests.C2309_L1_pg_a_failed_node_commits_before_its_failure_status_is_posted` (new partial `ReviewEndToEndApiTests.ClaimFence.cs`). Layer: pg, shared host, test executor.
  - Recipe: the `SeedRunningVerifyAsync` shape, PR 23091.
  - `factory.Completions.Prompted` throws `InvalidOperationException("c2309 verifier crash")` for this run's correlation id. The exception escapes the chain, so verify fails under the default stop policy.
  - New `ScriptedCodeHost.BeforeStatus` hook (`Func<CodeHostTarget, CodeHostCommitStatus, CancellationToken, Task>?`, run before the status is recorded) holds the `Error` status for PR 23091 on a `TaskCompletionSource`.
  - Oracle, while the write is held, from a fresh scope: run `Status == Failed`, `WaitingOn == null`; verify node `Status == Failed` and its `Summary` contains "c2309 verifier crash".
  - After release: exactly one `Error` status for the head SHA, starting `Failed at verify:`.
  - Red at A1: the fresh read gives `Running` (decisive: `run.Status.ShouldBe(ReviewRunStatus.Failed)`).
- **V-2** `ReviewEndToEndApiTests.C2309_L2_pg_a_stale_executor_released_after_a_takeover_commits_nothing`. Layer: pg, two test executors on one `ControlledTimeProvider`, each with a recording `ILogger<ReviewWorkflowExecutor>` passed to `ActivatorUtilities.CreateInstance`.
  - Recipe: `SeedRunningVerifyAsync` (lease = `max(30, LeaseSeconds)`), PR 23092, the default single-entry verify chain.
  - `Prompted` gates this run's verify request 1 (gate A) and request 2 (gate B). Request 1 answers C1 at p 0.9 (kept). Request 2 answers at p 0.1 (dropped).
  - Steps:
    1. The first executor runs and reaches gate A.
    2. `Clock.Advance(lease + 1 s)`.
    3. The second executor's `RunPendingAsync` reclaims the run and reaches gate B.
    4. Release gate A, and await the first pass, which returns normally.
    5. Release gate B, and await the second pass.
  - Oracle:
    - Persisted verify `VerifyOutput.Kept` is empty (the second executor's answer).
    - Exactly one accepted review, carrying no C1 title.
    - The run is `AwaitingFixes`, not `Failed`.
    - No `Error` status was posted.
    - The first executor's log has the claim-lost Information line naming the run and **no** Error entry. The second's log has no Error entry.
  - No `CostUsd` assertion, so the test holds whether or not group B has landed. V-11 owns the fenced spend.
  - Red at A1: at base the released first executor commits verify with `Kept=[C1]` and publishes. Decisive: `Kept.ShouldBeEmpty()`.
- **V-2b** `Phase9ReviewWorkflowExecutorStoreTests.C2309_each_claim_writes_its_claim_id(string path)`, 3 cases: `claim`, `queued`, `reclaim`. Layer: pg, isolated schema, store only.
  - Seed a claimable run of the right kind (Queued for `claim`/`queued`, Running lapsed for `reclaim`) with `ExecutorClaimId` set to a stale Guid.
  - Call that claim method with a fresh `claimId`.
  - Oracle: it returns 1, the row's `ExecutorClaimId == claimId`, and a second claim before the lease lapses returns 0 and leaves the id unchanged.
  - Red at A1: the column stays the stale Guid.
- **V-2b'** `Phase9ReviewWorkflowExecutorStoreTests.C2309_only_the_latest_claim_holds_the_run`. Layer: pg, `ReviewWalkStore.HoldsClaimAsync`.
  - Oracle: claim A, then claim B after the lease lapses. `HoldsClaimAsync(run, B)` is true, `HoldsClaimAsync(run, A)` is false, and a run with a null claim id holds no claim.
  - Red at A1: the stub returns true for A.
- **V-2c** `ReviewWalkUnitTests.C2309_a_walk_that_lost_its_claim_discards_its_changes_and_throws(string save)`, 2 cases: `open` (`SaveIfOpenAsync`) and `reviewer` (`SaveReviewerIfCurrentAsync`). Layer: unit, in-memory store and work (`FakeStore` gains `Holds` and records `holds <claimId>`).
  - Oracle: the save throws `ClaimLostException`. The calls are begin, lock, `holds`, then `discard`, with no `save` and no `commit`. With `Holds = true`, the existing sequences are unchanged except for the `holds` entry.
  - Red at A1: the save commits.
- **V-2d** `ReviewWorkflowExecutorUnitTests.C2309_a_walk_error_fails_the_run_only_while_the_executor_holds_its_claim(string kind)`, 3 cases. Layer: unit, the executor over `FakeStore` and `RecordingWork`. `FakeStore.ClaimAsync` returns 1, and `TrackedWalkRunAsync` throws per case:
  - `error-held`: `InvalidOperationException`, holds true -> `fail-nodes` and save happen (control: today's behaviour).
  - `error-lost`: `InvalidOperationException`, holds false -> no `fail-nodes`, no save.
  - `claim-lost`: `ClaimLostException` -> `FailRunAsync` is not entered (no owned transaction is begun after the walk), and one Information log names the run.
  - The fakes gain `HoldsClaimAsync` and a recording `FailRunningNodesAsync`. `FailRunAsync` resolves `IReviewWalkStore`, so the unit scope provides the fake.
  - Red at A1: `error-lost` and `claim-lost` fail the run (2 red, `error-held` green).

Group B (verifier attempt ledger). Red commit B1, green B2:

- **V-3** `ReviewEndToEndApiTests.C2309_V1_pg_a_paid_partial_answer_survives_a_takeover_and_is_never_asked_again` (new partial `ReviewEndToEndApiTests.VerifyAttempts.cs`). Layer: pg, two test executors on one clock.
  - Recipe: `SeedRunningVerifyAsync` extended to two candidates C1 and C2, PR 23093. The verify node's params set `chain: c2309-two`. Factory `PostConfigure<ReviewCompletionSettings>` adds the scripted providers `c2309-primary` and `c2309-secondary` and the chain `c2309-two`.
  - `Prompted` per `options.ProviderId`, counted per provider:
    - primary answers facts and worth for C1 only, at $0.0042;
    - secondary call 1 is held on a gate;
    - secondary call 2 answers C2 at $0.0017.
  - Steps and oracle:
    1. The first executor reaches the secondary gate.
    2. **Busy read** from a fresh scope: run `Running`, `WaitingOn == Bot`; verify node `Running`; `OutputJson.verifyAttempts` holds primary `finished` (its call admitted, $0.0042) and secondary `started`; node `CostUsd == run CostUsd delta == 0.0042`. This is risk R-2, checked.
    3. `Clock.Advance(lease + 1 s)`. The second executor reclaims, and the run reaches `AwaitingFixes`.
  - Final oracle, read before the first executor is released:
    - primary invocations 1, secondary 2;
    - `decisionCalls` = primary ok, secondary `Interrupted` ($0, `CostSource=unpriced`, the D-6 reason), secondary ok;
    - `Kept` = [C1, C2];
    - node `CostUsd` = run `CostUsd` delta = 0.0059;
    - the node summary contains "1 attempts interrupted, cost unknown" (D-6/R-3 text).
  - Then cancel the first executor (gate token) and await its exit. Nothing is asserted after that point, so V-3 does not depend on group A.
  - Red at B1: the busy read finds no `verifyAttempts` (decisive). Without that check, primary would be invoked twice.
- **V-11** `ReviewEndToEndApiTests.C2309_V3_pg_a_fenced_late_attempt_still_adds_its_charge_to_the_run_total`. **Only when group A has landed** (D-4). The same recipe as V-3, PR 23094, with one difference: after the second executor parks, the first executor's held secondary call answers at $0.0099.
  - Oracle:
    - the first pass returns normally;
    - the node row is unchanged from the second executor's (`CostUsd` 0.0059);
    - run `CostUsd` delta = 0.0158 (0.0042 + 0.0017 + 0.0099);
    - one Warning names the run and the late attempt's id.
  - Red at B1 (stub helper does nothing): the run delta is 0.0059.
- **V-11b** `ReviewEndToEndApiTests.C2309_V11b_pg_the_new_owner_keeps_fenced_spend_when_it_books_its_own_answer` (B-1). On PR 23095 hold the new owner's secondary call, release the stale answer and verify the running total is $0.0141. After the new answer the node has $0.0059 and the parked run must have $0.0158. At `cb6b8a05` the run falls back to $0.0059.
- **V-4** `ReviewVerifyUnitsTests.C2309_two_cancellations_record_interrupted_attempts_and_charge_each_paid_call_once`. Layer: unit, `VerifyWorld(Diff, chain: ["fake","strong"])`, the recording walk store (B1), `secondFinding: true`, and one `ReviewRun`/`ReviewNodeExecution` reused across three walks.
  - `fake` answers C1 at $0.0042. `strong` call 1 and call 2 are each held, then cancelled through the `CancellationTokenSource` passed to `VerifyAsync`. `strong` call 3 answers C2 at $0.0017.
  - Oracle:
    - each cancelled pass throws `OperationCanceledException`;
    - after pass 1, the last saved snapshot has `fake` finished and `strong` started;
    - `fake` requests 1, `strong` 3;
    - the final `Usage.Calls` = fake ok, strong `Interrupted`, strong `Interrupted`, strong ok; each Interrupted call is $0, `unpriced`, with the D-6 reason;
    - `Usage.CostUsd == 0.0059`, `Usage.PrechargedUsd == 0.0059`;
    - `walk.Run.CostUsd == 0.0059` after the three passes (booked once each).
  - Red at B1: `fake` requests 3.
- **V-5** `CompletionModelTests.C2309_the_observer_sees_each_attempt_before_the_next_entry_starts`. Layer: unit (in `Antiphon.Tests`). Three entries: not configured (skipped), schema failure (paid, rejected by `rejectResponse`), and admitted.
  - Oracle: the events are `Starting(0)`, `Finished(0, null)`, `Starting(1)`, `Finished(1, null)`, `Starting(2)`, `Finished(2, text)`.
  - While `Finished(1)` is held on a TCS, entry 2's model has 0 requests and `Starting(2)` is not recorded. The chain continuation is blocked on the observer's task, so this needs no timing.
  - Red at B1: no events.
- **V-6** `ReviewVerifyUnitsTests.C2309_units_scorer_charges_are_booked_before_a_later_batch_is_cancelled`. Layer: unit, `VerifyWorld(Units, …, decisionModel: …)`: two findings, two scorer batches.
  - The scorer model answers batch 1 at $0.0002 and cancels batch 2.
  - Oracle: `BuildAsync` throws `OperationCanceledException`, and the `booked` callback received exactly one `NodeUsage` with `CostUsd == 0.0002` before the throw.
  - Red at B1: the callback is never invoked.
- **V-6b** `ReviewVerifyUnitsTests.C2309_V6b_units_saves_the_first_batch_before_cancellation_in_the_same_finding` (B-2). Use V-6 with one finding and `MaxQuestionChars = 160`. Batch two cancels and the first batch must already have one saved selection, node and run cost $0.0002 each. At `cb6b8a05` there are no saves.

Group C (direct reviewer). Red commit C1, green C2:

- **V-7a** `ReviewSupersededUsageTests.C2316_a_reserved_cli_launch_runs_once_under_its_reserved_handle`. Layer: unit, `CliReviewAgentRunner` over `FakeCli`.
  - Oracle: `runner.ReserveHandle(request)` starts with `CliReviewAgentRunner.HandlePrefix`. `RunAsync(request with { ReservedHandle = h })` returns `Pending(h)`. A second `RunAsync` with the same reservation and no `Handle` polls the same run (`Pending(h)`, then `Completed` once the fake finishes). `FakeCli.Requests.Count == 1`.
  - Red at C1: the returned handle is not `h`.
- **V-7b** `ApiReviewAgentRunnerTests.C2316_a_reserved_api_launch_runs_once_under_its_reserved_handle`. The same oracle on `ApiReviewAgentRunner` over `ScriptedModel`, with `ApiReviewAgentRunner.HandlePrefix` and model requests == 1.
- **V-9a** `ReviewSupersededUsageTests.C2316_stopping_a_taken_cli_call_returns_its_usage_once`.
  - Oracle: `RunAsync`, completion, then a poll returns `Completed` (now `Taken`). `StopAsync(h)` returns the completed usage (tokens and `CostUsd` equal to the poll's). A second `StopAsync(h)` returns null.
  - Red at C1: the first stop returns null.
- **V-9b** `ApiReviewAgentRunnerTests.C2316_stopping_a_taken_api_call_returns_its_usage_once`. The same oracle on the API runner.
- **V-10** `ReviewAgentAnswerRecoveryTests.C2316_stop_after_a_restart_returns_the_saved_answer_usage_once`. The C330 recipe: the first runner completes and saves its answer. A new runner (the restart) shares `MemoryAnswers`.
  - Oracle: `StopAsync(handle)` returns the saved usage (1,816,382 / 2,190 / $3.87). A second `StopAsync(handle)` returns null. A handle saved for another run returns null. `cli.Calls == 1`.
  - Red at C1: null.
- **V-12** `ApiReviewAgentRunnerTests.C2316_the_selected_runner_reserves_through_the_runner_its_transport_picks`. The services shape of `The_selected_runner_sends_an_api_routed_group_to_the_api_runner_and_polls_it_there`, plus the CLI runner.
  - Oracle: `ReserveHandle` for an api-routed group starts with `ApiReviewAgentRunner.HandlePrefix`, and for a cli-routed group with `CliReviewAgentRunner.HandlePrefix`.
  - Red at C1: the interface default returns null.
- **V-8** `ReviewEndToEndApiTests.C2316_R1_pg_a_lost_launch_acknowledgement_still_leaves_a_handle_refresh_can_stop` (new partial `ReviewEndToEndApiTests.ReviewerReceipts.cs`). Layer: pg, shared host, background executor, Refresh through the API push (C279 shape), PR 23161.
  - `factory.Reviewer.Inner` (new, see the fixture list) is a real `CliReviewAgentRunner` over a test-local `FakeCli` and `NoCheckout`, as in `ReviewSupersededUsageTests.Runner`. It is used for PR 23161 only. The `FakeCli` streams one usage turn and then holds until stopped.
  - The new `ReviewerCommitCut` interceptor is armed from `ScriptedReviewer.AfterRun` with the launched child's execution id. It fails the **commit** of the next save of that child: it throws in `TransactionCommittingAsync`, after `SaveChanges` accepted the changes, and the transaction rolls back. This is the uncertain-commit shape.
  - Oracle:
    - at launch (checked inside `FakeCli`, from a fresh scope), the child row is committed with `ReviewerOutput.Handle == request.ReservedHandle`;
    - the fan-out node fails and the run is Failed;
    - a push with a new head runs Refresh: `StopAsync` was called with that handle once;
    - the child's `CostUsd` equals the stop's priced usage (> 0);
    - the run `CostUsd` delta equals it exactly once;
    - `FakeCli.Requests.Count == 1` for that group.
  - Red at C1: `request.ReservedHandle` is null, no child row was committed, and nothing is stopped. Decisive: the committed-at-launch check.
- **V-9** `ReviewEndToEndApiTests.C2316_R2_pg_a_paid_completion_whose_receipt_commit_is_lost_is_billed_at_retirement`. The same host and `Inner`, PR 23162.
  - The `FakeCli` completes at once (priced usage, $0.0310). The walk polls and takes it (`Taken`).
  - `ReviewerCommitCut` is armed on the child for the receipt save (the first save of that child after the poll returned `Completed`, armed from `AfterRun` when the result status is Completed), as an uncertain commit.
  - Oracle:
    - the fan-out node fails;
    - Refresh via push stops the open child's handle once;
    - child `CostUsd == 0.0310`;
    - run delta == 0.0310 once;
    - `FakeCli.Requests.Count == 1`.
  - Red at C1: `StopAsync` returns null for the `Taken` run, so child `CostUsd == 0`.
  - The plain failed-write case from the draft is dropped. At base the next step save writes the still-tracked receipt, so it is green (not a red witness).

### Guards the regression

- **R-1 (existing classes, stay green; listed per group row):**
  - A: `ReviewEndToEndApiTests/(C2110_S1_pg_*)|(C328_*)` (14), `ReviewWalkUnitTests` and `ReviewWorkflowExecutorUnitTests` (their existing sequences gain only the `holds` step where Code records it), and `Phase9ReviewWorkflowExecutorStoreTests` (signatures gain the claim id).
  - B: the same 14 pg tests, `CompletionModelTests`, `ReviewCliFailureWorkflowTests` (CLI completion failure keeps its Failed node), `ReviewVerifyUnitsTests` (45 methods over the new recording store) and `ReviewWorkflowExecutorUnitTests`.
  - C: `ReviewEndToEndApiTests/(C279_*)` (2: `ScriptedReviewer`'s `ReserveHandle` defaults to null, so non-armed walks are unchanged), `ReviewSupersededUsageTests` (incl. `A_call_superseded_mid_stream_*`'s once-only stop), `ReviewAgentAnswerRecoveryTests` and `ApiReviewAgentRunnerTests`.
- **R-2 (D-2 A only): migration and model checks.** `WholeMigrationHistoryTests`, `MigrationWindowGuardTests`, `BaselineEquivalenceTests`, `LegacyMigrationChainTests`, `RunnerDefaultMigrationTests`, `AppDbContextModelTests`, `SessionTranscriptSummaryMigrationInvariantTests` and `ContractSnapshotTests`. Decisive: empty-to-tip equals the model, and tip-to-tip is a no-op (whole-history), with no pending model changes.
- **R-3 (D-2 A only): migration safe on a populated database, Up and Down.** New `tests/Antiphon.Migrations.Tests/AddReviewRunExecutorClaimMigrationTests.cs`, `[MigrationTarget("<id>_AddReviewRunExecutorClaim", needsPredecessor: true)]`, `ClonePredecessorAsync`:
  - `C2309_Up_adds_a_null_claim_to_existing_runs_and_keeps_every_row`: seed a Running and a Queued `ReviewRuns` row with a node at the predecessor, then migrate Up. Both rows keep every column, `ExecutorClaimId IS NULL`, and the column is `uuid`, nullable, with no default. Decisive: `ExecutorClaimId.ShouldBeNull()` on the existing rows.
  - `C2309_Down_drops_only_the_claim_column_and_keeps_every_row`: Up, write a claim id, Down to the predecessor. The column is gone, and every other column and row is unchanged.
  - Production never runs Down (docs/database-migrations.md:20). The Down test pins that the rollback leaves data intact.

### Guard inventory

Each safety-critical guard is mapped 1:1 to a distinct PC. Guards that are only defence in depth are listed with the reason they get no PC.

- G-1: D-3, `StepAsync` commits the Failed node and run before `ReportFailureAsync` | PC-1
- G-2: D-2, `SaveIfOpenAsync` refuses a walk that does not hold its claim (it also fences `ReleaseAsync` and `SaveAndPublishAsync`) | PC-2
- G-3: D-2, `SaveReviewerIfCurrentAsync` refuses a non-holder | PC-3
- G-4: D-2, `ClaimAsync` (events off, the path the test host and the default config use) writes the minted claim id | PC-4
- G-5: D-2, `ClaimQueuedAsync` writes the claim id | PC-5
- G-6: D-2, `ReclaimRunningAsync` writes the claim id | PC-6
- G-7: D-2, `HoldsClaimAsync` compares the stored id with the walk's id (not "any id") | PC-7
- G-8: D-2, `FailRunAsync` refuses when the executor no longer holds the claim | PC-8
- G-9: D-2, `WalkOnScopeAsync` ends a `ClaimLostException` quietly, without `FailRunAsync` | PC-9
- G-10: D-2, the walk carries the id its own claim wrote (availability: the fence has no false positives) | PC-10
- G-11: D-2 A migration, `ExecutorClaimId` is nullable with no default or backfill, so existing and old-server rows read as unclaimed | PC-11
- G-12: D-5, the chain awaits the observer's `Starting` before each provider call and `Finished` after each recorded call, before the next entry | PC-12
- G-13: D-5, verify's observer commits the ledger (`SaveIfOpenAsync`) per attempt | PC-13
- G-14: D-5, verify resumes from the ledger (answers, remaining, firstEntry) | PC-14
- G-15: D-6, a `started` attempt without `finished` is recorded as Interrupted ($0, `unpriced`, reason) | PC-15
- G-16: D-7, `StepAsync` adds only `usage.CostUsd - usage.PrechargedUsd` to the run | PC-16
- G-17: D-7, each finished paid attempt books its cost to the execution and the run in its ledger save | PC-17
- G-18: D-8, `BuildAsync` books each scorer call through `booked` before the next batch | PC-18
- G-18b: D-8, each batch within one finding is booked before the next decision | PC-18b
- G-19: D-4 (A landed), a fence-refused attempt save adds the attempt's cost to `ReviewRuns.CostUsd` | PC-19
- G-19b: D-4, a claimant saving under the run lock preserves already committed fenced charges | PC-19b
- G-20: D-10, CLI `RunAsync` keys the run by `ReservedHandle`, and a present handle is polled, not relaunched | PC-20
- G-21: D-10, API `RunAsync` does the same | PC-21
- G-22: D-10, the walk commits the reservation before calling the runner | PC-22
- G-23: D-11, CLI `StopAsync` returns a `Taken` run's usage | PC-23
- G-24: D-11, API `StopAsync` returns a `Taken` run's usage | PC-24
- G-25: D-11, CLI `StopAsync` recovers an unknown handle's usage from `ReviewAgentAnswers` (same run) | PC-25
- G-26: D-11, a recovered stop is once-only (the runner remembers the stopped handle) | PC-26
- G-27: D-11, `Stopped` stays the once-only guard for an in-memory run | PC-27
- G-28: D-10, `SelectedReviewAgentRunner.ReserveHandle` delegates to the runner its transport picks | PC-28
- G-29: D-10, `CachingReviewAgentRunner` delegates `ReserveHandle` (it is in the walk's composition) | PC-29
- G-30: D-10, `ChainReviewAgentRunner` delegates `ReserveHandle` for a non-chain group | PC-30
- G-31: D-2, the executor's walk is never unfenced. `WalkAsync` always sets `ClaimId`. A null `ClaimId` (`ReviewDeckService`'s walks, unit fixtures) means "not an executor walk" | PC-31

Not safety-critical, so no PC:

- G-X1: `SupersededAsync` claim check. Its writes are `ResumeRunningNodesAsync` and `RetireNodesAsync`, which only touch Running nodes of an iteration the new owner has parked or retired (`ReviewWorkflowExecutor.cs:828-858`), so a stale call changes nothing observable. It is kept as defence in depth.
- G-X2: `ChainReviewAgentRunner` returns null for a chain group. A wrong reservation costs at most one Lost restart (Plan, Availability).
- G-X3: the migration's Down. Production never runs it. R-3 still asserts it.

### Positive controls

- PC-1: break G-1 by moving `await ReportFailureAsync(...)` back into the Failed branch before `SaveAndPublishAsync`. Expect `C2309_L1_pg_*` red at `run.Status.ShouldBe(Failed)` in the held-status read.
- PC-2: break G-2 by deleting the `HoldsClaimAsync` check in `SaveIfOpenAsync`. Expect `ReviewWalkUnitTests.C2309_a_walk_that_lost_its_claim_*` case `open` red at the call-sequence assertion.
- PC-3: break G-3 by deleting the check in `SaveReviewerIfCurrentAsync`. Expect the same method's case `reviewer` red at the call sequence.
- PC-4: break G-4 by dropping `.SetProperty(r => r.ExecutorClaimId, claimId)` from `ClaimAsync`. Expect `Phase9ReviewWorkflowExecutorStoreTests.C2309_each_claim_writes_its_claim_id` case `claim` red at `ExecutorClaimId.ShouldBe(claimId)`.
- PC-5: the same for `ClaimQueuedAsync`. Case `queued` red.
- PC-6: the same for `ReclaimRunningAsync`. Case `reclaim` red.
- PC-7: break G-7 by making `HoldsClaimAsync` return `ExecutorClaimId != null`. Expect `C2309_only_the_latest_claim_holds_the_run` red at `HoldsClaimAsync(run, A).ShouldBeFalse()`.
- PC-8: break G-8 by deleting the claim check in `FailRunAsync`. Expect `ReviewWorkflowExecutorUnitTests.C2309_a_walk_error_*` case `error-lost` red (`fail-nodes` recorded).
- PC-9: break G-9 by removing the `ClaimLostException` filter in `WalkOnScopeAsync`, so it falls into the generic catch. Expect case `claim-lost` red (`FailRunAsync` entered: an owned transaction recorded after the walk).
- PC-10: break G-10 by giving the walk `ClaimId = Guid.NewGuid()` in `WalkAsync` instead of the claim's id. Expect `C2309_L2_pg_*` red at `run.Status.ShouldBe(AwaitingFixes)`: the second executor's saves are refused.
- PC-11: break G-11 by adding `defaultValueSql: "gen_random_uuid()"` to the migration's `AddColumn`. Expect `AddReviewRunExecutorClaimMigrationTests.C2309_Up_*` red at `ExecutorClaimId.ShouldBeNull()`.
- PC-12: break G-12 by calling `FinishedAsync` for every recorded call after the entry loop. Expect `CompletionModelTests.C2309_the_observer_*` red at the event-order assertion.
- PC-13: break G-13 by having verify's observer update `OutputJson` without calling `SaveIfOpenAsync`. Expect `ReviewVerifyUnitsTests.C2309_two_cancellations_*` red at "after pass 1 the saved snapshot holds fake finished".
- PC-14: break G-14 by having verify ignore the ledger and start at entry 0 with all candidates. Expect the same method red at `fake` requests == 1.
- PC-15: break G-15 by dropping `started` attempts during the resume reconciliation. Expect the same method red at the `Usage.Calls` outcomes (no Interrupted calls).
- PC-16: break G-16 by restoring `walk.Run.CostUsd += usage.CostUsd`. Expect `C2309_V1_pg_*` red at run delta == 0.0059 (it reads 0.0118).
- PC-17: break G-17 by having the observer skip the cost booking while `PrechargedUsd` is still reported. Expect `ReviewVerifyUnitsTests.C2309_two_cancellations_*` red at `walk.Run.CostUsd == 0.0059`.
- PC-18: break G-18 by awaiting `booked` only once, after the scorer loop. Expect `ReviewVerifyUnitsTests.C2309_units_scorer_*` red at "booked one usage before the throw".
- PC-18b: defer booking until `ScoreAsync` returns for the finding. Expect V-6b to fail on the missing saved selection.
- PC-19: break G-19 by not calling the D-4 helper on a fence refusal. Expect `C2309_V3_pg_*` red at run delta == 0.0158.
- PC-19b: omit the locked run-cost rebase while keeping the fenced increment. Expect V-11b to read $0.0141 while running, then $0.0059 instead of $0.0158 when parked.
- PC-20: break G-20 by having CLI `RunAsync` mint its own key when `ReservedHandle` is set. Expect `ReviewSupersededUsageTests.C2316_a_reserved_cli_launch_*` red at `started.Handle.ShouldBe(h)`.
- PC-21: the same in `ApiReviewAgentRunner.RunAsync`. Expect `ApiReviewAgentRunnerTests.C2316_a_reserved_api_launch_*` red there.
- PC-22: break G-22 by moving the reservation save after the runner call. Expect `C2316_R1_pg_*` red at the committed-at-launch check.
- PC-23: break G-23 by restoring `|| run.Taken` in CLI `StopAsync`'s guard. Expect `ReviewSupersededUsageTests.C2316_stopping_a_taken_cli_call_*` red at the first stop's usage.
- PC-24: the same in API `StopAsync`. Expect `ApiReviewAgentRunnerTests.C2316_stopping_a_taken_api_call_*` red.
- PC-25: break G-25 by returning null for an unknown handle in CLI `StopAsync`. Expect `ReviewAgentAnswerRecoveryTests.C2316_stop_after_a_restart_*` red at the first stop's usage.
- PC-26: break G-26 by not remembering a recovered stop. Expect the same method red at "second stop is null".
- PC-27: break G-27 by deleting `run.Stopped ||` from CLI `StopAsync`'s guard. Expect `ReviewSupersededUsageTests.C2316_stopping_a_taken_cli_call_*` red at "second stop is null".
- PC-28: break G-28 by deleting `SelectedReviewAgentRunner.ReserveHandle`, so the interface default returns null. Expect `ApiReviewAgentRunnerTests.C2316_the_selected_runner_reserves_*` red at the api prefix.
- PC-29: break G-29 by deleting `CachingReviewAgentRunner.ReserveHandle`. Expect `C2316_R1_pg_*` red at `ReservedHandle.ShouldNotBeNull()`.
- PC-30: break G-30 by having `ChainReviewAgentRunner.ReserveHandle` always return null. Expect `C2316_R1_pg_*` red at the same assertion.
- PC-31: break G-31 by leaving `ClaimId` unset in `WalkAsync`. Expect `C2309_L2_pg_*` red at `Kept.ShouldBeEmpty()`: the stale executor commits unfenced.

Post-land Mutation: break, red, restore, green per PC, method-scoped `--treenode-filter "/*/*/<Class>/<Method>"`. Code runs the V/R rows. Review judges the design before land.

- Batching allowed (different files and methods, disjoint witnesses):
  - {PC-2, PC-8}, {PC-3, PC-9};
  - {PC-20, PC-21}, {PC-23, PC-24, PC-28};
- Everything else runs alone.
- PC-29 and PC-30 share V-8's assertion, so they run one at a time. So do PC-12 and PC-16, which both affect V-3, and PC-10 and PC-31, which share V-2 and `WalkAsync`.
- Batches never cross groups: each group's PCs run after that group lands.

### Out of scope

- The draft's separate class `ReviewDirectReviewerReceiptTests` (its own `ServiceCollection` and isolated schema). V-8 and V-9 reuse the shared host's real Refresh path (`ReviewService` through the API push), which that wiring would have to rebuild. There is no new host or schema (R10).
- V-9's plain failed-write case. It is green at base, because the next step save writes the still-tracked receipt, so it proves nothing red-first.
- A pg cancel-and-resume witness for V-4. The shared host's background executor claims any Queued run, so V-4 runs at the unit seam. The executor's `ReleaseAsync` itself is unchanged and fenced through G-2.
- The fences on `SupersededAsync`'s writes and on Down (G-X1, G-X3) as positive controls, with the reasons given in the guard inventory.
- A real `claude` process, Kafka-events-on executors in pg (V-2b covers `ClaimQueuedAsync` and `ReclaimRunningAsync` at the store) and Windows. Nothing here is OS-specific.
- D-12 as the Plan lists it.

### Existing tests affected

- **CARD-1782 rows (D-2 A only):**
  - `migrations`: `WholeMigrationHistoryTests`, `MigrationWindowGuardTests`, `BaselineEquivalenceTests` and `LegacyMigrationChainTests` (`Antiphon.Migrations.Tests`); `RunnerDefaultMigrationTests` (`Antiphon.Tests`); `AppDbContextModelTests` (`Antiphon.Server.Persistence.Tests`). The new class `AddReviewRunExecutorClaimMigrationTests` joins the window guard's recent set.
  - `persistence-model-checks`: `AppDbContextModelTests`, `SessionTranscriptSummaryMigrationInvariantTests`.
  - `contracts`: `ContractSnapshotTests` (`Antiphon.E2E`). No public DTO changes, so its fixtures stay byte-identical.
- **Signature and fixture changes (behaviour unchanged):**
  - `Phase9ReviewWorkflowExecutorStoreTests`: the three claim calls gain the claim id.
  - `ReviewWorkflowExecutorUnitTests.FakeStore`: the claim signatures change. `HoldsClaimAsync` and a recording `FailRunningNodesAsync` are added. `A_lost_claim_walks_nothing_*` changes its expected `claim …` string only if Code records the id.
  - `ReviewWalkUnitTests.FakeStore`: gains `HoldsClaimAsync`. A walk with a null `ClaimId` is unfenced, so the two existing sequences are unchanged. Why a null claim is unfenced: `ReviewDeckService` builds walks outside the executor at `:129`, `:359`, `:438`, `:475`, `:587`, `:638`, `:671`, `:796` and `:995`, so a fence that refused a null claim would break deck generation. The executor's walk is always fenced (G-31).
  - `ReviewVerifyUnitsTests.VerifyWorld`: gains the recording store and unit of work (B1).
  - `ReviewEndToEndApiTests.Factory`: registers the new `ReviewerCommitCut` interceptor beside `VerifyCut` and `EvidenceCut`, and adds the `c2309-primary`/`c2309-secondary` providers and the `c2309-two` chain.
  - `ReviewEndToEndFakes.cs`:
    - `ScriptedCodeHost.BeforeStatus`;
    - `ScriptedReviewer.Inner` plus an `InnerFor` predicate, and `AfterRun`;
    - `ScriptedReviewer.ReserveHandle`, which forwards to `Inner` when the predicate matches and returns null otherwise, so every other test's walk is unchanged.
- **Public DTOs and routes, operation labels, remote script functions, statement budgets:** none, as the Plan found.

### Checkpoints

This manifest replaces the draft table.

- Lane: server2 (Linux). One table, three `After` groups (A2, B2, C2). Each Code task runs only its own group's rows (`--rows`), on its own committed tip.
- A row reuses an earlier build only inside its own group. Builds are never reused across groups.
- Each row's filter was run on server2 at `30147c63ca` (the Plan commit, 2026-12-19, load average 35-41 on 24 cores). The existing part of each filter matched the count given in its notes. No `C2309_`, `C2316_` or `AddReviewRunExecutorClaim` test exists yet.
- Every class prefix in the filters is unique (`grep class <Name>\w` gives only the class itself).

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-A1 | A2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2309-a-tests-rw-cp-a1/` | fence-pg | `/*/*/ReviewEndToEndApiTests/(C2309_L*)|(C2110_S1_pg_*)|(C328_*)` | V-1, V-2, R-1 | all 16 (2 new + 14 measured), 0 failed/skipped | 16 | 14 |
| CP-A2 | A2 | `tests/Antiphon.Tests -> bin-c2309-a-tests/` | migrations-app | `/*/*/RunnerDefaultMigrationTests/*` | R-2 | all 5 (measured), 0 failed/skipped | 5 | 3 |
| CP-A3 | A2 | `tests/Antiphon.Tests -> bin-c2309-a-tests/` | impact-index | `/*/*/DerivedImpactIndexInvariantTests/committed_index_matches_the_builder` | index includes the new files | 1 passed (the index regenerated in A1; it is stale at base, see notes) | 1 | 3 |
| CP-A4 | A2 | `tests/Antiphon.Server.Review.Tests -> bin-c2309-a-review/` | fence-unit | `/*/*/(ReviewWalkUnitTests*)\|(ReviewWorkflowExecutorUnitTests*)/*` | V-2c, V-2d, R-1 | all 12 (7 measured + V-2c x2 + V-2d x3), 0 failed/skipped | 12 | 5 |
| CP-A5 | A2 | `tests/Antiphon.Server.Persistence.Tests -> bin-c2309-a-persist/` | fence-store-model | `/*/*/(Phase9ReviewWorkflowExecutorStoreTests*)\|(AppDbContextModelTests*)\|(SessionTranscriptSummaryMigrationInvariantTests*)/*` | V-2b, V-2b', R-1, R-2 | all 33 (5 + 24 measured + 4 new), 0 failed/skipped | 33 | 4 |
| CP-A6 | A2 | `tests/Antiphon.Migrations.Tests -> bin-c2309-a-migr/` | migrations | `/*/*/(AddReviewRunExecutorClaimMigrationTests*)\|(WholeMigrationHistoryTests*)\|(MigrationWindowGuardTests*)\|(BaselineEquivalenceTests*)\|(LegacyMigrationChainTests*)/*` | R-2, R-3 | all 26 (24 measured + 2 new), 0 failed/skipped | 26 | 15 |
| CP-A7 | A2 | `tests/Antiphon.E2E -> bin-c2309-a-e2e/` | contracts | `/*/*/ContractSnapshotTests/*` | R-2 | all 8 (measured), fixtures unchanged | 8 | 10 |
| CP-B1 | B2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2309-b-tests-rw-cp-b1/` | ledger-pg | `/*/*/ReviewEndToEndApiTests/(C2309_V*)|(C2110_S1_pg_*)|(C328_*)` | V-3, V-11, V-11b, R-1 | 17 with group A and B-1, 0 failed/skipped | 17 | 14 |
| CP-B2 | B2 | `tests/Antiphon.Tests -> bin-c2309-b-tests/` | chain | `/*/*/(CompletionModelTests*)\|(ReviewCliFailureWorkflowTests*)/*` | V-5, R-1 | all 26 (25 measured + V-5), 0 failed/skipped | 26 | 4 |
| CP-B3 | B2 | `tests/Antiphon.Tests -> bin-c2309-b-tests/` | impact-index | `/*/*/DerivedImpactIndexInvariantTests/committed_index_matches_the_builder` | index includes the new files | 1 passed | 1 | 3 |
| CP-B4 | B2 | `tests/Antiphon.Server.Review.Tests -> bin-c2309-b-review/` | ledger-unit | `/*/*/(ReviewVerifyUnitsTests*)\|(ReviewWorkflowExecutorUnitTests*)/*` | V-4, V-6, V-6b, R-1 | 76 with group A and B-2, 0 failed/skipped | 76 | 5 |
| CP-C1 | C2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2316-c-tests-rw-cp-c1/` | receipts-pg | `/*/*/ReviewEndToEndApiTests/(C2316_*)|(C279_*)` | V-8, V-9, R-1 | all 4 (2 new + 2 measured), 0 failed/skipped | 4 | 13 |
| CP-C2 | C2 | `tests/Antiphon.Tests -> bin-c2316-c-tests/` | impact-index | `/*/*/DerivedImpactIndexInvariantTests/committed_index_matches_the_builder` | index includes the new files | 1 passed | 1 | 3 |
| CP-C3 | C2 | `tests/Antiphon.Server.Review.Tests -> bin-c2316-c-review/` | receipts-unit | `/*/*/(ReviewSupersededUsageTests*)\|(ReviewAgentAnswerRecoveryTests*)\|(ApiReviewAgentRunnerTests*)/*` | V-7a, V-7b, V-9a, V-9b, V-10, V-12, R-1 | all 32 (26 measured + 6 new), 0 failed/skipped | 32 | 5 |

- **Validated:** `scripts/antiphon checkpoints import --plan <this plan>` gives 14 rows and 9 builds. A reused build repeats its `<project> -> <bin>/` cell, because the IDs are not `CP-<digits>`. Derived row timeouts: CP-A1 42, CP-A6 45, CP-A7 30, CP-B1 42, CP-C1 39, all others 15.
- **Run grouping.**
  - Group A runs two checkpoint runs:
    - `--rows CP-A1,CP-A2,CP-A3,CP-A4,CP-A5,CP-A6`, derived total `max(30, 2*44+10)` = 98 min;
    - CP-A7 alone, 30 min. An E2E row in its own run keeps an E2E output-ledger problem off the other receipts (CARD-0588 memory). It is fixed on master, but it costs nothing to isolate.
  - Group B: one run, `max(30, 2*26+10)` = 62 min.
  - Group C: one run, `max(30, 2*21+10)` = 52 min.
  - No `totalTimeoutOverrideReason` is needed.
  - Row timeouts derive as `max(15, 3*EstimatedMinutes)`, so 15 to 45 min. That is at least 2x each measured wall (the largest is CP-A6, 13.6 min measured, timeout 45).
- **Measured basis (server2, `30147c63ca`, one sample each, loaded).**

  | Measured row | Build | Run | Wall |
  |---|---|---|---|
  | `Antiphon.Tests` build | 9m55s | | |
  | RunnerDefault | (with the build) | 1m08s | 15.2 min |
  | DerivedImpactIndex | | | 141 s |
  | 14 pg R-1 | | 56 s | 162 s (45 s slot wait) |
  | CompletionModel+CliFailure (25) | | 1m48s | 211 s |
  | C279 (2) | | 1m13s | 141 s |
  | Review.Tests | 3m20s | | 281 s first row; 30 s and 29 s `--no-build` rows |
  | Persistence | 1m29s | 12 s | 139 s; Phase9 `--no-build` 64 s |
  | Migrations (24) | 3m23s | 6m37s | 13.6 min |
  | E2E ContractSnapshotTests (8) | 4m15s | 2m30s | 8.8 min |

  - New pg tests are estimated at 7-10 s each (the class host is shared). New unit tests take milliseconds.
- **Inherited red, not this work.** `DerivedImpactIndexInvariantTests.committed_index_matches_the_builder` is red at `30147c63ca`: its committed index lacks CARD-2315's `DelegationCapabilityTests` and others. Regenerating it at that commit changes 80 lines. Each group's red slice regenerates the index (the Plan's slice table), which also carries that drift. CP-A3, CP-B3 and CP-C2 then go green. If the index has been refreshed on master meanwhile, the regeneration diff is only the new files.
- **Red runs (not manifest rows; one fresh build each at the red commit; a V-n that is green, or fails anywhere other than its decisive assertion, is not red evidence).**
  - A1:
    - `checkpoints row --name A1-red-tests --project tests/Antiphon.Tests --output-path bin-c2309-a1red-tests/ --filter '/*/*/ReviewEndToEndApiTests/(C2309_L*)' --min-executed 2`. Expect executed 2, failed 2.
    - `A1-red-review`, `tests/Antiphon.Server.Review.Tests`, filter `/*/*/(ReviewWalkUnitTests*)|(ReviewWorkflowExecutorUnitTests*)/(C2309_*)`, min 5. Expect failed 4 (V-2c x2, V-2d `error-lost` and `claim-lost`) and passed 1 (`error-held`).
    - `A1-red-persist`, `tests/Antiphon.Server.Persistence.Tests`, filter `/*/*/Phase9ReviewWorkflowExecutorStoreTests/(C2309_*)`, min 4. Expect failed 4.
    - R-3 is not red-first: the migration exists from A1 on, because V-2b needs the column. It is a regression and safety row with PC-11.
  - B1:
    - `B1-red-tests`, filter `/*/*/(ReviewEndToEndApiTests*)|(CompletionModelTests*)/(C2309_V*)|(C2309_the_*)`, min 2. Expect failed 2 (V-3, V-5), or failed 3 with V-11 when group A has landed.
    - `B1-red-review`, filter `/*/*/ReviewVerifyUnitsTests/(C2309_*)`, min 2. Expect failed 2 (V-4, V-6).
  - C1:
    - `C1-red-tests`, filter `/*/*/ReviewEndToEndApiTests/(C2316_*)`, min 2. Expect failed 2.
    - `C1-red-review`, filter `/*/*/(ReviewSupersededUsageTests*)|(ReviewAgentAnswerRecoveryTests*)|(ApiReviewAgentRunnerTests*)/(C2316_*)`, min 6. Expect failed 6.
- **Compiling stubs per red commit** (so each red is an assertion, never a compile error):
  - A1:
    - `ReviewRun.ExecutorClaimId`, its model configuration and the scaffolded migration with its snapshot;
    - `ClaimLostException`;
    - `ReviewWalk.ClaimId`;
    - `IReviewWalkStore.HoldsClaimAsync`, with the EF stub returning true;
    - the claim methods take `Guid claimId` and ignore it.
  - B1:
    - `ICompletionAttemptObserver` and the optional `CompleteAsync` parameter, ignored;
    - `NodeUsage.PrechargedUsd`, unused;
    - `BuildAsync`'s `booked` parameter, ignored;
    - with A landed, the D-4 helper as a no-op;
    - the `VerifyWorld` recording store.
  - C1:
    - `IReviewAgentRunner.ReserveHandle` (default null);
    - `ReviewAgentRequest.ReservedHandle`;
    - the `ScriptedReviewer`, `ScriptedCodeHost` and `ReviewerCommitCut` fixture additions;
    - the V-1 hook lands in A1.
- **If the operator vetoes D-2 A:**
  - CP-A1's filter becomes `/*/*/ReviewEndToEndApiTests/(C2309_L1*)|(C2110_S1_pg_*)|(C328_*)` with Min 15.
  - CP-A2, CP-A4, CP-A5, CP-A6 and CP-A7 drop. CP-A3 stays.
  - The A1 red run is `A1-red-tests` with `(C2309_L1*)`, min 1.
  - V-11 is never written, so CP-B1 keeps Min 15.

### Cost

- **Ordinary V/R floor (Code) = sum of EstimatedMinutes = 101 min:** A 54 (44 in the first run plus 10 for E2E), B 26, C 21.
- **Per group, Code floor including red runs:**
  - A: 54 rows + red builds (Antiphon.Tests 11.5 + Review.Tests 4.7 + Persistence 2.3, plus runs about 2) ≈ 75 min of checkpoints, plus authoring (Plan: 3-4 h).
  - B: 26 + red (11.5 + 4.7 + about 1) ≈ 43 min, plus authoring 4-5 h.
  - C: 21 + red (11.5 + 4.7 + about 1) ≈ 38 min, plus authoring about 3 h.
  - About 156 min of checkpoint wall across the three groups.
- **PC floor (Mutation): 31 PCs, about 4.6 h estimated.** Per mutant, a build of the witness project plus a method-scoped red run. One restore build and green re-run per project per group. Batches as listed under Positive controls.

  | Group | Project | PCs | Builds (mutants + restore) | Estimate |
  |---|---|---|---|---|
  | A | Antiphon.Tests | PC-1, 10, 31 | 3 + 1 at 11.5 min, runs about 9 | ≈ 55 min |
  | A | Review.Tests | PC-2, 3, 8, 9 | 2 batches + 1 at 4.7 | ≈ 16 min |
  | A | Persistence | PC-4..7 | 4 + 1 at 2.3, runs about 5 | ≈ 17 min |
  | A | Migrations | PC-11 | 1 + 1 at about 11 (build plus predecessor-template run) | ≈ 22 min |
  | B | Antiphon.Tests | PC-12, 16, 19 | 3 + 1 | ≈ 54 min |
  | B | Review.Tests | PC-13, 14, 15, 17, with PC-18 batched | 4 + 1 | ≈ 27 min |
  | C | Review.Tests | PC-20, 23, 25, 26, 27, with PC-21, 24, 28 batched | 5 + 1 | ≈ 31 min |
  | C | Antiphon.Tests | PC-22, 29, 30 | 3 + 1 | ≈ 52 min |

  - Totals: A ≈ 110 min, B ≈ 81 min, C ≈ 83 min, about 274 min overall.
  - Saving available: every Antiphon.Tests mutant changes only `server/` code. A server-only dll swap into a copied test output (`docs/testing-and-build.md`, PC execution details; it keeps the copy inside a repo tree) replaces the about-10-minute test-project build with a server build. For the 9 Antiphon.Tests mutants that saves an estimated 40-50 min (unmeasured). Mutation decides.
- **Total: about 156 min Code checkpoints plus about 274 min Mutation ≈ 7.2 h of host wall** on loaded server2, plus authoring. Measured: every existing-class count and build/run time above. Estimated: the new tests' run times and the mutant builds (measured build times times counts).
- **Savings, quantified:**
  - V-8 and V-9 reuse the shared host instead of a new class with isolated-schema wiring. That avoids a new host start and per-test schema clones, roughly 10-20 s per test, and no new fixture to maintain.
  - V-4 runs at the unit seam (milliseconds instead of about 8 s pg, and no background-executor race).
  - V-2b, V-2c and V-2d put the fence logic at store and unit seams, so 9 of group A's 11 fence PCs rebuild Review.Tests (4.7 min) or Persistence (2.3 min) instead of Antiphon.Tests (11.5 min). That saves about 60 min of Mutation.
  - Dropping `ReviewCliFailureWorkflowTests` from group C (not touched by C) saves about 3.5 min per C run.
- **R10:**
  - No new test starts a child process: FakeCli and ScriptedModel are in-process, and there is no git.
  - The existing `ReviewCliFailureWorkflowTests` (CP-B2) keeps its 3 fake-exe starts.
  - Setup: the pg witnesses share the class host (one per class run). Store and migration tests take one template clone per test (the existing fixture). R-3 adds one predecessor template for the new migration, built once per process.
  - No clock-dependent pass/fail: lease expiry moves only by `ControlledTimeProvider.Advance`, and provider and reviewer calls are held on gates.
  - No seam or budget gap found that needs Plan.

Handoff: guards=31, mapped=31, missing=0, duplicate PC maps=0. All PCs run post-land per group. Numeric Cost above.

Group B repair after Review `f032a3ca` adds G-18b and G-19b with PC-18b and PC-19b (33 guards and controls total). Each runs separately in Mutation. Using the original build estimates, allow one more Review.Tests build and one more Antiphon.Tests build, about 17 additional minutes.
