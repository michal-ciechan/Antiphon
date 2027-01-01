# 24 old cards on 2026-12-28

| Card | Verdict | Proof |
|---|---|---|
| CARD-0789 | REPAIR | The original two command rows are still independent. The test command installs missing packages and the build command immediately uses them. |
| CARD-0790 | CLOSE (not worth it) | The 12-bullet reminder still follows the six-bullet guidance. The length gate bounds delivery and falls back to the raw report. |
| CARD-0792 | REPAIR | The class moved to Server.Git and still spawns real Git outside the assembly's Git limiter and roster. |
| CARD-0794 | PENDING | The Codex test now uses a controlled clock and snapshot barrier. The PTY test now uses the platform shell and awaits the owned host's exit. |
| CARD-0797 | CLOSE (not worth it) | A PostgreSQL NOWAIT conflict and a stale answer still share a 409 code. The contended check refuses without accepting an answer. |
| CARD-0798 | CLOSE (settled) | Vitest, client lint and nightly share a content-based ESLint cache. Uncached files still get linted and any warning fails the gate. |
| CARD-0799 | WINDOWS | Board E2E still starts and disposes a fresh app, runner and Postgres per test. The current Windows fixture share of the run needs phase timings. |
| CARD-0803 | REPAIR | A project override opposite the global value makes the Inherit option advertise the wrong value. |
| CARD-0809 | REPAIR | A live prep push still fences the land lease. Dispatch now distinguishes a running child, while land can still record “owner unknown.” |
| CARD-0812 | DECIDE | Secondary-repository admission landed. The card's operator park and live markdown-package acceptance remain. |
| CARD-0815 | CLOSE (not worth it) | The September full-run timeout was in a retired one-shot usage harness. The caller reports a completed 410-group Windows release at 7501a32432. |
| CARD-0818 | REPAIR | Either gated append can leave disposal queued behind an unreleased test gate on timeout or assertion failure. |
| CARD-0825 | REPAIR | Checkpoint test children still inherit ambient bind URLs and runner settings. The direct row clears only its phase metadata prefix. |
| CARD-0828 | PENDING | Both methods now own and join executor lifetime. There is a forced-abort fixture witness for the original leak. |
| CARD-0829 | REPAIR | Failed adoption can still signal an unproven host PID. After a container recreate that PID can belong to another process. |
| CARD-0830 | CLOSE (settled) | Unit 20 removed the usage observer and its unbounded child-wait path. Its roster producer survives. |
| CARD-0831 | CLOSE (settled) | Retirement requires audited publication proof and a Ready receipt. The default path refuses unpublished work before volume removal. |
| CARD-0832 | PENDING | CARD-2449 maps completed Codex command items into paired runner `ToolCall` and `ToolResult` rows carrying command, output and failure status. |
| CARD-0834 | CLOSE (not worth it) | Non-descending tips still refuse by design. Fresh dispatch at the required base or ordinary land is the supported workflow. |
| CARD-0836 | CLOSE (settled) | The scheduler includes the in-flight build in `WhenAny` and repicks when that build finishes. |
| CARD-0837 | REPAIR | Ordinary settlement can still succeed at a partial push. Detached and sequencer refusals still fall through to no-progress when origin is missing or at the baseline. |
| CARD-0838 | WINDOWS | The historical Git-exit assertion is gone and the shared-scope method later passed on Windows. Verify both on the completed cut. |
| CARD-0839 | CLOSE (settled) | The rewritten row captures Git source and sets the explicit child working directory from the same repository. |
| CARD-0840 | CLOSE (not worth it) | The empty run parent still survives leaf removal. The retired usage observer no longer reports zero residue. |

Base `315279fc6c75b66609f9a1fe7ca607a94891605f`. Read all 24 public board descriptions with `scripts/antiphon card get CARD-nnnn --board Antiphon`. The Windows aggregate was supplied by the caller. PENDING-VERIFICATION

**0789.** CP-13 and CP-14 remain in `docs/superpowers/plans/2026-09-07-card-0417-channel-reply-conciseness-plan.md:1097–1098`. `ClientChecks.cs:303–315` installs on a missing tree. `client/package.json:9` directly invokes TSC and Vite, and `RunScheduler.cs:875–906` has no dependency edge for these command rows. Card transcript 8b5bba6f records exit 127 on a fresh checkout and exit 0 on the rerun after CP-13 installed.

**0790.** Contract v5 `2d61d1358a` kept six and checks length first at `server/Bundles/output-distiller.md:15–18`. The 12 ceiling still appears at line 38, in `OutputDistillation.cs:43–44,88` and in `DelegationReportFormatter.cs:696`. The card predicts which instruction wins, with no current window attributing a rejection to that reminder. Closing leaves the inconsistent prompt and no dedicated measurement of its effect on fallback rate.

**0792.** `a78f13d0ddc11bcec8bd83991d9c057a0021da47` moved `GitServiceTests`. Its declaration at `tests/Antiphon.Server.Git.Tests/Infrastructure/GitServiceTests.cs:12–14` has no limiter. Its fixture launches real Git at lines 230–266. The assembly's Git roster is `ServerGitProcessSpawnLimitTests.cs:36–49`. The uncapped launches add contention on loaded qualification workers. The card recorded no failure attributed to this class.

**0794.** `c345371e2aa0ed5c127b27f71d3199a29421122f` replaces the 20 ms race in `RunnerCodexAdapterReadyTests.cs:43–111`. `d72aa0a440e74177f4abf37475b3f6e988f44c89` selects the platform shell in `RunnerMultilinePromptDeliveryTests.cs:82–88`. Lines 101–108 await teardown and assert the host is gone. PENDING-0794

**0797.** `AgentTaskDecisionQuestionStore.cs:14–24,50–57` and `AgentTaskDecisionQuestionService.cs:28–42,61–78` map lock contention and stale state to the same code. The card's 96/100 refusals were from its stress test. It records no failed user decision. Closing leaves callers without a distinct automatic retry signal for contention.

**0798.** `3fba88f9e4ddd9314b7738d2280b969e3ed79b96` switched `client/src/lint.gate.test.ts:19–32` to the gate's content strategy and path. `234ea5058ad68a9e6d7a600df3fb42f3c5d7d67f` keeps the install and cache across nightly runs. `NightlyTests.cs:396–429,455–468` invalidates on reinstall and uses the shared cache. The 57.859 s and 86.489 s cited by the card were uncached historical cases.

**0799.** Look up phase timings for `BoardE2ETests.Board_user_can_create_board_create_card_and_open_card_modal` and `BoardE2ETests.Board_user_can_drag_card_between_columns_and_reload_persists_move` on 7501a32432. `BoardE2ETests.cs:34–50` still initializes a per-test app. `AntiphonAppFixture.cs:107–149,293–320` has initialize and dispose spans. The card measures 944.6 s between bodies in a mixed Linux run and 239.8 summed container-start seconds. The [Windows run analysis](2026-12-28-release-run-in-half-the-time.md#1-where-the-ten-hours-go) records 130 minutes across 81 E2E groups and lacks phase attribution.

**0803.** `ProjectService.cs:546–548` computes effective commit behavior as override-or-global, and `client/src/features/settings/ProjectConfig.tsx:550–555` uses that value for the inherit label. With global off and an on override the user sees “Inherit (on)” although selecting it will inherit off. The neighboring workspace picker reads a separate global value at lines 568–572.

**0809.** `RemoteWorkspaceService.cs:142–148` issues a tagged push without a lease in the desktop-checkout branch. `LandingGit.cs:475` journals the owned mutation and `RepositoryMutationLease.cs:110–126` fences the lease. Commit `4f106d37984dc934ea2e15ade7254e11ad9ec532` addresses orphan recovery, and the live-child dispatch text now says wait at lines 183–195. `AgentTaskLandService.cs:1934–1983` still derives land's note from the owner slot. The card records three short holds and one unnecessary Debug dispatch.

**0812.** `2cad7db724801e61a9c1c6ec98182777e6ae515c` adds named mirrors. `RunnerWorkspaceService.cs:161,488–502` selects the repository from the request and `RunnerWorkspaceServiceTests.cs:224–245,330–368` covers clone routing and push admission. PENDING-0812 The card asks for live secondary-repository acceptance after an operator park. Windows lookup if reopened uses `RunnerWorkspaceServiceTests.Mirror_of_a_second_repository_clones_beside_the_primary_and_removes_through_its_own_checkout` and `Mirror_accepts_a_secondary_repository_when_push_dry_run_succeeds`.

**0815.** b172e455 run `20260929-132603-15d5` recorded 9,699 passes, 932 failures, 17 skips and a 190-minute timeout. The original CP-11/12 usage driver was removed in `3937ffdb7f4502c1b08bcb97c83e805fd4f10b55`. The caller's completed release aggregate covers the current grouped run. Earlier failure notes exist at that SHA, including [the connection-open failures](2026-12-28-why-missed-land-boundary-connection-open.md). Closing gives up the historical Windows TEMP observer comparison and its shared-DB diagnosis.

**0818.** `CheckpointExecutorLogTests.cs:20–46,243–262` has two waits whose release calls are later in the body. The sink ignores cancellation while gated. `ExecutorLogWriter.cs:82–101,127–165` drains disposal behind that append, so the revised writer and 60 s guard leave the old timeout path reachable. Windows review 953ac836 records a 30-minute CP-2 timeout. PENDING-0818

**0825.** `docker-compose.server2-runner.yml:51,74–76,107–111` supplies runner defaults. `ProcessDriver.cs:56–82` inherits the environment except requested prefixes and task-storage keys. `RunScheduler.cs:788–807` passes the row environment and `RowCommand.cs:37,234–256` adds only the phase prefix. `BuildSlot.cs:524–534` inherits except explicit overrides. Review d9b74136 records a child listening on the runner port. Individual fixtures can override settings, as `IsolatedSessionRunner.cs:157` does.

**0828.** `6a62c7d1056e57ef089200863dec398b94bf5f27` replaced both test bodies with scripted guards and an executor-owned cancellation/join in `CheckpointTaskOwnershipTests.cs:406–502` and `CheckpointTimingHarness.cs:164–197`. Incomplete work remains registered so teardown retains its root. PENDING-0828

**0829.** Compose persists the manifest directory on the tmp volume at `docker-compose.server2-runner.yml:108,126`. `ProcessLivenessProbe.cs:29–58` accepts a PID up to two minutes newer. An absent socket can time out in `PtyHostClient.cs:53–119` and reach the generic catch at `SessionRunnerRuntime.cs:2164–2177`. `Program.cs:154–160,245–252` registers and starts the runtime without a workspace gate, so that catch can signal the PID as a host without start identity at lines 2279–2300. The path was reconstructed from source and no process was signalled.

**0830.** `3937ffdb7f4502c1b08bcb97c83e805fd4f10b55` deleted `scripts/verify-checkpoint-temp-usage.ps1` and `scripts/lib/checkpoint-usage.ps1` after their plan rows completed. `docs/testing-and-build.md:2635–2641` records removal and the retained `CheckpointRoster`. The old TEMP sampling and progress transcript would need a port for future reuse.

**0831.** CARD-1609 replaced blind retirement, and `f6d8605bc81a596a1016ae0bdfd730ffd514abc8` moved the entry points to commands. `Server2RollingDeploy.cs:1495–1550` invokes host preview and requires Ready for proof apply. `scripts/c1008-retirement.sh:461–491` refuses unpublished work by default. `VolumeRetirementContentTests.cs:1314–1315` asserts refusal on an unpublished child and the [stored CP-6 reconstruction](2026-10-30-card-1609-s5-checkpoint-debug.md#assertion-failures) records a real two-commit refusal. Explicit listed-loss acceptance requires operator authorization.

**0832.** `bf0fe0bc642200c3d9287d81cd7c61ab2e6fcd2e` added the mapping in `CodexTranscriptNormalizer.cs:283–331`. `CodexTranscriptTailer.cs:389–416` publishes normalized parts with tool fields. PENDING-0832 The measured thread-item dialect is covered. Flat exec events remain outside the mapping.

**0834.** `RemoteWorkspaceService.cs:906–918,1110–1115` rejects the ancestry shape observed for task be011a4c. The [runner contract](../orchestration-loop.md#3-writing-a-brief) explicitly preserves dispatch ancestry and documents fresh dispatch at a selected start ref or ordinary land. Closing leaves the cost of redispatch and context transfer when a running task needs a different base.

**0836.** `678b5bcb31407b348c340d3f4f6dabb210238984` changed `RunScheduler.cs:286–305` to include the build in the wait set. Finishing a build clears its in-flight marker and re-enters admission even if the long-running sibling stays live. This removes the wait edge in historical run `20260930-031734-a7a1`. PENDING-0836

**0837.** Ordinary completion uses `inspectMirror: false` at `TaskCompletionProgressService.cs:132–136` and `RemoteWorkspaceService.cs:673–675`. When origin S is ahead of B, lines 1003–1007 skip mirror T and lines 1199–1216 confirm only S. For missing/S=B, `RunnerWorkspaceService.cs:645–655` returns `unknown` for detached or sequencer state, and lines 1024–1033,1075–1079,1213–1216 of the service map neither to a blocked result. `RunnerTaskSettlementTests.cs:939–964` pins `NoPushedProgress` for `not_on_branch` on the review path. The removal fallback still uses the dispatch base when no confirmed or pending SHA exists at `RemoteWorkspaceService.cs:1588–1593`.

**0838.** Look up `AgentTaskWorktreeLockOutcomeTests.C443_BusyRecipientGetsUnlandedSiblingWarning` (four variants) and `AgentTaskScopeOverlapCreateTests.a_shared_task_is_told_it_will_wait_behind_the_running_one`. The [November Windows rerun](2026-11-26-why-missed-group-93-shared-dispatch-cap.md) passed the latter. The optional third witness is `PinnedProfileLaunchSpecTests.T8_model_rule_one_flag_from_ModelId_or_the_profile_kind_tier_alias`, whose CARD-0783 repair is `dd38b1569a71ee2c72826f719e0c657ffa590900`. The removed TEMP observer's 989 failures were a separate older run with no controlled estimate of sampler interference.

**0839.** `3937ffdb7f4502c1b08bcb97c83e805fd4f10b55` removed the PowerShell build driver. `scripts/run-checkpoint.ps1:61–77` now delegates to `row`. In `RowCommand.cs:147–156,227–245` the same `repo` supplies receipt source and child working directory, forwarded by `RowRunner.cs:546–549` to `ProcessDriver.cs:222–230`. The historical cwd mismatch cannot split the receipt and build at this boundary.

**0840.** `BaselineComparer.cs:161–182,189–211` uses a run-specific temp parent and removes the checkout leaf only after ordinary completion. The card found 14 empty directories in its sandbox and 64 entries consuming 260 KB on server2-temp in September. Closing leaves empty-directory accumulation outside the checkpoint roots. Current disk impact is unmeasured.

## Not done, noted

- CARD-0829. Roughly 25–55 lines in `SessionRunnerRuntime.cs`, host identity code and an adoption witness. A runner recreate can kill an unrelated service.
- CARD-0837. Roughly 50–100 lines in `RemoteWorkspaceService.cs` and settlement tests. A caller can receive success at S and a subsequent land can omit T.
- CARD-0825. Roughly 25–50 lines in `RowRunner.cs`, `ProcessDriver.cs` and launch tests. A checkpoint can bind the runner port or inherit its settings.
- CARD-0818. Roughly 15–35 lines in `CheckpointExecutorLogTests.cs` and its lifetime witness. One expired gate can cost a qualification host its entire row and results.
- CARD-0789. Roughly 10–25 lines in client checkpoint commands and their fixture. Fresh-checkout verification can require one failed row and a manual rerun.
- CARD-0792. Roughly 4–8 lines in `GitServiceTests.cs` and `ServerGitProcessSpawnLimitTests.cs`. The class contributes uncapped Git children alongside the assembly lane.
- CARD-0803. Roughly 15–30 lines in `ProjectService.cs`, `ProjectDto.cs` and `ProjectConfig.tsx`. Users choosing Inherit can be shown the opposite of the value they are applying.
- CARD-0809. Roughly 20–40 lines in `AgentTaskLandService.cs`, the lease diagnostic and focused tests. A brief live push can cost an operator investigation into an apparent orphan.

## Decision

**0812.** Should the parked markdown-package live acceptance be commissioned now? Recommend leaving it parked until a secondary project needs live Worktree dispatch, since the single-repository defect is gone and the live run requires an operator decision.
