# Old backlog census (2026-12-26)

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

