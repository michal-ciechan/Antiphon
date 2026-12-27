# CARD-2810: tests nobody runs (investigation, 2026-12-27)

Task 2d6cf23c, read-only. Worktree HEAD `160a45d9226b964b2b7647fb83164fd5296963db`.
Evidence folder (outside the repository): `C:\Antiphon\evidence\card-2810-2d6cf23c\`
(scripts `no_result_classes.py` and `linux_only_methods.py`, TRX lists, outputs `out-strict\`, `out-broad\`,
selector outputs `next-cut-selection-*.json`, `narrow-*.json`).

## Verdict

Confirmed, reconstructed from stored records. Two gaps hid the failure. **The nightly does not exist.** It has
never been registered in Windmill, and its state folder has not changed since 2026-09-04. **The release run
never runs Windows-excluded "Linux-only" tests on Linux.** `RunnerLinuxCompilerPolicyTests` is excluded from the
Windows lane with the reason "Linux-only". Its siblings in that exclusion list carry the words "remains required on
Linux". But the Linux half of a release runs a fixed list of 4 + 87 companion cases, and the credit check
*requires* exactly that list. No release run since at least 2026-12-17 has executed the class anywhere. It was
not selected-then-overlooked, not credited from an older run, and not red-and-ignored. It was excluded and never
owed.

## 1. Why no release run reported it

| # | Statement | Evidence |
|---|---|---|
| 1 | The class is excluded on the Windows lane, whole class, owner CARD-1906, reason "Linux-only by construction: deployment grammar and Compose rendering use bash and POSIX fixture paths ...". | `tests/test-execution-policy.json:2117-2123` (class row at line 2119, `"platform": "windows"`) |
| 2 | rc/2026-12-26 (published v1.20261226.0-rc.2, run 8535b232, outcome green) lists the failing method as `disposition: excluded` with that reason. | `C:\Antiphon\releases\candidates\rc-2026-12-26-746d22b4e9ce\logs\2026-12-26-1854-8535b232\summary.json`, `suiteExclusions.antiphon[421]` (siblings [389]-[423]) |
| 3 | rc/2026-12-23 (published v1.20261226.0-rc.1, run da27f35b, outcome green) has the same record. | `...\rc-2026-12-23-de5b80e9ff73\logs\2026-12-25-2254-da27f35b\summary.json`, `suiteExclusions.antiphon` entry for `Saved_values_render_and_survive_each_named_phase_independently` |
| 4 | No Windows TRX of either run, nor of rc/2026-12-26's first cut 20f1a6cc (387 TRX), contains the class. | 36 / 19 / 387 TRX in those log folders, 0 hits for `RunnerLinuxCompilerPolicy` |
| 5 | Not credited from an older run: no carry or seed file names it. | `attempts\8535b232\restart-carry.json`, `attempts\da27f35b\restart-carry.json`, every `prior-failures-seed.json`: 0 hits |
| 6 | The Linux companion of both releases ran exactly 4 Antiphon.Tests rows (3 `C2368CheckpointSlotLayoutTests` methods and `HealthEndpointTests.C495_VersionAdvertisesLandV2`) and 4 SessionRunner rows (C0824 slot reset/rehome/custody). Verdict GREEN. | `candidates\rc-2026-12-26-746d22b4e9ce\linux\Antiphon.Tests\20261226-152116-c2e0\manifest.resolved.yaml` (CP-1..CP-4 filters), the same for `rc-2026-12-23-de5b80e9ff73\linux\Antiphon.Tests\20261225-202707-94b7`; plans `docs/rc-cut-plan/linux-admission/plan-antiphon-tests.md:9-12`, `plan-sessionrunner-tests.md:9-12` |
| 7 | That list is hard-coded and enforced: the Linux discovery and the Linux TRX census must equal `Companion(project)` exactly, so a broader Linux run cannot even be attached to the release credit. | `scripts/lib/Antiphon.Nightly/RcImpactCredit.cs:772-774` (`AntiphonTestsCompanion`), `:776-801` (`Companion`), `:877-878` (discovery must equal it), `:864` (`impact-linux-census`, the TRX census must equal it) |
| 8 | Nothing anywhere turns "The case remains required on Linux" into an obligation. The text exists only as a reason string. No code reads it. | `grep "remains required on Linux"` in `scripts/lib`: no hits. 125 `"platform": "windows"` rows in `tests/test-execution-policy.json` |
| 9 | The impact index does not know the class is Linux-only: `linuxOnly` holds one class (`PlatformTaxonomyClassFilterTests`), so selection marks it `lanes: ["portable"]`. | `tests/derived-impact-index.json:150` (`linuxOnly`), `:116` (`windowsOnly`, 32 entries) |
| 10 | Selection did not matter. rc/2026-12-20 (9bdb52ca) *selected* the class (`lanes: ["portable"]`, reason `declared`/`derived`), and the Windows exclusion still dropped it. rc/2026-12-26's first cut (20f1a6cc, 2454 classes) and every rc/2026-12-23 cut did not select it. The published attempts were restarts with `classes: []`. | `candidates\rc-2026-12-20-f7201d37f7ac\attempts\9bdb52ca\restart-selection.json` (class entry), `rc-2026-12-26-ee1243de4de5\attempts\20f1a6cc\restart-selection.json` (absent), `rc-2026-12-26-746d22b4e9ce\attempts\8535b232\restart-selection.json` (`mode: restart`, `classes: []`) |
| 11 | The breaking commit would not have selected the class even in a cut that ran it. Commit 86ca5d4de8 changed `docker-compose.server2-runner.yml`. The class reads that file at run time through a node fixture, and the index has no such edge. `impacted-classes --range 86ca5d4de8~1..86ca5d4de8 --release-uncapped` selects 750 classes, and this class is not among them. | `scripts/fixtures/c1906-compiler-policy-compose.mjs:235` reads the compose file; `tests/derived-impact-index.json:1760` (compose path, 25 classes, not this one) and `:30327` (capped entry, 26 classes); `narrow-86ca5d4de8.json` in the evidence folder |
| 12 | Cut-time Linux packs kept in the release root also never ran it (0 hits in every `linux*` TRX under `C:\Antiphon\releases\task-*`). | `trx-broad.txt`, `out-broad\classes.csv` (class still listed) |

Classification: **excluded on Windows, owed on Linux, and never run on Linux.** Not "never selected", not "credited",
not "red and overlooked".

Uncertainty: release-root TRX before 2026-12-17 were not kept (`rc-2026-12-07.30-*` and `rc-2026-12-16-*` hold only
`logs\timing-*`), so for 2026-11-29 to 2026-12-16 the claim rests on the same unchanged exclusion and the same
companion design, not on a TRX search.

## 2. Classes with no real result since 2026-12-01

Method: `no_result_classes.py`. The census is the 3,333 .NET test classes of the 52 `*-profile.discovery.json`
files of run 20f1a6cc (rc/2026-12-26 first cut, full discovery). Exclusions come from that run's
`summary.json`. A real result means a Passed or Failed `UnitTestResult` in any TRX. Carry, credit and skips do
not count. TUnit class-data suffixes (`Foo(Factory)`) are normalised. Two TRX sets were used:

- strict: 5,348 TRX under `C:\Antiphon\releases\candidates\**` dated 2026-12-01 or later (in practice 12-17 to 12-27, see the uncertainty above);
- broad: 9,721 TRX, which adds cut packs, rehearsals and Linux packs under `C:\Antiphon\releases\task-*`.

The nightly contributes nothing (section 3). Vitest/client suites are out of scope.

| Reason | strict | broad |
|---|---:|---:|
| Whole class excluded on Windows as Linux-only, never run on Linux | 60 | 50 |
| Whole class excluded as opt-in, headed or real-provider canary | 47 | 46 |
| Excluded, other (QEMU placeholders, manual benchmarks, live-quota, native Linux pin/argv) | 13 | 13 |
| Never selected (not excluded, no result) | 0 | 0 |
| **Total without a real result** | **120** | **109** |

Every class without a result is a declared exclusion. The wide December cuts (rc/2026-12-17, 12-20, 12-22)
ran nearly everything else on Windows at least once. At method level the hole is larger than at class level.
Of the 804 distinct (class, method) pairs excluded on Windows with a Linux-only reason, **694 never produced a
real result** in any release-root TRX. Only 110 ran on Linux, all in cut-time packs (`out-broad\linux-only-methods.json`).
The largest owners of never-run Linux methods are CARD-1050 (115), CARD-1609 (75), CARD-1210 (58), CARD-0590 (31),
CARD-1901 (31), CARD-1561 (27) and CARD-1619 (27 in session-runner, 21 in antiphon, 20 in pty-host).

Also note: since 2026-12-23 both published releases were narrow restarts (`classes: []`). A class that last
ran on 12-17 has not run for 10 days, and nothing reports that.

### The 20 most important classes without a result (data, landing, delivery, rollout, deletion)

| # | Class (suite) | Methods | Owner | Protects |
|---|---|---:|---|---|
| 1 | VolumeRetirementContentTests (antiphon) | 36 | CARD-1609 | volume deletion during rollout |
| 2 | VolumeRetirementReceiptTests (antiphon) | 28 | CARD-1609 | deletion receipts |
| 3 | VolumeRetirementCloseExemptionTests (antiphon) | 7 | CARD-1609 | deletion exemptions |
| 4 | VolumeRetirementDockerTests (antiphon) | 4 | CARD-1609 | Docker volume retirement |
| 5 | RetiredTempContainerHostTests (antiphon) | 22 | CARD-1050 | retire-temp rollout phase |
| 6 | RollingProductionMountTests (antiphon) | 12 | CARD-1050 | production mounts in rollout |
| 7 | RollingVolumeRecycleDockerTests (antiphon) | 4 | CARD-1050 | volume recycle |
| 8 | C0824BranchDeletionRecycleAuditTests (antiphon) | 3 | CARD-0824 | branch deletion audit |
| 9 | C0824BranchRefsDeliveryTests (antiphon) | 4 | CARD-0824 | branch ref delivery (landing) |
| 10 | GithubCredentialHelperTests (antiphon) | 6 | CARD-0590 | Linux push credentials (landing) |
| 11 | C2126EvidenceRetentionTests (session-runner) | 9 | CARD-2126 | task evidence deletion; the same commit 86ca5d4de8 changed it |
| 12 | C2682WarmRetentionTests (session-runner) | 12 | CARD-2682 | slot trimming deletion |
| 13 | C1677TempSweepNativeTests (session-runner) | 8 | CARD-1677 | /tmp sweep deletion |
| 14 | TempRootSweepAnchoredDeleteTests (checkpoint-contracts) | 9 | CARD-1596 | anchored delete (symlink/FIFO safety) |
| 15 | SafeDeleteProcessBoundaryTests (checkpoint-contracts) | 2 | CARD-0590 | safe delete |
| 16 | C0824WorkspaceSlotOverflowTests (session-runner) | 10 | CARD-0824 | workspace slots (unpublished work) |
| 17 | UnixPtyDeliveryEnvelopeTests (agents-pty) | 7 | CARD-1907 | message delivery into Linux PTYs |
| 18 | PhoneHomeMirrorJoinTests (antiphon) | 6 | CARD-1032 | runner phone-home delivery |
| 19 | Card1619LinuxStopIntentTests (session-runner) | 15 | CARD-1619 | session stop on server2 runners |
| 20 | CheckpointRecoveryLinuxTests (checkpoint-contracts) | 10 | CARD-0590 | checkpoint custody recovery |

The full list with reasons is `out-strict\classes.csv` and `out-broad\classes.csv`.

## 3. The nightly

It did not run in December, and it has never run on a schedule. Its last result reached nobody.

- Windmill on server2 has **no schedule and no script** for `u/lndcobra/antiphon_nightly_tests`, and none for
  `antiphon_nightly_readiness`. `schedule` holds 11 rows, none of them nightly. `script where path like '%nightly%'`
  returns 0 rows. `v2_job` (retained from 2026-11-23) has no nightly job. All were read-only SELECTs on
  `windmill-windmill_db-1`, 2026-12-27.
- `C:\Antiphon\nightly\last-run.json`: the last attempt was 2026-09-04 17:48. It was a manual run of
  `feat/card-task-2aab4b1c` at 829e516a79, `succeeded: false`, `exitCode: 1`. There is no `last-complete-green.json`,
  no `last-monitor.json` and no `readiness-config.json`. The checkout `C:\Antiphon\nightly\checkout` is still at 829e516a79
  (2026-09-04).
- The CARD-0545 watchdog has no container and no systemd unit on server2, so nothing alerts on `script-missing`.
- Earlier plans recorded the same absence: `docs/superpowers/plans/2026-09-04-card-0124-overnight-windmill-nightly-card-plan.md:19`
  and `docs/superpowers/plans/2026-09-11-card-0487-scoped-dispatch-testing-plan.md:28`. The operator chose Hangfire
  over Windmill for Antiphon scheduling on 2026-09-23, after three cards stalled on Windmill registration.
- The docs still state that it runs: `AGENTS.md:79` ("Overnight build+test is Windmill `u/lndcobra/antiphon_nightly_tests`")
  and `docs/testing-and-build.md:2205-2207` ("intended Windmill registration"). Readers trust a backstop that is not there.

Even if it ran, it would be a Windows run with the same 125 `platform: windows` exclusions. It would not have
caught this class.

## 4. Smallest repair, with sizes

No new service. Each item reuses an existing mechanism.

1. **Weekly full Linux lane on server2 (closes this card's hole).** Add a checked-in checkpoint plan, for example
   `docs/rc-cut-plan/linux-weekly/plan.md`, run by the existing checkpoint runner on server2. Give it one row per
   project with a category filter for the Unit and Integration lanes of `Antiphon.Tests`,
   `Antiphon.SessionRunner.Tests`, `Antiphon.PtyHost.Tests`, `Antiphon.Agents.Pty.Tests` and
   `Antiphon.Tests.Checkpoints.Contracts`. Start it weekly with an existing **scheduled card action**
   (`ScheduleService`, `Start=Release`, `acceptSpend`; `server/Application/Services/ScheduleService.cs:569-590`).
   The card's brief says: run the plan, file or update one card per red class, and end. Size: 1 plan document,
   1 card, 1 schedule row. No production code, about half a day. Runtime: `Antiphon.Tests` takes about 25 minutes on
   Windows (CARD-0110); read the server2 figure from task a17eea4d before setting the row budgets. Keep it outside
   the release credit. `RcImpactCredit.cs:864,877-878` would refuse a wider companion.
2. **The release report names every class without a result in the last 14 days.** This is `no_result_classes.py`
   moved into `scripts/lib/Antiphon.Nightly`: the census from the run's discovery files, minus classes with a
   Passed or Failed result in any release-root or weekly-Linux TRX of the last 14 days. Print the list in the run
   summary and in the `publish-release --what-if` preview. It is advisory and does not block. Size: about 150-250
   lines of C# plus one test class.
3. **A known red gets an owner and an end date.** Add `until: <date>` to exclusion rows in
   `tests/test-execution-policy.json` that say "remains required on Linux", or that park a known red. Add one
   invariant test that fails when a date has passed. Size: about 50 lines and a data migration of the existing rows
   (125 windows rows).
4. **Correct the false claim.** Correct `AGENTS.md:79` and `docs/testing-and-build.md:2205` now. Register the nightly, or
   replace it with item 1. Registering or retiring it is the operator's choice. Size: a docs change.

Item 1 alone would have caught `RunnerLinuxCompilerPolicyTests` within a week. Item 2 would have named it in the
first release report after 2026-12-01.

## 5. Why-missed text

Required by `docs/orchestration-loop.md:1088-1100` (CARD-1781) and `:1102-1140` (CARD-0811). The CARD-0811 trigger
does not hold: `GET /api/stage-outcomes?cardId=35cf5692-...&stage=Review` for CARD-2126 has no Review row before
2026-12-10, so no Clean Review covers 86ca5d4de8. The five CARD-1781 items follow.

```
WHY-MISSED
1. introducing commit/card: 86ca5d4de893ed5c2e6ce4759a279da79028b8f1 (CARD-2126, "Schedule guarded runner
   retention and disk pressure admission", 2026-11-29). It added two HostStats volume lines to
   docker-compose.server2-runner.yml. The compose-equivalence fixtures c1906/c346 did not allow them.
   Repaired by 2566a83222e530591382500772b2fc4debddb095 (2026-12-27).
2. approving review(s): none recorded. /api/stage-outcomes has no CARD-2126 Review before 2026-12-10. The land
   came through the retention-slice repair merge d7492a47b1 (task ac678e37). Every later release run
   (rc/2026-12-17 .. rc/2026-12-26) ran an Impact selection on Windows plus the fixed Linux companion (4+87 cases).
3. why outside the selection: lane = Windows excluded the whole class (tests/test-execution-policy.json:2119,
   platform windows, "Linux-only"). The Linux companion is a fixed list (RcImpactCredit.cs:772-801) that does not
   include it. The impact index has no edge from docker-compose.server2-runner.yml to the class, because the read
   happens in scripts/fixtures/c1906-compiler-policy-compose.mjs:235. Category Unit.
4. cheapest pre-land check: `docker-compose.server2-runner.yml` -> `/*/*/RunnerLinuxCompilerPolicyTests/*`, run on a
   Linux runner (server2), not on Windows.
5. Exemption: none (first note for "Windows-excluded Linux-only class never run on Linux").
```

## The three newer reds on master 160a45d922

Method: `impacted-classes --range 9fc3189887..160a45d922 --release-uncapped --json`. 9fc3189887 is the merge base of
rc/2026-12-26 and master, so this is the range the next cut from master covers. The result has 2,593 classes,
`complete: false` (Directory.Build.props/targets allowlisted). Output: `next-cut-selection-9fc3189887..160a45d922.json`.

| Test | Selected by the next cut? | Excluded on Windows? | Would the next release run report it? |
|---|---|---|---|
| `ClosingReportNudgeLifecycleTests.Delivery_claim_racing_report_keeps_single_input_ownership` (Antiphon.Tests) | yes, `owedOnly` (broad owed paths such as `DelegationReportFormatter.cs`, `SessionMessageQueueService.*`) | no | **Yes, if it fails on Windows.** It runs in the Windows lane. If it is red only on Linux, no: the Linux companion does not include it. Not verified which platform shows the red. |
| `TaskSupervisionReceiptTests.C1610...` (Antiphon.Tests) | yes, `derived` (`CheckCompactionContinuationService.cs`, `SessionMessageQueueService*.cs`) | no | **Yes, if it fails on Windows.** It has the same Linux-only caveat. |
| `CliLauncherTests.The_real_cli_inputs_include_every_project_link_and_build_file` (Antiphon.Tests.Scripts) | yes, but only by accident (`derived` from `Antiphon.Nightly.csproj`, `Program.cs`, `LeaseTempDirectory.cs` changed by other commits) | no | **Yes, for this wide range.** The test is platform-neutral (`tests/Antiphon.Tests.Scripts/Scripts/CliLauncherTests.cs`). But the breaking commit alone does not select it: `impacted-classes --range 080c387f0f~1..080c387f0f` gives 122 classes without it (`narrow-080c387f0f.json`). A narrow hotfix or restart range would miss it. |
| `RunnerLinuxCompilerPolicyTests` (for comparison) | yes | **yes** | **No.** The fix 2566a83222 is not in 160a45d922, and a release run would still not execute the class. |

## Not done, noted

- Fix idea (not designed): make a `platform: windows` row with "required on Linux" create a Linux obligation that the release report counts, rather than a reason string.
- Did not run any test to find which platform shows the three newer reds.
- Did not query Hangfire's recurring jobs; Hangfire storage is in-memory and its worker is off in the Linux stack (`docs/investigations/2026-10-21-card-1401-postgres-server2-and-snapshots.md:130`), so a scheduled card action is the safer existing trigger.
