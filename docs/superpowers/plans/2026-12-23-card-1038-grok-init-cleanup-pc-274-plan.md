# CARD-1038 | Recover the original Grok recipient before rules ACK

Add one integration test for [CARD-1029 G-274 / PC-274](2026-10-04-card-1029-control-qualification.md#positive-controls-and-qualification). Interrupt the launch after the runner submits the rules prompt. Replace the server graph while the recipient holds the acknowledgement (ACK). **After recovery and before ACK, the original task must have zero linked queue rows.** After ACK, the same recipient must receive the task exactly once.

Antiphon board revision 4. Source at [Investigate](../../investigations/2026-12-23-card-1038-grok-init-cleanup-pc-274-crash-reattach.md) commit `0acbb74eb93d83158ee5d723e38f93769d44ff48`. The launch, queue, recovery and fixture paths inspected here agree with master `91e52d3afbe7922e016caeefee3dd960bd590bee`. TestDesign follows separately. Mutation stays paused.

## Ground truth

Service paths below are under `server/Application/Services/`. Test paths are under `tests/Antiphon.Tests/Application/` unless qualified.

| Card premise or question from [October P-1](2026-10-04-card-1029-inert-observation-verification-gaps-plan.md) | Current code | Consequence |
|---|---|---|
| Canceling initialization always kills the recipient. | `AgentSessionService.cs:713–725,792–798,828–839` saves Running first. [CARD-1892](../../session-runtime-invariants.md#input-uncertainty-card-1892) retains Running on uncertain input, including cancellation. A canceled caller still sees cancellation. Ordinary failures still request generation cleanup or persist remote kill intent. | Model a lost Input reply. Keep ordinary exceptions, cleanup and launch tokens intact. The three uncertainty cases use inserted transcript entries and direct reconcile. |
| Launch ownership blocks concurrent recovery. | `AgentSessionLaunchQueue.cs:55–68,113–121,204–207,269–307` registers the generation, launches with `CancellationToken.None` and unregisters in `finally`. `GrokRulesRefreshService.cs:38` skips owned sessions. Joining observes settlement even on a fault. | Prove ownership during the cut, then absence and surviving state after the join. Disposing a blocked graph alone cannot do this. |
| Does CP-5 cover pre-ACK recovery? | `CodexCliObservationGapTests.cs:34–93,117–157` checks PC-263 during launch. Both recovery calls follow ACK. All four post-commit Grok cases observe a successful save, retain the recipient and submit once. | Preserve all 16 cases, including PC-273. Neither the queue-save fault nor a retry into a new session supplies this witness. |
| Can terminal silence prove zero rows? | `AgentTaskDispatcher.cs:6537` defers the rules launch brief. `GrokRulesRefreshService.cs:45–62,190–208` reloads after reconcile and enqueues a delegation by `SourceTaskId` for an active task lacking a brief. `server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs:286–293` independently filters ordinary work while Pending. | Count persisted rows across statuses and both linkage columns. Prove the same producer becomes effective after ACK. |

## Decisions

**D-1. Use the in-process alternative allowed by P-1.** Lose only the return from the real local rules Enter. The queue commits the attempt before typing and keeps Sent with a null verdict on input cancellation (`SessionMessageQueueService.cs:2986–3064`). `InitializeAsync` sees `HasUncertainDeliveryAsync` after flush and exits through `InputDeliveryUncertainException` before the next poll (`GrokRulesRefreshService.cs:162–180`). This lets every old operation finish without completing startup, killing the terminal or delivering a task. Discard all server services and caches. Only runner state, durable storage, the test clock and observation data survive.

This models the state visible to recovery after server loss at that boundary. A transport incident may be recorded on unwind. It has no role in the recovery predicate. The Codex-only `TestHelpers/CodexStartupDeliveryWorker.cs` would require a second provider, pipe protocol and process ownership machinery. Reserve that approach for a separately commissioned process-death test or a demonstrated failure of this equivalence. Never suppress a kill, unregister manually, fabricate positive database state or leak a suspended operation.

**D-2. One local, initially eligible Worktree task.** Use the actual create, dispatcher, launch queue, Grok adapter, rules file, Postgres store and brief producer. The existing in-process recipient substitutes for the external TUI. Local and remote share the recovery predicate. Local preserves the exact input exception across the boundary. No new transport matrix, live CLI, production runner or change to F4. Bind PC-274 alone to a new exact method so a future control need not repeat CP-5's 16 cases. Retain the historical results and all other PC mappings.

## Implementation slices

Keep S1 and S2 together in one test-only commit and one checkpoint. The fixture extension has one consumer.

### S1 — Interrupt the owned launch

* In `CodexCliDeliveryWorld.cs`, allow this local world to take a `ControlledTimeProvider` initialized once near UTC now. Keep the existing `Clock` type with `new ScaledTimeProvider(1, source: control)`. Pass the same clock to both graphs and the recipient. Set `HarnessOptions.QueueClockOptIn` to `QueueTestClock.DriveQueueTimers(...)` with the reason. Keep existing callers' defaults. For this local-only setup use `LocalDirectory`, `LocalRecipientClient` and disabled `PhoneHomeRunnerSettings`. Skip the unused phone-home host, peer and live polling, and dispose only resources opened.
* In `CodexCliRemoteDeliveryFixture.cs`, add one optional, instance-local callback in `Recipient.StartAsync`'s rules submission path immediately after `_heldAcks.Add`, before returning the Input reply. The terminal has already recorded the submitted body and the recipient has appended its actual UserPrompt. Leave `ReleaseAcks`, task input, kill and disposal unchanged.
* In `CodexCliObservationGapTests.cs`, add `[Test] C1038_Grok_pending_recovery_waits_for_rules_ack`. Use `World.CreateAsync` with Grok, local, non-busy, ready, `Ack=false`. Create `Body`, dispatch once, capture the original task, attempt, session, normalized accepted start and `Freeze` evidence. Arm the callback for that session and call `Launch()`. In the callback capture the exact terminal reference, submitted prompt UUID/text, `OwnsGeneration` and a fresh `w.Context()` snapshot of the committed session and rules attempt. Disarm and throw `OperationCanceledException` once to lose the reply. Assert the captured facts in the test after `JoinLaunchAsync()` so a swallowed launch fault cannot pass.
* Drive the operation and its registered timers together, following `PermissionWaitFixture.JoinDeliveryAsync`. Start observing before launch. Advance the **source** via `WaitForTimerAsync` and `AdvanceTo` for live readiness and queue polls (50 ms), settle and separate Enter (20 ms). Race timer registration with completion, cancel and join the losing waiter. Repeat for recovery delivery. Never jump to the rules deadline, advance only the wrapper offset, sleep or poll database state. Leave product timeouts unchanged.

### S2 — Reattach, recover and release in that test

1. **Establish the cut.** Require one callback with ownership true. Match session and runner receipts by generation, SHA-256, byte count and path. Compare the cut snapshot with a fresh read after join. Require the same sole `launch:{generation:N}` row, Sent, one attempt, original delivery generation, unchanged baseline and null verdict. The effective floor is `LastDeliveryBaselineSequence ?? GrokRulesLaunchTranscriptFloor ?? 0`. The joined owner must report `Owns(session) == false`. Require Running/Pending, no launch completion, end, failure, Ready time or ACK, one live original terminal and the same Dispatched task with zero linked rows. Keep the answer held.
2. **Replace the server.** Use `World.RecreateAsync(session)` unchanged. It closes the old harness, joins adapter watchers, preserves the database and recipient, creates a new provider, calls `AttachAsync`, registers and catches up. Require a distinct launch queue with no owner, the identical terminal object, `Killed == false` and the same accepted start (`SessionGeneration.Equal`). The rules GUID is separate from the process generation. No second start, dispatch, retry, seeded transcript or direct call to the brief producer.
3. **Run recovery before ACK.** Verify the original row still has no `RulesPromptSequence` before the call. Catch-up alone persists transcript data. Await the fresh provider's `GrokRulesRefreshService.RecoverSessionAsync(session, ct)`. In a new untracked context require that row's `RulesPromptSequence` now points to the one complete submitted rules UserPrompt above its floor, with the original UUID and `LateConfirmed`. This transition exposes a skipped recovery. Require Running/Pending, no answer, no task submission and the original active task. Execute the decisive assertion here, outside any release or cleanup block.

   ```csharp
   (await db.SessionQueuedMessages.CountAsync(
       q => q.SourceTaskId == taskId || q.ExecutionTaskId == taskId, ct))
       .ShouldBe(0, "C1029-pc-274 no task row after recovery before rules ACK");
   ```

4. **Show progress.** Arm `ObserveFile` for the original task. Call `Recipient.ReleaseAcks()` once to publish its matching standalone ACK and report-boundary TurnEnd. Await recovery again. Require the original rules row acknowledged, Ready, one rules submission total and exactly one linked Delegation row by `SourceTaskId` for the same attempt and session. Use `AssertReceiptAsync` for frozen brief bytes, actual wire text, separate Enter, generation, one task submission and one complete matching UserPrompt above the task attempt floor. Keep the same live terminal through this assertion.
5. **Always finish.** Use `await using` on the world. On an interrupted test, disarm the fault, unblock any remaining launch only for teardown, service pending timers and join before disposal. Retain the original failure. Close graph services and watchers before disposing the recipient, clone and scratch roots. No detached worker or input-waiting user session is introduced.

## Red witness and defect decision

For TestDesign, bind G-274 to PC-274 at the exact CP-1 method below. In **`RecoverSessionAsync` only**, widening `session.GrokRulesState == GrokRulesState.Ready` to `session.GrokRulesState is GrokRulesState.Ready or GrokRulesState.Pending` must reach the original active task and insert **one** row. Expect the named count assertion to fail with actual 1, expected 0. Changing `InitializeAsync` exercises PC-263 instead. A timeout, fixture failure, early return, compile error or zero matches supplies no red evidence.

Current production should pass. Code and Review do not run mutants. Preserve the exact method binding for separately authorized post-land red, restore and green. If the unchanged product fails, first isolate any missing cut, timer, ownership, identity or transcript prerequisite. Repair test setup only where it caused the failure. For a reproducible invariant violation with valid inputs and committed state, preserve the pushed failing test, report the receipt and request separate Debug/Code work before any production edit. Never weaken the witness or change cleanup to make it pass.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards). One portable Server Integration/Slow case in `Antiphon.Tests` uses Server, SessionRunner, Contracts, Tests.Support and the existing Git worktree graph. No project edges or downstream binaries change. Retain `NotInParallel("MessageQueue")` and the assembly-local `ParallelLimiter<ProcessSpawnLimit>` of one.

* [Investigate measurements](../../investigations/2026-12-23-card-1038-grok-init-cleanup-pc-274-crash-reattach.md#measured-on-linux) at `f2b0681bebf5f4ea3bc2defbd3f937f88193c6c3`, Linux, load unknown, one observation each. Debug build 914 s, uncertainty selection 54.5 s, CP-5 81.9 s. These bound expectations for related work. The new method has no measured p95.
* [Project proxy](2026-12-23-card-2269-evidence-and-scratch-retention-plan.md#performance-budget) from Dec 14–22, Debian 12, 24 CPUs, load 2.06–61.81, 352 clean 1–16-result rows with analyzers off. Build, driver, paired execution and summed slot wait p95 were 782.4, 140.6, 859.8 and 210 s. Paired p95 sample `20261219-150330-04ec` CP-2 at `532bea52b91f02b13071ffedaee39f314d7b328d`. Budget **29 min** execution and **7 min** additional admission headroom at twice those last two p95s. The scheduler shares the build and row override. Keep the existing 30 s launch join and 5 s watcher guards provisional under CARD-1038. Reassess with the first CP and next three comparable routine samples per OS under CARD-1404, without timing-only reruns.
* Expect one build (~9 min) and one driver (~90 s), about 10.5 min for the row, batch and run before admission. Allow 15 s discovery, 10 s container/readiness, 15 s migration or cached template restore, 1 s clone, 10 s seed and dispatch, 6 s for both graph starts, 20 s body including launch and both recoveries, 8 s teardown, 5 s remainder. Test target ~45 s including isolated setup and teardown. Share Postgres, template and Git seed once per test process. Use one cloned database and one scratch repo across the restart. Only server graph state needs a fresh start. No AppHost, HTTP peer or external provider.
* Provisional child budget per case, cold seed 9 Git calls once (`ScratchGitRepo`), zero on template copy, allow 1–6 Git calls for local Worktree dispatch and zero for recovery and teardown. Include push helpers, maintenance and launcher children when measuring. Allow roughly 10–20 starts on Linux, 30–50 on Windows with Git launchers (~0.6 s per start on slow hosts). Count the checkpoint launcher, build and test host separately. Existing Git setup preserves real dispatch lineage. No shell replay or server child.
* Keep ignored reports, fresh TRX and timing traces under `.antiphon/checkpoints/<run-id>/`. Record SHA, host/load, membership, waits, build, discovery, phase and wall times via existing TestTiming/TestTrace and checkpoint output. Distinguish bounded DB, filesystem and Git calls, harness startup, timer waits and cleanup. Use cancellation on observer reads, recovery and waits, inherited fixture and process bounds and the outer execution cap. Record missing spans as unknown. Any expected or observed selection, batch or run over 30 minutes needs Debug with timing evidence.

## Verification design

### Inspection

| Bodies read | Boundary and coverage |
|---|---|
| `CodexCliObservationGapTests.C1029_Per_kind_receipts`, `GrokFaultAsync`, `ObserveFile`, `ExpectedWire`, `AssertReceiptAsync` | Reuse V-1 receipt checks. Neither recovery call precedes ACK. The seeded transcript in `GrokRulesReadyOrderingTests.Ambiguous_input_preserves_launch_and_waits_for_transcript` also misses R-1. |
| `World` launch, join, recreate and disposal, `HeldLaunches`, `Freeze`, `Recipient.StartAsync` and `ReleaseAcks`, `FakeAgentProtocolAdapter.SendInputAsync`, `BridgeQueueHarness.CreateAsync`, `PermissionWaitFixture.JoinDeliveryAsync` | V-1 follows the submitted Enter through the lost reply and reattachment. The local client forwards the exception. The launch queue owns the generation. |
| `AgentTaskDispatcher` claim, `AgentSessionLaunchQueue.TrackLaunch`, `AgentSessionService.LaunchInteractiveProcessAsync`, queue attempt save and `GrokRulesRefreshService.InitializeAsync` | V-1 requires the committed attempt and retained process. |
| `CatchUpTranscriptAsync`, `RecoverSessionAsync`, `ReconcileAsync`, `Judge`, `QueueLaunchBriefAsync`, `GrokRulesStore` task and brief reads, `EnqueueCoreAsync`, `FlushIfIdleAsync`, `ListDeliverablePendingAsync` | R-1 distinguishes skipped recovery and early insert. V-1 checks delivery after release. |

### Delivery inventory

One real Worktree dispatch uses the production queue, a local scripted runner and Grok terminal, and a fresh server graph after [uncertain input](../../session-runtime-invariants.md#input-uncertainty-card-1892). No production delivery changes.

| Producer → destination | Durable boundary, recovery and receipt |
|---|---|
| Rules initialization → Grok terminal | Match session ID and normalized accepted start, then rules generation, path, hash and byte count. Sent commits before input. Lose the reply after submission. Recover the same attempt from the complete UserPrompt in R-1. Match the later standalone ACK by row ID, rules generation and hash, followed by the recorded report-boundary TurnEnd. |
| Dispatcher claim → recovery brief producer → same terminal | Keep the committed task ID, attempt and session. After ACK require one linked Delegation row by SourceTaskId, one submission and one complete matching UserPrompt above its attempt floor in the same generation. Compare the wire body to the frozen brief or pointer and any spill bytes observed before input to the full UTF-8 brief. |

The new case starts eligible. Holding the answer leaves the rules turn open. The existing 16-case method retains busy and eligible recipients, pre-insert failure with retry and committed handoff across recreation. Its recovery calls follow ACK and stay outside CP-1.

### Proves it works now

V-1 `CodexCliObservationGapTests.C1038_Grok_pending_recovery_waits_for_rules_ack` runs once in CP-1 (Server Integration/Slow). Require one owned callback, then after join no owner, the same live terminal, incomplete Running/Pending launch and unchanged Sent attempt without verdict. Reattach with a fresh provider and unowned launch queue. Run R-1, then release once. Require the second recovery to acknowledge that row, set Ready and submit the task once **before** AssertReceiptAsync drains actions. Require both receipts above without an extra flush or synthetic eligibility signal.

### Guards the regression

R-1 `CodexCliObservationGapTests.C1038_Grok_pending_recovery_waits_for_rules_ack` must observe the first recovery **while ACK is held**. Use fresh untracked reads on either side of the awaited call.

1. Catch-up has persisted the recipient's rules UserPrompt. The original row still has no prompt sequence or verdict. Keep the harness action worker off and actions undrained.
2. Recovery must set RulesPromptSequence to that unique prompt's stored sequence above the S2 floor. Match session, UUID and full submitted text to the cut and row body. Require LateConfirmed on attempt one, still Running/Pending without ACK or TurnEnd. Skipping recovery fails here.
3. With the original Dispatched task attached, require **zero** rows by SourceTaskId or ExecutionTaskId across all sessions, origins and statuses (S2 step 3). Then check for zero task submissions.

### Guard inventory

| Guard | Safety-critical decision | Control |
|---|---|---|
| G-274 | D-1, S2 steps 3–4. After reconciliation and reload, recovery may produce the original task brief only when rules are Ready. | PC-274 |

Ownership, continuity and the prompt transition establish reachability. The post-ACK delivery proves the producer can act. PC-263 and PC-273 retain their original launch and deduplication coverage.

### Positive controls

Only the [October PC-274 selector](2026-10-04-card-1029-control-qualification.md#positive-controls-and-qualification) changes. One local, argument-free case, variant **a**. **Mutation stays paused.** Classification is `higher-tier-required` (`binding-missing`), **binding required after Code**. At confirmed operation O and landed SHA L, bind the unique edit, preimage and payload hashes, build identity, phase commands, case and oracle under the [mechanical contract](../../mechanical-pc-contract.md).

| PC | Compiling defect | Detecting filter | Only acceptable red |
|---|---|---|---|
| PC-274 | In `server/Application/Services/GrokRulesRefreshService.cs`, only in `RecoverSessionAsync` immediately before `QueueLaunchBriefAsync`, replace `session.GrokRulesState == GrokRulesState.Ready` with `session.GrokRulesState is GrokRulesState.Ready or GrokRulesState.Pending`. | `/*/*/CodexCliObservationGapTests/C1038_Grok_pending_recovery_waits_for_rules_ack` | R-1 fails at `C1029-pc-274 no task row after recovery before rules ACK`, expected 0, actual 1. |

No owner, a valid receipt and Running bypass the early returns. Without the answer, the reloaded state stays Pending. The widened branch finds one active task and no prior brief. WhenIdle saves one SourceTaskId row with inline delivery disabled and no completion digest. Busy state and the rules barrier can suppress typing but cannot undo the insert. Count before checking the entire queue or spill creation.

Code runs V-1/R-1 together. Review judges the ordinary evidence and recipe. Only separately authorized post-land SourceLanding Mutation runs PC-274. Force builds for baseline, mutant and restored source. Use the exact filter above, Min 1, one execution each, exits 0/1/0, failures 0/1/0, zero skips or companions. Restore even on failure. Keep fresh per-phase TRX, build provenance and restoration evidence in the external root.

### Out of scope

Real OS process termination remains unqualified. The old operations unwind and join. This test cannot establish remote transport loss, F4 process survival or live provider compliance. Repeating checks on owned paths would add complexity for the unsupported writer in Known issues.

### Existing tests affected

The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) for the three test paths names `CodexCliObservationGapTests`, `CodexCliObservationTests`, `WindowsDeliveryFixtureWitnessTests`, `TestLaneCategoryGuardTests` and `TestFixtureCleanupGuardTests`. Only the first gains a method. Keep other consumers in rc. No migrations, public DTOs/routes, operation labels, remote script functions or statement budgets change.

### Checkpoints

Closed **Any** lane. The December 23 reads of `GET /api/runner-defaults` and `GET /api/session-runners` showed an eligible default. Leave placement unpinned. One exact, argument-free method, one class declaration, no OR or suffix expansion. Confirm exactly that result in the TRX. Disable clone prefill for this single database.

totalTimeoutMinutes: 29
totalTimeoutOverrideReason: CARD-1038 has one build and one driver. The row already includes twice the paired project p95.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1-S2 | `tests/Antiphon.Tests -> bin-c1038-grok/` | grok-pending-recovery | `/*/*/CodexCliObservationGapTests/C1038_Grok_pending_recovery_waits_for_rules_ack` | V-1, R-1, G-274 | 1 executed, 1 passed, 0 failed or skipped | 1 | 29 | `ANTIPHON_TEST_PG_POOL=0` |

Run once on the pushed test commit in the assigned worktree. Use the checkpoint's own slot. Preserve the unedited CHECKPOINT line, run identity, clean source SHA, verified build and fresh `.antiphon/checkpoints/<run-id>/rows/CP-1/run.trx`. Exit 75 requires waiting on the same run until terminal. Exit 4 means unrun.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-23-card-1038-grok-init-cleanup-pc-274-plan.md \
  --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)" \
  --row-timeout 29m --hard-wall-timeout 36m
```

### Cost

**Code floor 29 min** for CP-1. The [352 paired observations](#performance-budget) give ceil(2 × 859.8 / 60) = 29 min, also 1.93× the [69 single-row observations' p95](2026-12-23-card-2269-evidence-and-scratch-retention-plan.md#cost) of 901.8 s. The 87 min row default (3 × 29) and 68 min total (2 × 29 + 10) multiply that margin again. Use the CLI row/build override and the plan's 29 min execution cap. The 36 min wall adds 7 for admission (2 × 210 s).

TestDesign import accepted one row, Min 1, in 108 s including tool bootstrap (Plan measured 68 s). Expect the 87 min advisory and `WARNING refused: checkpoint-total-below-derived`. With the reason above, import exits 0 and records `explicitTotalMinutes: 29`.

**Paused Mutation floor 88 min** for PC-274 variant a, **combined 117 min** excluding waits, binding and reporting. Allow 3 × 29 min for separate forced builds and CP-1 drivers plus 1 min for backup, edit and restore. The single-row median projects to 27.5 min (3 × 530.4 s + 60 s). The Plan estimate of 9 min build plus 90 s driver including setup projects to 32.5 min per cycle. A combined run at that estimate requires Debug with timings. No Mutation time commissioned.

**[R10 and R11](../../test-performance-standards.md#r10-cheap-seams)**

* **1–4.** One world, one tiny seeded file, one Body and one retained terminal. Share the database clone and template copy across both graphs. Cold setup uses 9 Git calls once (3 init/config, 2 add/commit, 4 origin/push), warm copy 0. Allow 1–6 for dispatch including worktree creation and fallback reads, 0 each for recovery and teardown. Including helpers and launchers, estimate 10–20 cold host starts on Linux and 30–50 on Windows (18–30 s at 0.6 s/start). Count container setup and any in-container snapshot tools separately once per driver.
* **5–8.** The S1 source clock drives readiness, queue timers and the rules deadline. Await registration or completion and join both paths. Keep real Git for dispatch lineage, in-process reads where available and the scripted terminal for controlled receipt loss. No CLI text assertion. Reuse the frozen claim and captured receipt. Each fresh read follows a state transition. Keep a fixed number of transcript and queue queries, with no per-row rescans in the test.
* **9–12.** The two recoveries depend on one ordered history. Keep the width-one process limiter for Git and the MessageQueue exclusion. One native build and driver cover both outcomes, avoiding a second build (~9 min). No independent cases or Unit shards. Only S1's clock opt-in and one-shot callback are needed. Method, forced-build and Windows p95s remain unknown. Follow the phase recording and bounded CARD-1404 sampling in Performance budget.

## Known issues

The cut establishes the durable recovery state. OS process termination, remote transport loss and live Grok behavior remain unqualified. Changing an owned path concurrently after admission is [unsupported](../../project-context.md#threat-model-operator-decision-2026-11-29) and could invalidate the fixture. Use existing path admission once. Repeated Git checks or hashes would add cost without covering a supported writer.

## Activation

None. Tests and documentation only. No server restart, rollout, operator action or resumption of Mutation.
