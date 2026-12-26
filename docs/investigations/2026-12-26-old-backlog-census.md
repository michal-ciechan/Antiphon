# Old backlog census (2026-12-26)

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

The other 269 in-scope backlog cards, starting at CARD-0673, were not read.
