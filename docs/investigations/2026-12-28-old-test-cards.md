# 26 old test cards on 2026-12-28

| Card | Verdict | Proof |
|---|---|---|
| CARD-0596 | CLOSE (not worth it) | Grok 1.0.41 returned zero project files untrusted and two in the trust control, both inside the Git root. Closing leaves the opt-in canary without a trust-aware fixture. |
| CARD-0605 | CLOSE (settled) | Linux launcher class 6/6. The `test-linux` profile explicitly owns it. |
| CARD-0618 | CLOSE (settled) | The original claim-and-rollback assertion passed 1/1. |
| CARD-0622 | CLOSE (not worth it) | 10/10, max 28.08 s against 90 s. Closing drops the old loaded-class timeout follow-up. |
| CARD-0623 | CLOSE (settled) | The exact TaskDetailBody assertion passed 1/1 in 359 ms. |
| CARD-0624 | CLOSE (not worth it) | 10/10, max 28.61 s against 90 s. Closing drops tracking of the original 91 s run. |
| CARD-0625 | CLOSE (not worth it) | 10/10, 2.24–5.84 s against 20 s. Closing drops tracking of the historical timeout. |
| CARD-0630 | CLOSE (settled) | The current producer, crash matrix and restoration witnesses passed 12/12 with one receipt per replay. |
| CARD-0637 | CLOSE (not worth it) | Three narrow transport fault witnesses are still missing. Existing send-gate and connection tests cover the ordinary path. |
| CARD-0639 | CLOSE (settled) | Five targeted cases passed. The recovery and queue-commit tripwires count the complete persisted `UserPrompt`. |
| CARD-0713 | CLOSE (settled) | 34 card-file cases and 19 CLI cases passed. Six native junction cases skipped on Linux. |
| CARD-0715 | CLOSE (settled) | Exact duplicate-directory case 1/1 with a fresh context and the first project’s ID in the conflict. |
| CARD-0733 | CLOSE (settled) | CARD-1864 shares the ordinary build across five of the original six cases. G065 still compiles its special shape. 7/7, including the cache-identity witness. |
| CARD-0745 | REPAIR | 135/135. Test-body span 146.14 s, including 120.95 case-seconds in the 122 cases with historical method names. |
| CARD-0751 | CLOSE (settled) | 180/180 over 10 executions of the two resilience classes at TUnit max parallelism 8. |
| CARD-0752 | WINDOWS | Native cancellation and killed-worker closure are still the decisive probes. |
| CARD-0756 | CLOSE (settled) | 8/8 Linux snapshots and the user-secrets witness after the fixture and host changes. |
| CARD-0763 | WINDOWS | Bounded Windows sharing retries landed. The native fresh-fixture repetition is the remaining evidence. |
| CARD-0764 | REPAIR | A single green baseline result still yields `INTRODUCED` for a red tip. |
| CARD-0769 | REPAIR | The Windows command row still builds the same `cmd.exe /d /s /c` ArgumentList as the historical false green. |
| CARD-0770 | REPAIR | A nonexistent relative run returned `HEARTBEAT run=?`, exit 75. |
| CARD-0773 | CLOSE (settled) | CARD-0810 serializes builds. Native output admission also waits for previous rows of the same project. The exact scheduler witnesses passed 2/2. |
| CARD-0774 | REPAIR | Run `20261228-165845-95f6` published timeout while its detached pipe holder was alive. Piped output closed 159.77 s after the starter exited. |
| CARD-0782 | WINDOWS | V28 now witnesses the dropped wakeup for the delivered note. C540 busy and queue-insert crash still require native results. |
| CARD-0783 | CLOSE (settled) | CARD-0796 restored runner-less desktop admission and strengthened all four assertions. Four Codex dispatch cases and the pinned-profile T8 case passed on Linux. |
| CARD-0787 | CLOSE (settled) | Platform-resolvable launch and refresh harnesses. 28/28 launch cases plus 3/3 refresh cases. |

Base `d8b2cb941823f7f17cedb5c0735a556bee941d1e`. All 26 public card descriptions were read with `scripts/antiphon card get CARD-nnnn --board Antiphon`. Debian 12 x64, SDK 10.0.405, test runtime 9.0.23, TUnit 1.44. One slot-gated native Debug build of 15 selected test projects with `UseAppHost=false` took 5m01s (2,288 warnings, zero errors). A supplemental native build covered the linked Checkpoints assembly after the original assembly returned zero cases (29s, 55 warnings, zero errors). Focused executions reused the builds with `dotnet run --no-build -p:UseAppHost=false --project tests/<project> -- --timeout 3600s --treenode-filter <filter> --report-trx`. The repeat selections used fresh test processes. TUnit max parallelism was 8 on the repair-source and resilience passes. The repair-source class retained its one-at-a-time process limiter and those runs started at one-minute host loads from 21.37 to 39.67. Linux proof is scoped to these checks. The preceding Linux lane report documents targeted verification. New test counts come from this base. An initial client preflight used the wrong lint path and was corrected. An empty PhoneHome selection was replaced with the full class. The checkpoint retries use the linked-source assembly introduced by `cad0e9cf31e43270b6e09695ef750bb70949771b`. The empty native E2E selections provide no Windows evidence. The focused runs recorded 508 passes, 0 failed cases and 7 platform or prerequisite skips. Filtered-out Vitest cases and the 5 zero-case selections do not count as executed cases.

**0596.** `OrchestratorWorkspaceLayoutCanaryTests.cs:131–173` reaches the same empty-array assertion after path normalization. The Linux test skipped because `GkSession.cs:26–27` requires the user-profile `grok.exe`. An offline reconstruction with Grok 1.0.41 (4220f3b224a6) found the same root and 0 project paths with `projectTrusted=false`. The same fixture with the process-local `GROK_FOLDER_TRUST=0` control reported `projectTrusted=true` and both project files inside that root. The old Windows receipt does not pin its version or trust state. Closing leaves the opt-in canary’s trust setup unresolved, with no reported user or gate failure.

**0605.** `tests/Antiphon.PtyHost.Tests/LinuxPtyHostLauncherTests.cs:20–29` is still Linux-gated. `tests/test-execution-policy.json:862–869` routes the entire class to `test-linux`. The on-demand lane was added through CARD-2810, in `7dfde8ac5822090f5a80866bd59ed8c48a97f30b`. All six cases executed on this host.

**0618.** `RepairSourceDispatchTests.cs:226–252` retains the failing assertion from the card. Its fixture still requires the leftover to point at the owner SHA, checks the queued database row has no baseline, then retries and sees the baseline on the dispatched task. The same test passed. The post-claim fault is now absorbed by the dispatch loop and the test was updated for that control flow in `d7484412d8cfa342a3d7322786e153b49054a3d6`.

**0622.** `RepairSourceSettlementTests.cs:421–437` still uses a 90 s guard and verifies projected detail after dispatch and settlement. The selected method passed 10/10 with a 28.08 s maximum. The original timeout was in a 36-method class pass. Closing drops tracking of that load-only timeout.

**0623.** `client/src/features/delegations/TaskDetailBody.test.tsx:172` retains the named assertions. The exact Vitest selection passed in the normal client runner.

**0624.** `RepairSourceSettlementTests.cs:25–69` still exercises both worktrees under the 90 s guard and checks attributable completion. The selected method passed 10/10, 2.10–28.61 s. Closing drops follow-up on the 91.09 s observation while retaining the two-worktree verification.

**0625.** `client/src/features/agents/AgentsPage.test.tsx:686` still runs under the configured 20 s Vitest budget in `client/vite.config.ts:165`. The selected test passed ten times in fresh Vitest processes. Dropping the old card leaves the draft-and-create test in place, with the 2026-09-23 timeout as historical evidence.

**0630.** `PostLandMutationDeliveryTests.cs:1008–1026` still reconciles twice and checks one exact receipt. The G134–G138 proof moved to independently bound crash variants in `2b342761f22f36f5624f054f9928820447e0df50`, documented at `:186–192`. The class moved to `Antiphon.Server.PostLandMutation.Tests` in `3aaa01bca4c2e31ad483ce38db5a24e8d016144d`.

**0637.** `PhoneHomeConnectionService.cs:506–523`, `PhoneHomeFraming.cs:176–179` and `PhoneHomeConnectionWriter.cs:53–67` retain the three behaviors. `PhoneHomeConnectionServiceTests.cs:369–377` tests a failed standalone heartbeat send and gate release. The complete neighboring class passed 28/28. Closing leaves no direct witness for reply-send abort, undersized type-only Error, or close-gate timeout, and the card records no current failed connection or blocked qualification.

**0639.** `ChannelBridgeTests.cs:108–119` remains a routing test. `:453–483` sends and counts a matching transcript receipt. CARD-0593 (`cc3a2475b5f643c7645809a0b8c8d9d8a7a3d610`, `a56c3a7e7889f120630faa412d51b40f8c3458d0)) adds recovery of an owned prompt and failed commit/replay witnesses in `ChannelInboundRecoveryTests.cs:2197–2330`. The routing and exact redelivery selections also passed 2/2.

**0713.** Hook/ignore classes ran alongside the Linux privacy path cases. `e1fd65823671fb3ead5ad261b388f44dcd2f65bd` adopted executable hooks, now set via `ScratchGitRepo.cs:368–379`. `CardFilePrivacyGitTests.cs:82` and `CardFilePrivacyPathTests.cs:26` explicitly gate NTFS cases. `0e3507b90eea557c93debab79aeddc81e0415af2` replaced `card.ps1`. `CardCli.cs:1360–1364` and `CardFilePrivacyScriptTests.cs:52–60` exercise the remote Windows path spelling from Linux.

**0715.** `ProjectSetupServiceTests.cs:126–138` checks the second setup rejects the already-owned directory. `bb535e01fcd7cd8fec6376f70ad4d5c12e11cdac` made the reverse lookup use shared host-independent path identity. `28952e581b71a7fe8c86e72988e58c2a8ac3710a` moved the test into the Projects assembly.

**0733.** `b6e40159c1061f32b0389ae930ea500bb2e2a927` added the per-class shared ordinary probe at `TestClassificationPolicyTests.cs:940–949,1063–1068`. G065 directly opens its distinct generated assembly before cleanup at `:237–252`. Seven cases passed. TRX measured 12.22 s for the ordinary cache-identity witness and 11.24 s for G065. Each of the other five cases took under 4 ms when the ordinary result was warm.

**0745.** `968257193ea7db6c5ca9753fbcaa0ed8e4f24d46` moved the class. Speed 5 remains at `SessionMessageQueueDeliveryVerificationTests.cs:33–51`. TRX gives 146.14 s first-to-last, 146.00 summed case-seconds (122 name-matched cases 120.95 s, 13 others 25.05 s) and 167.22 s test-host time. Case p50 was 0.76 s, p95 3.88 s and max 8.55 s. September’s Linux body took 95–99 s with a different case mix and host load. TRX cannot split adapter delays, DB/setup and clock waits.

**0751.** The old wall-clock-driven fake-time loop was replaced by phase-acknowledged timer advancement in `c345371e2aa0ed5c127b27f71d3199a29421122f`. `1b16bcfe7005687688c93360a05bd0c5603a559c` moved the class into `Antiphon.Resilience.Tests`. Both affected classes passed in all ten host runs, 18 cases per run. One-minute host load at invocation ranged from 12.84 to 31.41. The prior full-lane failure remained absent in this selection.

**0752.** `RepositoryMutationLeaseTests.cs:41,488`. Look up `C448_V28_CancellationAwaitsOwnedGitBeforeReleasingExclusion` and `C448_C24_KilledWorkerLeavesLiveGitChildFenced` in the current Windows cut. `c622298f61f6bd961322c80003c7bc910109e72e` replaced machine-speed/PATH-dependent waits. The later unrelated reflection failure was repaired in `0ae681065ccc0bfb182bf93ac707234d3227ca34`, with 32 Linux passes and two Windows skips in the November report.

**0756.** `6ad006737f9eae24c734827729c18cbfbe515b12` refreshed contracts and `92e0a33edd2783541808f138f81f351be0c85e9b` pinned the seeded tool path. `7024b3bd5e3c4a4ada9fa980a180671f30427574` drops user-secrets sources at `AntiphonAppFixture.cs:627,743–750`. The full current class includes the exact no-user-secrets check at `ContractSnapshotTests.cs:72`.

**0763.** `84e19071e25abc7a595fddfac145b187dc5f2d11` guards the rename/record and `d9904b1dc2f2a4c01b0066aa3efa58d8c6c795a0` guards delete on transient Windows sharing errors. The unchanged-fixture check still reports the residue and step at `LandingRemovalPolicyControlTests.cs:260–271`. Look up `LandingRemovalPolicyControlTests.C448_V36_EachAuthorityCoordinatePrecedesMutation`.

**0764.** `BaselineComparer.cs:131–153,237–245` runs once per failing class and labels a name introduced as soon as it is present among executed baseline cases without a failure in that one result. `BaselineComparerTests.cs:24–50` encodes that rule. The exact linked-assembly test passed 1/1 by asserting the current `INTRODUCED` behavior. A red inherited flake can be sent to Code as a false regression.

**0769.** Historical `8f63dfb3` and current `RowRunner.cs:161–179` both pass `/d /s /c` and the whole command as one token into `ProcessDriver.cs:56–63`. `WindowsJobProcessHandle.cs:28–29,55–60` still hands those arguments to the runtime. The same quoting failure follows from that boundary and the original Windows observation. The raw executable round-trip at `TimeoutProcessContractTests.cs:78–99` does not exercise the `cmd.exe` command row. A quoted Windows verification command can still appear green. Quoted command rows are in use, for example `docs/superpowers/plans/2026-11-21-checkpoint-contract-replay-checkpoints.md:37–39`.

**0770.** `Program.cs:333–346,759–762` resolves the supplied relative path, and `WaitCommand.cs:167–181` interprets missing state on timeout as still running. `checkpoints wait --run bcca02a0-no-such-run/wrong --results-root <empty-root> --max-wait 1s` emitted `HEARTBEAT run=? elapsed=0m00s` and `STILL RUNNING exit=75`. A caller that loops on 75 never reaches a terminal state for that typo.

**0773.** `678b5bcb31407b348c340d3f4f6dabb210238984` established one in-flight build (`RunScheduler.cs:255–274`). `95d96c9870c35d7be12141255c8e474b6ae1363b` binds native output and protects a prior same-project row at `:912–919`.

**0774.** `DetachedLauncher.cs:23–34` starts the executor with inherited stdio and a new session. `ProcessDriver.cs:123–147,184–190` requests a tree kill and bounds the post-kill drain. The Unix handle skips the kill once the root exits (`ProcessHandles.cs:43–49`). The witness reparented only a 95 s scratch sleeper, observed it alive after the timeout report, and waited for it to finish naturally. The executor was admitted after 76 s and the downstream pipe saw EOF 159.77 s after starter exit.
```text
CHECKPOINT CP-0774 commit=d8b2cb941823f7f17cedb5c0735a556bee941d1e build=n/a filter=sh -c 'printf "%s\n" "$$" > .antiphon/old-test-cards-bcca02a0/pipe-holder.pid; sleep 95; printf "holder finished\n" > .antiphon/old-test-cards-bcca02a0/pipe-holder.done' & exit 0 executed=n/a passed=n/a failed=n/a skipped=n/a trx=n/a timeout=1m slot=granted waited=76s dirty=0 source=d8b2cb941823f7f17cedb5c0735a556bee941d1e sourceState=clean buildSource=notApplicable sourceMode=head
CHECKPOINT-TIMING CP-0774 waited=76s executed=74.489s wall=150.754s reason=row-deadline-exceeded
```

**0782.** `7cba89090d4b36b6430fa0ddd484299a4a158592` replaced the stale observation. `LandDeliveryFixture.cs:61–66` explicitly requires native ConPTY/FakeGrok. Look up `AgentTaskLandDeliveryE2ETests.C467_V28_LostFlushWakeupRecoversOnIdleCaller` and `C488_ApprovalLostFlushRecovers`, plus `DispatchBaseWarningDeliveryE2ETests.C540_CollapsedWarningsWaitForBusyCaller` and `C540_QueueInsertCrashReusesRows`.

**0783.** `dd38b1569a71ee2c72826f719e0c657ffa590900` restores desktop qualification in `DefaultRunnerRoutingPolicy.cs` and updates the four original witnesses. The exact `PinnedProfileLaunchSpecTests.T8_model_rule_one_flag_from_ModelId_or_the_profile_kind_tier_alias` portable fixture passed 1/1. The three restored dispatch methods passed 4/4 cases, including both cold-dispatch arguments.

**0787.** `93d74092a2c4206be204e8e4110d9c2594855f19` makes the launch fixture portable, now in `SystemPromptLaunchWorld.cs:44–49`. `0e9270368a3ed0f9ab05b41034aa92858421a9f0` does the same for `PolicyRefreshServiceTests.cs:665–670`, where the deliberate relaunch-failure test still checks the incident at `:373–400`.

## Not done, noted

- CARD-0770. Roughly 20–35 lines in `Program.cs`, `WaitCommand.cs` and wait tests to give a polling caller a terminal invalid-run result.
- CARD-0769. Roughly 35–60 lines in `RowRunner.cs`, `ProcessDriver.cs` and `TimeoutProcessContractTests.cs` for quoted Windows row exit fidelity.
- CARD-0764. Roughly 20–40 lines in `BaselineComparer.cs` and its tests to keep a single passing baseline from overstating regression evidence.
- CARD-0774. Roughly 80–140 lines in `DetachedLauncher.cs`, `ProcessDriver.cs` and checkpoint process contracts. A timed-out Linux row can leave its reparented descendant running beyond the lease, and a piped caller can wait for the entire detached run.
- CARD-0745. Roughly 40–80 lines across the delivery verification class and `BridgeQueueHarness.cs`, provisional until setup and clock phases are measured. The class currently consumes 146 s of case time each time it is selected.
