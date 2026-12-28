# CARD-2834 · Final Code repair · 25b94db2

Both failures from Review 47947192 reproduced before the repair. Operator stops now complete for new and pre-generation Herdr attachments, and a failed runner read reaches the caller with the compatibility warning still available.

## Source

- Original Code and landing owner `6ef17fcc-1315-4034-aced-fa46344d38e4` on `feat/card-task-6ef17fcc`. Original base `31f53d807823bca7151b620f08d03caf73054b0e`.
- Repair `25b94db2-941b-4858-8065-87659d367cbc` on `feat/card-task-25b94db2`, worktree `/work/worktrees/ws-30-d6`, starting at the reviewed `7a4722bebc803e1f7c3194c42d7284260553eb46`.
- Plan `docs/superpowers/plans/2026-12-28-card-2834-desktop-stop.md`. Original audit `.antiphon/task-6ef17fcc.md`. This evidence `.antiphon/task-25b94db2.md`. Raw TRX, build logs and JSON remain ignored in the run folders below.
- Restart impact is server and desktop runner. Both ends need the change for old sidecars. An older runner will still refuse a null generation. No migration, rollout, restart, merge, rebase or landing was performed.

## Findings

**D-1.** For an active operator stop of a Herdr session, the server accepts the runner's distinct detach result only for the requested ID with no killed process or generation, and the runner emits it only for a null generation with explicit `attached` origin under the launch lock.

`AgentControlService` hands `IHerdrLane` the saved row. `HerdrLane` sends its microsecond-normalized start. Reattaching a still-running process advances the prior generation with `SessionGeneration.Next`. A replay of the first stop now misses the new attachment even with the same process start. The optional `detachLegacyAttachment` flag on the desktop generation route keeps the check and action together on the captured object. A separate GET followed by an unconditional ID kill could stop a replacement. The default request omits the flag. A normal launched pane missing its token, a different non-null generation and strict cleanup callers remain protected. The server still checks for exit and locks the original generation before completion.

The additional client entry point carries the opt-in request through scoped and routed clients to the existing HTTP endpoint. Without it, all strict cleanup callers would have to carry operator policy, or the server would have to split the check from the action. Both client paths share the HTTP implementation. The runner's existing attached-origin detach preserves the pane and clears its sidecar. No new endpoint or persistent schema.

**D-2.** `AgentSessionRuntime.SupportsGenerationStopAsync` uses `ReadLaunchCapabilitiesAsync`. The test injects an unavailable transport with no cached answer on a running session, observes the propagated service error and durable Stopping row, then a genuine feature refusal on the same ID. Neither operation issues a kill and only the second raises a warning. Existing last-known-good capability caching is unchanged.

## Changes and verification history

1. `ca6a677ee5fa137dd976b6dcf0d8113ff61645b2` committed the regression cases and plan before production edits. CP-1 had 8 passes and one failure, the swallowed probe error. CP-11 had 19 passes and two failures, both Stopping instead of Stopped. The launched and superseded controls passed.
2. `09c293c1f0f276c9f23eada3b6b7be6e4ab43ade` repaired the two product defects, tested the request format and same-process reattach, updated the runtime contract and regenerated the index. CP-12, CP-13 and CP-19 validated together. CP-20 had four passes and a native Windows skip. The full receipt was refused with `skip_identity_unlisted` because C502_V25 uses an unmarked Windows skip. CP-20 remains owed on Windows. CP-21 covers all four portable methods with the original assertions.
3. `d560e941b2fe3d46afc74c5babfd64ebde2bfad4` replayed the captured request instead of constructing a second one, checked the returned replacement stamp, and separated the Windows witness. Regeneration cleared an index-only merge conflict. CP-14 had 110 passes and one failure in `CodexCliObservationGapTests.C1029_Enqueue_fault_and_retry_keep_identity`, local before-save. The retry failed on duplicate `IX_Agents_Slug` (23505). The other eight rows passed their executed tests but the validator refused their subset with `report_failed`.
4. `c0749e642cdeacaa08ba759375f8ab222e68253f` corrected only the CP-14 delivery fixture. The fake returned a successful stop stamped with the current clock even for an absent process. The generation check rejected that result, so the first pool agent remained and blocked the retry. The fixture now remembers the independently enqueued generation of a discarded launch, reports AlreadyExited only on a match, and returns Missing for unknown IDs. A started terminal reports its own stamp. No production stop policy, retry assertion or timeout changed. CP-14 passed all 111 tests including the four-world retry test. Base objects contain the clock-based fake, but the assigned checkout restriction rules out a second base build. No base execution is claimed.

## Ordinary verification

The 18 qualified Linux rows passed 1381 cases with zero failures and one Windows-only skip in CP-2. This count uses one final result per selection. CP-13 and CP-19 are from the validated subset at `09c293c1f0f276c9f23eada3b6b7be6e4ab43ade`. Both classes are unchanged by the follow-up fixture edits. The other 16 rows validated in three reports at `c0749e642cdeacaa08ba759375f8ab222e68253f`, covering CP-14, seven split-project rows and the eight rows refused in the mixed report. All validated receipts used head mode with clean tracked source and verified build provenance. No full single-tip receipt is claimed.

| Row | Passed | Failed | Skipped | Slot | Wait (s) |
|---|---:|---:|---:|---|---:|
| CP-2 | 60 | 0 | 1 | granted | 0 |
| CP-3 | 401 | 0 | 0 | granted | 56 |
| CP-4 | 40 | 0 | 0 | granted | 0 |
| CP-5 | 26 | 0 | 0 | granted | 170 |
| CP-6 | 350 | 0 | 0 | granted | 55 |
| CP-7 | 78 | 0 | 0 | granted | 28 |
| CP-8 | 1 | 0 | 0 | granted | 0 |
| CP-9 | 3 | 0 | 0 | granted | 32 |
| CP-10 | 37 | 0 | 0 | granted | 112 |
| CP-12 | 21 | 0 | 0 | granted | 62 |
| CP-13 | 31 | 0 | 0 | granted | 13 |
| CP-14 | 111 | 0 | 0 | granted | 0 |
| CP-15 | 5 | 0 | 0 | granted | 60 |
| CP-16 | 173 | 0 | 0 | granted | 0 |
| CP-17 | 8 | 0 | 0 | granted | 0 |
| CP-18 | 22 | 0 | 0 | granted | 0 |
| CP-19 | 10 | 0 | 0 | granted | 3 |
| CP-21 | 4 | 0 | 0 | granted | 101 |

- **V-1 passed.** The original five Running and Stopped request, reply and late-error variants in CP-2 preserve the replacement. CP-12 also exercises the same live process on reattach, an actual pre-generation sidecar restored on restart, the null-generation launched control and a superseded attachment. CP-19 verifies the wire opt-in.
- **V-2 passed.** Both stall-scan orderings and the fresh scan spare the resumed process.
- **V-3 passed.** Two legacy refusals generated one notice and neither kill. An unreachable runner did not spend the notice.
- **R-1 passed on Linux.** Stop, cancellation, rearming, stall-store, settlement including all six C1499 cases, delivery recovery and all three C2785 launch cases passed. CP-21 covers generation publication, relaunch, manifest and pending/retired objects.
- **R-2 passed on Linux with Windows work below.** The repair range matched input-delivery-uncertainty, layering-guard, test-fixture-cleanup and test-lane-category. The original range also matched persistence-model-checks and nightly-live-lane. CP-13 through CP-18 cover all ten input-delivery classes. CP-6 included MechanicalPcContractTests 11, TaskPlatformGuidanceTests 5, C1729LayeringGuardTests 6, TestClassificationGuardTests 1, TestLaneCategoryGuardTests 8, NativeLinuxPolicyWitnessTests 3 and DerivedImpactIndexInvariantTests 3. CP-7 covered classification policy 45, slow registry 5, tripwire 2 and derived index 26. CP-8 covered the cleanup guard. CP-10 covered both live-lane cost readers. No whole assembly or Unit lane ran. Unit omits delivery, landing, leases and persistence and stays with nightly/rc.
- **R-3 inspected.** The UI session action posts the ID to the session kill endpoint and the agent action reaches `AgentControlService.StopAsync`. Both pass OperatorRequest into the service. The desktop call reaches `/sessions/{id}/kill-generation` through the client, with the launch gate on the runner and the row lock outside runner I/O on the server. The phone-home path and CARD-2144 retry remain strict. CARD-2828 at `0dba69c714b4c6be76f06360deb4aa1fc70b4fdc` checks the starting pool generation on promotion and uses its own losing-generation cleanup. The previous ID-only inventory still applies. The early startup cleanup paths, runner fallback in ZombieAgentReaper, separate generation-disposal window and resumed-silence observation from Review remain notes. No other manual acceptance was specified.

## Platform and provenance

The read-only runner defaults and session runners GETs answered successfully. The three listed runners advertised sessionGenerationV1. No fleet location was hard-coded or selected. There is no new OS-specific production branch. Native Windows remains owed for the raw-worktree ConPTY method in AgentSessionServiceIntegrationTests and the actual runner executable C502_V25 in RunnerSessionGenerationTests. The impact tool also names DelegateLaunchArgvIntegrityTests in Antiphon.Server.InstructionBundles.Tests and AgentSessionServiceIntegrationTests, DelegationBriefCeilingPtyTests, GrokDelegateEndToEndTests, SessionMessageQueueGrokPtyIntegrationTests, SessionMessageQueuePtyIntegrationTests and SessionQueueReceiptPlumbingTests in Antiphon.Tests. No Windows pass is claimed.

At the last tested source, `scripts/antiphon evidence-diff --base` found no violations over four repair commits or twelve commits from the original base. After fetching master, `git merge-tree --write-tree origin/master HEAD` was clean against `74cff5656f9a8f415bc8133286f96311ae2cbf60`, tree `3bec7aba1a0b11ac18c25f6721660167d10da45b`. The task's assigned branch was pushed after every slice.

## R11 costs

1. The new Herdr, wire and unavailable-runner cases add zero CLI starts in setup, action or teardown, hence no additional Windows process-start cost. They use in-process test clients, fake Herdr and a scripted transport. The existing C1029 worlds still use real Git operations for checkout and delivery. The fixture change adds no processes. Total legacy Git children were not instrumented.
2. PostgreSQL templates and seed-repo copies are shared. Per-case state is limited to the isolated database or owned rows, service scope, fake endpoint and temporary pane files.
3. Restore the sidecar through real in-process runner adoption. Seed a running row for the probe test. No CLI or transcript replay is needed to manufacture a delivery claim.
4. One pane and one operator request replay distinguish replacements. Two reads on the same session distinguish probe failure from later legacy refusal.
5. The fake process creation time is stable. Await the restart, stop, probe and reply directly. No new sleeps, polls or deadlines.
6. Assert row and runner states, preserved pane, removed sidecar, absence of ID kills, rejection of stale requests and actual warning count. Wire checks inspect the serialized request at the existing client boundary.
7. The accepted start comes from the saved row. No runner pre-read or second kill. The existing after-call read confirms exit and the locked reload protects against resume.
8. Launch discard is a single pass. Generation lookup uses a dictionary. The new fixtures have no nested scans over growing input.
9. The existing Herdr class serializes its process-wide Grok home. Other sessions and the four C1029 worlds own independent state.
10. No new limiter. The existing main class includes real Git and PTY paths and the delivery fixture retains its process limiter.
11. Native outputs and shared builds were reused within each group. The checkpoint tool handled build leases with committed HEAD, head mode and the requested 3600 s row ceiling. Green builds used `--analyzers`. The two non-test index regenerations used `scripts/antiphon build-slot` with `--no-build`, slot=granted waited=8s and slot=granted waited=23s. No unlisted test driver ran. The longest batch was below 30 minutes. Unknown phases are unmeasured.
12. Fresh TRX definitions and results matched the intended classes and arguments. CP-6 is the planned open set of main-project Invariants classes for source and metadata guards, budgeted at 8 minutes. No repeat for a flake. The changed replay case, portable receipt and rejected mixed-batch receipts account for repeat selections.

The unreachable case took 0.393 s, and the four stop/reattach and restart cases took 0.465–4.697 s each on the last run. CP-12 ran for 53.652 s after its slot wait, within the 6 minute estimate. CP-6 covered 59 classes in 86.802 s after admission. CP-3 ran for 177.513 s with 447 s summed against the 562 s roster estimate. Canceled turns summed to 210 s against 181 s estimated, with the CP-2 row executing in 61.627 s. No deadlines were increased.

All builds reported zero errors. The final eight-row recovery builds reported 47 warnings. Microsoft RouteHandlerAnalyzer raised AD0001 (IndexOutOfRangeException) in Antiphon.Tests and Antiphon.Tests.Support during analyzer builds, as in the original report. Its coverage is limited. No suppression was added.

| Run | Wall (s) | Analyzers | Build admission and execution |
|---|---:|---|---|
| 20261228-133903-040c | 340.7 | off | bin-antiphon.tests slot=granted waited=2s build=216.5s<br>bin-antiphon.server.standingsessions.tests slot=granted waited=24s build=31.7s |
| 20261228-134942-d5f4 | 353.0 | on | bin-antiphon.server.standingsessions.tests-2 slot=granted waited=103s build=109.4s<br>bin-antiphon.server.runners.tests slot=granted waited=0s build=21.5s<br>bin-antiphon.sessionrunner.tests slot=granted waited=42s build=42.5s |
| 20261228-135828-3190 | 889.8 | on | bin-antiphon.tests-2 slot=granted waited=25s build=221.2s<br>bin-antiphon.server.standingsessions.tests-2 slot=granted waited=59s build=27.7s<br>bin-antiphon.sessionrunner.tests-2 slot=granted waited=118s build=21.2s |
| 20261228-141606-9c22 | 265.0 | on | bin-antiphon.tests-2 slot=granted waited=0s build=150.0s |
| 20261228-142050-0d29 | 614.6 | on | bin-antiphon.server.sessionqueue.tests slot=granted waited=1s build=25.1s<br>bin-antiphon.server.persistence.tests slot=granted waited=38s build=19.8s<br>bin-antiphon.tests.invariants slot=granted waited=163s build=14.3s<br>bin-antiphon.server.attention.tests slot=granted waited=68s build=24.2s<br>bin-antiphon.server.phonehome.tests slot=granted waited=68s build=36.8s<br>bin-antiphon.server.hosting.tests slot=granted waited=49s build=24.5s |
| 20261228-143129-10ef | 649.3 | on | bin-antiphon.tests-2 slot=granted waited=39s build=27.4s<br>bin-antiphon.server.standingsessions.tests-2 slot=granted waited=29s build=23.3s<br>bin-antiphon.sessionrunner.tests-2 slot=granted waited=36s build=24.1s |

## SourceLanding Mutation

No numbered controls were commissioned in the original brief. The unbound candidate is `docs/superpowers/mutations/2026-12-28-card-2834-candidate.md`. PC-1a, PC-1b, PC-1c, PC-1d, PC-2a, PC-2b, PC-2c, PC-3a and PC-3b each await method-scoped red, restoration and green on caller-bound source. There are no numbered variants for D-1 or D-2. The ordinary failures above confer no mutation credit.

## Checkpoint receipts

All paths below are in the assigned Linux worktree. Each source was the full expected SHA of committed HEAD. The report commit adds only this Markdown. The following lines are copied without editing from each run's report, including red history and superseded results.

### 20261228-133903-040c

```text
CHECKPOINT CP-1 commit=ca6a677ee5fa137dd976b6dcf0d8113ff61645b2 build=ok filter=/*/*/AgentSessionServiceIntegrationTests/C2834_* executed=9 passed=8 failed=1 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-133903-040c/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=ca6a677ee5fa137dd976b6dcf0d8113ff61645b2 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-11 commit=ca6a677ee5fa137dd976b6dcf0d8113ff61645b2 build=ok filter=/*/*/AgentAttachHerdrTests/* executed=21 passed=19 failed=2 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-133903-040c/rows/CP-11/run.trx slot=granted waited=0s dirty=0 source=ca6a677ee5fa137dd976b6dcf0d8113ff61645b2 sourceState=clean buildSource=verified sourceMode=head
```

### 20261228-134942-d5f4

```text
CHECKPOINT CP-12 commit=09c293c1f0f276c9f23eada3b6b7be6e4ab43ade build=ok filter=/*/*/AgentAttachHerdrTests/* executed=21 passed=21 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-134942-d5f4/rows/CP-12/run.trx slot=granted waited=0s dirty=0 source=09c293c1f0f276c9f23eada3b6b7be6e4ab43ade sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-13 commit=09c293c1f0f276c9f23eada3b6b7be6e4ab43ade build=reused filter=/*/*/StandingSessionSwitchConcurrencyTests/* executed=31 passed=31 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-134942-d5f4/rows/CP-13/run.trx slot=granted waited=13s dirty=0 source=09c293c1f0f276c9f23eada3b6b7be6e4ab43ade sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-19 commit=09c293c1f0f276c9f23eada3b6b7be6e4ab43ade build=ok filter=/*/*/SessionRunnerGenerationWireTests/* executed=10 passed=10 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-134942-d5f4/rows/CP-19/run.trx slot=granted waited=3s dirty=0 source=09c293c1f0f276c9f23eada3b6b7be6e4ab43ade sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-20 commit=09c293c1f0f276c9f23eada3b6b7be6e4ab43ade build=ok filter=/*/*/RunnerSessionGenerationTests/* executed=4 passed=4 failed=0 skipped=1 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-134942-d5f4/rows/CP-20/run.trx slot=granted waited=0s dirty=0 source=09c293c1f0f276c9f23eada3b6b7be6e4ab43ade sourceState=clean buildSource=verified sourceMode=head
```

### 20261228-135828-3190

```text
CHECKPOINT CP-2 commit=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 build=ok filter=/*/*/(AgentSessionServiceIntegrationTests*)|(RunAttemptStallDetectorTests*)|(RunAttemptStallDetectorUnitTests*)|(AgentSessionCancelledTurnTests*)/* executed=60 passed=60 failed=0 skipped=1 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-135828-3190/rows/CP-2/run.trx slot=granted waited=0s dirty=0 source=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-6 commit=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 build=reused filter=/*/*.Invariants/*/* executed=350 passed=350 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-135828-3190/rows/CP-6/run.trx slot=granted waited=110s dirty=0 source=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-3 commit=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 build=reused filter=/*/*/AgentTaskReplyIntegrationTests/* executed=401 passed=401 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-135828-3190/rows/CP-3/run.trx slot=granted waited=66s dirty=0 source=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-9 commit=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 build=reused filter=/*/*/AgentSessionLaunchFailureTests/C2785_A_launch_whose_work_is_never_typed_ends_at_the_stall_timeout executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-135828-3190/rows/CP-9/run.trx slot=granted waited=9s dirty=0 source=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-10 commit=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 build=reused filter=/*/*/(LiveLaneRunnerTests*)|(NightlyCoreGoldenTests*)/* executed=37 passed=37 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-135828-3190/rows/CP-10/run.trx slot=granted waited=44s dirty=0 source=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-7 commit=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 build=reused filter=/*/*/(TestClassificationPolicyTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(DerivedImpactIndexTests*)/* executed=78 passed=78 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-135828-3190/rows/CP-7/run.trx slot=granted waited=12s dirty=0 source=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-12 commit=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 build=ok filter=/*/*/AgentAttachHerdrTests/* executed=21 passed=21 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-135828-3190/rows/CP-12/run.trx slot=granted waited=44s dirty=0 source=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-14 commit=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 build=reused filter=/*/*/(AgentTaskMidTurnRefineTests*)|(CodexCliObservationGapTests*)|(GrokRulesCompactionRecoveryTests*)|(GrokRulesReadyOrderingTests*)|(LandRefusalDeliveryWitnessTests*)/* executed=111 passed=110 failed=1 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-135828-3190/rows/CP-14/run.trx slot=granted waited=37s dirty=0 source=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-21 commit=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 build=ok filter=/*/*/RunnerSessionGenerationTests/(C502_V26_*)|(C502_V27_*) executed=4 passed=4 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-135828-3190/rows/CP-21/run.trx slot=granted waited=136s dirty=0 source=d560e941b2fe3d46afc74c5babfd64ebde2bfad4 sourceState=clean buildSource=verified sourceMode=head
```

### 20261228-141606-9c22

```text
CHECKPOINT CP-14 commit=c0749e642cdeacaa08ba759375f8ab222e68253f build=ok filter=/*/*/(AgentTaskMidTurnRefineTests*)|(CodexCliObservationGapTests*)|(GrokRulesCompactionRecoveryTests*)|(GrokRulesReadyOrderingTests*)|(LandRefusalDeliveryWitnessTests*)/* executed=111 passed=111 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-141606-9c22/rows/CP-14/run.trx slot=granted waited=0s dirty=0 source=c0749e642cdeacaa08ba759375f8ab222e68253f sourceState=clean buildSource=verified sourceMode=head
```

### 20261228-142050-0d29

```text
CHECKPOINT CP-4 commit=c0749e642cdeacaa08ba759375f8ab222e68253f build=ok filter=/*/*/DeliveryFailurePageTests/* executed=40 passed=40 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-142050-0d29/rows/CP-4/run.trx slot=granted waited=0s dirty=0 source=c0749e642cdeacaa08ba759375f8ab222e68253f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-15 commit=c0749e642cdeacaa08ba759375f8ab222e68253f build=reused filter=/*/*/SessionMessageQueuePhoneHomeDropTests/* executed=5 passed=5 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-142050-0d29/rows/CP-15/run.trx slot=granted waited=60s dirty=0 source=c0749e642cdeacaa08ba759375f8ab222e68253f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-8 commit=c0749e642cdeacaa08ba759375f8ab222e68253f build=ok filter=/*/*/TestFixtureCleanupGuardTests/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-142050-0d29/rows/CP-8/run.trx slot=granted waited=0s dirty=0 source=c0749e642cdeacaa08ba759375f8ab222e68253f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-5 commit=c0749e642cdeacaa08ba759375f8ab222e68253f build=ok filter=/*/*/(Phase9RunAttemptStallStoreTests*)|(AppDbContextModelTests*)|(SessionTranscriptSummaryMigrationInvariantTests*)/* executed=26 passed=26 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-142050-0d29/rows/CP-5/run.trx slot=granted waited=170s dirty=0 source=c0749e642cdeacaa08ba759375f8ab222e68253f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-16 commit=c0749e642cdeacaa08ba759375f8ab222e68253f build=ok filter=/*/*/AttentionServiceTests/* executed=173 passed=173 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-142050-0d29/rows/CP-16/run.trx slot=granted waited=0s dirty=0 source=c0749e642cdeacaa08ba759375f8ab222e68253f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-17 commit=c0749e642cdeacaa08ba759375f8ab222e68253f build=ok filter=/*/*/PhoneHomeOutageMentionTests/* executed=8 passed=8 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-142050-0d29/rows/CP-17/run.trx slot=granted waited=0s dirty=0 source=c0749e642cdeacaa08ba759375f8ab222e68253f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-18 commit=c0749e642cdeacaa08ba759375f8ab222e68253f build=ok filter=/*/*/SessionQueueAbandonTests/* executed=22 passed=22 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-142050-0d29/rows/CP-18/run.trx slot=granted waited=0s dirty=0 source=c0749e642cdeacaa08ba759375f8ab222e68253f sourceState=clean buildSource=verified sourceMode=head
```

### 20261228-143129-10ef

```text
CHECKPOINT CP-2 commit=c0749e642cdeacaa08ba759375f8ab222e68253f build=ok filter=/*/*/(AgentSessionServiceIntegrationTests*)|(RunAttemptStallDetectorTests*)|(RunAttemptStallDetectorUnitTests*)|(AgentSessionCancelledTurnTests*)/* executed=60 passed=60 failed=0 skipped=1 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-143129-10ef/rows/CP-2/run.trx slot=granted waited=0s dirty=0 source=c0749e642cdeacaa08ba759375f8ab222e68253f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-6 commit=c0749e642cdeacaa08ba759375f8ab222e68253f build=reused filter=/*/*.Invariants/*/* executed=350 passed=350 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-143129-10ef/rows/CP-6/run.trx slot=granted waited=55s dirty=0 source=c0749e642cdeacaa08ba759375f8ab222e68253f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-3 commit=c0749e642cdeacaa08ba759375f8ab222e68253f build=reused filter=/*/*/AgentTaskReplyIntegrationTests/* executed=401 passed=401 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-143129-10ef/rows/CP-3/run.trx slot=granted waited=56s dirty=0 source=c0749e642cdeacaa08ba759375f8ab222e68253f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-9 commit=c0749e642cdeacaa08ba759375f8ab222e68253f build=reused filter=/*/*/AgentSessionLaunchFailureTests/C2785_A_launch_whose_work_is_never_typed_ends_at_the_stall_timeout executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-143129-10ef/rows/CP-9/run.trx slot=granted waited=32s dirty=0 source=c0749e642cdeacaa08ba759375f8ab222e68253f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-7 commit=c0749e642cdeacaa08ba759375f8ab222e68253f build=reused filter=/*/*/(TestClassificationPolicyTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(DerivedImpactIndexTests*)/* executed=78 passed=78 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-143129-10ef/rows/CP-7/run.trx slot=granted waited=28s dirty=0 source=c0749e642cdeacaa08ba759375f8ab222e68253f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-10 commit=c0749e642cdeacaa08ba759375f8ab222e68253f build=reused filter=/*/*/(LiveLaneRunnerTests*)|(NightlyCoreGoldenTests*)/* executed=37 passed=37 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-143129-10ef/rows/CP-10/run.trx slot=granted waited=112s dirty=0 source=c0749e642cdeacaa08ba759375f8ab222e68253f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-12 commit=c0749e642cdeacaa08ba759375f8ab222e68253f build=ok filter=/*/*/AgentAttachHerdrTests/* executed=21 passed=21 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-143129-10ef/rows/CP-12/run.trx slot=granted waited=62s dirty=0 source=c0749e642cdeacaa08ba759375f8ab222e68253f sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-21 commit=c0749e642cdeacaa08ba759375f8ab222e68253f build=ok filter=/*/*/RunnerSessionGenerationTests/(C502_V26_*)|(C502_V27_*) executed=4 passed=4 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-143129-10ef/rows/CP-21/run.trx slot=granted waited=101s dirty=0 source=c0749e642cdeacaa08ba759375f8ab222e68253f sourceState=clean buildSource=verified sourceMode=head
```
