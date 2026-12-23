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

## Existing tests affected

The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) for the three test paths names `CodexCliObservationGapTests`, `CodexCliObservationTests`, `WindowsDeliveryFixtureWitnessTests`, `TestLaneCategoryGuardTests` and `TestFixtureCleanupGuardTests`. Only the first gains a method. Keep other consumers in rc. No migrations, public DTOs/routes, operation labels, remote script functions or statement budgets change.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards). One portable Server Integration/Slow case in `Antiphon.Tests` uses Server, SessionRunner, Contracts, Tests.Support and the existing Git worktree graph. No project edges or downstream binaries change. Retain `NotInParallel("MessageQueue")` and the assembly-local `ParallelLimiter<ProcessSpawnLimit>` of one.

* [Investigate measurements](../../investigations/2026-12-23-card-1038-grok-init-cleanup-pc-274-crash-reattach.md#measured-on-linux) at `f2b0681bebf5f4ea3bc2defbd3f937f88193c6c3`, Linux, load unknown, one observation each. Debug build 914 s, uncertainty selection 54.5 s, CP-5 81.9 s. These bound expectations for related work. The new method has no measured p95.
* [Project proxy](2026-12-23-card-2269-evidence-and-scratch-retention-plan.md#performance-budget) from Dec 14–22, Debian 12, 24 CPUs, load 2.06–61.81, 352 clean 1–16-result rows with analyzers off. Build, driver, paired execution and summed slot wait p95 were 782.4, 140.6, 859.8 and 210 s. Paired p95 sample `20261219-150330-04ec` CP-2 at `532bea52b91f02b13071ffedaee39f314d7b328d`. Budget **29 min** execution and **7 min** additional admission headroom at twice those last two p95s. The scheduler shares the build and row override. Keep the existing 30 s launch join and 5 s watcher guards provisional under CARD-1038. Reassess with the first CP and next three comparable routine samples per OS under CARD-1404, without timing-only reruns.
* Expect one build (~9 min) and one driver (~90 s), about 10.5 min for the row, batch and run before admission. Allow 15 s discovery, 10 s container/readiness, 15 s migration or cached template restore, 1 s clone, 10 s seed and dispatch, 6 s for both graph starts, 20 s body including launch and both recoveries, 8 s teardown, 5 s remainder. Test target ~45 s including isolated setup and teardown. Share Postgres, template and Git seed once per test process. Use one cloned database and one scratch repo across the restart. Only server graph state needs a fresh start. No AppHost, HTTP peer or external provider.
* Provisional child budget per case, cold seed 9 Git calls once (`ScratchGitRepo`), zero on template copy, allow 1–6 Git calls for local Worktree dispatch and zero for recovery and teardown. Include push helpers, maintenance and launcher children when measuring. Allow roughly 10–20 starts on Linux, 30–50 on Windows with Git launchers (~0.6 s per start on slow hosts). Count the checkpoint launcher, build and test host separately. Existing Git setup preserves real dispatch lineage. No shell replay or server child.
* Keep ignored reports, fresh TRX and timing traces under `.antiphon/checkpoints/<run-id>/`. Record SHA, host/load, membership, waits, build, discovery, phase and wall times via existing TestTiming/TestTrace and checkpoint output. Distinguish bounded DB, filesystem and Git calls, harness startup, timer waits and cleanup. Use cancellation on observer reads, recovery and waits, inherited fixture and process bounds and the outer execution cap. Record missing spans as unknown. Any expected or observed selection, batch or run over 30 minutes needs Debug with timing evidence.

### Checkpoints

Closed **Any** lane. The December 23 reads of `GET /api/runner-defaults` and `GET /api/session-runners` showed an eligible default. Leave placement unpinned. One exact, argument-free method, one class declaration, no OR or suffix expansion. Confirm exactly that result in the TRX. Disable clone prefill for this single database.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1-S2 | `tests/Antiphon.Tests -> bin-c1038-grok/` | grok-pending-recovery | `/*/*/CodexCliObservationGapTests/C1038_Grok_pending_recovery_waits_for_rules_ack` | V-1, R-1, G-274 | 1 executed, 1 passed, 0 failed or skipped | 1 | 29 | `ANTIPHON_TEST_PG_POOL=0` |

Run once on the pushed test commit in the assigned worktree. Use the checkpoint's own slot. Preserve the unedited CHECKPOINT line and run identity. Exit 75 requires waiting on the same run until terminal. Exit 4 means unrun.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-23-card-1038-grok-init-cleanup-pc-274-plan.md \
  --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)" \
  --row-timeout 29m --total-timeout 29m --hard-wall-timeout 36m \
  --total-timeout-override-reason "CARD-1038 single row at twice paired project p95"
```

### Cost

Ordinary floor **29 min** including build. The Plan import accepted one row, minimum one execution, with a 68 s tool bootstrap. Override the importer's 87 min row advisory and the runner's 68 min derived total as above. V-1 covers the interrupted launch through eventual delivery. R-1 covers the pre-ACK count after recovery. No Mutation time commissioned. TestDesign should refine the isolated PC cost and record the replacement method in this plan without rewriting historical evidence.

## Known issues

The cut establishes the durable recovery state. OS process termination, remote transport loss and live Grok behavior remain unqualified. Changing an owned path concurrently after admission is [unsupported](../../project-context.md#threat-model-operator-decision-2026-11-29) and could invalidate the fixture. Use existing path admission once. Repeated Git checks or hashes would add cost without covering a supported writer.

## Activation

None. Tests and documentation only. No server restart, rollout, operator action or resumption of Mutation.
