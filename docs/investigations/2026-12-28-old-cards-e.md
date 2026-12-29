# 25 old cards, CARD-1751 through CARD-1902

| Card | Verdict | Proof |
|---|---|---|
| CARD-1751 | DECIDE | The recorded broker metadata came from the phone-home runner. Staging-container metadata is still missing and CARD-1752 still names it as a prerequisite. |
| CARD-1786 | CLOSE (settled) | Retrospective is published at `5783827ce481bc87feacaa30128b3c2bff998e18`. The fixture repairs and migration selection landed. |
| CARD-1824 | WINDOWS | The desktop Postgres was removed on November 24. CARD-1349 is the remaining release-run lookup. |
| CARD-1837 | CLOSE (not worth it) | The masking defect remains in a retired cutover monitor. Closing drops the backlog for its residual masking and key-list cases. |
| CARD-1839 | REPAIR | `AgentTaskService.cs:1900–1909` checks handoff capacity before closed-card admission. The lifecycle guide gives the opposite order. |
| CARD-1840 | REPAIR | Both API guides still document the old overdue rule and omit the predecessor 403. The child POST conflict still lacks direct coverage. |
| CARD-1845 | CLOSE (not worth it) | The watcher and ledger were ported. The watcher now has an ETA error test. Closing drops the additional reader/filler refusal witnesses. |
| CARD-1846 | WINDOWS | `588747a803943477b465f3926858c6ad5d305629` confines the three inherited reds to native Windows. Check those cases and the C1210 audit. |
| CARD-1847 | REPAIR | The current selector assigned MarkdownPdf and Observability classes to `tests/Antiphon.Tests`, which does not compile them. |
| CARD-1848 | CLOSE (settled) | Both routes now share `ReleaseAuthority.PolicyFromBytes`. The PowerShell worker and the CLI parity class were replaced. |
| CARD-1849 | REPAIR | Expiry accepts a receipt on the parent after ordinary reconcile rejected it. A separate seat-release query still counts expired notes as pending. |
| CARD-1852 | REPAIR | The Linux test passed by observing the owned child alive after timeout, with its repository fence still held. |
| CARD-1858 | REPAIR | The stale roster was deleted. A leased `DelegationSettings.cs` selector query still omitted `AgentTaskWorktreeLockOutcomeTests`. |
| CARD-1867 | CLOSE (settled) | `a3bea86507d8adda29d7db1a5b99b88e607686b2` removed the PowerShell selector and its hosted transport. |
| CARD-1869 | CLOSE (not worth it) | Historical run passed 178/178 in 1,951 s, with 270 s of admission. Closing drops the follow-up on that guard batch. |
| CARD-1870 | CLOSE (settled) | `b5d8930f9d8ba5345144b41f308d344efcf4c2cc` put the driver in the solution. Land builds it before regeneration and push. |
| CARD-1874 | CLOSE (not worth it) | Historical run passed 177/177. Finalization accounting attributes 164.437 of 164.819 s to output cleanup. Closing drops investigation of that old cleanup implementation. |
| CARD-1879 | CLOSE (not worth it) | The unsafe-delete command guard remains, with adjacent input assertions. Closing drops one isolated negative case. |
| CARD-1880 | REPAIR | The explicit release-input diagnostic still evaluates trusted project files outside the regular audit's expression precheck and can refuse a normally built checkout. |
| CARD-1881 | CLOSE (not worth it) | The rewritten collision ID still fails manifest validation. Admission catches the refusal and gives no reuse credit. Closing leaves that chunk without reuse evidence. |
| CARD-1895 | CLOSE (not worth it) | The shared device had 503.6 GB available. Later incidents crossed the trigger and identified retained scratch and evidence with their own custody work. Closing drops idle-slot bin/obj pruning as a separate proposal. |
| CARD-1897 | CLOSE (not worth it) | Historical run passed 560/560. The receipt accounts for 855.289 s in admission. Closing drops a fairness investigation of that one queue. |
| CARD-1898 | REPAIR | The deletion exception still requires a real nested `.git` directory. Neither the gitdir-file nor the symlink refusal has a direct fixture case. |
| CARD-1900 | CLOSE (settled) | The two historical red arguments passed in two Linux test processes. The focused run passed all 10 cases. |
| CARD-1902 | CLOSE (not worth it) | Historical run passed 215/215. Admission totaled 570 s and execution was split across six rows. Closing drops further attribution of that run. |

Investigated 2026-12-29 at `3f8e2d247116923caee6fef984eaa6f1473f641b`. Card evidence is the public `scripts/antiphon card get CARD-nnnn --board Antiphon` text. The caller supplied the completed Windows cut `7501a3243271c5f54ef7e415ed87eef1f628a957` with 410 groups and 38,182 green cases. It is a different tree and its per-method receipts were unavailable here. One slot-gated Linux Debug build of `Antiphon.Tests` with `UseAppHost=false` completed in 4m29s with 1,348 warnings and zero errors. The first test filter used full-path OR and over-selected. The run expired at four minutes with 48 passing cases recovered and no failed cases recorded. The two focused runs reused that build and passed 11/11 with zero skips. Local receipts are in `.antiphon/old-cards-e-36cfe093/`.

**1751.** The CARD-1751 public measurement identifies the source as the phone-home runner. `docs/investigations/2026-11-07-decide-card-1746-broker-placement.md:105,121` requires the staging source because the hairpin path can differ. CARD-1742's Done revision proves the compose was shipped at `f336c3ced190461de84adaab22a60642b09baeec` and still says the drill is owed. CARD-1752 remains in Review with 1751 as a blocker. The missing receipt is the staging/container source address, same broker cluster identity and advertised endpoint. No broker or staging container was contacted.

**1786.** Review history and the 52 failing Integration cases in 37 files are recorded in the published retrospective at `5783827ce481bc87feacaa30128b3c2bff998e18:docs/investigations/2026-11-08-post-land-retrospective-rc-regressions.md:21–44,115–119`. The retrospective itself was never added to master. `517b705036e1496388a562835c03d3e15b522370` and `11cbc60027f2514145abfd673fcf49c11908c62d` repaired the fixture rewind. `9f12cd0fc23f389caf1e9c522438d978152b9d03` wired migration coverage into RC and impact selection. Prevention is separately tracked under CARD-1782 through CARD-1785.

**1824.** The original index and Windows filter are `dbb22ef37c` and `5f4e92e4e6`. The pool reset setting was changed in `69ffaffafd`. `docs/investigations/2026-11-24-desktop-postgres-teardown.md:8–10,37–45` records the desktop database's removal and clients using server2. The two historical desktop before/after rates cannot now be measured on that database. Check the exact CARD-1349 methods below to close the remaining item.

**1837.** `scripts/postgres-cutover-monitor.ps1:342–349,735–742,771–776` still passes a deep diagnostics subtree through to a later text-redaction pass. This is a source finding, with no live disclosure established. `6b23450c0654a334425c2ccb15ba689a71e9bfb5` documented that the desktop cutover scripts are reference-only, and `docs/docker-stack.md:1948–1952` records the deletion of their database. Repairing an archived tool would protect only an unsupported invocation.

**1839.** `docs/agent-card-lifecycle.md:79` still promises the refusal before capacity ensure. The ordinary create path checks first (`AgentTaskService.cs:1818`). The handoff path checks host capacity and the null-gate fallback first (`:1900–1909`), so a capped handoff can report capacity before it names the closed card.

**1840.** `PipelineHandoffActionService.cs:217–242` checks overdue `NextObservationAt` and retains historical gaps. `docs/ops-http.md:377–379` and `docs/antiphon-api.md:1300–1303` still describe latest-eligible only. `PipelineHandoffPilotTests.cs:254–264,304–337` shows distinct 403 codes for signed-in scopes and exercises mismatch through GET. `AgentTaskService.cs:1859` still supplies the POST conflict. The existence distinction is a read-side note under `docs/project-context.md:5–9`.

**1845.** The original review is `877eb0c66d11c101aa05fef7cb4e577135a50fc8`. `ca787f9369` rewrote the watcher and `WatchQualTests.cs:201–207` pins continuing after ETA-ERROR. `d69dda3ff9b79578f788fa8fc7bb89c6431a891e` retired the ledger constructor and stamp-script header. The current C# reader and filler still refuse invalid OS and duplicate inputs (`RcLedger.cs:329,569,597`). Extra negative fixtures would improve coverage of refusals that remain in place.

**1846.** `LibGit2VsGitWorkingTreeVerdictTests.cs:407–421` now gates all three cases named in `e5dbd5ee6155f611df9ce078c4dc2dab2d65d937`. A-1 remains a shadow-only selection gap (`tests/test-selection-policy.json:2,833`), A-3 is covered by the solution build, A-4 is covered by the nightly/RC suite (`tests/test-execution-policy.json:115,210`), and A-5 loses only a direct fully qualified-name witness. The native lookup is below.

**1847.** The leased selector returned `MarkdownPdfCommandTests`, `StartupEndpointTests` and `NativeLinuxPolicyWitnessTests` only under `tests/Antiphon.Tests`. `ImpactedClassesInputs.cs:319–327,472–485,669–679` retains lexical matches and falls back to the main project when no directory is listed. The stale mirror list in `docs/testing-and-build.md:586` and raw-string phantom rows are lower-value advisories. Shared linked declarations still receive a single default row in the observed selection.

**1848.** `6f62f10e78357ffd3ca49831e6b2cdab92894739` moved release authority to C#. `794aa6f1f7615b0ee5e14553dd4510a007a663dd` removed `ReleaseSelectionCliTests` and moved selection and baseline into `Antiphon.Nightly`. `ReleaseSelectionBaseline.cs:143` now calls the same authority as qualification replay (`QualificationReplay.cs:44`). `ReleaseAuthority.cs:486–491` refuses a missing required suite. The old duplicate-list parity scenario and its proposed mapping are obsolete.

**1849.** `AgentTaskLandNotificationService.cs:363–376,531–575` scans the carried destination in ordinary reconcile but exempts an aged Sent row if either session has a receipt. `C0747LandReceiptReplayTests.cs:62–76` pins the parent-only case staying AwaitingReceipt. The open row is reconsidered and reread. `TerminalRunnerSeatReleaseStore.cs:103–105` also counts `LegacyUnverified` as open. The seeded carry and held-token advisories have no separate reproduced failure. CARD-0747 rev 15 records 849 old pending queue rows cancelled, 1,939 → 1,093. The distinct land-note cohort's before/after counts remain unverified.

**1852.** `LandingGit.cs:584–590,649–656` can detect an owned sleeper after the tree kill and retain its fence. `OwnedChildMarker.cs:51–60,83–96` only signals Windows job members. `LandingGitTests.cs:845–869` asserted that the Linux holder survived, kept the journal and survived an attempted recovery while live. Its exact run passed 1/1 in 13.38 s with `C1076_PIPE elapsed=00:00:06.3700206` and `repository_child_journal_handoff` in `holder/Antiphon.Tests_net9.0_x64.trx`. An affected custom hook keeps the repository fenced until its child exits.

**1858.** `9d98ed09237fe10b80a145dc8d5ef3d3a4676675` deleted `tests/linux-test-roster.json`. The leased selector omitted the C443 class for the live `DelegationSettings.cs` path. `DelegationSettings.cs:324–331` sets the Unix ceiling and `AgentTaskWorktreeLockOutcomeTests.cs:26–40,101–109` still exercises it. The card records 20 historical misses after that dependency changed.

**1867.** The three advisories are preserved in `c51187ea4:.antiphon/task-9295f0f3.md`. `a3bea86507d8adda29d7db1a5b99b88e607686b2` removed `impacted-classes.ps1` and its hosted protocol, including the host stream and queue-deadline concern. The same checked-in index is still compared by `DerivedImpactIndexInvariantTests.cs:27`, now a repository invariant.

**1869.** CARD-1869's validated receipt for `20261113-050644-1f79` gives 1,680.995 s charged execution and 270.010 s admission, including the initial 255 s build wait. It also names 557 s for the old derived replay class and a 206.817 s cleanup phase. The assigned host no longer has that worktree. The slow hosted replay was replaced and the current native output policy differs (`docs/testing-and-build.md:2012`).

**1870.** The fixed link list remains at `scripts/regenerate-derived-impact-index/Antiphon.DerivedImpactIndex.csproj:13–17`. Since `b5d8930f9d8ba5345144b41f308d344efcf4c2cc`, `Antiphon.sln:70` includes the driver, so a missing required link fails the combined build before regeneration. `docs/orchestration-loop.md:827–849,979` records both the linked-project rule and the pre-push regeneration order. `1ccd67354572548aa4325e7a7b71705d7f1f6ba8` retired the old script.

**1874.** CARD-1874's validated `20261113-064813-e161` receipt records 1,883.015 s wall, 1,762.726 s charged and 120.194 s admission. The guard row took about 798 s and finalization about 165 s, almost entirely cleanup. The old worktree is absent. `95d96c9870c35d7be12141255c8e474b6ae1363b` replaced the named build-output model used by that run.

**1879.** `ClaudeDialogActions.cs:8–34` still requires the command substring alongside shape checks. `ClaudeDialogInputGuardTests.cs:284–340` distinguishes aligned warnings from previews and other dialogs. The action guarded by this predicate submits a refusal (`SessionRunnerRuntime.RunnerSession.cs:183`). No present malfunction is reported, and the missing test would isolate one recognition condition.

**1880.** `ReleaseInputCommand.cs:35–61` goes directly to `ReleaseInputEvaluation.cs:28,50,127`. The expression precheck is in `SolutionAudit.cs:37`. The opt-in path still redirects intermediate coordinates, retaining the built-checkout refusal observed by Review. It stamps `complete=false, fallback=Full` even with compiler binding (`ReleaseInputCommand.cs:75–78`). Package and literal-cap advisories add no observed release failure.

**1881.** The PowerShell paths became `RcBoundary.cs` and `RcChunkDigest.cs` in `0664df8bbd7af7c028c22bfd21c67f7b8d970698` and `119a8ca598ab17a6cf0239d27e9f45804749fbdc`. The producer rewrites the ID (`RcBoundary.cs:422–426`), the manifest checks the ordinary ID (`RcChunkDigest.cs:149–150`), and `RcAdmission.cs:212–216,500–504` records/refuses invalid evidence. The case still forfeits reuse. The stored Review records the mismatch and gives no release false green.

**1895.** `findmnt` bound `/work` to the shared `ubuntu--vg-ubuntu--lv`. `df -B1` showed 503,592,501,248 bytes available of 968,012,517,376. `docs/investigations/2026-12-23-card-2126-server2-disk-filled-by-unbounded-task-evidence-postgres-crashed.md:7–9,59–65,79` records later genuine pressure and different high-volume populations. Warm slot outputs remain with warm reset. `0605897ae262a95871c7a9e7e3582a8d24da2771` prunes finished desktop worktrees only.

**1897.** CARD-1897's `20261113-161719-e75f` receipt records 1,966.153 s wall, 1,110.672 s charged and 855.289 s admission union. CP-4 waited 420 s and CP-5 waited 195 s, then both passed. A full four-slot broker admitted every row. The retained summary does not identify holders well enough to distinguish unusually long leases from ordinary contention. The old worktree is absent.

**1898.** `scripts/c590-remote.sh:7383–7388,8751–8763` puts boundary-crossing fixtures through the normal Git audit. `VolumeRetirementContentTests.cs:758–795` rewrites the outer worktree's pointer in the `linked` case and always initializes the nested fixture with a `.git` directory. The card records scratch audit confirmation for both missing variants. A future mistake here could discard unpublished nested work during retirement.

**1900.** `OutputDistillationDeliveryTests.cs:93–116,205–228` still contains both original arguments and assertions. On this base `Mode_and_terminal_status_preserve_report(Shadow, False, True)` passed in 2.20 s and 1.77 s, and `Apply_preserves_handoff_warnings_and_generated_deliverables(False)` in 4.92 s and 3.92 s (`results/` and `delivery/` TRX). The earlier S1-only reds at `6a42fc4d7884951f0337eb976c7ed9df57269e1f` remain unattributed. That SHA is outside this base's ancestry.

**1902.** CARD-1902's validated `20261113-190159-d6e8` receipt records about 33m38s, including 570 s broker admission, 314.55 s MSBuild and 99.439 s output cleanup. At 30m02s only the last guard was waiting for admission. No timeout or setup failure is asserted. The old worktree is absent.

## Not done, noted

- CARD-1858. `tests/impacted-classes.json` and selector witness, about 12–25 lines. A settings change can leave out the integration class that caught 20 failures.
- CARD-1849. `AgentTaskLandNotificationService.cs`, `TerminalRunnerSeatReleaseStore.cs` and receipt/release tests, about 35–70 lines. Aged rows can keep scanning or hold seat release after expiry.
- CARD-1847. `ImpactedClassesInputs.cs`, `tests/test-selection-policy.json` and selector witnesses, about 25–60 lines. Wrong-project rows allow a Merge to finish while skipping intended tests if enough neighboring cases pass.
- CARD-1898. `VolumeRetirementContentTests.cs`, about 20–40 lines. Add evidence for the custody checks protecting nested unpublished work.
- CARD-1839. `docs/agent-card-lifecycle.md`, about 2–4 lines. Give callers the actual order of capacity and closed-card refusal.
- CARD-1880. `ReleaseInputEvaluation.cs`, `ReleaseInputCommand.cs` and `ReleaseImpactEvaluationTests.cs`, about 30–70 lines. Explicit diagnostics can evaluate project expressions before the normal audit check or refuse ordinary built worktrees.
- CARD-1852. `LandingGit.cs` and `LandingGitTests.cs`, about 80–150 integration/test lines if the existing Git owner is reused. A cancelled land with a reparented owned hook can block later repository mutations.
- CARD-1840. `docs/antiphon-api.md`, `docs/ops-http.md` and `PipelineHandoffPilotTests.cs`, about 20–40 lines. Operators can misread an overdue flag and lack the exact recovery code in the guide.

## Decisions

- CARD-1751. Should CARD-1752 still require the historical staging-network proof? Keep the gate and ask the staging owner for the original receipt or an authorized metadata-only observation from that container.

## Windows receipt lookup

- CARD-1824. In `DispatcherSiblingInspectionSchedulingTests`, look up `C1349_LaterTaskReceivesBriefBeforeInspectionCompletes`, `C1349_StaleInspectionCannotDispatch` and `C1349_InspectionQueueRecovers`. In `DispatchSiblingInspectionTests`, look up `C1349_InspectionLimits`, `C1349_ContainedInventory`, `C1349_DocumentationSourceIsPreserved` and `C1349_ReductionRemainsBounded`. In `AgentTaskDispatchBaseGuardTests`, look up `T0442_V20_pending_land_precedes_source_selection_in_every_mode` and `T0442_V30_incomplete_dispatch_inspection_blocks_previewed_source_and_keeps_land_hold`. In `RemoteWorkspaceReadinessTests`, look up `C1349_CaptureRefreshesReadyHold`, `C1349_LateCaptureCannotReplaceCurrentHold` and `C1349_ReadyProjectionSurvivesLostNotification`. In `DispatchBaseInspectionDiagnosticsTests`, look up `C1349_BlockedLogMatchesCommittedReason` and `C1349_InspectionAttentionExplainsRecovery`. Also check `DispatchBaseNotificationTests.C1349_InventoryOverflowKeepsProjectDefaultObservation`.
- CARD-1846. Check `LibGit2VsGitWorkingTreeVerdictTests.Status_and_ls_files_verdicts_match_git` for `long-path-untracked`, `same-size-edit-mtime-restored-settled` and `same-size-edit-mtime-restored-inside-the-index-second`. Also check `WindowsUnitPlatformAdmissionTests.C1210_Windows_linux_only_outcomes_are_exact`.
- CARD-1848 historical parity was already discharged by the Review's native Windows `ReleaseSelectionCliTests.BaselineMatchesWorker` (17/17 at `cc1a00bb7`). That method was removed by the port.
- CARD-1852. `RepositoryMutationLeaseTests.C448_V28_CancellationAwaitsOwnedGitBeforeReleasingExclusion` and `LandingGitTests.C1076_RunOptionsBudgetKillsASlowPushAndClearsItsJournal` are the related native controls. They do not replace the Linux detached-holder result.
