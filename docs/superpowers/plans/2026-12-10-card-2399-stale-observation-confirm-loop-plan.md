# CARD-2399 symptom 1: stale confirm-loop Enter

## Problem and evidence

CARD-2399 symptom 1 kills healthy AlwaysOn sessions every 10–20 minutes. The investigation is [docs/investigations/2026-12-10-card-2399-compaction-stops.md](../../investigations/2026-12-10-card-2399-compaction-stops.md) at `723b588ad0d3caa1f242ceba8a75b74b0782d597` on `feat/card-task-701bac89`. This plan re-read the delivery path on this branch `4170e7165a64ec1c6509231a3ff36ecd42f94fd1` and `origin/master` `37da64127c910e6619b6c61b8a3eb2a32397b1da` on 2026-12-10.

`git diff 4170e7165a64ec1c6509231a3ff36ecd42f94fd1 origin/master -- server/Application/Services/SessionMessageQueueService.cs` is empty. The line numbers below are that file on both commits. The only queue-file movement on master is `SessionMessageQueueService.DispatchBrief.cs` (6 lines, CARD-2145's 60-second send bound, `92612c6990`). This slice does not edit that file.

Complexity is **small**. One classification change in the confirm loop. No migration, no route, no runner fence change, no settings change. TestDesign is the next stage. This plan's `### Checkpoints` table is the closed row list TestDesign wraps. There is one slice.

This is not a structural change. The verdict stays in `SessionMessageQueueService`, which already owns delivery confirmation. The runner's sequence fence stays the authority that writes zero bytes.

Source base for the reading: `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`. Code rebases onto current `origin/master` before editing (see Rebase).

## Ground truth

| Claim | What the code does | Verdict |
|---|---|---|
| After the first Enter lands, the observable confirm loop re-presses Enter even though the runner sequence has already moved. | [SessionMessageQueueService.cs](../../../server/Application/Services/SessionMessageQueueService.cs) `WaitForTranscriptConfirmAsync` records `sawSequenceAdvance` at 4769–4774, then 4891–4898 keeps the observable re-Enter unconditional. The send is 4937. | Open |
| The runner refuses that write when `LastSequence` moved and writes zero bytes. | [SessionRunnerRuntime.cs](../../../src/Antiphon.SessionRunner/SessionRunnerRuntime.cs) `SendConditionalInputAsync` returns `StaleObservation` at 1538–1541 and again at the pre-I/O fence 1560–1572. | Correct. This slice does not edit it. |
| Claude queue input turns every non-`Written` outcome into `ProviderDialogInputRefusedException`. | [AgentSessionRuntime.cs](../../../server/Application/Services/AgentSessionRuntime.cs) `SendInputAsync` 2476–2479 builds the conditional request from the dialog snapshot, then `ProviderDialogObservationService.RequireWritten` ([ProviderDialogObservationService.cs](../../../server/Application/Core/ProviderDialogObservationService.cs) 49–54) throws `ProviderDialogInputRefusedException` with `result.Outcome`. | Open as the transport of the bad verdict. The exception already carries `Reason`. |
| That refusal becomes `NoComposerEvidence`. | The confirm loop is inside the `try` that starts at 4590. The catch at 4668–4672 maps every `ProviderDialogInputRefusedException`, including a re-Enter, to `DeliveryVerdict.NoComposerEvidence`. `Describe` at 4227 is `BootPromptDeliveryHistory.MissingComposerEvidence`: "required composer evidence was not observed". | Open. This is the misclassification. |
| A real missing composer still fails before any Enter. | 4597–4635: `WaitForComposerEvidenceAsync` fails, Enter is withheld, the method returns `NoComposerEvidence` on 4635, outside the catch. | Keep. |
| `NoComposerEvidence` kills an AlwaysOn session whose server transcript reads idle. | `HandleDeliveryFailureAsync` 5786–5794: `AlwaysOn && !working && !allSupervision && !preFirstTurn && !persistBlind`, and the verdict is not `ForbiddenBody`, `LocalCommandNotAccepted`, or `BackendUnreachable`. Kill is `KillGenerationAsync` at 5932–5933. `working` is `ReadWorkingAsync` 6185–6186 over the server transcript, not the TUI spinner. Auto `CompactBoundary`, the continuation prompt, and local-command rows are housekeeping ([TranscriptWorkingState.cs](../../../src/Antiphon.SessionRunner.Abstractions/TranscriptWorkingState.cs) 69–86). | The kill predicate stays. This refusal must not reach it. |
| A handed-in `NoComposerEvidence` already kills. | `C561_a_no_composer_evidence_verdict_with_a_mark_keeps_the_card_0103_rules` asserts `Killed` is true, the attempt stays 1, and the incident does not say "matcher was blind". It does not assert the restart sentence. | Keep green. |
| The wedged-composer path already kills with the composer-evidence sentence. | `Wedged_composer_withholds_enter_reverts_message_and_restarts_always_on_agent` asserts the incident contains "required composer evidence was not observed", Enter was withheld, and `Killed` is true. | Keep green. This is the genuine missing-composer control. |
| A body refusal is already not a kill. | 4566–4569 maps a refused body to `ModalBlocked`. `DeliveryVerdict` treats that as not a failure. | Unchanged. |

The comment at 4693–4696 says a second Enter is a no-op when the first submit emptied the composer. For Claude the sequence fence refuses it instead. The comment at 5704–5709 says `NoComposerEvidence` means the body never rendered and Enter was withheld. That is true of the return at 4635. It is false of the catch at 4668, which runs only after the body write and the composer-evidence wait.

`GET /api/runner-defaults` and `GET /api/session-runners` were not read. This worktree's `127.0.0.1:17202` refused the connection. The plan does not name a fleet host. Checkpoints omit `--runner` and `--platform`.

## Decisions

- D-1. One slice, S1. The production edit is the confirm-loop re-Enter in `WaitForTranscriptConfirmAsync` only. A `ProviderDialogInputRefusedException` whose `Reason` is `ConditionalInputOutcomes.StaleObservation`, thrown by that re-Enter, and taken after the runner sequence has already moved past `sequenceBeforeSubmit`, stays inside the loop. It is not `NoComposerEvidence`, it records no incident, and it does not call `KillGenerationAsync`. The loop polls again for the `UserPrompt`. Rejected alternative: changing `HandleDeliveryFailureAsync` so every `NoComposerEvidence` skips the kill. The wedged-composer path must still kill. Rejected alternative: marking the attempt `Delivered` or screen-confirmed because the sequence moved. CARD-0055 still requires a matching `UserPrompt`.
- D-2. "Sequence advanced" means `sawSequenceAdvance` is already true, or a fresh `TryGetLiveMetadataAsync` reports `LastSequence` greater than `sequenceBeforeSubmit`. `sequenceBeforeSubmit` is the post-evidence baseline captured before the first Enter (4639–4646). A metadata miss with the flag still false takes the existing catch. Rejected alternative: treating every `StaleObservation` as advanced. Input-revision and runtime-epoch mismatches also return that outcome from `CheckDialogInput` (RunnerSession.cs 163–166) without `LastSequence` moving.
- D-3. On that advanced refusal, do not increment `entersSent`. The runner wrote zero bytes. Do set `lastEnter` to now so the next re-Enter waits `ReEnterIntervalSeconds` (production 7, harness 1). The body is not retyped. A later re-Enter may still be written if the sequence settles and `SubmitAttempts` has not been spent by writes that returned `Written`. Rejected alternative: incrementing `entersSent` for a refused write. That would spend the attempt budget on bytes that never left.
- D-4. The outer catch at 4668–4672 stays for every other refusal, including a `StaleObservation` whose sequence has not advanced, a `ModalBlocked` or `GenerationMismatch` re-Enter, and a refused first Enter at 4646. Those still return `NoComposerEvidence` and still reach the existing kill rules. Update the catch comment so it no longer says every refused Enter is missing composer evidence. Do not edit the kill predicate or the refund block at 5712. Rejected alternative: also swallowing a `StaleObservation` on the first Enter. That Enter never landed, so the body can still be sitting unsubmitted.
- D-5. If the loop later hits the existing deadline with no matching `UserPrompt`, it still returns `NoTranscriptRecord` (4880) and the existing failure handler still applies, including the kill when the server transcript is idle. This slice removes the immediate composer-evidence kill. It does not suppress a confirm-window timeout. Symptom 2 can still reach that timeout. Rejected alternative: withholding `KillGeneration` for the rest of the session after one stale re-Enter.
- D-6. The red witness needs a test-only hook on `FakeAgentProtocolAdapter.SendConditionalInputAsync`: `Func<RunnerConditionalInputRequest, CancellationToken, Task>? BeforeConditionalAdmission`, null by default, awaited before `ConditionalOutcomeOverride` and before the `SnapshotSequence` compare. Production code and the runner do not gain a hook. The red test uses the hook to increment `SnapshotSequence` on the second `\r`, so the refusal is the real `SnapshotSequence != ExpectedLastSequence` return (459–462), which does not append that `\r` to `ConditionalInputs`. Rejected alternative: `ConditionalOutcomeOverride`. That path records the input before returning and does not prove the sequence fence.
- D-7. No new session that waits for input. The confirm loop already holds the per-session queue lock until `TranscriptConfirmTimeoutSeconds`. Parking stays disabled (CARD-1083). This slice adds no release deadline. Activation is the server process that hosts the queue. No migration, no client bundle, no runner binary, no settings change. Landing does not restart a host.
- D-8. Code rebases the task branch onto `origin/master` and never merges `origin/master` into the branch. A merge commit is a land-gate refusal. This plan branch is fast-forward-only from `4170e7165a64ec1c6509231a3ff36ecd42f94fd1` and is not rebased here.

### Operator defaults

No operator choice is required to dispatch TestDesign. The defaults above are D-1 through D-8.

## Collision and order

Re-read on 2026-12-10 after `git fetch origin master`.

| Work | Where it is | Overlap with S1 |
|---|---|---|
| `origin/master` | `37da64127c910e6619b6c61b8a3eb2a32397b1da`, "Merge origin/master 2a2a7340a9 into CARD-2145 S2 merge" | `SessionMessageQueueService.cs` is unchanged from `4170e7165a`. `DispatchBrief.cs` has the 60-second bound. S1 does not edit `DispatchBrief.cs`. |
| CARD-2145 S2, task `6aa6f187` | `origin/feat/card-task-6aa6f187` is `37da64127c`, the same tip as `origin/master`. `git diff origin/master...origin/feat/card-task-6aa6f187` is empty. | Published. The S3/S4 plan's sentence that S2 is unpublished is stale. |
| CARD-2145 S3/S4 plan, task `bdd396e1` | `origin/feat/card-task-bdd396e1` at `2e7b7c658cf9f1a2b54f96771cc723378a9ea85e`. Docs only: `docs/superpowers/plans/2026-12-10-card-2145-dispatcher-hazards-s3-s4-plan.md`. The plan's code targets are `AgentTaskDispatcher.cs` and `AgentTaskDispatcher.Admission.cs`. It names `SessionMessageQueueService.cs` and `DispatchBrief.cs` as not edited. | No shared statements. Do not wait for it. |
| CARD-2400 | No `CARD-2400` commit on `origin/master`. The brief assigns `RunnerTerminalSession.cs`, `GrokStartupReadiness.cs`, and the watchdog loop. | Different files. Do not wait. |
| CARD-2398 | No `CARD-2398` commit on `origin/master`. The brief assigns the phone-home heartbeat. | Different files. Do not wait. |

Recommendation: dispatch S1 without waiting. Rebase onto current `origin/master` first. Expect `SessionMessageQueueService.cs` to apply cleanly. If a later land edits the confirm-loop region of that file, rebase again. Do not merge master.

## Slices

### S1. Re-observe a stale confirm-loop Enter

Files:

- `server/Application/Services/SessionMessageQueueService.cs`, the re-Enter at 4928–4939. Catch `ProviderDialogInputRefusedException` there. Apply D-1, D-2, and D-3. Leave 4646 and 4668–4672 as D-4.
- `tests/Antiphon.Tests/Agents/FakeAgentProtocolAdapter.cs`, the null hook in D-6 only.
- `tests/Antiphon.Tests/Application/SessionMessageQueueDeliveryVerificationTests.cs`, the two methods below. The class is already `partial`.

Red witness, committed before the production edit. The hook and both tests land in that commit. Production behavior is unchanged, so the advanced test fails and the no-advance test passes.

`Stale_observation_after_the_confirm_sequence_advanced_does_not_kill`:

- `ObservableHarnessAsync(alwaysOn: true, rePressMargin: true)`. The earlier turn makes the baseline observable. The session is AlwaysOn, so today's failure kills.
- Replace `OnSubmitted` with a no-op that remembers the body and inserts no transcript row. Inserting the `UserPrompt` from `OnSubmitted` confirms before the re-Enter, the refusal never happens, and the test is a stub.
- On the hook's second `\r` (the confirm-loop re-Enter; the body write is not a `\r`): insert one matching `UserPrompt` and a following `TurnEnd` through `BridgeQueueHarness.InsertEntryAsync`, then increment `SnapshotSequence`. The `TurnEnd` keeps `ReadWorkingAsync` false. An open `UserPrompt` with no end reads as working, today's kill is withheld by 5791, and `KillGenerationCalls.ShouldBeEmpty()` passes for the wrong reason. That is a stub.
- The first Enter must already have submitted. `SubmittedBodies` is the one body. `ConditionalInputs` is the body plus one `\r`. The refused re-Enter is absent from `ConditionalInputs` and from `Inputs`.

The first failing assertion on this base, after those arrange assertions, is:

```csharp
h.Adapter.KillGenerationCalls.ShouldBeEmpty();
```

Today the catch returns `NoComposerEvidence`, the server transcript is idle, and `KillGenerationAsync` runs once. The same test also asserts there is no incident whose message contains "required composer evidence was not observed", and that the queued row is `Sent`. Those fail too. A red run whose first failure is an arrange assertion, or a red run with zero tests, is a stub.

Green after S1: the refusal stays in the loop, the next poll sees the `UserPrompt`, the row is `Sent`, `KillGenerationCalls` is empty, and no delivery-verification incident is recorded. The body is not retyped.

`Stale_observation_without_a_sequence_advance_still_kills` is the positive control for D-2 and D-4. It is green on this base and stays green.

- Same observable AlwaysOn harness. `SubmitAck = ""` so the first Enter does not emit and the runtime delta sequence does not move past `sequenceBeforeSubmit`. `OnSubmitted` inserts nothing.
- The hook increments `SnapshotSequence` on the second `\r` and inserts no transcript row.
- The incident contains "required composer evidence was not observed" and "Restarting the session". `Killed` is true. `KillGenerationCalls` has one entry.
- A fix that re-observes every `StaleObservation` reaches the deadline and says "never became a transcript record" instead. That fails this test.

Existing positive controls, unchanged and green on both commits:

- `Wedged_composer_withholds_enter_reverts_message_and_restarts_always_on_agent`: composer evidence never appears, Enter is withheld, the incident contains "required composer evidence was not observed", and the session is killed.
- `C561_a_no_composer_evidence_verdict_with_a_mark_keeps_the_card_0103_rules`: a handed-in `NoComposerEvidence` still kills and does not take the blind-matcher excuse.

Risks: swallowing the refusal without a sequence check hides a re-Enter that was refused because the input revision or the runtime epoch moved and the body is still unsubmitted. D-2 keeps that on the kill path. Confirming from sequence advance alone would mark a redraw as `Sent`. D-1 does not. Inserting the `UserPrompt` before the refusal returns is safe only because today's loop does not look again until the next iteration; the green path must look again, and the red path must kill first.

Restart: server process only, after the slice is activated. No migration. No runner deploy.

## Existing tests affected

No migration, public DTO, route, operation label, remote script, or statement budget changes. No OS branch.

[tests/impacted-classes.json](../../../tests/impacted-classes.json) (CARD-1782). `FakeAgentProtocolAdapter.cs` matches no row. `SessionMessageQueueService.cs` matches these rows. The classes are owed at Final and are not checkpoint rows:

| Row id | Why it matches | Classes owed at Final, not in this slice's checkpoints |
|---|---|---|
| `codex-real-cli-boot` | glob `SessionMessageQueueService*.cs` | `CodexBootPointerCanaryTests` |
| `input-delivery-uncertainty` | exact `SessionMessageQueueService.cs` | `AgentTaskMidTurnRefineTests`, `AttentionServiceTests`, `CodexCliObservationGapTests`, `GrokRulesCompactionRecoveryTests`, `GrokRulesReadyOrderingTests`, `LandRefusalDeliveryWitnessTests`, `PhoneHomeOutageMentionTests`, `SessionMessageQueuePhoneHomeDropTests`, `SessionQueueAbandonTests`, `StandingSessionSwitchConcurrencyTests` |
| `e2e-unknown-input-hold` | exact `SessionMessageQueueService.cs`, `windows: only` | `AgentTaskLandDeliveryE2ETests/C488_ReviewDeliveryCrashMatrix_Batch4` on a Windows lane. Not this dispatch. |

## Performance budget

No test was executed for this plan. The reading is source base `4170e7165a64ec1c6509231a3ff36ecd42f94fd1` on this Linux worktree. `SessionMessageQueueService.cs` matches `origin/master` `37da64127c910e6619b6c61b8a3eb2a32397b1da`. There is no measured p95 for the two new methods. The figures are provisional. [docs/investigations/2026-11-30-dev-loop-speed.md](../../investigations/2026-11-30-dev-loop-speed.md) measured granted `Antiphon.Tests` checkpoint builds at median 507 seconds and p90 784 seconds (n=105). That census is not this SHA and is not a p95 of these methods. Each closed row uses `EstimatedMinutes` 14, which covers 784 seconds plus that census's startup for a row of four methods. Two times 784 seconds is 26.2 minutes. The importer's row ceiling is `max(15, 3 * EstimatedMinutes)` = 42 minutes, wider than the R5 formula. CARD-1404 owns that gap. Do not add an explicit row timeout above that derivation. Do not set a lower `--total-timeout`. No `totalTimeoutOverrideReason`.

A selection, row, batch, or run observed over 30 minutes gets a Debug task with that timing. Each checkpoint invocation is one row. Fourteen minutes is under that line, so no Debug task is owed on the estimate. The two rows are two commits. Code runs one `--after` per invocation. A whole-table invocation on one tree is impossible: the red commit and the fix commit are not one tree. Case time is not the 14 minutes. The harness clock runs at speed 5. `ReEnterIntervalSeconds` is 1 virtual second and `EvidenceTimeoutSeconds` is 1 virtual second. The advanced test returns on the poll after that re-Enter. The no-advance test returns at the refusal. Neither sleeps the production 7-second interval or the 30-second confirm window. `C561` is an in-process failure handoff. The wedged test pays the 1-second virtual evidence timeout and one Esc retry.

Selection: the four methods in the checkpoint filter. Project: `tests/Antiphon.Tests`. Category: server integration, real Postgres, no downstream app, no AppHost, no runner process, no git, no phone-home process. The class carries `[Category("Integration")]`, `[Category("Slow")]`, and `[NotInParallel("MessageQueue")]`. The row does not run the class.

Phases, all provisional:

| Phase | Owner |
|---|---|
| Container start and readiness | `TestDbFixture`, once per run, not per test |
| Schema | One isolated schema per test from that shared server |
| Seed | `ObservableHarnessAsync`: one running Claude session, one AlwaysOn agent, one completed turn |
| Body | In-process queue delivery. The hook inserts one `UserPrompt` and one `TurnEnd` on the advanced test. No wall sleep of the production confirm window |
| Teardown | Fixture dispose of that schema |
| Build and slot wait | Outside the case budget. The checkpoint row reports them separately (CARD-1531). Output paths are `bin-c2399-red/` and `bin-c2399/` |

Recording: each row's `report.json` and TRX under its results root (gitignored). Membership is the four methods. External calls are Postgres through the shared fixture. Unavailable phases stay unknown. Build time and build-slot wait are reported apart from case time.

The same census reports `Antiphon.Tests` slot-wait median 45 seconds and p90 421 seconds. Slot wait stays outside `EstimatedMinutes`. Exit 4 is reported and is not retried unleased.

R10. Every test in the row starts zero git, dotnet, shell, or phone-home processes. Setup is one schema from the container the run started once. The hook and the queue are in process. Virtual-clock intervals mean the result does not depend on host speed. Assert kill calls, incident text, `Sent` or `Pending`, and the conditional-input list. Do not assert command text.

## Checkpoints

The closed rows are the one `### Checkpoints` table. TestDesign adds the verification design around this table and does not add a second `### Checkpoints` heading. Red and green are different commits, so they do not share a build. `Min` is the executed count. Failed tests count as executed. There are no `[Arguments]` rows. The four method suffixes were checked against this tree: each names one method, and the two new names do not prefix each other.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Tests -> bin-c2399-red/` | confirm-red | `/*/*/SessionMessageQueueDeliveryVerificationTests/(Stale_observation_after_the_confirm_sequence_advanced_does_not_kill*)\|(Stale_observation_without_a_sequence_advance_still_kills*)\|(Wedged_composer_withholds_enter_reverts_message_and_restarts_always_on_agent*)\|(C561_a_no_composer_evidence_verdict_with_a_mark_keeps_the_card_0103_rules*)` | advanced refusal red; three kill controls green | 4 executed, 3 passed, 1 failed, 0 skipped, exit 1 | 4 | 14 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2399/` | confirm-advanced | `/*/*/SessionMessageQueueDeliveryVerificationTests/(Stale_observation_after_the_confirm_sequence_advanced_does_not_kill*)\|(Stale_observation_without_a_sequence_advance_still_kills*)\|(Wedged_composer_withholds_enter_reverts_message_and_restarts_always_on_agent*)\|(C561_a_no_composer_evidence_verdict_with_a_mark_keeps_the_card_0103_rules*)` | advanced refusal re-observes; three kill controls stay green | 4 executed, 4 passed, 0 failed, 0 skipped, exit 0 | 4 | 14 |

The importer accepts five path segments and refuses a namespace segment plus a trailing `/*`. Both rows name the same four methods as `/*/*/SessionMessageQueueDeliveryVerificationTests/(Method*)|...`.

A green CP-1 is a stub and does not count. CP-1's failed test is `Stale_observation_after_the_confirm_sequence_advanced_does_not_kill`. Its first failing assertion is `h.Adapter.KillGenerationCalls.ShouldBeEmpty()`. A zero-test TRX is not a red witness.

Code runs one invocation per commit:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-10-card-2399-stale-observation-confirm-loop-plan.md --after S1-red --expected-source-sha <test-commit sha>`

and the same command with `--after S1` on the fix commit. Head mode. Omit `--runner` and `--platform`. The tool takes its own build slot. Exit 75 means wait. Exit 4 means the row did not run: report it, and do not retry unleased or with `--no-slot`.

Direct `dotnet build` stays on native `bin/` and `obj/` and does not pass `OutputPath`. The paths above are the row outputs, each ending in a forward slash.

Lane is the default portable Linux-capable placement. The card's platform is Any.

## Separately scoped, no slices

### Symptom 2. Server observation frozen at 05:48

Separate defect. The investigation says `lastSeenAt` froze for every already-live standing session at 05:48:16, queues showed "Claude dialog snapshot unavailable", and `GET` of the runner snapshot still returned a valid `runtimeEpoch`. Only a session launched after 05:48 was observed. AppHost in that window flapped session-runner and fake-gateway `Running` / `RuntimeUnhealthy`. Those logs were not opened. A frozen server ingest makes symptom 1's confirm loop miss the `UserPrompt` and makes `ReadWorkingAsync` stay false, so every later delivery can reach the kill. It does not explain the kills from 23:36 through 00:44, which used the same incident text before this outage. `RepeatedResumeFailure` at 00:44 is the supervisor continuity hold after those kills. S1 does not repair the ingest freeze. After S1, a freeze that outlasts `TranscriptConfirmTimeoutSeconds` (30s) still ends as `NoTranscriptRecord` and can still kill (D-5).

### Symptom 3. TUI stuck on /remote-control

Separate defect. Session `b2f1a869` stuck on the Remote Control Continue dialog. Gym Stat `4f71db42` has had `/remote-control` in the composer with the slash menu open since 12 Nov, and Enter/Esc via the input route do nothing. `RemoteControlArmSuppressed` is `SessionHealthService.WatchRcAsync`: the bridge was never armed, so a typed `/remote-control` maintenance request is queued. That is an unarmed-bridge warning, not the delivery-verification kill. Claude's `/remote-control` is a local command that writes no `UserPrompt` (`ProviderContractCatalog`, CARD-0354). Symptom 1's text is composer evidence, not "never became a transcript record". A slash palette or Remote Control dialog that ignores Enter/Esc is the overlay/menu path. Not re-run against a live TUI here. CARD-2400's files are the neighboring edit, and S1 does not touch them.

### 159.4% fullness

The log line is `SessionContextUsage` when `fullness > 1.0` (SessionContextUsage.cs 118–122). `ContextWindow:DefaultContextTokens` is 200000 and `ModelOverrides` is `{}` in [server/appsettings.json](../../../server/appsettings.json) (349–351). `ContextWindowSettings.ModelOverrides` has no `claude-sonnet-5-5` entry, and that model id does not contain `[1m]`, which is the only larger-window pattern the tests use. Claude occupancy is input plus cache read plus cache creation plus output of the newest usage row. 159.4% of 200000 is about 318800 tokens, so the stored usage sum exceeded the configured ceiling. The live usage row was not read, so the split across the four fields is unknown. Whether Sonnet 5.5's real window is larger than 200000 is not written down in this repo.

Relative to the restart loop the line is cosmetic. `Compute` does not stop, kill, or compact. Fullness is compared with the auto-compact percent only after the session is running, not working, idle for `IdleMinutes`, and outside cooldown. The default idle is 480 minutes. `CompactionContinuationPolicy` does not read fullness. The missing per-model ceiling is a real configuration gap. It is not a control input to symptom 1, and this plan does not add an override.

## Out of scope

- A `StaleObservation` on the first Enter (4646). It still returns `NoComposerEvidence`.
- The deadline `NoTranscriptRecord` kill when no `UserPrompt` arrives (D-5).
- Symptom 2's frozen ingest, symptom 3's Remote Control dialog, and a `claude-sonnet-5-5` ceiling override.
- `SessionRunnerRuntime.SendConditionalInputAsync`, `AgentSessionRuntime.SendInputAsync`, and `DispatchBrief.cs`.
- The kill predicate, the CARD-0103 refund, and CARD-0079's compaction-continuation stop.
- Session parking and any new session that waits for input.

## Rebase

Code and repair tasks rebase onto `origin/master` and never merge `origin/master` into the task branch (D-8). Do that before the first edit. This branch was cut at `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`. Master is now `37da64127c910e6619b6c61b8a3eb2a32397b1da`. Rebase again if the confirm-loop region of `SessionMessageQueueService.cs` changes before S1 lands. A merge commit in the branch is a land-gate refusal, not a conflict to resolve in place.
