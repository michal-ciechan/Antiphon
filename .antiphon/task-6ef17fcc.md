# CARD-2834 · Code 6ef17fcc · Final

Desktop stops and stalled-attempt stops now use the generation they observed. Both red races ended the replacement before the fix. The eight final race and compatibility cases passed on Linux.

- Original Code task and landing owner `6ef17fcc-1315-4034-aced-fa46344d38e4`, branch `feat/card-task-6ef17fcc`, mirror `/work/worktrees/ws-30-d6`.
- Base `31f53d807823bca7151b620f08d03caf73054b0e`. Tested implementation `338ca48ebcb442867b4cfba196692f599dd077cc`. Last tested source `e5dd1d71c83ad828cfe4966e977be2a622820038`. The publication commit adding this report is documentation only.
- Plan `docs/superpowers/plans/2026-12-28-card-2834-desktop-stop.md`. Runtime contract `docs/session-runtime-invariants.md`. Evidence `.antiphon/task-6ef17fcc.md` and ignored worktree-local `.antiphon/checkpoints/<run>/report.{md,json}` with TRX paths below.
- Restart impact is server only. No restart, schema change, migration, deployment, runner change, merge or mutation run.

## Repair and scope

Between selection and the ID-only RPC, a resume could replace the process in the runner's dictionary. The original tracked session and the ID-keyed adapter removal could also overwrite or dispose the replacement after a delayed response.

Production changes total **5 files, +147 / −79**.

| File | Added / removed | Change |
|---|---:|---|
| server/Application/Services/AgentSessionRuntime.cs | 43 / 3 | Resolve the runner, require sessionGenerationV1 and use RequestGenerationKillAsync with normalized StartedAt. Check response ID, generation and Killed or AlreadyExited. Share the retry's one-warning latch. |
| server/Application/Services/AgentSessionService.cs | 49 / 33 | Protect the active stop intent, completion, error writes and terminal cleanup with the observed start and row lock. Retain exit confirmation for an active stop. |
| server/Application/Services/RunAttemptStallDetector.cs | 43 / 43 | Stop candidates before locking. Exclude replacements from the write, disposal, count and notifications. Publish after commit. |
| server/Application/Interfaces/IRunAttemptStallStore.cs | 3 / 0 | Expose one batch generation lock. |
| server/Infrastructure/Data/RunAttemptStallStore.cs | 9 / 0 | Lock current starts in ID order outside EF's original tracking results and exclude pre-resume silence on a new scan. |

The runner call stays outside the row locks. A runner missing the feature receives neither kind of kill. The server raises a visible warning once per session ID per server uptime, shared with the retry. An unconfirmed active stop retains ownership in Stopping for reconciliation. An already terminal row stays terminal. A stalled entry without confirmation stays out of the completion batch.

## Commits and historical results

Each slice was pushed to the assigned branch.

1. `7f08f40138434cfcce63d3c78a689b2ab870137e` committed the plan and failing tests. CP-1 had six intended failures and one duplicate worktree path setup failure, excluded as proof.
2. `3b773581ab3d10e9a66e742994ecf92e81eb82b6` fixed only that setup. CP-1 had seven assertion failures. Both active and finished stops and the delayed second stall killed G2. A late terminal reply disposed G2. A late active reply or exception wrote a failure reason to G2. The unsupported runner received two ID kills. The tool treats red rows as ineligible for green qualification.
3. `46534bc1b67af9226eaeb88f045fb4f7abcd06cf` repaired production and fixtures, added the independent delayed-second-reply stall variant, documented the contract and regenerated the index. CP-2, 4, 5, 7, 8 and 9 passed their executed cases. CP-3 failed two of 401 and CP-6 failed one of 350. The batch was red.
4. `69e97476e93401dfc6050b9ac89485e91e7502a3` repaired the C1499 test double. Its two successful release cases had expected the retired ID-only call. It now advertises the feature, records the requested start, and exercises the generation reply, read and 404 with the negative paths intact.
5. `27e97f6bd08274b40af9dc0914ab368a1de88dc7` addressed the independent guard failure C1514LandingSplitBudgetTests.C1584_E2EExpandedBudget. The base Git objects contain CARD-2818's AntiphonAppFixtureHostPathTests.Every_user_data_path_stays_inside_the_fixture_workspace but omit it from the census. The assignment permits only read-only base inspection, so there is no claim of a base test run. I added that one identity, counted 249 total and 242 required with the same seven exclusions, kept the existing per-case estimate of 300 s for the class and exported the expected duration roster. No timeout was widened or assertion loosened.
6. `338ca48ebcb442867b4cfba196692f599dd077cc` regenerated the derived impact index after the two test fixes. CP-3 and CP-6 reran for the reds. CP-2 and CP-7 covered the main test project and updated policy/index inputs. CP-10 follows the additional mandatory impact glob from the roster correction. The checkpoint validator returned `report_failed` even for the green CP-4/5/8/9 subset of the mixed batch. The recovery rule in docs/testing-and-build.md requires fresh receipts after refusal. I kept their earlier outcomes and recovered only those four uncovered filters at this same source.
7. `e5dd1d71c83ad828cfe4966e977be2a622820038` aligned only three descriptions after a fresh fetch revealed that `bef4057a20d0348743508b0763be8c2cf35d9f1e` independently fixed the same census on master. The counts, cases, exclusions, costs and test logic were already identical. The index generator returned unchanged. The affected inputs are the CP-6 census and CP-10 class-cost rows. No rebase, target merge or change to the service.

## Ordinary verification

The full selection has valid receipts at `338ca48ebcb442867b4cfba196692f599dd077cc`. CP-6 and CP-10 additionally cover the matching wording commit `e5dd1d71c83ad828cfe4966e977be2a622820038`. The nine green filters executed 995 cases with zero failures and one separately reported OS skip. I checked the fresh TRX class identities and parameter outcomes. Before-fix and superseded receipts are retained below.

- V-1 passed. C2834_Delayed_first_stop_leaves_the_resumed_session_alone covered Running and Stopped at arrival and acknowledgement, plus a late Running error. The original token was sent and the real resumed session stayed active, registered, undisposed and unmodified without a spurious SessionExited.
- V-2 passed. C2834_Stall_scan_spares_a_resumed_later_entry covered both blocking the earlier request and delaying the later acknowledgement. Only the earlier entry was counted and announced. The replacement survived both the original and fresh scans.
- V-3 passed. C2834_Legacy_runner_gets_neither_kill_and_one_visible_notice saw two attempts, zero ID calls, zero generation calls and one session-specific feature warning.
- R-1 passed on Linux. CP-2 ran AgentSessionServiceIntegrationTests 32, AgentSessionCancelledTurnTests 20, RunAttemptStallDetectorTests 1 and RunAttemptStallDetectorUnitTests 6. CP-3 passed AgentTaskReplyIntegrationTests 401 including both confirmation/eviction cases and all four negative C1499 variants. CP-4 passed DeliveryFailurePageTests 40. CP-5 passed Phase9RunAttemptStallStoreTests 2, AppDbContextModelTests 22 and SessionTranscriptSummaryMigrationInvariantTests 2. CP-9 passed the three C2785_A_launch_whose_work_is_never_typed_ends_at_the_stall_timeout cases (0, 1 and 3).
- R-2 passed on Linux. CP-6 ran the parallel Invariants filter, 350 including C1514LandingSplitBudgetTests 5, ExpectedDurationSyncTests 7, C1729LayeringGuardTests 6, MechanicalPcContractTests 11, TaskPlatformGuidanceTests 5, NativeLinuxPolicyWitnessTests 3, TestClassificationGuardTests 1 and TestLaneCategoryGuardTests 8. CP-7 covered TestClassificationPolicyTests 45, SlowTestRegistryMergeTests 5, SlowTestTripwireTests 2 and DerivedImpactIndexTests 26. CP-8 covered TestFixtureCleanupGuardTests 1. CP-10 covered LiveLaneRunnerTests 7 and NightlyCoreGoldenTests 30.
- R-3 completed by inspection below. Other ID-only risks remain outside the repair.

### Scope, receipts and native work

`scripts/antiphon impacted-classes --range 31f53d807823bca7151b620f08d03caf73054b0e..HEAD --json` identified layering-guard, test-fixture-cleanup, test-lane-category, persistence-model-checks and nightly-live-lane. CP-10 is the only extra filter beyond the table, required by the matched scripts/lib/nightly-class-costs.json glob. Derived reader sets for AgentSessionRuntime (146), AgentSessionService (41), FakeAgentProtocolAdapter (83) and FakeSessionRunnerClient (5) are separate release scope. The Unit lane omits delivery, landing, leases and persistence. It remains nightly/rc work. No whole Unit or assembly run. The broad filter is restricted to the main assembly's Invariants namespaces for repository policy, platform, structure and mechanical contracts. The 8 minute execution estimate covered the observed 79 s execution at 338ca48ebc plus 160 s slot wait.

The assigned Linux mirror cannot witness the Windows ConPTY case AgentSessionService_start_to_first_text_delta_with_real_worktree_and_raw_pty. The impact tool's native Windows classes are `Antiphon.Server.InstructionBundles.Tests/DelegateLaunchArgvIntegrityTests` and `Antiphon.Tests/AgentSessionServiceIntegrationTests` and `Antiphon.Tests/SessionMessageQueueGrokPtyIntegrationTests`. Native coverage remains for release qualification. No changed OS branch, production factory, configuration property or bootstrap path. The Linux tests exercise the actual service, EF resume and stall store, with explicit missing-capability and absent-record outcomes. GET /api/runner-defaults and GET /api/session-runners returned 200, and all three listed runners advertised sessionGenerationV1. No host was pinned or modified.

The checkpoint tool supplied each build slot. I used the supported `--row-timeout 3600s` ceiling, bounded waits and committed HEAD as expected SHA. An initial unsupported timeout spelling was rejected before running a build. Three gated no-build derived-index generations waited 0 s, 199 s and 11 s and held slots for 42 s, 43 s and 38 s. The duration export was a roster maintenance command. The main-project build at 338ca48ebc had analyzers on, 0 errors and 1,901 warnings. AD0001 reported an IndexOutOfRangeException in Microsoft's ASP.NET RouteHandlerAnalyzer in Antiphon.Tests.Support and Antiphon.Tests. This limits that analyzer's coverage. The last producer at e5dd1d71c8 built with analyzers on in 160 s, 0 errors and 1,737 warnings, including AD0001. Its CP-6 took 4m33s overall and CP-10 reused it in 26s overall. No warning suppression was added.

### R11 cost review

1. Each new race and compatibility case starts zero child processes, including setup and teardown. The additional Windows launcher charge is zero as planned. This excludes the one shared test host and database service. The existing fixture and census changes add no CLI starts.
2. The shared PostgreSQL fixture supplies isolated schemas for competing scopes. The per-case schema, small service provider and separate EF contexts keep resume and scan tracking independent.
3. Seed final session and attempt rows directly. Use the compiled service's real ResumeAsync and fake protocol/runner clients in process.
4. Use one session and one replacement per stop race, two attempts for ordered blocking and two refusals for deduplication. No real repository tree, provider, transcript replay or time-based load is needed.
5. A FakeTimeProvider fixes the stall cutoff. The awaited runner callback completes resume before continuing. No new sleep or poll. Real start timestamps are compared by generation.
6. Assertions cover process survival, disposal, registration, database fields, event groups, counts, runner request identity and the warning. No command-text assertion or CLI contract was added.
7. The original start is reused across the RPC. Reload under lock occurs at a write boundary that can see a concurrent resume. A fresh scan tests old silence separately.
8. The scan collects results and filters by dictionary after one ordered batch lock. The application passes are linear. No query per candidate to repeat the final batch check.
9. Runner requests retain their scan order. The common write is after the RPCs, with session rows locked in stable order, no added global lock.
10. The existing class limiter still protects the real PTY and git paths in neighbouring tests. No additional limiter, child or serial group was introduced.
11. Reuse the verified main build for settlement, invariants, policy, CP-9 and CP-10. Separate test projects have separate native outputs. CP-1 took 6m57s then 4m08s including the fixture correction run, both within the 10 minute estimate. The mixed batch took 16m36s, the three-project receipt recovery 2m45s, individual CP-9 and CP-10 1m53s and 51s and the 338ca48ebc analyzer batch 12m09s. Its producer waited 54 s and built in 226.49 s. CP-2 host startup/tests/teardown took 28.10/20.07/8.71 s. The eight new cases took 0.075–0.840 s each on Linux. CP-3 ran in 167.60 s, 451 s summed class time against the 562 s estimate. Canceled-turn cases summed to 242 s against 181 s estimated, with concurrency keeping the stop row well within budget. No deadline change. Unrecorded phases remain unknown.
12. TRX confirmed all parameter variants, intended classes and nonzero counts. Only the documented Windows method was skipped. The new delayed stall acknowledgement is an additional green variant. Its separate red control awaits Mutation.

### SourceLanding Mutation

The brief supplied zero numbered controls. `docs/superpowers/mutations/2026-12-28-card-2834-candidate.md` is an unbound candidate. All of PC-1a (terminal arrival), PC-1b (active arrival), PC-1c (terminal disposal), PC-1d (late diagnostic), PC-2a (stall request), PC-2b (late stall write), PC-2c (next scan), PC-3a (capability) and PC-3b (notice latch) await caller-commissioned, method-scoped red, restore and green on bound source. None ran or received credit here.

## R-3. ID-only kill audit

I traced KillAsync, the HTTP and phone-home routes, operator callers, runner lookup and script fallbacks. An explicit request to stop the current session can select by ID. For historical decisions there are two separate windows. This change protects the desktop service from its first read of StartedAt through disposal. A caller can still hand it a stale ID before that read. No other caller was converted in this slice.

### Calls into AgentSessionService

- `SessionEndpoints.cs:194` accepts POST `/api/sessions/{id}/kill` as OperatorRequest, appropriate for a person asking to stop the current session under that ID.
- `client/src/api/sessions.ts:262` sends only the ID, so neither caller can promise to stop an old generation shown on a stale page.
- `SessionTabs.tsx:164,186` offers the action for the selected live tab, acceptable when the displayed session is current.
- `AttentionPanel.tsx:393,514` confirms a targeted stop, with the same condition on freshness.
- `AgentControlService.StopAsync:1602` checks the live agent and stops its current persistent session, appropriate for a current-session operator command.
- `AgentService.StopLiveSessionBeforeDeleteAsync:997` targets the current session during deletion, safe only with that intent, while specialist deletion already carries a DeleteTarget generation.
- `AgentSessionLaunchQueue.StopCompletedSessionAsync:434` uses an earlier completed launch result, so a replacement before service lookup can be selected.
- `AgentTaskDispatcher.FailNeverStartedAsync:2957` checks task eligibility without binding the session start, leaving the same risk.
- `AgentTaskDispatcher.FailWedgedAtLimitAsync:7306` can await notification between the wedge decision and stop, leaving the selection stale.
- `AgentTaskReplyService.ReleaseDelegateAsync:3215` gets a fresh scope to isolate tracked writes, but no token connects the task release decision to a process.
- `AgentTaskService.StopDelegateAsync:4937` checks for another user of the session, which can change before the ID is resolved.
- `PolicyRefreshService.RelaunchAsync:375` bases its stop on an earlier idle and policy observation that can predate a resume.
- `SessionMessageQueueService:6251` saves boot-wedge evidence before the kill, leaving time for the session to change.
- `StandingSpecialistSeatService.ReconcileAsync:44` checks for work before passing the ID, so a subsequent replacement can be missed.
- `StandingSpecialistSeatRuntime:23` forwards that ID as SystemRequest without a generation.
- `SessionHealthActions.KillSessionAsync:46` also forwards only an ID, with no live caller found in this search.

### Direct, transport and object-scoped paths

- `AgentSessionService.FailRecoveredRulesStartupAsync:1680` directly asks the runtime to stop the desktop ID after a startup decision, so a late request can hit a replacement.
- `AgentSessionService.StopUnattachedLaunchAsync:1761` also uses the raw desktop runtime after an earlier launch decision and has that risk.
- `StopTimedOutLaunchAsync:984` kills the launch adapter, safe for an owned process but subject to ID reuse for a runner-backed terminal.
- `KillAndDisposeAsync:1074` has an adapter branch without a generation, including card launch failure cleanup, with the same distinction.
- `AgentSessionRuntime.KillAsync:2546` resolves a test adapter or sends the ID to the runner, with no production generation check.
- `RunnerClaudeAdapter:95`, `RunnerCodexAdapter:79`, `RunnerGrokAdapter:106`, `RunnerOpenCodeAdapter:51` and `RunnerRawAdapter:51` each delegate to RunnerTerminalSession, so none pins the remote process.
- `RunnerTerminalSession:457` holds an ID that can resolve to a later process when the call arrives.
- `RoutingSessionRunnerClient:205` selects a host by ID and forwards an unqualified kill.
- `RunnerScopedSessionRunnerClient:178` selects a client without checking the start time.
- `SessionRunnerHttpClient:1187` posts to `/sessions/{id}/kill`, which carries no expected generation.
- `Antiphon.SessionRunner/Program.cs:354` invokes the current-ID kill route, suitable only for a current target.
- `SessionRunnerRuntime:1135` looks up the current object by ID and kills that object, so the window extends up to lookup.
- `SessionCpuWatchdogService:135` samples PID, uptime and idleness before that ID lookup and can act on a replacement.
- `EmptySessionRunnerClient.KillAsync:3336` returns a synthetic exit and cannot affect a process.
- `SessionRunnerEndpoints:438` exposes an explicit operator release of the current runner slot at `/api/session-runners/{runnerId}/slots/{sessionId}/release`, appropriate only with current-slot intent.
- `AgentTaskDispatcher.PoolSupervision:369` checks inactivity and task identity for a ghost sweep, then calls ReleaseForGhostSweepAsync with only IDs, so its selection can age.
- `RunnerSlotService.ReleaseOneAsync:422` records intent then sends ReleaseSlot by ID for both paths, and a generation on the later end proof cannot protect the earlier command.
- `RoutingSessionRunnerClient:208` and `RunnerScopedSessionRunnerClient:181` forward the slot ID with no process token.
- `PhoneHomeCommandDispatcher:1170` and `PhoneHomeRuntimeAdapter:192` pass that ID to the runner release gate unchanged.
- `RemoteWorkspaceService.ReleaseSlotAsync:511` concerns a task's workspace preparation and store, separate from killing a session.
- `PhoneHomeRunnerClient.KillAsync:877` maps to ReleaseSlot by ID and can release a replacement on late delivery.
- `ISessionRunnerClient.ReleaseSlotAsync` defaults to KillAsync by ID, with the same risk.
- `SessionRunnerRuntime.ReleaseSlotUnderGateAsync:1808` serializes release with launch only after arrival, so stale selection before the gate is possible.
- `/kill-generation` and phone-home KillGeneration compare the expected start under the launch gate, protecting the replacement.
- The compaction continuation stop checks its evidence under the gate, restricting the action to the observed continuation.
- `kill-all` intentionally enumerates current objects for a bulk stop and acts on those objects.
- Local Claude, Codex and raw PTY adapters, PtyAgentRunner, PtyHostServer/HostSession and RunnerSession child kills act on the held process, child or connection without another session-ID lookup.
- `PtyHostReaper.cs:354` stops a previously observed orphan by runner ID and can race reuse.
- `ZombieAgentReaper.cs:947,956` uses the server stop then a direct runner fallback and both can act on an aged observation.
- `docs/investigations/evidence/card-0462/Program.cs` is a historical probe outside the live application.

### Neighbours

CARD-2828 (`feat/card-task-464992c5`) also edits AgentSessionService, in cancel/start and pool sections separate from these desktop-stop hunks. Both may regenerate tests/derived-impact-index.json. CARD-2144 (`feat/card-task-90edf9de`) touches deferred stops and shared runtime documentation, already reflected on master at `3f3ee53ecc448728b14e89f9854d489837f68a6e`. No changes to the deferred-kill worker, pool or cancellation implementation. The first integration preview conflicted only in the derived index. Regenerating it after the test changes cleared that conflict. The independent census wording conflict is described above. After aligning the three descriptions, the source-only merge preview against `9c3ebd7bf71e700840c9e7f73d145a8d6d1f837d` gave clean tree `3f5d142dc2f88cca25d6948fd75ec08220070e52`.

## Checkpoint provenance

I ran `scripts/antiphon evidence-diff --base 31f53d807823bca7151b620f08d03caf73054b0e` through e5dd1d71c8 with seven commits and zero violations. The task's generated evidence remains ignored. These are the unedited CHECKPOINT lines from the assigned worktree, including both CP-1 attempts and the superseded mixed batch. Green report validation used `scripts/antiphon checkpoints validate --evidence <report.json> --expected-source-sha <tested SHA>` and returned SOURCE VALID for all six final reports covering 4, 1, 1, 3, 1 and 1 rows respectively. Slot waits in the lines cover test admission. The separate three-project recovery build waits were 39 s for CP-4 and 24 s each for CP-5 and CP-8. No receipt is claimed at the documentation-only tip.

```text
CHECKPOINT CP-1 commit=7f08f40138434cfcce63d3c78a689b2ab870137e build=ok filter=/*/*/AgentSessionServiceIntegrationTests/C2834_* executed=7 passed=0 failed=7 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/CP-1-20261228-115605-d71c/run.trx slot=granted waited=113s dirty=0 source=7f08f40138434cfcce63d3c78a689b2ab870137e sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-1 commit=3b773581ab3d10e9a66e742994ecf92e81eb82b6 build=ok filter=/*/*/AgentSessionServiceIntegrationTests/C2834_* executed=7 passed=0 failed=7 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/CP-1-20261228-120340-293d/run.trx slot=granted waited=12s dirty=0 source=3b773581ab3d10e9a66e742994ecf92e81eb82b6 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-2 commit=46534bc1b67af9226eaeb88f045fb4f7abcd06cf build=ok filter=/*/*/(AgentSessionServiceIntegrationTests*)|(RunAttemptStallDetectorTests*)|(RunAttemptStallDetectorUnitTests*)|(AgentSessionCancelledTurnTests*)/* executed=59 passed=59 failed=0 skipped=1 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-121421-0fa8/rows/CP-2/run.trx slot=granted waited=0s dirty=0 source=46534bc1b67af9226eaeb88f045fb4f7abcd06cf sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-4 commit=46534bc1b67af9226eaeb88f045fb4f7abcd06cf build=ok filter=/*/*/DeliveryFailurePageTests/* executed=40 passed=40 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-121421-0fa8/rows/CP-4/run.trx slot=granted waited=26s dirty=0 source=46534bc1b67af9226eaeb88f045fb4f7abcd06cf sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-3 commit=46534bc1b67af9226eaeb88f045fb4f7abcd06cf build=reused filter=/*/*/AgentTaskReplyIntegrationTests/* executed=401 passed=399 failed=2 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-121421-0fa8/rows/CP-3/run.trx slot=granted waited=0s dirty=0 source=46534bc1b67af9226eaeb88f045fb4f7abcd06cf sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-5 commit=46534bc1b67af9226eaeb88f045fb4f7abcd06cf build=ok filter=/*/*/(Phase9RunAttemptStallStoreTests*)|(AppDbContextModelTests*)|(SessionTranscriptSummaryMigrationInvariantTests*)/* executed=26 passed=26 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-121421-0fa8/rows/CP-5/run.trx slot=granted waited=0s dirty=0 source=46534bc1b67af9226eaeb88f045fb4f7abcd06cf sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-6 commit=46534bc1b67af9226eaeb88f045fb4f7abcd06cf build=reused filter=/*/*.Invariants/*/* executed=350 passed=349 failed=1 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-121421-0fa8/rows/CP-6/run.trx slot=granted waited=46s dirty=0 source=46534bc1b67af9226eaeb88f045fb4f7abcd06cf sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-7 commit=46534bc1b67af9226eaeb88f045fb4f7abcd06cf build=reused filter=/*/*/(TestClassificationPolicyTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(DerivedImpactIndexTests*)/* executed=78 passed=78 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-121421-0fa8/rows/CP-7/run.trx slot=granted waited=84s dirty=0 source=46534bc1b67af9226eaeb88f045fb4f7abcd06cf sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-8 commit=46534bc1b67af9226eaeb88f045fb4f7abcd06cf build=ok filter=/*/*/TestFixtureCleanupGuardTests/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-121421-0fa8/rows/CP-8/run.trx slot=granted waited=192s dirty=0 source=46534bc1b67af9226eaeb88f045fb4f7abcd06cf sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-9 commit=46534bc1b67af9226eaeb88f045fb4f7abcd06cf build=reused filter=/*/*/AgentSessionLaunchFailureTests/C2785_A_launch_whose_work_is_never_typed_ends_at_the_stall_timeout executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-121421-0fa8/rows/CP-9/run.trx slot=granted waited=208s dirty=0 source=46534bc1b67af9226eaeb88f045fb4f7abcd06cf sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-2 commit=338ca48ebcb442867b4cfba196692f599dd077cc build=ok filter=/*/*/(AgentSessionServiceIntegrationTests*)|(RunAttemptStallDetectorTests*)|(RunAttemptStallDetectorUnitTests*)|(AgentSessionCancelledTurnTests*)/* executed=59 passed=59 failed=0 skipped=1 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-123711-2054/rows/CP-2/run.trx slot=granted waited=0s dirty=0 source=338ca48ebcb442867b4cfba196692f599dd077cc sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-3 commit=338ca48ebcb442867b4cfba196692f599dd077cc build=reused filter=/*/*/AgentTaskReplyIntegrationTests/* executed=401 passed=401 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-123711-2054/rows/CP-3/run.trx slot=granted waited=62s dirty=0 source=338ca48ebcb442867b4cfba196692f599dd077cc sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-6 commit=338ca48ebcb442867b4cfba196692f599dd077cc build=reused filter=/*/*.Invariants/*/* executed=350 passed=350 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-123711-2054/rows/CP-6/run.trx slot=granted waited=160s dirty=0 source=338ca48ebcb442867b4cfba196692f599dd077cc sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-7 commit=338ca48ebcb442867b4cfba196692f599dd077cc build=reused filter=/*/*/(TestClassificationPolicyTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(DerivedImpactIndexTests*)/* executed=78 passed=78 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-123711-2054/rows/CP-7/run.trx slot=granted waited=15s dirty=0 source=338ca48ebcb442867b4cfba196692f599dd077cc sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-10 commit=338ca48ebcb442867b4cfba196692f599dd077cc build=reused filter=/*/*/(LiveLaneRunnerTests*)|(NightlyCoreGoldenTests*)/* executed=37 passed=37 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/CP-10-20261228-124940-a50b/run.trx slot=granted waited=23s dirty=0 source=338ca48ebcb442867b4cfba196692f599dd077cc sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-9 commit=338ca48ebcb442867b4cfba196692f599dd077cc build=reused filter=/*/*/AgentSessionLaunchFailureTests/C2785_A_launch_whose_work_is_never_typed_ends_at_the_stall_timeout executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/CP-9-20261228-125038-6041/run.trx slot=granted waited=56s dirty=0 source=338ca48ebcb442867b4cfba196692f599dd077cc sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-5 commit=338ca48ebcb442867b4cfba196692f599dd077cc build=ok filter=/*/*/(Phase9RunAttemptStallStoreTests*)|(AppDbContextModelTests*)|(SessionTranscriptSummaryMigrationInvariantTests*)/* executed=26 passed=26 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-125243-5b73/rows/CP-5/run.trx slot=granted waited=0s dirty=0 source=338ca48ebcb442867b4cfba196692f599dd077cc sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-4 commit=338ca48ebcb442867b4cfba196692f599dd077cc build=ok filter=/*/*/DeliveryFailurePageTests/* executed=40 passed=40 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-125243-5b73/rows/CP-4/run.trx slot=granted waited=0s dirty=0 source=338ca48ebcb442867b4cfba196692f599dd077cc sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-8 commit=338ca48ebcb442867b4cfba196692f599dd077cc build=ok filter=/*/*/TestFixtureCleanupGuardTests/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/20261228-125243-5b73/rows/CP-8/run.trx slot=granted waited=0s dirty=0 source=338ca48ebcb442867b4cfba196692f599dd077cc sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-6 commit=e5dd1d71c83ad828cfe4966e977be2a622820038 build=ok filter=/*/*.Invariants/*/* executed=350 passed=350 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/CP-6-20261228-125728-0011/run.trx slot=granted waited=4s dirty=0 source=e5dd1d71c83ad828cfe4966e977be2a622820038 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT CP-10 commit=e5dd1d71c83ad828cfe4966e977be2a622820038 build=reused filter=/*/*/(LiveLaneRunnerTests*)|(NightlyCoreGoldenTests*)/* executed=37 passed=37 failed=0 skipped=0 trx=/work/worktrees/ws-30-d6/.antiphon/checkpoints/CP-10-20261228-130210-e469/run.trx slot=granted waited=1s dirty=0 source=e5dd1d71c83ad828cfe4966e977be2a622820038 sourceState=clean buildSource=verified sourceMode=head
```
