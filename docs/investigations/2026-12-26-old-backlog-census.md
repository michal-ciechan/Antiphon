# Old backlog census (2026-12-26)

Pass 4 is at the end of this file. It judged the 99 in-scope cards that were not in the earlier table, CARD-1959 through CARD-2415, against master `c89a529bf14be91f4b6efeeb63d2bdf364eba1f3`.

Pass 1 reviewed 48 cards and stopped after CARD-0670. Pass 2 reviewed the next 90, CARD-0673 through CARD-0898. Both passes are below. The cards still on Backlog that this census would close are in the pass 2 close table. CARD-1553, CARD-0636, CARD-0628 and CARD-0626 were absent from the Backlog list taken this session (365 cards, truncated=false).

Read-only. Board Antiphon `8988ca03-7414-47ad-b0b6-51556c701703`, status Backlog, complete list (369 cards, `truncated=false`). No board writes. Base `04a047bff309198fc19989b35002f15a7292b010`.

Scope: `externalIssue` null, identifier below CARD-2640, title not starting with `DECISION`. That is 317 cards. Four `DECISION` titles and two GitHub-linked backlog cards below CARD-2640 were left out. Five null-external backlog cards at CARD-2640 or above were left out.

Order: Critical, High, Normal, Low, then lowest number. Stopped after 48 cards, the last reviewed being CARD-0670. Next card is CARD-0673.

A commit that only names a card is not proof. DONE means every point of the ask is in master or in a live read that the ask named. Otherwise the row is OPEN and names the rest.

## Counts (these 48)

| Verdict | Count |
|---|---:|
| DONE | 2 |
| OVERTAKEN | 0 |
| DOUBLE | 0 |
| OPEN | 23 |
| UNSURE | 23 |

## Close

| Card | Proof |
|---|---|
| CARD-1553 | `a705977dccb1bc11d04bdcd9f25a908a81ffe1b4`. The five C1115 false/unavailable cases take an independent lease in `ArmBaselineFetchBlocker.HoldAsync` (`tests/Antiphon.Tests/Application/RepairSourceDispatchTests.cs:720-727`), and `C1553_ReleasedDispatchLeaseFetchesUncachedBaseline` (`:777-801`) expects Present when that lease is not held. |
| CARD-0636 | `a9b86001d8610d28dab6e7d7e7927abbe243e3ad` (CARD-0644). A retired Worktree predecessor with an omitted or Worktree follow-up continues at the frozen tip as Worktree (`server/Application/Services/AgentTaskService.cs:615-632`). It does not drop to Shared in the canonical checkout. |

## Ten OPEN cards to do next

1. CARD-2437. Critical. Standing desktop and server2 already report codex-cli 0.177.4 and `gpt-6.3-astra` is in live availability. Finish server2-temp and record one Frontier transcript per host.
2. CARD-2431. High. The activation-eval switch still does not gate a workflow-editor save.
3. CARD-0363. The read half of tracker sync still fetches with the board's parsed config and no resolved token.
4. CARD-0463. `RequireCurrentCheckLaunchAsync` still treats the Check slug as a seat.
5. CARD-0626. A lease-expired phone-home connection is marked unavailable and is not closed.
6. CARD-0627. An epoch mismatch on the receive loop is still a silent `continue`. The request timeout itself landed under CARD-0629.
7. CARD-0602. `Antiphon.DockerStack.Fixture` `Serve` still ignores its arguments and prints `serve`.
8. CARD-0114. S0 and S1 shipped. The importer and the AgentTuiSecret deletion have not.
9. CARD-2295. High. The child-written-path helper was not added. The parked fake-pty redesign is not on master. Windows.
10. CARD-0530. The distillation gate still requires the handoff text verbatim, with no 400-character cap.

## Table

| Card | Imp | Verdict | Evidence and remainder | Worth | Size | Needs |
|---|---|---|---|---|---|---|
| CARD-2437 | Critical | OPEN | Frontier is `gpt-6.3-astra` at `src/Antiphon.Server.Codex/CodexModelLadder.cs:51` (`dfdc0cdae2124fcfb441a5a730c5c0c3c016a2c5`, ancestor of serving `de5b80e9ff73`). Live `GET /api/session-runners` on 2026-12-26: desktop `0.177.4` fresh, server2 `0.177.4` stale, server2-temp version null and `acceptingNewWork=false`. `gpt-6.3-astra` is in `GET /api/model-availability`. Rest: temp container, and a stored Frontier-task transcript per host. The 2026-12-15 investigation's "cannot dispatch" note is older than the promotion. | yes | small | operator |
| CARD-0628 | High | OPEN | Image installs Claude (`docker/session-runner-grok/Dockerfile` pin 2.1.354), `.dockerignore:8` excludes `**/.claude`, probe and home are `PhoneHomeSettings.cs:54-65` (`15bc5c7ac4f550e59e91f0379a42d23db7a9aa77`, `55a8c7d1c2349019394fec0d2b3706018d6a487c`). Live server2 `provider-auth/claude` at 2026-12-26T05:05:33Z: `loggedIn=true`, `authMethod=oauth_token`. Rest: the ask names Opus 5.5; `docs/agent-kinds.md:260-264` says 2.1.354 sends opus 5.6 unless `ANTHROPIC_DEFAULT_OPUS_MODEL=claude-opus-5-5`. | no | small | operator |
| CARD-0812 | High | OPEN | Per-repo admission is `RunnerWorkspaceService.ResolveRepository` (`src/Antiphon.SessionRunner/RunnerWorkspaceService.cs:488-502`, `2cad7db724801e61a9c1c6ec98182777e6ae515c`). `DefaultCloneSource` is still the Antiphon URL and is only the primary. Rest: no in-repo markdown-package `-Worktree` acceptance. | no | small | operator |
| CARD-1553 | High | DONE | See Close. Nothing in the ask is left. | | | |
| CARD-1751 | High | UNSURE | The card's own numbers are from the phone-home runner container, not the CARD-1742 staging container. No later doc records that container's cluster id. Production now answers on server2; that does not prove this probe. | | small | Linux, operator |
| CARD-2295 | High | OPEN | No `ChildWrittenPath` type. The 2026-12-06 note says the fake-pty redesign is parked and not landed. | yes | large | Windows |
| CARD-2431 | High | OPEN | `ReviewWorkflowEditorService.SaveAsync` (`server/Application/Review/ReviewWorkflowEditorService.cs:34`) has no activation-eval reference. A save at instance or repository scope still applies without the hold. | yes | medium | |
| CARD-0081 | Normal | OPEN | Still a pointer at `ideas.md` for a headless Grok ACP adapter. The 2026-08-18 decision was PTY-only, and the card says not to dispatch it. | no | large | operator |
| CARD-0114 | Normal | OPEN | S0+S1 are recorded on the card at `54ff073`. `AgentTuiSecretIdempotencyCache` and `AgentTuiSecretMigrator` are still in the tree. Rest: S2 importer and S3 deletion of AgentTuiSecret. | yes | medium | |
| CARD-0363 | Normal | OPEN | `ExternalTrackerSyncService.SyncAsync` parses the board and fetches with that config (`server/Application/Services/ExternalTrackerSyncService.cs:78-99`). `TrackerBidirectionalSyncService` resolves the token into a local copy (`:114-124`) and then calls the read sync, which parses the board again. `GitHubIssuesTracker.ResolveToken` (`server/Infrastructure/IssueTrackers/GitHubIssuesTracker.cs:476-483`) sends a bearer only when `ResolvedToken` or `ApiKeyEnv` is already set. | yes | small | |
| CARD-0364 | Normal | OPEN | No `UnannouncedStateChange` symbol. S3 digest continuity is not in the tree. | yes | medium | |
| CARD-0365 | Normal | UNSURE | Ask read: daily Review-column digest or auto-close. No commit subject names the card. A dedicated symbol search was not run. | | medium | operator |
| CARD-0368 | Normal | OPEN | No `DeliverableUndelivered` and no `attach-pdf` symbol. S4-S6 are not in the tree. | yes | medium | |
| CARD-0371 | Normal | UNSURE | Ask read: CARD-0281 S4-S7 per-agent fallback, identity, schedules. Not traced past the card text. | | large | |
| CARD-0376 | Normal | OPEN | `GrokTranscriptNormalizer` still says retry_state is not emitted (`src/Antiphon.SessionRunner/GrokTranscriptNormalizer.cs:46`) and the test expects no retry_state parts (`tests/Antiphon.SessionRunner.Tests/GrokTranscriptTailerTests.cs:729`). | yes | small | |
| CARD-0428 | Normal | UNSURE | `WallRecoveryFixture` still exists. The two optional residuals were not re-read against the fixture. | | small | |
| CARD-0434 | Normal | OPEN | No daily channel thread-starter symbol. | yes | medium | operator |
| CARD-0435 | Normal | OPEN | Review replies now use a durable store (`ReviewReplyDispatcher`, `server/Application/Services/ReviewReplyDispatcher.cs:8-17`). Rest: S4 eventual-cost accounting was not found. | yes | medium | |
| CARD-0447 | Normal | OPEN | `CapacityRecoveryPolicy.CompareGrantOrder` is still only called from tests, with the EF query told to stay aligned (`server/Infrastructure/Data/CapacityRecoveryStore.cs:157`). The other three notes were not re-checked; one open note keeps the card open. | no | small | |
| CARD-0463 | Normal | OPEN | `RequireCurrentCheckLaunchAsync` calls `IsCheck(agent, settings)` (`server/Application/Services/AgentSessionService.cs:1017-1021`). That overload is the typed seat OR the configured slug (`StandingSpecialistSeatPolicy.cs:42-43`). | yes | small | |
| CARD-0530 | Normal | OPEN | `CollectHandoffMisses` still requires the handoff string verbatim in the distillation (`server/Application/Services/OutputDistillationGate.cs:148-152`). No 400-character enforcement. | yes | medium | |
| CARD-0532 | Normal | OPEN | No same-company Review warning symbol. | yes | medium | operator |
| CARD-0536 | Normal | UNSURE | Ask read: 103 remaining CARD-0443 test targets. Not traced. | | large | Windows |
| CARD-0576 | Normal | UNSURE | Ask read: V-14 two-claim native receipt. Not traced. The word search for a second claim hit unrelated files. | | medium | |
| CARD-0583 | Normal | OPEN | Hindsight is named only as out of scope of the checkpoint plan. No integration. | no | medium | operator |
| CARD-0591 | Normal | UNSURE | Ask read: server poller 404s stranded session ids forever. The 404 text exists in diagnostics and the runner. The poller stop was not traced. | | medium | |
| CARD-0596 | Normal | UNSURE | `Grok_inspect_is_bounded_at_the_nested_checkout_git_root` is still at `tests/Antiphon.Agents.Pty.Tests/OrchestratorWorkspaceLayoutCanaryTests.cs:131`. It was not re-run, so the failure is not remeasured. | | small | |
| CARD-0602 | Normal | OPEN | `tests/Antiphon.DockerStack.Fixture/Program.cs:66-69` `Serve` prints `serve` and returns 0. `Observe` (`:17-32`) checks that an identity file exists and prints `observe`. | yes | medium | |
| CARD-0605 | Normal | UNSURE | Ask read: `RequireLinux` classes had no lane. Linux qualification exists now. Whether `LinuxPtyHostLauncherTests` runs in that lane was not traced. | | medium | Linux |
| CARD-0612 | Normal | UNSURE | Ask read: client lint gate red and not enforced at land. `lint.gate` is referenced from client-check scripts. Whether land runs it was not traced. | | small | |
| CARD-0618 | Normal | UNSURE | `C499_V07_ABaselineIsPersistedOnlyWithTheClaimAndRecapturedOnRetry` is still at `RepairSourceDispatchTests.cs:226`. It was not re-run. | | medium | |
| CARD-0623 | Normal | UNSURE | The TaskDetailBody test named on the card is still `client/src/features/delegations/TaskDetailBody.test.tsx:172`. It was not re-run. | | small | |
| CARD-0626 | Normal | OPEN | `PhoneHomeRunnerDirectory.Status` sets `lease_expired` and clears availability (`server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerDirectory.cs:872-895`). No close of the socket on lease expiry in that type. | yes | medium | |
| CARD-0627 | Normal | OPEN | Receive loop still `continue`s on `frame.Epoch != Epoch` with no log (`PhoneHomeLiveConnection.cs:642-643`). Rest of the ask is done: `RequestAsync` is bounded (`:500-514`, comment names CARD-0629). | yes | small | |
| CARD-0630 | Normal | UNSURE | `PostLandMutationDeliveryTests` still exists. The second-reconcile duplicate was not re-read. | | medium | |
| CARD-0634 | Normal | UNSURE | Ask read: DinD CP-14 egress 403 and containment probe. Not traced. | | medium | Windows |
| CARD-0635 | Normal | UNSURE | Ask read: inherited-red Code must still be landable, and Review must not leave a detached unpushed HEAD. Not traced. | | medium | |
| CARD-0636 | Normal | DONE | See Close. | | | |
| CARD-0637 | Normal | UNSURE | Ask read: three missing phone-home reply tests. `CloseAsync` hits were unrelated types. The three cases were not opened. | | small | |
| CARD-0638 | Normal | UNSURE | Ask read: CARD-0628 CP-5, Linux token inheritance, tmpfs mount, locked-vault test. Live Claude auth does not discharge those rows. | | medium | Linux, operator |
| CARD-0639 | Normal | UNSURE | `ChannelBridgeTests` still exists. Whether the fake adapter writes a UserPrompt was not opened. | | small | |
| CARD-0644 | Normal | OPEN | Omitted workspace for a fresh task is Worktree (`AgentTaskService.cs:2787-2791`). Rest: `scripts/restart-apphost.ps1:24` still takes `-AllowWorktree`, and the repo rule still refuses a worktree restart without it. | yes | medium | operator |
| CARD-0648 | Normal | UNSURE | Ask read: auto-recover a dead repository-child journal. Alarm types mention journals. The sweeper was not traced. | | medium | |
| CARD-0652 | Normal | UNSURE | Ask read: attribute a report to the latest marked prompt, not a Grok system-reminder UserPrompt. Not traced. | | medium | |
| CARD-0663 | Normal | UNSURE | Ask read: AppHost bind failure should retry. The only "address already in use" hit was an E2E fixture. The restart script was not traced. | | medium | Windows |
| CARD-0668 | Normal | UNSURE | `/proc` starttime is read in `src/Antiphon.HostCleanup.Native.Linux/LinuxCheckpointNativePlatform.cs:19`. Whether `recover-repository-children.ps1` uses that identity was not traced. | | medium | Linux |
| CARD-0669 | Normal | OPEN | CARD-1432 `LandRefRetention` deletes superseded `refs/antiphon/land` and progress refs, including source-recheck observation pins, while the land lease is held (`server/Application/Services/LandRefRetention.cs:9-16`). Rest: the ask wants a lock-free sweeper, `antiphon-land-verify-*` cleanup (`AgentTaskLandService.cs:2045` still creates that prefix), and a per-land git-spawn measurement. | yes | medium | |
| CARD-0670 | Normal | UNSURE | Ask read: a retention policy for never-landed non-Code worktrees. No matching symbol. The remover was not traced, so absence is not proven. | | medium | |

## Not done, noted

Pass 1 stopped here. Pass 2, below, read the next 90, starting at CARD-0673.

## Pass 2

Read-only, same board and same base `04a047bff309198fc19989b35002f15a7292b010`. Continued in the same order from CARD-0673. Ninety cards, the last reviewed being CARD-0898. Next card is CARD-0899. 179 in-scope backlog cards remain after that.

A commit that only names a card is not proof. DONE means every point of the ask is in master. Otherwise the row is OPEN and names the rest. UNSURE means the named symbol was checked once and the behaviour was not re-run or not opened.

### Counts (these 90)

| Verdict | Count |
|---|---:|
| DONE | 3 |
| OVERTAKEN | 2 |
| DOUBLE | 1 |
| OPEN | 28 |
| UNSURE | 56 |

### Close (this pass)

| Card | Proof |
|---|---|
| CARD-0761 | `1802fa23a418cb29619abbbc9862a6dc64660e2a`. The websocket hang test keeps the accepted client alive through a forced GC (`PhoneHomeConnectionServiceTests.cs:655-662`). |
| CARD-0771 | `38f8f0a73bf85a31113c3573d87811b4f12f9985`. The checkpoint owner check authenticates `GET /api/agent-tasks/current-assignment` and refuses an unknown token before start. |
| CARD-0793 | `0e3507b90eea557c93debab79aeddc81e0415af2`. `card.ps1` is gone. The C# CLI does not `Join-Path` a Windows repository path. |
| CARD-0814 | Overtaken by `31e6dc060f58ed7260e7c4a812b10199c9044ebe`. The runner image pins Claude Code 2.1.354, and `sonnet` resolves to Sonnet 5.6. |
| CARD-0841 | Overtaken by `936a8d126bc68c272d675ca5612a54bfcdc47083`. A checkpoint run owns no build output, so it cannot delete another row's `bin-*`. |
| CARD-0702 | Double of CARD-0673. Same bin-deletion acceptance. CARD-0673 stays open. |

### Ten OPEN cards to do next

Taken across both passes.

1. CARD-2437. Critical. Finish the server2-temp Codex CLI and record one Frontier transcript per host.
2. CARD-2431. High. The activation-eval switch still does not gate a workflow-editor save.
3. CARD-2295. High. The child-written-path helper and the parked fake-pty redesign. Windows.
4. CARD-0674. Fill the preferred host, then overflow by weight, with load-aware admission.
5. CARD-0682. Expose refine-now on the queue Now path, and show how long a refinement has been pending.
6. CARD-0724. A land must refuse opted-out card exports anywhere in the published range.
7. CARD-0363. The tracker read sync still fetches without the resolved token.
8. CARD-0732. The Unit lane still starts PostgreSQL. Several Unit classes call the shared store.
9. CARD-0695. A worktree row whose directory is gone still fails the task.
10. CARD-0114. The secret importer and the AgentTuiSecret deletion are still absent.

### Table

| Card | Imp | Verdict | Evidence and remainder | Worth | Size | Needs |
|---|---|---|---|---|---|---|
| CARD-0673 | Normal | OPEN | No `scripts/clean-build-output.ps1`. A Windows Codex review still has no sanctioned delete of its own `bin-*`. Native `bin/` (CARD-1629) does not meet that acceptance. | yes | small | Windows |
| CARD-0674 | Normal | OPEN | `DefaultRunnerRoutingPolicy` is still one create-time default host (`server/Application/Services/DefaultRunnerRoutingPolicy.cs:41-59`, CARD-0659). No weights, fill-then-overflow, load-aware admission, or readiness retry. | yes | large |  |
| CARD-0682 | Normal | OPEN | `RefineAsync` still enqueues `WhenIdle` (`AgentTaskReplyService.cs:820`). `delegate refine` has `--interrupt`, not queue Now (`DelegateCli.cs:30,203`). Pending age is a settlement warning only (`AgentTaskReplyService.cs:3144-3148`). | yes | medium |  |
| CARD-0683 | Normal | OPEN | Runner sessions sit in a process-wide dictionary (`SessionRunnerRuntime.cs:29`), so a socket reconnect does not clear that table. No test reconnects the phone-home socket and then GETs the session. | yes | small | Linux |
| CARD-0686 | Normal | OPEN | No detector for a `<task-notification>` enqueue with no later turn. `ModelWaitDeadlineMinutes` is still 20 (`TaskCeilingHarness.cs:35`). | yes | medium |  |
| CARD-0689 | Normal | OPEN | `CheckInterpretationValidator` rejects a long or marked reading (`CheckInterpretationValidator.cs:31-37`). `TryReadReportVerdict` keeps the whole body above a trailing token (`DelegationUnitTests.cs:1097-1107`). It does not keep one reading line and drop the narration. | yes | small |  |
| CARD-0695 | Normal | OPEN | A missing directory still throws (`DelegationWorktreeService.cs:495-500`). CARD-1448 refuses an incomplete create; it does not recreate or discard the half-made worktree. | yes | medium |  |
| CARD-0702 | Normal | DOUBLE | Same acceptance as CARD-0673: a Windows Codex review deletes its own `bin-*` without a policy refusal. |  |  |  |
| CARD-0703 | Normal | OPEN | The ask is still to decide the unlanded CARD-0395 tree at `card-task-dfc6f878` before deleting it. No Grok-argv guard was found in `CardService.cs`. | no | small | operator |
| CARD-0704 | Normal | UNSURE | No master commit names the card. One step: the two named worktrees and the drawer-polling symbol were not opened. The ask is a keep-or-drop decision from 2026-09-25. |  | medium | operator |
| CARD-0713 | Normal | UNSURE | No master commit names the card. One step: the Linux card-file integration classes (hooks, junctions, Windows path display) were not opened. |  | medium | Linux |
| CARD-0715 | Normal | UNSURE | The conflict throw is present (`ProjectSetupService.cs:240-243`) and the test still expects it (`ProjectSetupServiceTests.cs:126-138`). The 2026-09-25 Linux miss was not re-run. |  | small | Linux |
| CARD-0720 | Normal | UNSURE | No master commit names the card. One step: `FOR UPDATE` was not found on a session-deletion type. The cascade race was not opened. |  | medium |  |
| CARD-0724 | Normal | OPEN | No land path refuses an added or modified file under an opted-out board's card directory. `54248ad4` dropped an opted-out land guard while landing CARD-0700. | yes | medium |  |
| CARD-0725 | Normal | OPEN | `SweepRepositoryAsync` still syncs every board that `NeedsInspection` (`CardTaskFileService.cs:266-270`), and `card_file_sync_running` still exists (`CardTaskFilePolicy.cs:51`). Items 2-4 were not opened. | yes | medium |  |
| CARD-0731 | Normal | OPEN | A refinement still queued at settlement adds a warning (`AgentTaskReplyService.cs:3144-3148`) and does not stop a clean success. No mid-turn acknowledgement requirement was found on the completion path. | yes | medium |  |
| CARD-0732 | Normal | OPEN | Several `Category("Unit")` classes still call `CreateIsolatedSchemaAsync`, including `CommitOnSettleModelTests.cs` and `HangfireDurableStorageTests.cs`. `docs/testing-and-build.md:1534` still says the full Unit lane is not a zero-DB run. `SessionDeliveryProfileTests` itself moved off PostgreSQL in `9d8417bd`. | yes | medium |  |
| CARD-0733 | Normal | OPEN | `TestClassificationPolicyTests` is still Unit and on `ParallelLimiter<ProcessSpawnLimit>` (`TestClassificationPolicyTests.cs:9-10`) and still calls `RunProbeAsync` (`:241`), which builds a throwaway project. | yes | medium |  |
| CARD-0734 | Normal | UNSURE | No master commit names the card. One step: the class name `RunCheckpointScriptTests` is not in the tree. The pwsh-per-assertion harness was not found under a new name. |  | medium |  |
| CARD-0736 | Normal | OPEN | Four methods still each call `TranscriptHotPathFixture.CreateAsync(large: true)` (`TranscriptHotPathQueryTests.cs:17` and `:42`, two more in the same file). | yes | medium |  |
| CARD-0739 | Normal | OPEN | `VerificationRoundDeliveryTests.cs` is still present and a search of `VerificationRound*.cs` found no `ScaledTimeProvider`. The other two named classes were not opened. | yes | medium |  |
| CARD-0743 | Normal | UNSURE | No master commit names the card. One step: a docs-only lease bypass was not found by name. The land lease path was not opened. |  | medium |  |
| CARD-0744 | Normal | UNSURE | No master commit names the card. One step: no per-runner auth-probe type was found. The phone-home settings map was not opened. |  | small |  |
| CARD-0745 | Normal | UNSURE | No master commit names the card. One step: `SessionMessageQueueDeliveryVerificationTests` still exists. Its wall clock was not remeasured. |  | medium |  |
| CARD-0746 | Normal | UNSURE | The log line `Phone-home connection ended` still exists (`PhoneHomeConnectionServiceTests.cs:713`). The deploy-gate predicate in `scripts/c590-remote.sh` was not opened. |  | small | Linux |
| CARD-0750 | Normal | UNSURE | No master commit names the card. One step: the warning write under the claim lock in `PrepareRemoteWorkspaceAsync` was not opened. |  | small |  |
| CARD-0751 | Normal | UNSURE | No master commit names the card. One step: `HttpResilienceRegistrationTests` was not re-run. |  | small |  |
| CARD-0752 | Normal | UNSURE | No master commit names the card. One step: `C448_V28` and `C448_C24` were not re-run on Windows. |  | medium | Windows |
| CARD-0756 | Normal | UNSURE | No master commit names the card. One step: `ContractSnapshotTests` fixtures were not opened. |  | small | Windows |
| CARD-0761 | Normal | DONE | `1802fa23a418cb29619abbbc9862a6dc64660e2a` (CARD-1669). The hang test holds the accepted socket through a forced GC (`PhoneHomeConnectionServiceTests.cs:655-662`). |  |  |  |
| CARD-0763 | Normal | UNSURE | `C448_V36_EachAuthorityCoordinatePrecedesMutation` is still in `LandingRemovalPolicyControlTests.cs`. It was not re-run, so the dirty-fixture flake is not remeasured. |  | small | Windows |
| CARD-0764 | Normal | OPEN | `BaselineComparer.Classify` still returns `INTRODUCED` when one baseline pass executed the name and did not fail it (`BaselineComparer.cs:237-245`). No second baseline run. | yes | small |  |
| CARD-0765 | Normal | OPEN | `ParentAlive` still checks only that the pid has not exited (`Program.cs:164-169`). The slot holder compares start time (`LeaseHolder.cs:50`); this hold loop does not. | yes | small |  |
| CARD-0769 | Normal | UNSURE | No `cmd /d /s /c` remains under `tools/Antiphon.Checkpoints`. The card's `RowRunner.cs` quoting site was not found, and the replacement command builder was not read. |  | small | Windows |
| CARD-0770 | Normal | OPEN | When state is missing, wait still prints `HEARTBEAT run=?` and returns exit 75 (`WaitCommand.cs:170-181`). No early refusal of a path that is not a run id was found. | yes | small |  |
| CARD-0771 | Normal | DONE | `38f8f0a73bf85a31113c3573d87811b4f12f9985`. Owner admission reads `GET /api/agent-tasks/current-assignment`, which rejects an unknown token (`AgentTaskService.cs:297-311`). `AdmitStarterAsync` then refuses (`TaskOwnerGuard.cs:112-115,191-195`). A stale token on public `GET /{id}` stays unattributed (`AgentTaskCallerResolutionTests.cs:50-58`). |  |  |  |
| CARD-0773 | Normal | UNSURE | No master commit names the card. One step: whether the checkpoint scheduler still starts three builds of `tests/Antiphon.Tests` at once was not opened. Native `bin/` does not by itself serialize them. |  | medium | Linux |
| CARD-0774 | Normal | OPEN | Linux launch now goes through `setsid` (`DetachedLauncher.cs:23-34`). A row-timeout kill of that process group, and the piped-start hang, were not found. | yes | medium | Linux |
| CARD-0775 | Normal | OPEN | Registration now adds `hostStatsV1` (`PhoneHomeCommandDispatcher.cs:224`). Rest: deploy-parent is not shown to reset a dirty work checkout, and the stuck mirror task was not re-checked. | yes | medium | Linux, operator |
| CARD-0782 | Normal | UNSURE | No master commit names the card. One step: `completion-scan` is still a boundary name (`CompletionNoteWorkHostedService.cs:97`). The three native E2E rows were not re-run. |  | medium | Windows |
| CARD-0783 | Normal | UNSURE | No master commit names the card. One step: `codex_desktop_unqualified` still exists (`DefaultRunnerRerouteTests.cs`). `CodexDelegateDispatchTests` was not opened. |  | small |  |
| CARD-0787 | Normal | UNSURE | `AgentSystemPromptLaunchTests.cs` still exists. Whether its harness still hard-codes `cmd.exe` was not opened. |  | medium | Linux |
| CARD-0790 | Normal | OPEN | `OutputDistillation.OutputFormatReminder` still says "at most 12 bullets" (`OutputDistillation.cs:43-44`). `output-distiller.md:17` says "Write six" and `:38` says "at most 12". | yes | small |  |
| CARD-0792 | Normal | OPEN | `GitServiceTests` still has no `ParallelLimiter<ProcessSpawnLimit>` (`tests/Antiphon.Server.Git.Tests/Infrastructure/GitServiceTests.cs:12-14`) and still runs git. | yes | small |  |
| CARD-0793 | Normal | DONE | `0e3507b90eea557c93debab79aeddc81e0415af2` deleted `card.ps1`. The C# CLI prints a Windows `repositoryPath` as text and does not `Join-Path` it (`CardCli.cs:1360-1364`). |  |  |  |
| CARD-0794 | Normal | UNSURE | No master commit names the card. One step: `RunnerCodexAdapterReadyTests` was not re-run, and the broken-pipe hang was not opened. |  | small | Linux |
| CARD-0798 | Normal | UNSURE | No master commit names the card. One step: `client/src/lint.gate.test.ts` cache settings were not opened. |  | small |  |
| CARD-0799 | Normal | UNSURE | No master commit names the card. One step: E2E fixture startup sharing was not opened. |  | large |  |
| CARD-0809 | Normal | OPEN | `PushBranchAsync` still pushes with a `RepositoryChildTag` of `RemotePrepPush` and takes no repository lease in that method (`RemoteWorkspaceService.cs:142-148`). | yes | medium |  |
| CARD-0814 | Normal | OVERTAKEN | The image pin is Claude Code 2.1.354, which sends `claude-sonnet-5-6` for `sonnet` (`31e6dc060f58ed7260e7c4a812b10199c9044ebe`, `docker/session-runner-grok/Dockerfile:104`, `docs/agent-kinds.md:260-263`). The 2.1.284 pin for Sonnet 5.5 was an intermediate step recorded at `docs/agent-kinds.md:255-259`. |  |  |  |
| CARD-0815 | Normal | UNSURE | No master commit names the card. One step: the 2026-09-29 Windows full-suite failure set was not re-run. |  | large | Windows |
| CARD-0818 | Normal | UNSURE | `concurrent_callbacks_append_each_line_once_without_overlap` is still in `CheckpointExecutorLogTests.cs`. The finally-release was not opened, and the test was not re-run. |  | small |  |
| CARD-0825 | Normal | UNSURE | No master commit names the card. One step: checkpoint child environment scrubbing of `ASPNETCORE_URLS` was not opened. |  | medium | Linux |
| CARD-0828 | Normal | UNSURE | No master commit names the card. One step: `CheckpointTaskOwnershipTests` timeouts were not re-run. |  | small | Windows |
| CARD-0829 | Normal | UNSURE | `HostPid` is still on the pty-host manifest path. Whether adoption compares start time across a container recreate was not opened. |  | medium | Linux |
| CARD-0830 | Normal | UNSURE | No master commit names the card. One step: `scripts/verify-checkpoint-temp-usage.ps1` was not opened. |  | medium | Windows |
| CARD-0831 | Normal | UNSURE | `down -v` still appears under `scripts/`. Whether `retire-temp` still deletes unpublished mirrors was not opened. |  | medium | Linux, operator |
| CARD-0832 | Normal | UNSURE | No master commit names the card. One step: a `tool_use` hit was not tied to runner Codex transcript ingest. The tailer was not opened. |  | medium |  |
| CARD-0834 | Normal | OPEN | Settlement still has the refusal `runner_sync_diverged` (`RemoteSettlementSyncDtos.cs:94`). No sanctioned re-base of a runner Code task onto a newer master was found. | yes | medium |  |
| CARD-0836 | Normal | UNSURE | No master commit names the card. One step: `RunScheduler` wakeups were not opened. |  | medium |  |
| CARD-0837 | Normal | UNSURE | No master commit names the card. One step: `SyncOwnedCheckoutAsync` salvage relations were not opened. |  | medium |  |
| CARD-0838 | Normal | UNSURE | No master commit names the card. One step: `C443_BusyRecipientGetsUnlandedSiblingWarning` was not re-run on Windows. |  | medium | Windows |
| CARD-0839 | Normal | UNSURE | No master commit names the card. One step: `scripts/run-checkpoint.ps1` HEAD vs process cwd was not opened. |  | small | Windows |
| CARD-0841 | Normal | OVERTAKEN | `936a8d126bc68c272d675ca5612a54bfcdc47083`. A checkpoint run owns no build output and cleans nothing (`CheckpointApp.cs:430-433`). It cannot delete another row's `bin-*`. |  |  |  |
| CARD-0844 | Normal | OPEN | A failed verify still records `LastReason` `verification_failed` with no error tail (`AgentTaskLandVerifierTests.cs:78`). | yes | small |  |
| CARD-0848 | Normal | UNSURE | No master commit names the card. One step: `DetachedLauncherTests.executor_survives_its_starter` was not re-run. |  | small | Linux |
| CARD-0850 | Normal | OPEN | The false `outputs: deleted` line is gone: an empty output list prints `outputs: none` (`ReportWriter.cs:87-88`) because the run owns no output (`CheckpointApp.cs:430-433`, `936a8d126`). Rest: `builds:` is still `model.Builds.Count` (`ReportWriter.cs:67`), and the required `--keep-outputs` tool test was not found. | yes | small |  |
| CARD-0853 | Normal | UNSURE | No master commit names the card. One step: where a Worker launch copies `ANTIPHON_TASK_TOKEN` was not opened. |  | small | Linux |
| CARD-0857 | Normal | UNSURE | No master commit names the card. One step: Grok MCP loading from outside `GROK_HOME` was not opened. |  | medium |  |
| CARD-0862 | Normal | UNSURE | No master commit names the card. One step: a stale-writer test for the quota xmin token was not found by name. |  | small |  |
| CARD-0864 | Normal | UNSURE | `CreateFileW` remains in other scripts. `HerdrDisposalLocatorStore` was not opened, so the Linux `kernel32` failure was not confirmed or cleared. |  | medium | Linux |
| CARD-0865 | Normal | OPEN | `28d0136e2c7c1481ecf05ac8be41f5976d2bb05b` runs the Herdr Grok always-on resume row on Linux and records the same failure as Windows: native history is missing, so the runner refuses `--resume`. The other arms of the card were not re-run. | yes | medium | Linux |
| CARD-0867 | Normal | UNSURE | `is still starting` is still a queue message (`SessionMessageQueueService.cs`). `CodexStartupDeliveryTests` was not re-run. |  | small | Linux |
| CARD-0868 | Normal | UNSURE | No master commit names the card. One step: `CodexTranscriptTailerTests` share-mode assertion was not opened. |  | medium | Linux |
| CARD-0869 | Normal | UNSURE | No master commit names the card. One step: the Information-level `codex-startup ready` test was not found by name. |  | small |  |
| CARD-0871 | Normal | UNSURE | No master commit names the card. One step: `GrokRulesAdoptionTests` was not re-run on Linux. |  | medium | Linux |
| CARD-0872 | Normal | UNSURE | `HerdrPeerIdentity.FromSocket` still exists (`HerdrPeerIdentity.cs`). Whether it compares uid was not read. |  | medium | Linux |
| CARD-0873 | Normal | UNSURE | No master commit names the card. One step: pty-host leak on test-host exit was not opened. |  | small |  |
| CARD-0874 | Normal | UNSURE | No master commit names the card. One step: a search for an unknown-as-zero counter test did not find one. `scripts/c590-remote.sh` predicates were not executed. |  | small |  |
| CARD-0875 | Normal | UNSURE | `c849_seed` is still in `scripts/c590-remote.sh`. Whether an EXIT trap removes the stage directory was not read. |  | medium | Linux |
| CARD-0877 | Normal | UNSURE | No master commit names the card. One step: the CARD-0801 Windows tests named as assertion-free were not opened. |  | medium | Windows |
| CARD-0878 | Normal | UNSURE | No master commit names the card. One step: `Standing_native_wire_missing_target_never_creates` was not re-run. |  | small | Linux |
| CARD-0879 | Normal | UNSURE | No master commit names the card. One step: the named Herdr always-on flake was not re-run on Windows. |  | small | Windows |
| CARD-0887 | Normal | UNSURE | `C807_WarningPreservesOtherWarnings` is still in `ReviewEvidenceSettlementTests.cs`. The CRLF raw-string failure was not re-run. |  | small | Windows |
| CARD-0893 | Normal | OPEN | A test row whose `buildSource` is not `verified` is refused (`ReportValidator.cs:80-82`). Rest: the receipt-count token disagreement with the script validator was not opened. | yes | small |  |
| CARD-0894 | Normal | UNSURE | No master commit names the card. One step: the eight positive-control labels were not re-run. |  | medium |  |
| CARD-0895 | Normal | UNSURE | No master commit names the card. One step: the named guard-removal survivors were not re-mutated. |  | medium |  |
| CARD-0896 | Normal | UNSURE | No master commit names the card. One step: `SourceSnapshot.cs` guard tests were not opened. |  | medium |  |
| CARD-0897 | Normal | UNSURE | No master commit names the card. One step: `scripts/lib/checkpoint-source.ps1` guard tests were not opened. |  | medium |  |
| CARD-0898 | Normal | UNSURE | `CheckpointSourceStateTests` still exists. The plan's missing V-4, V-9, V-12, V-13, V-14 and V-23 assertions were not checked one by one. |  | medium |  |

## Not done, noted

The other 179 in-scope backlog cards, starting at CARD-0899, were not read. Pass 1's 23 UNSURE rows were not re-opened.

## Pass 3

Read on 2026-12-26 against master `dc423d00d0962e40e69269eb3f57e45267ecafd9`. The live Backlog list was 358 cards, `truncated=false`. This pass judged the next 80 in-scope cards, CARD-0899 through CARD-1951, all Normal. It stopped before CARD-1959. Eighty-eight in-scope cards remain, through CARD-2415. Pass 1's 23 UNSURE rows were not re-opened. Nothing on the board was moved.

### Counts

| Verdict | Cards |
|---|---|
| DONE | 4 |
| OVERTAKEN | 2 |
| DOUBLE | 0 |
| OPEN | 74 |
| UNSURE | 0 |
| Total | 80 |

### Close

| Card | Proof |
|---|---|
| CARD-0922 | `PlacementSkips` (`tools/Antiphon.Checkpoints/Report/ReceiptQualification.cs:113-134`) admits skips only for a non-Windows host, one repetition, and WindowsOnly roster entries read at the receipt SHA. Introduced in `49b4cb27153b9fa380dc2d2e2061e15687e0e804`. |
| CARD-1117 | `C1105_Resume_identity_refusals` (`tests/Antiphon.Tests/Scripts/RemoteScriptContractTests.cs:3761-3804`) plus `C1105_Compose_cmp_refuses_before_removal` (`:3737-3753`, `RecycleComposeMismatch`, nothing removed). The comment at `:3756` names this card. `a0ca0b49908f99badd082cbe13b6be3ad2005170`. |
| CARD-1279 | `client/src/features/settings/SettingsPage.test.tsx:139-162` keeps routing fetches at zero until the Routing tab opens, then mounts once. `ab122130cf65bf615dc5eb5124da706df85e843b`. |
| CARD-1613 | `tests/Shared/NativeLinuxPolicyWitnessTests.cs:13` witnesses pinned `[NativeLinuxOnly]` by reflection. `docs/testing-and-build.md:73` retires `scripts/lib/linux-only-gate-witness.cs`. `c77deb93d3800a9d112c843babcf8bc3a4fa6886`. The card's "45 rows" figure was not re-counted. |
| CARD-0938 | Overtaken by CARD-1637. Plain land still refuses a branch that already contains the target. `MergeRoleDetail` (`server/Application/Services/AgentTaskLandingProtocol.cs:1401-1408`) tells a Merge-role task to publish that commit unchanged as a fast-forward. |
| CARD-1863 | The refusing fixture is gone. `tests/Antiphon.Tests/Scripts/RunnerRestartHealthTests.cs:13-16` says `RunnerRestartScriptCompatibilityTests` was deleted and the shell argument went with the scripts. The rows now run in-process. |

### Ten OPEN cards to do next

1. CARD-1726. The 2026-12-25 rc red (Antiphon.Tests, client, Messaging.Tests, ApiSettings.Tests) is still Backlog with an empty body. Large. Windows.
2. CARD-0914. Most projects are still `net9.0` (`src/Antiphon.Server.Persistence/Antiphon.Server.Persistence.csproj:11`). net9 standard support ended 2026-11-10. Large. Windows gates are part of the ask.
3. CARD-1429. Land cleanup and ref release still run inside `LandRepositoryLeaseScope` (`server/Application/Services/AgentTaskLandService.cs:582-616`). Medium.
4. CARD-1881. A short-id collision is rewritten to `b-unassigned-<64 hex>` (`scripts/lib/Antiphon.Nightly/RcBoundary.cs:425`) and the digest recomputes the ordinary id, then throws `chunk-membership-mismatch` (`scripts/lib/Antiphon.Nightly/RcChunkDigest.cs:149-150`). Small.
5. CARD-1837. `Hide-CutoverSecrets` returns the object raw when depth is over 12 (`scripts/postgres-cutover-monitor.ps1:344`). Medium. The key-list choices need the operator. The depth cap does not.
6. CARD-0935. `docs/docker-stack.md:175` still says there is no independent promotion phase. Medium.
7. CARD-1852. `C1076_BudgetKillDoesNotWaitOutADetachedPipeHolder` requires the reparented grandchild to stay alive (`tests/Antiphon.Tests/Infrastructure/LandingGitTests.cs:851-852`). Medium. Linux.
8. CARD-0923. Every non-Code worktree reply still warns `progress=none` (`server/Application/Services/AgentTaskReplyService.cs:1361-1368`). Small.
9. CARD-1903. The compiler-cap cache is self-signed and has no kill-by-name red test. Do this before any default-on. Medium.
10. CARD-1951. `LaunchPlanner` still mirrors the old profile packer, including its chunk count (`scripts/lib/Antiphon.Nightly/LaunchPlanner.cs:1-3`). Medium.

### Table

| Card | Imp | Verdict | Evidence and remainder | Worth | Size | Needs |
|---|---|---|---|---|---|---|
| CARD-0899 | Normal | OPEN | `tools/Antiphon.Checkpoints/Program.cs:494` prints `receipt-merge-ineligible` plus `ReportMerger.cs:26`, which names no run ids. No test asserts that refusal. Rest: name the runs and add the CLI test. | yes | small | |
| CARD-0906 | Normal | OPEN | `tests/Antiphon.Tests/Scripts/RemoteScriptContractTests.cs:4765` `C849_front_door_passes_every_full_case_name_to_the_invoker` still sets `OnVerify` to 1 and only checks the case name. Rest: front-door coverage of the single-case validators. | yes | small | |
| CARD-0910 | Normal | OPEN | `scripts/lib/Antiphon.Nightly/CodexImageQualification.cs:245-250` still trusts the image revision label plus a clean checkout. Rest: a provenance parameter, or an evidence-only sentence. The label-mismatch exit 2 is already tested. | yes | small | |
| CARD-0914 | Normal | OPEN | `src/Antiphon.Server.Persistence/Antiphon.Server.Persistence.csproj:11` is still `net9.0`. `tools/Antiphon.LandGraphAudit/Antiphon.LandGraphAudit.csproj` is already `net10.0`. Rest: the repo-wide move and both gates. | yes | large | Windows |
| CARD-0917 | Normal | OPEN | `src/Antiphon.HostCleanup/Checkpoints/TestRootGuard.cs:21` still uses `.checkpoint-root.lock`. `tests/Antiphon.Tests/Checkpoints/CheckpointTestScope.cs` dispose removes the directory once and retries only a Windows read-only clear. Rest: retry a lock that appears after enumeration. | yes | small | |
| CARD-0922 | Normal | DONE | `ReceiptQualification.PlacementSkips` (`tools/Antiphon.Checkpoints/Report/ReceiptQualification.cs:113-134`) is the roster admission. `49b4cb27153b9fa380dc2d2e2061e15687e0e804`. | | | |
| CARD-0923 | Normal | OPEN | `server/Application/Services/AgentTaskReplyService.cs:1364-1365` calls `NoPushedProgressWarning` for every non-Code worktree. Rest: limit it to Plan, TestDesign and Docs. | yes | small | |
| CARD-0924 | Normal | OPEN | `server/Application/Settings/GitSettings.cs:48` still defaults the worktree-base inspection to 5 seconds, and `candidate_limit` is still a reason (`server/Application/Core/CardWorktreeBaseSelection.cs:23`). Rest: a desktop sample and batched `merge-base --independent`. | yes | small | Windows |
| CARD-0930 | Normal | OPEN | `server/Application/Services/AgentTaskReplyService.cs` still refuses merge-back when automatic workspace mutation is off, and `AgentTaskReplyIntegrationTests.C788ClockSkew.cs:52-65` expects the worktree kept. Rest: the card wanted that commit merged. Current settlement wants it kept for review. | no | medium | |
| CARD-0932 | Normal | OPEN | No `cp19-loaded/burners.txt` controller is in the tree. The card's own text says only the quiet fallback ran, 180/180. Rest: the 24-burner loaded row was never produced. Later FakeTime work is why this is not worth repeating. | no | small | |
| CARD-0935 | Normal | OPEN | `docs/docker-stack.md:175` still says there is no independent promotion phase. Phases remain deploy-temp, drain-old, redeploy-old, drain-temp, retire-temp. | yes | medium | |
| CARD-0936 | Normal | OPEN | The N=30 loaded and quiet rows CP-13, CP-14 and CP-17, and the Windows rows, are not recorded. No code defect beyond the missing stress is named. | no | medium | Windows |
| CARD-0938 | Normal | OVERTAKEN | CARD-1637. `AgentTaskLandingProtocol.MergeRoleDetail` (`server/Application/Services/AgentTaskLandingProtocol.cs:1401-1408`) is the sanctioned fast-forward. Plain land still rebases and then refuses. | | | |
| CARD-0941 | Normal | OPEN | `docs/docker-stack.md:94-97` still tells an empty cache volume to use `--case Seed --cold`, otherwise the legacy full seed. That is the sentence the card says misleads orchestrators. | yes | small | |
| CARD-0949 | Normal | OPEN | `tests/Antiphon.Tests/Application/InstructionBundleTests.cs:641-642` still removes the sentence from a scratch copy and asserts `ShouldContain` throws. That check cannot fail while the real pin passes. `ShouldContain` on that line is not `Case.Sensitive`. | yes | small | |
| CARD-0962 | Normal | OPEN | No argument-quoting helper remains under `src/Antiphon.Agents.Pty`. The throwaway child that saw `"\"a b\""` was not re-run. Rest: a Linux child-argv witness for spaces and embedded quotes. | yes | small | |
| CARD-0968 | Normal | OPEN | `CheckpointRepeatExecutionTests`, `CheckpointRepeatReceiptTests` and `CheckpointPhaseTimingTests` have no matches. The 14 methods and the benchmark were never authored. | yes | medium | Windows |
| CARD-0979 | Normal | OPEN | The nine seam-dependent V rows, Windows V-5 and the 81 SourceLanding positive controls are still the card's ask. CARD-0939 already landed the product change. No new failing behaviour is named. | no | medium | Windows |
| CARD-0982 | Normal | OPEN | `Test-C973Jq` survives only as a comment at `tests/Antiphon.Tests.Scripts/Scripts/Server2RollingDriverTests.cs:467`. `PlanCoveragePcTests.cs:231` still expects `C973_JQ case=present`. The Windows matrix (no wsl, no distro, distro without jq, with jq) is not recorded. | yes | small | Windows |
| CARD-0990 | Normal | OPEN | `tests/Antiphon.Tests/Infrastructure/LandRecoveryIgnoredObstructionTests.cs:122-142` still has the GEN and Gen rows and skips off Windows. The card's own text says the `Ordinal` mutation was not run. | yes | small | Windows |
| CARD-1000 | Normal | OPEN | `tests/Antiphon.Server.LandCleanup.Tests/Application/AgentTaskLandHalfResetTests.cs:168` `PorcelainPath` and `:171-174` are the test-only fix. No Windows checkpoint of the class is recorded, and the scratch drop of the registration check was not shown staying red. | yes | small | Windows |
| CARD-1030 | Normal | OPEN | The twelve `C1008HostFixture` failures are the card's Windows evidence. This pass did not re-run them. Rest: bash launcher path, git init argv, and the flock sentinel on Windows. | yes | medium | Windows |
| CARD-1080 | Normal | OPEN | No seat-grace invariant was found. `tests/Antiphon.Tests/Application/AgentTaskReplyIntegrationTests.cs:3973` `a_blocked_delegate_keeps_its_session_and_agent` still expects the stopper to kill nothing. | yes | medium | |
| CARD-1114 | Normal | OPEN | The two `C1050_Windows_*_outcomes_are_exact` audits skip off Windows. No recurring Windows run with the checkpoint source stamp was found. | yes | small | Windows |
| CARD-1117 | Normal | DONE | Seven refusals: `RemoteScriptContractTests.cs:3761-3804` and `:3737-3753`. Comment at `:3756` names the card. `a0ca0b49908f99badd082cbe13b6be3ad2005170`. | | | |
| CARD-1172 | Normal | OPEN | `Test-C889CancelFile` is absent. The successor cancel-file share mode was not found, so the Windows reader collision is not proved gone. | yes | small | Windows |
| CARD-1214 | Normal | OPEN | `tests/Antiphon.Tests/Scripts/EvidenceGitFixture.cs:42` still does `git clone --shared` for an anchored fixture. That is the blob:none failure. | yes | medium | |
| CARD-1215 | Normal | OPEN | The five named evidence-guard methods are still the card (`EvidenceApprovedFixtureGuardTests`, `EvidenceDeletionGuardTests`, `EvidenceDiffGuardTests`). They were not re-run on Windows. | yes | small | Windows |
| CARD-1216 | Normal | OPEN | `C1192_Lock_probe_distinguishes_shared_and_private_scratch` is still at `tests/Antiphon.Tests/Scripts/RemoteScriptContractTests.cs:1307`. The five base-red methods were not re-run. CARD-1208's rewrite was not shown to have turned them green. | yes | small | |
| CARD-1218 | Normal | OPEN | The three extra base-red Windows methods (C913 image wrapper, C1191 lock-probe handoff, C1192 npm refill) were not re-run. | yes | small | Windows |
| CARD-1220 | Normal | OPEN | No document names launch `e4073ef5`. One Grok launch on 2026-10-13 produced no transcript. The operator hold ended 2026-10-16. | no | small | |
| CARD-1279 | Normal | DONE | `SettingsPage.test.tsx:139-162`. `ab122130cf65bf615dc5eb5124da706df85e843b`. | | | |
| CARD-1309 | Normal | OPEN | `docs/investigations/2026-10-16-release-candidate-native-e2e.md` is the snapshot: 18 failing of 42, 27 landing cases unrun. No later note in this pass shows those sections green. | yes | large | Windows |
| CARD-1334 | Normal | OPEN | `GrokDelegateEndToEndTests.PumpTranscriptAsync` starts `SessionRuntimeActionHostedService` (`daf376b0184e3104e8f4a27d277f39524d46089c`). The three Windows checkpoint rows were not recorded. | yes | small | Windows |
| CARD-1429 | Normal | OPEN | `server/Application/Services/AgentTaskLandService.cs:582-616` acquires `LandRepositoryLeaseScope` and logs cleanup while that ownership is still held. | yes | medium | |
| CARD-1437 | Normal | OPEN | `tests/Antiphon.Tests/Application/AgentTaskLandActiveSourceClaimTests.cs:22-25` is still in Antiphon.Tests, Integration and Slow, and `:354` still calls `mklink /J`. The Windows concurrent-mklink check and the git-lane move were not done. | yes | small | Windows |
| CARD-1443 | Normal | OPEN | `docs/superpowers/plans/2026-10-22-card-1432-repository-maintenance-plan.md:48` and `:199` still leave G7 and G8 out. `rev-list --left-right` appears in that plan, not in the land service. | yes | medium | |
| CARD-1444 | Normal | OPEN | A week of per-subcommand land git counts against the CARD-1432 estimates was not recorded. The October baseline is stale. | no | small | operator |
| CARD-1445 | Normal | OPEN | The refused path was `tests/Antiphon.Tests/bin-c1425/.../staticwebassets.build.endpoints.json`. No cleanup code mentions `staticwebassets`. That custom output layout is the one CARD-1629 retired. A native-output refusal of the same file was not shown. | no | small | Windows |
| CARD-1466 | Normal | OPEN | `shape_conflict_rule` and `negative qualification mismatch` have no current hit. `Registry_matches_compiled_metadata` exists at `tests/Antiphon.Tests.AssemblyCensus/Invariants/CheckpointAssemblyGuardTests.cs:22` and `tests/Shared/TestClassificationGuardTests.cs:13` and was not re-run. The C1155 roster and the C1382 load race were not re-checked. | yes | medium | |
| CARD-1468 | Normal | OPEN | `FileSystemEvidenceRetention.cs:80` returns `evidence_retention_verify_failed`, and no test contains that string. Partial-copy recovery, retained-root validation, the sweep e2e and the client unions were not re-checked. | yes | small | |
| CARD-1592 | Normal | OPEN | No `api/watchers` route, `WatcherService` or `CardWatcher` type was found. The arm-and-poll API is unbuilt. | yes | large | |
| CARD-1600 | Normal | OPEN | `CapacityRecoveryService.SupersedeTaskWaitsOnAsync` (`server/Application/Services/CapacityRecoveryService.cs:615`) takes the provider lock and no task lock. `RequeueOnWallAsync` (`server/Application/Services/AgentTaskService.cs:3716`) takes no provider lock. The old two-lock inversion is not at the cited lines. Rest: a lock-order witness. | yes | small | |
| CARD-1611 | Normal | OPEN | `BuildConfinement.cs` is gone. `tests/Antiphon.Tests/Checkpoints/CheckpointFixtureProcess.cs:133` sets `new UTF8Encoding(false)`, which replaces invalid bytes. The OEM test only checks a valid `café` name. Rest: fail closed, plus a Windows bad-name witness. | yes | small | Windows |
| CARD-1613 | Normal | DONE | Reflection witness `tests/Shared/NativeLinuxPolicyWitnessTests.cs:13`. Lexer retired at `docs/testing-and-build.md:73`. `c77deb93d3800a9d112c843babcf8bc3a4fa6886`. Row count not re-counted. | | | |
| CARD-1642 | Normal | OPEN | The parent CARD-1609 was closed by the operator. These native Windows rows (CP-11, CP-12, CP-13) and the delete-enabled qualification are still named as never run. | yes | medium | Windows |
| CARD-1643 | Normal | OPEN | CARD-1619's native CP-2 (Windows R-1/R-2) and CP-12 (cgroup-v1 V-16) are still named as never run. | yes | medium | Windows |
| CARD-1644 | Normal | OPEN | Windows reruns of `C448_V28_CancellationAwaitsOwnedGitBeforeReleasingExclusion` and `C1076_RunOptionsBudgetKillsASlowPushAndClearsItsJournal` are still named as never run. The Linux C1076 pipe witness exists and does not replace them. | yes | small | Windows |
| CARD-1646 | Normal | OPEN | The only subject that names the card is the plan mention. No deploy-server2 phase for the CARD-1610 S4b drain was found. The plan `docs/superpowers/plans/2026-10-29-card-1610-failed-task-live-session-plan.md` still holds that half. | yes | medium | |
| CARD-1726 | Normal | OPEN | Body is empty. Title is the 2026-12-25 rc red: Antiphon.Tests exit 2, client exit 1, Messaging.Tests exit 2, ApiSettings.Tests exit 2. No investigation of those four exits is in `docs/investigations` for that date. The suites were not re-run here. | yes | large | Windows |
| CARD-1786 | Normal | OPEN | The named note `docs/investigations/2026-11-08-post-land-retrospective-rc-regressions.md` is not on this tree. | no | small | |
| CARD-1837 | Normal | OPEN | `scripts/postgres-cutover-monitor.ps1:344` returns the object raw when `$Depth -gt 12`. The owner key-list decisions (bare userinfo, scheme-less keys, over-mask) are still the card's ask. | yes | medium | operator |
| CARD-1839 | Normal | OPEN | `docs/agent-card-lifecycle.md:79` still says handoff decides `card_implementation_closed` before capacity ensure. `server/Application/Services/AgentTaskService.cs:1865-1874` does the capacity ensure and the null-gate fallback first. | yes | small | |
| CARD-1840 | Normal | OPEN | `handoff_predecessor_denied` appears in no doc. `docs/ops-http.md:379` still describes eligibility older than 15 minutes with no child. Rest: both docs, the 403, and the child-mismatch POST test. | yes | small | |
| CARD-1845 | Normal | OPEN | Review note `877eb0c66` on `feat/card-task-9c7ca54d` is reachable. A-1 through A-4 are not accepted or rejected on this tree. | yes | small | |
| CARD-1846 | Normal | OPEN | Advisories A-1 through A-5 of the GitInProcess mirror review are not accepted or rejected on this tree. | yes | small | |
| CARD-1847 | Normal | OPEN | A-1 (mirrored-project list in the testing doc), A-2 (raw-string phantom rows) and A-3 are not accepted or rejected on this tree. | yes | small | |
| CARD-1848 | Normal | OPEN | `tests/impacted-classes.json` has no `ReleaseSelectionCli` row. A change to `scripts/lib/Antiphon.Scripts` or `release-authority.ps1` does not select that CLI suite, and the new-mirror divergence witness is absent. | yes | small | |
| CARD-1849 | Normal | OPEN | CARD-0747 advisories A-1 through A-4 are not accepted or rejected on this tree. The post-merge live sweep (dry run, then apply) needs an activated rc and the operator. | yes | small | operator |
| CARD-1852 | Normal | OPEN | `tests/Antiphon.Tests/Infrastructure/LandingGitTests.cs:851-852` expects the reparented grandchild to stay alive. The card wants that orphan killed. The shipped hook does not itself double-fork. | yes | medium | Linux |
| CARD-1858 | Normal | OPEN | The stale `linux-test-roster.json` sha and the DelegationSettings impacted-classes row are not corrected on this tree. | yes | small | |
| CARD-1863 | Normal | OVERTAKEN | `RunnerRestartHealthTests.cs:13-16`. The symlink refusal left with the deleted pwsh fixture. | | | |
| CARD-1867 | Normal | OPEN | The in-process derived-impact census dropping `Write-Host` and `Write-Warning` is still the advisory. No witness of that blind spot was found. | yes | small | |
| CARD-1869 | Normal | OPEN | The Final run was green, 178/178, and over 30 minutes because the build-slot budget was full. No product defect is asserted, and no debug note was written. | no | small | |
| CARD-1870 | Normal | OPEN | The batch-196 conflict needed one extra `Compile Include` after the driver became a fixed link list. No witness fails the driver build when a new script is missing from that list. | yes | small | |
| CARD-1874 | Normal | OPEN | The CARD-1871 Final checkpoint crossed 30 minutes. The evidence root was that task's worktree. No debug note is on this tree. | no | small | |
| CARD-1880 | Normal | OPEN | `tools/Antiphon.LandGraphAudit/ReleaseInputCommand.cs:48` still evaluates the solution. The file does not call `EvaluationExpressionPolicy`. A timeout watchdog (`:37-42`) is the only fence named in the command. | yes | small | |
| CARD-1881 | Normal | OPEN | `RcBoundary.cs:425` writes `b-unassigned-` plus the full digest. `RcChunkDigest.cs:149-150` recomputes via `ChunkData` and throws `chunk-membership-mismatch` when the ids differ. | yes | small | |
| CARD-1897 | Normal | OPEN | The overrun was the final row waiting on build-slot admission. No debug note is on this tree, and the card forbids widening the slot to make the run finish. | no | small | |
| CARD-1898 | Normal | OPEN | `VolumeRetirementContentTests.Selector_fixture_requires_ignored_scratch_no_remote_and_safe_parent` still does not build a nested fixture whose `.git` is a gitdir file or a symlink. Removing those two guards would not fail a C# test. | yes | small | |
| CARD-1900 | Normal | OPEN | The two `OutputDistillationDeliveryTests` reds (null `ResultFilePath`, null `value`) stayed unresolved after the attribution matrix. They were not re-run. The 3000/14400 issue is CARD-1899, not this card. | yes | small | |
| CARD-1902 | Normal | OPEN | Every completed row was green and none took 30 minutes. The wall was the sum. No debug note is on this tree. | no | small | |
| CARD-1903 | Normal | OPEN | Before any default-on: the compiler cache manifest is still self-signed, and there is no red test for a kill-by-name regression. The full A/B was not recorded. | yes | medium | |
| CARD-1909 | Normal | OPEN | The 2026-11-13 Windows Full note is not on this tree. The planned costs (session-runner g4 at 7.8x, antiphon g133 at 20x) have not been repriced here. | yes | small | |
| CARD-1921 | Normal | OPEN | The CARD-1884 plan's checkpoint table still needs CP-3 and CP-4 written as executable rows, plus an independent B1 ordering proof. The overhead test's cost (about 570 s) is part of that row. | yes | small | |
| CARD-1933 | Normal | OPEN | A 100-event `PersistTranscriptAsync` still leaves the summary `monotonic=false`. One-row appends stay valid. Rest: batch the inserts so an ordinary append keeps a usable summary. | yes | small | |
| CARD-1944 | Normal | OPEN | `HoldComposerlessUnknownLockedAsync` is still the hold (`server/Application/Services/SessionMessageQueueService.cs:2033` and `:3633`). A crash before the first typed byte still strands a composer-less caller. This is a product question. | yes | medium | operator |
| CARD-1945 | Normal | OPEN | The string literals `public partial class DispatchBaseWarningDeliveryE2ETests` are still at `tests/Antiphon.Tests.Invariants/DispatchBaseWarningRosterTests.cs:112` (and nine further lines). The file moved out of Antiphon.Tests. The selector was not re-run. | yes | small | |
| CARD-1949 | Normal | OPEN | `tests/Antiphon.SessionRunner.Tests/HostTopConsumerTests.cs:502` and `:592` still use `entered.Wait(TimeSpan.FromSeconds(2))`. That is the load flake the card names. | yes | small | Windows |
| CARD-1951 | Normal | OPEN | `scripts/lib/Antiphon.Nightly/LaunchPlanner.cs:1-3` still mirrors `ConvertTo-NightlyProfileLaunchGroups` and cites 1,321 leaves. The chunks were ported, not packed down. | yes | medium | |

## Not done, noted

Stopped after CARD-1951. Next unread in-scope Backlog card is CARD-1959. Eighty-eight cards remain, through CARD-2415. Pass 1's 23 UNSURE rows were not re-opened. No product fix: this pass is a census.

## Pass 4

Read on 2026-12-26 against master `c89a529bf14be91f4b6efeeb63d2bdf364eba1f3` (this branch's base; no product edit). The live Backlog list saved this session was 355 cards, `truncated=false`. Pass 3's "88 through CARD-2415" is stale: 99 in-scope cards (null `externalIssue`, identifier below CARD-2640, title not `DECISION`) were absent from the earlier table. They run CARD-1959 through CARD-2415 in importance order, including Normal CARD-2447, CARD-2521, CARD-2529 and CARD-2621, which sort before the Low cards. Nothing on the board was moved. The 79 UNSURE rows from passes 1 and 2 were not reopened.

A naming commit is not proof. DONE means every point of the ask is on this master tip.

### Counts

| Verdict | Cards |
|---|---|
| DONE | 7 |
| OVERTAKEN | 0 |
| DOUBLE | 0 |
| OPEN | 92 |
| UNSURE | 0 |
| Total | 99 |

### Close

| Card | Proof |
|---|---|
| CARD-1967 | `49b4cb27153b9fa380dc2d2e2061e15687e0e804`. `ReceiptQualification.Validate` admits placement skips (`tools/Antiphon.Checkpoints/Report/ReceiptQualification.cs:15-16`, `:75-76`, `:113-116`). `ReportValidator.Validate` refuses a skipped row unless that callback returns null (`tools/Antiphon.Checkpoints/Report/ReportValidator.cs:34-78`). |
| CARD-1993 | `4a936dc9ad9837e977acde136d47a6d530bdc873`. The comment at `tests/Antiphon.Tests/Scripts/VolumeRetirementHostProofTests.cs:370-372` names the 8,000 ms default and cap. `Final_live_check_bounds_the_configurable_desktop_budget` (`:375-392`) admits 8000 and refuses 0, 8001 and 11000. The card itself says the 5000 fixture defaults are not this comment. |
| CARD-2035 | `1ca8f3508223577184376cf1a70234a8c440ea37`. A target-manifest skip returns the matched digest and `trust=target-manifest` (`server/Application/Services/LandVerificationPolicy.cs:48`). The receipt writes `graph={decision.Graph}; trust={decision.Trust}` (`server/Application/Services/AgentTaskLandingProtocol.cs:370`). `C_FT2_CurrentTargetManifestSkipsWhenEmbeddedDiffers` asserts that text (`tests/Antiphon.Tests/Application/LandNonCodeSkipTests.cs:2780-2803`). |
| CARD-2038 | `4dec1d7a18be4b77e83838553da9e90c9c35b51c`. The witnesses are `shape_fixture_sdk_project_text_count` (`tests/Antiphon.Tests/Checkpoints/CheckpointShapeConflictTests.cs:96`) and `baseline_staged_fixture_sdk_project_text_count` (`tests/Antiphon.Tests/Checkpoints/CheckpointTrackedBaselineTests.cs:239`), both on `tests/Antiphon.Tests/Scripts/C1199CheckpointRoster.cs:25` and `:38`. `sdk_build_count` is gone from `*.cs` and `*.ps1`. |
| CARD-2042 | `e092cb7bebcb1175389058b72662efdd1a48027c`. Close surfaces a remote reason only from a fixed allow-list (`scripts/lib/Antiphon.Nightly/RetireRunnerVolumes.cs:209-235`). `Close_wrapper_redacts_unrecognized_remote_refusals` with `password x` expects `TempRetirementCloseRefused: JournalUnknown` (`tests/Antiphon.Tests/Scripts/VolumeRetirementCloseExemptionTests.cs:256-265`). |
| CARD-2394 | `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`. `SaveTrackedChangesAsync` stages compaction facts in the same save as the rows (`server/Application/Services/AgentSessionRuntime.cs:95-99`). Queue kinds do not read text (`server/Application/Services/SessionCompactionTracker.cs:11`; `server/Infrastructure/Data/ContextCompactionStore.cs:159` and `:173`). `Three_narrow_reads_select_text_only_for_compact_signals` shows activity and fullness omit `Text` and the signal read sees `/compact`, the compact boundary and `/clear` (`tests/Antiphon.Server.Persistence.Tests/Infrastructure/SessionCompactionFactsReadTests.cs:15-18`, `:25-88`). |
| CARD-0609 | `b5f8717dfa0cc131f0b5ea083d729bb7de46d7a3`. The class is `[NotInParallel("Headed")]` (`tests/Antiphon.Herdr.Tests/HerdrPaneDisposalGuardedLiveTests.cs:13-14`). `CLAUDE_CONFIG_DIR` is removed from a child `start.Environment` (`:136`). There is no process-wide assignment, so the `ClaudeConfigDirEnv` group is not required. |

### Ten OPEN cards to do next

1. CARD-1963. The release gate still refuses exit 8 and a zero-executed chunk (`scripts/lib/Antiphon.Nightly/ReleaseAuthority.cs:1134`). A clean Windows run of listed platform skips could not be published. Small.
2. CARD-2012. `AgentTasks.RequestedModelAlias` is still an unindexed nullable column (`server/Infrastructure/Data/AppDbContext.cs:2663`). The alias-history lookup has no partial index. Small.
3. CARD-2206. The database still does not record the release that last ran. `docs/release-gates.md` and `docs/release-notes/2026-12-01-semantic-versions.md` still name this card as the missing refusal. Medium.
4. CARD-2018. An unresolved retirement throws `TempRetirementUnresolved` plus the state only (`scripts/lib/Antiphon.Nightly/Server2RollingDeploy.cs:1207-1212`). No operation id and no Close command. Small.
5. CARD-1980. Gate 6 and phase 3 still list `public` tables only (`scripts/cutover-postgres-server2.ps1:807`). Zero sequences still print `PHASE 3 match: sequences` (`:707`). The statement timeout at `:766` is the part already done. Medium.
6. CARD-1959. A relative `HistoryPath` is refused at bind (`src/Antiphon.SessionRunner/HostLoadStoragePath.cs:11`). The application-directory refusal, the symlink walk, and the four witnesses are still absent. Medium.
7. CARD-2115. `C665_EmptyUnlistedJunctionTargetSurvivesRemoval` is still a platform skip (`tests/expected-platform-skips.json:332`), not a named suite exclusion, and the three credentialed live tests are still unexecuted outcomes. Medium.
8. CARD-2048. The Windows `attempt-before-write` failure still has no Windows proof run on master. The product and the test were byte-identical with the rc tip when the card was filed. Medium. Windows.
9. CARD-2095. The file-deleting sweep was removed after two failed reviews. The shared-claim redesign (persisted purge state, a holder scan that can see consumers, retain on uncertainty) is not on master. Large. Operator.
10. CARD-2272. The operator asked the pipeline Review step to dogfood the review engine. The five points (branch-diff subject, missed-defect `eval_case`, specialist nodes, shadow A/B, metrics) are not landed. The card's first step is an Investigate. Large.

### Table

| Card | Imp | Verdict | Evidence and remainder | Worth | Size | Needs |
|---|---|---|---|---|---|---|
| CARD-1959 | Normal | OPEN | Point 7 is done: a nonempty relative `HistoryPath` throws `host_load_history_path_requires_absolute_directory` (`src/Antiphon.SessionRunner/HostLoadStoragePath.cs:11`). Rest: application-directory refusal, no-follow symlink check, production-factory worker witness, scrub property witness, diagnostics lock measure, and a `CancellationToken` on the class timeout. | yes | medium | |
| CARD-1962 | Normal | OPEN | `docs/docker-stack.md:928` still says `failure-reason` is `proof`, `protocol`, `git` or `other`. `Live_scratch_refuses_a_bad_name_or_reparse_point` (`tests/Antiphon.Tests/Scripts/VolumeRetirementHostProofTests.cs:244`) still calls the helper directly. Rest: the token-list sentence and a post-`CreateDirectory` symlink witness. | yes | small | |
| CARD-1963 | Normal | OPEN | `scripts/lib/release-authority.ps1` is gone. `ReleaseAuthority.cs:1134` still adds `chunk-zero-executed` when executed is 0, and the gate still requires a passing row. No expected-platform-skip admission. The optional "do not dispatch a skip-only chunk" slice is also absent. | yes | small | |
| CARD-1965 | Normal | OPEN | AV-1 and AV-3 are in the C# port: `IsChunkId` requires `chunkId.Length == m.Length` (`scripts/lib/Antiphon.Nightly/RcBoundary.cs:370-375`) and one `Layers` plus `LaneSuites` list feeds `IsBoundary` (`:88-97`). AD-5 is moot because `rc-boundary.ps1` is gone. Rest: no test stubs an illegal id into the `boundary-pack: chunk id length` throw (`NightlyTestsPlan.cs:400`), and the CP-8 driver-build plan row is not a standing plan rule. | yes | small | |
| CARD-1967 | Normal | DONE | See the close table. StrictTrx and the reason-text note are the other gate and the plan's identity join, not extra work. Native Windows execution of C1210 is explicitly not this card. | | | |
| CARD-1970 | Normal | OPEN | The ask is a read-only count of null-UUID transcript duplicates on the desktop Postgres before any fix. No investigation document with those counts is in this tree. This runner must not query production and must not print transcript text. | yes | small | operator |
| CARD-1971 | Normal | OPEN | `tests/Antiphon.Tests/Scripts/ReleaseImpactScriptTests.cs` covers dynamic, missing, parse, ambiguous, outside and budget unresolved reasons, including `Join-Path '../../../outside.ps1'`. Rest: the literal `scripts/../fixture/scripts/real.ps1` path edge versus declaration-relative `../real.ps1` recording unresolved and no edge. | yes | medium | |
| CARD-1980 | Normal | OPEN | The statement-timeout bound is in (`scripts/cutover-postgres-server2.ps1:766` and `:788`). Rest: gate 6 and phase 3 still select `n.nspname = 'public'` (`:726`, `:807`), so `hangfire` is invisible, and an empty sequence list still prints `PHASE 3 match: sequences` (`:707`). | yes | medium | |
| CARD-1982 | Normal | OPEN | `Get-CutoverSessionOptions` pins TimeZone UTC, `extra_float_digits=1`, `bytea_output=hex`, `IntervalStyle=postgres` and DateStyle ISO (`scripts/cutover-postgres-server2.ps1:591-594`) and `Invoke-CutoverPsqlOutcome` uses it (`:604`). Commit `b1523e46c1b607af24fcc8598ce35ef1de098d69`. Rest: no test shows the gate refusing `extra_float_digits=0`. | yes | small | |
| CARD-1983 | Normal | OPEN | A compose-only selector was not found. The card's witness (a one-line compose diff selects only the classes that read that key, and a code diff in the same area stays wide) is absent. Fail-closed on an unresolved mapping is the constraint to keep. | yes | medium | |
| CARD-1988 | Normal | OPEN | `docker-compose.server2-postgres.yml:7-8` is still PostgreSQL 16.14, digest-pinned `postgres:16@sha256:95206741...`. The card says not to start until production on 16.14 is stable. | yes | large | operator |
| CARD-1990 | Normal | OPEN | `C1025_Preflight_is_fresh_for_each_entry` is still the named method (`tests/Antiphon.Tests/Scripts/HostJqPrerequisiteScriptTests.cs`). It is on the Linux-only roster. Rest: no p95 over 10 server2 runs, and no isolated copy that fits the wide lane without raising the 30 s deadline. | yes | small | |
| CARD-1992 | Normal | OPEN | The card's own measurement says unbundle alone exceeds 8,000 ms and `ANTIPHON_RETIRE_CONTROL_WINDOW_MS` must not be raised. The host-fence decision that would let unbundle share the window is not recorded. | yes | small | operator |
| CARD-1997 | Normal | OPEN | `scripts/c1008-retirement.sh` still fails Close with `JournalUnknown` (`c1609_close_fail JournalUnknown` near `:1314`). A superseded PartialRefused whose volumes a later operation removed is not accepted, and the docs do not name the receipt.json digest for that case. | yes | medium | |
| CARD-1998 | Normal | OPEN | No "never wrote its own text" grace string was found in the FakeGrok or E2E fixtures. `tests/Antiphon.E2E/Fixtures/LandDeliveryFixture.Dispatch.cs:163` is a different 120 s quiet window. Rest: measure the turn-end grace, then make FakeGrok write its text or fit the receipt wait to about 2x p95. Do not change a production grace. | yes | small | Windows |
| CARD-1999 | Normal | OPEN | The CP-4 class split, per-container CPU spreading, and peak-RSS logging of compiler servers are not in the checkpoint or grant code this pass opened. The two gitignored leftovers are host files, not a product change. | yes | medium | |
| CARD-2002 | Normal | OPEN | `dotnet-sdk-empty` stays `DefaultEnabled: false` (`src/Antiphon.SessionRunner/RunnerTempSweep.cs:143-144`). No aslot sweep family, no aggregated disabled-row report, and no empty-dir recheck before enable. The `/tmp/aslot-` lease in `scripts/lib/LeaseTempDirectory.cs` is the landed CARD-1981 lease, not this sweep. | yes | medium | |
| CARD-2011 | Normal | OPEN | `chunk-aborted` is absent from `*.cs` and `*.ps1`. A throw between the native run and the verdict still records no chunk revision. The suite-level shadow AND, the executed wiring witness, and the scalar-bool port notes are also absent. | yes | medium | |
| CARD-2012 | Normal | OPEN | `RequestedModelAlias` is `varchar(80)` nullable (`server/Infrastructure/Data/AppDbContext.cs:2663`). No `HasIndex` on `AgentTasks.AgentId` and no partial index `WHERE RequestedModelAlias IS NOT NULL`. `HasIndex(p => p.AgentId)` at `:364` is another entity. | yes | small | |
| CARD-2017 | Normal | OPEN | Nothing closes a PartialRefused journal when a later operation retires its volumes, and deploy-temp does not print the open operation id with the Close command. Depends on CARD-1997 for the Close that would make automatic closure possible. | yes | medium | |
| CARD-2018 | Normal | OPEN | `Server2RollingDeploy.cs:1207` and `:1212` throw `TempRetirementUnresolved ` plus the state. The message has no operation id, age, or `retire-runner-volumes.ps1 -Close` command. | yes | small | |
| CARD-2019 | Normal | OPEN | No relaunch watermark. Alias history still never expires, so a row relaunched without an alias stays ineligible for warm reuse. | yes | small | |
| CARD-2020 | Normal | OPEN | The FT-5 plan still claims unfiltered lands run `committed_index_matches_the_builder`. Unfiltered land verification does not run that check, and the plan does not say the post-land regeneration is the only backstop. | yes | small | |
| CARD-2023 | Normal | OPEN | Land-time index regeneration children are still not recorded with the land-child observer and `ChildProcessId`, and they do not receive the CARD-1981 lease `TMPDIR`. | yes | medium | |
| CARD-2024 | Normal | OPEN | A later land refusal still names only the last commit's conflict paths. Regenerated index hunks from earlier commits in the same rebase are not carried. | yes | small | |
| CARD-2025 | Normal | OPEN | `ObserveContainmentAsync` still uses `git cherry`. A sibling whose only difference is a regenerated index hunk is still reported absent. No witness excludes that path. | yes | small | |
| CARD-2028 | Normal | OPEN | `DescribeBuild` still compares `ProductVersion` and, when a path is set, hashes the assembly (`tests/Antiphon.SessionRunner.Tests/C1022BackendLaunchTests.cs`). The hash landed in `c49a1ac7eb548f600224748f875fc8ec13d70b24`. Rest: two `1.0.0+unknown` stamps still compare equal before that hash. The card asked for hash or MVID instead of the informational version. | no | small | Windows |
| CARD-2029 | Normal | OPEN | `start-windows-phone-home-runner.ps1 -NoBuild` still runs the exe on disk. No warning or override when the stamp is `unknown`. | yes | small | Windows |
| CARD-2030 | Normal | OPEN | `SourceRevisionStampContractTests` is still a textual witness. A quoted `dotnet publish`, a `# -p:SourceRevisionId` comment, and a whole-file `Contains` of a splatted `dotnet @` still satisfy it. No PowerShell AST parse. | yes | small | |
| CARD-2035 | Normal | DONE | See the close table. | | | |
| CARD-2036 | Normal | OPEN | A pre-FT-2 server still rejects `docs-skip-target-manifest` via `HasVerification`, so a land between Verified and PublicationConfirmed is `landing_transition_refused` after rollback. The rollback runbook does not say to roll back only when no land sits in that gap. | yes | small | |
| CARD-2038 | Normal | DONE | See the close table. | | | |
| CARD-2041 | Normal | OPEN | `docs/docker-stack.md` retirement Close text still says a finished lifecycle. It does not say `complete==true` with every child joined, nor that the owner check is what proves liveness. | yes | small | |
| CARD-2042 | Normal | DONE | See the close table. The audit-diagnosis case `("free-text", "password x", false)` in `Server2RollingWitnessTests.cs` is a different filter and is not this proof. | | | |
| CARD-2048 | Normal | OPEN | No Windows rerun of `SessionQueueReceiptPlumbingTests` `attempt-before-write` with `PTY_DIAGNOSTIC` and the row status is recorded on master. The arm is ConPTY-only and skips on Linux. | yes | medium | Windows |
| CARD-2059 | Normal | OPEN | `RcAdmission.Read` still verifies a retained anchor without a platform field, so a platformless Full proof can be eligible from the envelope's Windows label. The proof-platform binding was left for S6d and is not on master. | yes | medium | Windows |
| CARD-2088 | Normal | OPEN | The 20 loaded-Linux and 20 native-Windows samples of `CheckpointWarmBuildTests.overlapping_build_keeps_first_rows_partition` are not in `docs/investigations`. The watchdog budgets are not set from those p95 figures. | yes | small | Windows |
| CARD-2091 | Normal | OPEN | The 20-sample cold-first-launch timing behind the 16 s placement cutoff is not recorded for server2 or the desktop. The cutoff stays the eight-trial figure from CARD-2080. | yes | small | Windows |
| CARD-2092 | Normal | OPEN | `verification_custody_identity_mismatch` exists, but no test executes the local `/recover-dead-host` route, sends a mismatched generation, or deterministically rechecks under the row lock. The equivalent-mutant note and the three positive controls are also pending. | yes | medium | |
| CARD-2095 | Normal | OPEN | The sweep was removed. Master has no shared claim with writers and reactivation, no persisted purge state before the move, and no production-scanner test of a retained live tree plus an eligible unheld tree. | yes | large | operator |
| CARD-2111 | Normal | OPEN | `C665_EmptyUnlistedJunctionTargetSurvivesRemoval` still exists (`tests/Antiphon.Tests/Infrastructure/WorktreeGuardedCleanupTests.cs:446`) and is listed in `tests/expected-platform-skips.json:332`. That is a platform skip, not the card's product-versus-fixture decision or a justified suite exclusion. `coverageComplete` stays false while it skips. | yes | medium | Windows |
| CARD-2114 | Normal | OPEN | Live ETA eligibility still accepts an in-flight record before platform and scope are written. Automatic baseline selection can still rank a Linux diagnostic run ahead of an older Windows Full. A custom timing root whose name starts with `timing-` is still treated as a run id. | yes | medium | |
| CARD-2115 | Normal | OPEN | The three credentialed tests (`ReviewLiveGitHubTests` real PR, the poll pass, and `ClaudeCliLiveTests` Haiku) are not named RC suite exclusions with an owner and a reason. C665 must stay required until CARD-2111 decides it. | yes | medium | |
| CARD-2116 | Normal | OPEN | The five Blocked branch tips (ad2981cf, 11268aff, 1658d145, 3558c978, 7f6ea695) were not compared with `git log origin/master..origin/<branch>` this pass. No attention item fires for a Blocked task with no live session and no reply for 24 h. | yes | medium | |
| CARD-2124 | Normal | OPEN | `owner_selector_tokens_each_name_a_real_test_call_site` now lives at `tests/Antiphon.Tests.Invariants/AdditiveMigrationRuleWitnessTests.cs:71`. The per-token reparse was not shown removed, and the method was not re-timed toward 1.5 s. | yes | small | |
| CARD-2128 | Normal | OPEN | `ReviewService.DecideAsync` still replaces `summary` on a gate decision. Run detail still downloads every execution's full summary. `Down` of `20261128054109_AddReviewNodeExecutionWarnings` still throws unconditionally. | yes | medium | |
| CARD-2139 | Normal | OPEN | The five round-5 mutants were not executed. The busy-delivery producer witness, the rest of the 228 impacted classes, native Windows, the 18 SourceLanding controls, the clean CP-9/11/12 rerun, and the resolve-route HTTP cases are all still pending. | yes | large | Windows |
| CARD-2206 | Normal | OPEN | No stored last-release stamp and no startup refusal of a too-old major. The release note says this card is the contract until it lands. | yes | medium | |
| CARD-2215 | Normal | OPEN | `@org/team` CODEOWNERS entries are not expanded through the GitHub teams API. `ReviewService` still falls back to `Review:Viewers`. Repo-team, admin, and requested-reviewer fallbacks, and the token-refused acceptance case, are absent. | yes | medium | |
| CARD-2216 | Normal | OPEN | Analyzers are not run on a runner. SARIF ingestion exists. The analyse label, toolchain detection, and time budget are absent. The custom command node they need is a separate issue. | yes | large | |
| CARD-2247 | Normal | OPEN | `docs/ops-http.md:67` and `:79`, and `server/Bundles/board-api.md:13`, still say pass `--kind Codex` while Claude is held. An explicit Grok worker is supported and the wording does not say so. | yes | small | |
| CARD-2272 | Normal | OPEN | Commits that name the card are investigation and corpus notes, not the five-point dogfood. No pipeline Review runs the engine on a branch diff, and a defect found after Clean does not become an `eval_case` by itself. | yes | large | |
| CARD-2292 | Normal | OPEN | The card's own updates park the arm, the input fence, and the attributable-receipt rule after repeated review rounds. Master keeps today's Start and refresh behaviour. The recommended next step is a Plan around one compare-and-swap reservation, after a headed capture of the real `/remote-control` handoff. | yes | large | operator |
| CARD-2306 | Normal | OPEN | A claimed webhook callback can still read the live PR and review the replacement head before that head's deadline (`ReviewPoller.TriggerEvents`). The revalidate-after-gate witness is absent. The card waits on the debounce redesign, which CARD-2317 parked. | yes | medium | |
| CARD-2307 | Normal | OPEN | The Kafka offset is still committed when the dispatcher returns, and the accepted debounce deadline still lives in memory. The first rejected record on a partition can still disappear on restart under `Latest`. Decide among the three recovery options in a Plan with CARD-2317. | yes | medium | |
| CARD-2317 | Normal | OPEN | The in-memory debounce workers are still the implementation. The persisted `review_pending_refresh` row and the single sweeper were parked after about ten review rounds and are not on master. | yes | large | operator |
| CARD-2318 | Normal | OPEN | S1 and S7 were parked by the orchestrator; the other slices (receipt total, HTTP refusal, lease ownership, paid-attempt recovery, cache acceptance) are still the master behaviour the investigation named. Do not land the parked branches. | yes | large | |
| CARD-2394 | Normal | DONE | See the close table. | | | |
| CARD-2447 | Normal | OPEN | No `Missed` or `IgnoredAtMerge` learn kind exists under `server/Application/Review/Learn`. A human thread import and a merge of an open finding still write no learn signal. Storybook is still the only place those outcomes appear. | yes | medium | |
| CARD-2521 | Normal | OPEN | `CodexRealCliStubProxyCanaryTests.Exec_turn` still expects the helper-binary warning 0.177.4 stopped printing. `CodexCommandLengthSessionTests` still asserts no stub-port process immediately after `KillAsync` and ignores `ANTIPHON_CODEX_EXE`. The Windows land-graph pass budget is not 216 s. | yes | small | Windows |
| CARD-2529 | Normal | OPEN | Approval can still succeed when only a shadow group ran. A new head during intake still advances the round. Finish, reconcile, fix-verify and thread verdicts do not share one reviewed-iteration method. Item 1 needs the operator's simple-change decision before code. | yes | medium | operator |
| CARD-2621 | Normal | OPEN | `skip_host_ineligible` is still a receipt refusal (`tools/Antiphon.Checkpoints/Report/ReceiptQualification.cs:116`). Nobody has decided whether a host-ineligible skip should stay invalid or be recorded as eligible. | yes | small | operator |
| CARD-0609 | Low | DONE | See the close table. | | | |
| CARD-0619 | Low | OPEN | A dispatch provisioning failure still surfaces the generic validation message. `ValidationException.Errors` are not flattened into the operator-visible reason, so the refused selector is not in that text. | yes | small | |
| CARD-0621 | Low | OPEN | No single roster names the verbatim phrases in `server/Bundles/*.md` that tests pin. An editor can still delete a pinned sentence and find out from the suite. | yes | small | |
| CARD-0622 | Low | OPEN | `C499_V29_DetailProjectsProgressEvidence` is still in `RepairSourceSettlementTests` with the same 90 s class of budget as its neighbours. It was not re-run under load. The card's own note is that it passes alone. | no | small | |
| CARD-0624 | Low | OPEN | `C499_V17_TwoWorktreeIncidentSucceedsWithRepairSourceEvidence` is still `[Timeout(90_000)]` (`tests/Antiphon.Tests/Application/RepairSourceSettlementTests.cs:26-27`). It was not widened to 180 s and the work was not made faster. | yes | small | |
| CARD-0625 | Low | OPEN | `drafts agent fields from a description before creating` is still `client/src/features/agents/AgentsPage.test.tsx:686`. No stabilization is on that test. It was not re-run here. | yes | small | |
| CARD-0789 | Low | OPEN | A client-build checkpoint row can still start while a sibling client-test row is installing packages. There is no shared install barrier and no `npm ci` at the start of a client-build row. | yes | small | |
| CARD-0797 | Low | OPEN | `decision_question_busy` does not exist. A lock-contention 409 and a genuinely answered question still share `decision_question_stale`. | yes | small | |
| CARD-0803 | Low | OPEN | The commit-on-settle Inherit label still reads `editingProject?.effectiveCommitOnSettle` (`client/src/features/settings/ProjectConfig.tsx:554`). The workspace control beside it was fixed to the global default. This one was not. | yes | small | |
| CARD-0840 | Low | OPEN | `BaselineComparer` still checks out under `Path.GetTempPath()/antiphon-checkpoints-baseline/<runId>`. The empty run-id parent is not removed, and the usage gate still counts only registered roots. | yes | small | |
| CARD-0854 | Low | OPEN | A date-less `try again at 3:00 PM` still returns `ResetParse.Invalid("malformed dated reset")` (`server/Application/Services/UsageLimitWallParser.cs:270` and `:286`). The hold stays the 6 h estimate. The card asks for a real capture before a parser change. | yes | small | |
| CARD-0916 | Low | OPEN | The net9-offline image row still pins `RuntimeFrameworkVersion` and does not add a `global.json` or a net10.0 offline sub-check (`docker/session-runner-grok/verify-codex-image.sh`). | yes | small | |
| CARD-0920 | Low | OPEN | Prune preview can still refuse a cold marker with `CacheRecoveryInvalid` (`scripts/c590-remote.sh` around the preview marker read). `c849_require_ready` returns `CacheFullSeedRequired` for prune itself. No test presents a cold marker to preview. | yes | small | |
| CARD-0921 | Low | OPEN | Empty and symlink marker diagnoses (`CacheSeedMarkerInvalid`, dangling-link refusal, prune-before-preview) have no labelled assertion, and `docs/docker-stack.md` does not record the new codes. | yes | small | |
| CARD-0928 | Low | OPEN | `C912_Cold_marker_has_distinct_validation_and_full_context_refusal` still loops context labels that never reach the call. The real caller-to-`c849_require_ready` mapping is not asserted from source. | yes | small | |
| CARD-0929 | Low | OPEN | The cache seed marker is still created as host user `mc` with mode 0600. It is not root-owned and has no root-only integrity binding. | no | small | operator |
| CARD-1022 | Low | OPEN | `InboxConhost = 0` is still the enum (`src/Antiphon.SessionRunner.Contracts/PtyBackend.cs:11` and `src/Antiphon.Agents.Pty/PtyBackend.cs`). Commits that name the card record witnesses, not removal. The operator decision to remove it stands. | yes | large | Windows |
| CARD-1078 | Low | OPEN | The deferred inert-observation matrix (38/38/38), the F-families, and the caller-owned Windows rows are not in the shipped CARD-1029 set. The 211 primary positive controls stay paused. | no | large | Windows |
| CARD-1084 | Low | OPEN | The CARD-0811 retrospective trigger still requires a Clean Review of a landed change. A Critical audit-found design gap with no reviewed land does not get the companion, and the "named on an older card" check is absent. | yes | small | |
| CARD-1227 | Low | OPEN | Phone-home catch-up still re-reads the session list and transcripts. A transcript-bind or transcript-fault published during an outage is not replayed from a runner ring. | yes | medium | |
| CARD-1460 | Low | OPEN | CARD-0105 CP-6 Playwright is still owed on the Windows desktop. The touch-emulated long-press test and the single-guard touchcancel and primary-button tests are absent. | yes | small | Windows |
| CARD-1487 | Low | OPEN | The action-row witness, the authorization bit on the candidate key, the sweep overlap lock, and a batched first prune are not in the retention sweep. Removed rows for completed retirements are still written every day. | yes | medium | |
| CARD-1824 | Low | OPEN | The owed `pg_stat` seq-scan and `DISCARD ALL` counts, and the CARD-1349 Windows Full qualification id, are not recorded. This pass did not query the desktop database. | yes | small | operator |
| CARD-1879 | Low | OPEN | `ClaudeDialogActions.IsUnsafeDeleteApproval` still returns false when the warning box lacks `rm -rf`. No test isolates removal of that `Contains` check. | yes | small | |
| CARD-1895 | Low | OPEN | Slot-aware pruning under a free-space threshold is not implemented. The card says to revisit only when the server2 root volume is under 100 GB free, and it parks the earlier delete-at-task-end design. | no | large | operator |
| CARD-1946 | Low | OPEN | `EfProductionClockQueryTests` still binds four production methods. The fifteen other audited hoists (dispatcher notification, pump lines, channel reply, specialist, terminal seat release) are not called by the witness. | yes | medium | |
| CARD-1952 | Low | OPEN | `deploy-temp` can still drain and cache-seed before the shell refuses an invalid `stack.temp.env`. `redeploy-old` validates inside the shell first. No test pins refusal-before-drain. | yes | small | |
| CARD-1966 | Low | OPEN | Parked rows past the loaded attention page still count as Broken. The census has no parked Critical split, so a channel-bound Critical row on a later page shows as Broken. | yes | small | |
| CARD-1973 | Low | OPEN | `ApplicationPostgresConnection.SuppressJit` still treats a `--` after an argument-taking option as end-of-options. `-d -- -c jit=on` can be rewritten into a string PostgreSQL rejects. No throwaway-container witness keeps the original or places `-c jit=off` correctly. | yes | small | |
| CARD-1977 | Low | OPEN | The reflection classifier in `tests/Antiphon.Tests/Scripts/ReleaseImpactProjectGraph.cs` still flags a short receiver under `using System.Reflection` and any uninvoked identifier under a reflective static using. Both over-select. The false-positive witnesses are absent. | yes | medium | |
| CARD-1993 | Low | DONE | See the close table. | | | |
| CARD-2003 | Low | OPEN | No guard requires `[NativeLinuxOnly]` attribute text to equal the policy reason. `HostLoadCounterCache.Canonical` is still the static forwarder the fixture uses. | yes | small | |
| CARD-2007 | Low | OPEN | Parallel Windows rc lanes are not designed. The operator parked this on 2026-11-20. The four open questions (headroom, isolation, why the one-slot limit exists, failure attribution) are unanswered. | no | large | Windows |
| CARD-2223 | Low | OPEN | `tools/Antiphon.Checkpoints/Manifest/ManifestLoader.LoadYaml` still loads plan YAML with YamlDotNet and does not use the server `SafeYaml` alias budgets. A self-referential alias can still overflow that process. | yes | small | |
| CARD-2288 | Low | OPEN | An accepted cardless Start prompt is still not written as a durable input record with the generation reservation. A crash before the worker persists it loses the prompt. CARD-2292's parked redesign does not land this either. | yes | medium | |
| CARD-2380 | Low | OPEN | The warm-parity witness is a test only. `.github/workflows/rc-checkpoint-parity.yml` and `scripts/c2378-parity-verify.ps1` are not on master. Producer TRX and report.json digests are not captured in the same checkpoint step the verifier parses. | no | medium | |
| CARD-2415 | Low | OPEN | `ShadowFinding` still has no facts or worth fields, and verify still scores collate candidates only. A non-posting shadow verify is not stored on the collate JSON. Slice A's counts stay on CARD-2373. | yes | medium | |

## Not done, noted

The 79 UNSURE rows from passes 1 and 2 (CARD-1751 first, then the Normal list through CARD-0898) were not reopened. No product fix: this pass is a census.
