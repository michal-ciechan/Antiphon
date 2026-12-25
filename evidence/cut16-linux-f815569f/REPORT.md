archive: /work/worktrees/ws-29-d7/.antiphon/cut16-linux-8P79zwDa/cut16-linux-f815569f-evidence.tar.gz 36515008 bytes sha256 c7f6bd6882f9edbd308c446159f210ab8ed7c60ad41c062d7c6c76febd0e913a
index: /work/worktrees/ws-29-d7/.antiphon/cut16-linux-8P79zwDa/transfer/INDEX.md (guard-evidence: EVIDENCE CONTENT VALID)
evidence branch: feat/card-task-f815569f-evidence (this branch)

# rc/2026-12-23 attempt 16, Linux part: RED

RED. Both groups ran to the end and every failure is shown. Main group: 15 green, 4 red. Other group: 38 green, 2 red. The strict preflight on the pin was GREEN. In the whole-row reruns, 4 of the 6 failed rows went green with valid strict receipts. Two rows stayed red: `CP-cut-NightlyTestsParityTests` (a defect in my plan, not a test failure) and `CP-merge-subset-antiphon.tests.checkpoints.contracts` (a different test failed in the rerun: a real `/proc` race). The tool certifies nothing beyond the validated receipts listed below.

## A. Plan

- Strict preflight `qualification-invariant-preflight --merge --expected-source-sha 5e425c31…` on the pin: GREEN, exit 0, run `20261225-095946-2697`. `CP-invariants-merge-main` 6/6 (includes `DerivedImpactIndexInvariantTests.committed_index_matches_the_builder`), `CP-invariants-merge-cleanup` 1/1. sourceMode=strict, buildSource=verified. Run wall 9m23s, 12m09s including the tool build. Report: `.antiphon/checkpoints/20261225-095946-2697/report.md`.
- Attempt 15's plan was read from `e9f0afbbb5d38bee688780b863c51fa6df59ed7a` (FETCH_HEAD verified).
- The selection was regenerated with `scripts/antiphon impacted-classes --merge-subset --range 48fcd5ec..5e425c31 --json`. The merge subset is **unchanged** from attempt 15: the same 40 portable rows, filters and order, rows.tsv `e5abbd4587835e347b69032f4de8ee667eb28d9b6f232ba16c3abbbc2812eedf`, and the same 4 Windows rows. The expected-skip roster is still 68 entries, `b51f0fa05e88400d1015140800ec08be0d623544c482f9ad4e030f366ff7e6de`.
- Changes since attempt 15: the pin moved 6b8fcd0f → 5e425c31 (34 commits). They change client Vitest waits, ReviewRunsPage.tsx, the messaging send-timeout tests, the NightlyTestsParity S15 order fix, the C2495 `_direct` exemption, the derived-impact-index and investigation notes. Four whole-class rows were added: `CP-cut-NightlyTestsParityTests` (main, min 8), `CP-cut-SlackResilienceTests` (min 14), `CP-cut-TelegramResilienceTests` (min 8) and `CP-cut-SettingOverridesApiTests` (new project `tests/Antiphon.Server.ApiSettings.Tests`, min 15). The plan now has 59 rows (main 19, other 40) across 24 projects. manifest-rows.tsv is `c8c79efb09055ed03fb0e33b9b93eb08fb756afdd8c731c70a1982ec81f5cec1`. `checkpoints import` takes all 59 rows.
- Plan branch `feat/card-task-f815569f-plan`, built with git plumbing. HEAD stayed at the pin throughout. Plan commit `324752ebcee7959967b91779011f3463c6104795` (parent is the pin). Tip `9dbe0b99a0e9cb88d82fcc258734eef554db79ea` is an empty commit whose message line reads `plan=324752eb… rows=59 main=19 other=40 selector=40 projects=24 rowsTsvSha256=e5abbd45… manifestRowsSha256=c8c79efb… expectedSkips=68 expectedSkipSha256=b51f0fa0…`. The plan block checks `merge-base --is-ancestor $plan_sha FETCH_HEAD` and `$plan_sha^ == pin`.
- **Plan defect (mine):** `NightlyTestsParityTests.CSharp_runs_match_the_recorded_entry_on_the_C487_scenarios` throws SkipTestException on non-Windows. Linux therefore executes 7 cases, not 8, so min 8 gives `roster-miss` (exit 3). The skip is in neither `WindowsUnitSkipRoster.cs` nor `expected-platform-skips.json`. The Windows part should use the same plan. On Linux the row needs min 7 plus an admitted skip, or a method filter that leaves this case out. That decision is the caller's.

## B. Execution

Imported manifest `.antiphon/cut16-linux-8P79zwDa/cut.yaml`, sha256 `f95c9c3611554f3c4e9407e07657a99ca2da10b37f94901a537f698778d16154`. Strict source, `--analyzers`, default 2-row concurrency, no total timeout. No quiet-host wait.

| Group | Run | Start → end (UTC) | Wall | Startup | Result | Load 1-min min / median / max |
|---|---|---|---|---|---|---|
| main (19) | 20261225-101458-da4d | 10:14:52 → 10:59:07 | 43m54s (2634 s) | warm build 58 s, first row ≈1m07s | RED exit 5 `row-deadline-exceeded`, 15 green / 4 red | 16.06 / 34.1 / 87.76 (42 samples) |
| other (40) | 20261225-111410-eef0 | 11:13:57 → 11:51:24 | 37m04s (2225 s) | 23 builds 14–67 s each, first row ≈0m58s | RED exit 1, 38 green / 2 red | 21.06 / 43.95 / 77.41 (33 samples) |

Both groups ran over 30 minutes. Attempt 14 took 826.5 s for main (18 rows) and 603.7 s for other (35 rows). The extra time came from load, not from the four new rows, which together took about 3.6 minutes of row time. Builds: main 1 used (bin-cut16-antiphon-tests, 58 s), other 23. Max concurrent builds 1. No unlisted builds or tests. Second-group preparation, all under their own build-slot leases: `npm ci` 57 s, client build 2m00s, 11 discovery builds plus lists, and Chromium. **Chromium was missing**. I installed it with `tests/Antiphon.E2E/bin/Debug/net9.0/playwright.ps1 install chromium` (Chrome for Testing 153.0.8010.12, headless shell, ffmpeg) into the session's `XDG_CACHE_HOME`, which the executor inherits. There was no hard-linked esbuild refusal.

Discovery and inventory: the 11 namespace rows match `/*/*.Invariants/*/*` exactly. Each has the same membership as the `RepositoryInvariant` category, with no extras and no duplicates. Counts: tests 365, tests.invariants 296, sessionrunner 91, agents.pty 16, ptyhost 4, gitinprocess 3, messaging 3, server.git 3, e2e 2, resilience 2, markdownpdf 1. Inventories are in `inventory-main.json` and `inventory-other.json`. Contracts host after its build: `tests/Antiphon.Tests.Checkpoints.Contracts/bin/Debug/net9.0/script-harness-host/Antiphon.ScriptHarnessHost.dll`, nonempty, sha256 `8d583bd4df7e7ee27bc5331ebada57fe8ffbe4077d7fb060f4f5d1679fe3be2a`. Its build log is `discovery/Antiphon.Tests.Checkpoints.Contracts/build.log`.

### Validation
- Main: the group and the project report (tests/Antiphon.Tests) are both RED, so all 19 rows fail validation with `report_failed` (exit 2). The original rows have no receipts.
- Other: the group report is RED. 22 of 24 project reports are GREEN, and **37 rows validate against their project report, both original and `--verify-pack`** (exit 0, `CHECKPOINT SOURCE VALID … sourceMode=strict`), with `--required-invariant-cases` on the invariant rows. Three rows are invalid because their project report is RED: contracts, tests.invariants and `CP-cut-CheckpointContractDependencyTests` (green but uncovered).
- Reruns that went green each have their own strict report, valid original and pack: CP-invariants-tests (rr2), CP-invariants-antiphon.tests.invariants (rr3), CP-cut-LandNonCodeSkipTests (rr5), CP-merge-subset-tests (rr6).

### Rerun rule (quoted, docs/orchestration-loop.md §rc-cut-receipts)
"Retain independently validated receipts at the same pin." "Exclude only IDs covered by independent valid evidence." "A failed project report supplies no valid receipts, even for its green rows." "rerunning only the failed rows leaves the green rows of that project uncovered." So each green rerun receipt counts for its own row. The rule does **not** cover the 15 green main rows or `CP-cut-CheckpointContractDependencyTests`. Their project reports failed, and the brief authorised reruns of failed rows only. Covering them needs one recovery run per failed project. That is the caller's decision.

### Separation
- **Red (red twice):** `CP-cut-NightlyTestsParityTests` (plan min defect: 7/7 passed, 1 skipped by design, both runs). `CP-merge-subset-antiphon.tests.checkpoints.contracts`: first `EvidenceFolderGitContractTests.git_snapshot_read_in_process_agrees_with_git`, then `CheckpointOwnedOutputTests.changed_inventory_is_refused(reused)`.
- **Failed under load, green alone with a valid receipt:** `LiveLaneFingerprintInvariantTests.Stable_checkout_inputs` (CP-invariants-tests), `PhoneHomeRollingRunnerTests.A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror` (CP-merge-subset-tests), `LandNonCodeSkipTests` row deadline (CP-cut-LandNonCodeSkipTests), `ShellFixtureLineEndingContractTests.Shell_scripts_are_forced_lf_by_gitattributes` (CP-invariants-antiphon.tests.invariants).
- **Interrupted:** `CP-cut-LandNonCodeSkipTests` in the main run. The 15-minute derived deadline fired after 88/130 passed, with `C1380_NonAllowlistedInputsBuild` in flight. No TRX was emitted.
- **Unexecuted:** none.
- **Green but unproven (no valid receipt):** 15 main rows: land-2, land-1, C2531HeldSyncDebt, AntiphonCliLauncher, ReleaseGatePlatform, BootStallAttention, the 4 companions, RcFailedFirstPlanner, ReleaseCut, SourceRevisionStampContract, StagedHelperBuild and BuildOutputNesting. Plus `CP-cut-CheckpointContractDependencyTests`.

### Fails under load (each with its message)
1. `Antiphon.Tests.Invariants.LiveLaneFingerprintInvariantTests.Stable_checkout_inputs`: `_failed should be empty but had 1 item … C1545 StableCanonicalInputs/real-declaration reasons=graph:src/Antiphon.Server.Core/Antiphon.Server.Core.csproj:glob-timeout:..\..\server\Application\Interfaces\**\*.cs,namespace-outside-inputs:…` The group ran at load ~40. The rerun passed (17.4 s) at load 24–59.
2. `Antiphon.Tests.Application.PhoneHomeRollingRunnerTests.A_drain_during_an_in_flight_mirror_prepares_the_redirect_and_removes_the_old_mirror`: `world.PeerB.Launches.Count should be 1 but was 0` (PhoneHomeRollingRunnerDrainTests.cs:217). Passed alone in 2.4 s at load 20–42. Probably load.
3. `CP-cut-LandNonCodeSkipTests`: row-deadline-exceeded at 903.6 s (88/130). Alone it passed 130/130 in 293.7 s at load 38–49. The timeout was not raised.
4. `Antiphon.Tests.Checkpoints.EvidenceFolderGitContractTests.git_snapshot_read_in_process_agrees_with_git`: `TimeoutException: git fixture step exceeded 30000 ms (exit and output drains)`. Passed in the rerun (0.73 s). The row stayed red for item 6.
5. `Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.Shell_scripts_are_forced_lf_by_gitattributes`: `TaskCanceledException: A task was canceled.` in Process.WaitForExitAsync (55.4 s). Passed alone (0.43 s).
6. Real, not load: `Antiphon.Tests.Checkpoints.CheckpointOwnedOutputTests.changed_inventory_is_refused(reused)` (rerun only): `IOException: No such process : '/proc/15704/stat'` at `LinuxCheckpointNativePlatform.StartToken` (src/Antiphon.HostCleanup.Native.Linux/LinuxCheckpointNativePlatform.cs:21) ← `CheckpointTestScope.Register` ← `CheckpointOwnedOutputTests.InitRepo`. A git child had exited before its identity was captured, and ESRCH is not treated as process-gone. It passed in the first run. This needs a Debug task.

Verbatim consoles, failed TRX records with stacks and counters, and the group report row entries for every failure are in `FAILURES.md`, in the archive and on the evidence branch.

## Mandatory regression checks (TRX)
1. `DelegationDispatchRecoveryBoundaryTests` (CP-merge-subset-tests): discovered 392, passed 392, 0 skipped or missing, in the main run and again in rr6 (valid receipt). `C1153_Final_certificate_is_revalidated_under_lock(store-or-epoch-change)`, `(changed-generation)` and `(expired-proof)` all passed.
2. `C2531HeldSyncDebtTests`: 8/8 passed, including `InvalidRequest`. Green but no valid receipt.
3. `BootStallAttentionTests`: 7/7 passed, including `C1151_Attention_describes_detection_and_resolution(past-ceiling)`. Green, no receipt.
4. `TestTimingOperationLabelTests`: 2/2 passed, including `C1620_EveryCallSiteOperationLabelIsKept`. Main run and rr6 (valid).
5. `AgentContextContractTests.task_checkpoint_guides_use_the_assigned_worktree` passed (class 10/10) in the other run and in rr3 (valid).
6. `AppHostRestartTests`: 35 cases run (from TRX; Tests.Scripts had no discovery capture), 35 passed, including `An_apphost_that_died_with_nothing_on_17202_ends_the_wait_at_once`. Valid.
7. `DerivedImpactIndexInvariantTests.committed_index_matches_the_builder` passed in the main run and rr2 (valid), and in the preflight.
8. Companion rows, 1 executed and 1 passed each: C2368_CheckpointOutputReleasesAndReusesSlot, C2368_ReferenceFolderIsATrackedLinuxDefault, C2368_TrackedReferenceFolderReachesSdk, C495_VersionAdvertisesLandV2. Green, no receipt. They grant no admission credit.
9. `ResilienceOptionsAndTelemetryTests`: 10/10 passed, including `Retry_terminal_and_circuit_signals_are_exported_once`. Valid.
10. `GitInProcessAssemblyTests`: 3/3 passed, including `Mirror_holds_the_gitinprocess_tests`. Valid.
11. `C0824WorkspaceSlotRehomeTests` 36/36 and `C0824WorkspaceSlotResetTests` 48/48, 0 skipped. Valid.
12. Extra whole-class rows (discovered / passed / skipped): RcFailedFirstPlanner 3/3/0, ReleaseCut 10/10/0, SourceRevisionStampContract 18/18/0, AntiphonCliLauncher 53/49/4, StagedHelperBuild 3/3/0, BuildOutputNesting 19/19/0 (these are main-group rows: green, no receipt). LandNonCodeSkip 130/130 (rr5, valid). DelegateWatchScript 44/44, RcFailureHistory 4/4, AntiphonAppFixtureHostPath 4/4 (valid). C2531 and BootStall as above. New rows: NightlyTestsParity 8/7/1 (roster-miss), Slack 14/14, Telegram 8/8, SettingOverridesApi 15/15 (valid). The 4 AntiphonCliLauncher skips are rostered in `WindowsUnitSkipRoster.cs:393-396`: `Kept_launchers_and_restart_entries_parse_and_are_ascii(powershell·exe)` "CARD-1669: Windows PowerShell 5.1 (powershell.exe) exists only on Windows"; `Registered_task_actions_run_the_cli_command_and_return_its_exit_code` "the task actions run scripts\antiphon.cmd, a Windows entry"; `The_powershell_entry_hands_every_argument_shape_to_the_cli_and_returns_its_exit_code` and `Installing_over_a_running_entry_renames_it_away_and_removes_it_after_it_exits` "scripts\antiphon.exe is the Windows PowerShell entry".
- Contracts: `CheckpointBoundedReaderTests` 3/3 passed, including `C1381_Project_read_budget_excludes_startup_delay`. `CheckpointSourceStateTests.untracked_non_utf8_name_is_never_read` passed. `CheckpointContractDependencyTests.Contracts_keep_only_the_required_hosts` passed. All passed on Linux, but the contracts project report is RED, so they have no receipt.
- `PlanCheckpointClassSelectionGuardTests` 6/6 passed, including `C2082_Repository_readers_belong_to_the_invariant_namespace`. `BuildOutputNestingTests.Own_output_stays_under_file_ceiling` passed with ceiling 15,000. The test prints no count when it passes; an independent count, `find tests/Antiphon.Tests/bin/Debug/net9.0 -type f`, gives 8,714. `TestLaneCategoryGuardTests` `every_test_class_is_tagged_unit_xor_integration` and `source_census_reports_the_real_untagged_class_among_fixture_text` passed. All are from CP-invariants-tests in the main run and rr2 (valid).
- `LandNonCodeSkipInvariantTests.C1385_RegistryMatchesNarrowGraph`: 2.20 s in the main run and 8.91 s in rr2, both well under the 45 s and 77 s limits.
- `CP-merge-subset-antiphon.migrations.tests`: green, 31/31, 178.1 s wall (93 s slot wait). Valid. `CheckpointTempLifecycleTests.setup_failure_runs_teardown` passed in the other run (2.06 s) and in rr4 (3.04 s).

## Rows
All 59 rows are listed in `transfer/ROWS.md`. It gives project, group, run, state, exec/pass/fail/skip, wall seconds, validation and rerun for each.

## Paths
Evidence root `.antiphon/cut16-linux-8P79zwDa/`. Original runs are in `.antiphon/checkpoints/<run>/`. Group logs with unedited CHECKPOINT and CHECKPOINT-TIMING lines are `main.log` and `other.log`, plus `rr1.log`–`rr6.log`. Load samples are `load-*.tsv`. Packs are `pack-*`. Validation output is `validate-*.txt`. Required-check extraction is `required-checks.txt`. The raw Antiphon.Tests discovery diag (27.3 MB) is left out of the archive; its sha256 is in `discovery/Antiphon.Tests/diag-sha256.txt`.

## Git
The task branch is untouched at the pin (`5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0`). Nothing was committed to it because the brief keeps HEAD at the pin. I did not change the rc ref, launch qualification, tag, publish or promote.
