# Group 1 split test timings

The two full suites ran sequentially on Linux runner `6434b33729aa` with 24 logical CPUs visible and .NET SDK 10.0.405. Both used source `f0257d3bfd1a93f5f5d800d557a0b80db4c6b417`, one Debug build per project, default parallelism and a 3,600-second test timeout.

Wall time is the lifetime of the gated `dotnet run --no-build` process, observed at 100 ms intervals. It includes test host startup and report writing. Slot wait is shown separately. Case and class times come from the TRX result rows. The sum includes time spent in cases that ran concurrently. Host load is Linux `/proc/loadavg` sampled at process start, every 15 seconds and at process exit.

| Suite | Cases | Passed | Failed | Skipped | Wall (s) | Case time sum (s) | Slot wait (s) |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Release | 1060 | 974 | 84 | 2 | 554.98 | 956.54 | 0 |
| Scripts | 1798 | 1662 | 106 | 30 | 998.04 | 1264.45 | 162 |

## Host load

| Suite | Run (UTC) | Samples | 1-min load mean (min–max) | 5-min load mean (min–max) | 15-min load mean (min–max) |
| --- | --- | ---: | ---: | ---: | ---: |
| Release | 16:18:20–16:27:35 | 38 | 25.77 (16.13–43.05) | 27.67 (22.89–32.84) | 27.26 (25.55–28.68) |
| Scripts | 16:32:46–16:49:24 | 68 | 20.36 (9.57–33.89) | 21.90 (16.94–28.40) | 23.95 (21.40–26.93) |

## Release

### Ten slowest classes

| Class | Cases | Total seconds |
| --- | ---: | ---: |
| `LandGraphEvaluationTests` | 185 | 385.98 |
| `EvidenceDeletionGuardTests` | 6 | 168.68 |
| `ReleaseGatePublicationAuthorityTests` | 15 | 62.41 |
| `ReleaseTagAllocatorTests` | 8 | 46.87 |
| `RcHistoricalEvidenceTests` | 3 | 43.03 |
| `EvidenceApprovedFixtureGuardTests` | 7 | 28.48 |
| `IncrementalSelectionSoundnessInvariantTests` | 2 | 27.60 |
| `ReleaseImpactRelationTests` | 19 | 25.87 |
| `IncrementalSelectionSoundnessTests` | 8 | 24.36 |
| `ReleaseImpactEvaluationTests` | 5 | 17.92 |

### Ten slowest cases

| Case | Seconds |
| --- | ---: |
| `LandGraphEvaluationTests.C1780_RealRepositoryFlagsReferencesOutsideTheSolution` | 71.55 |
| `RcHistoricalEvidenceTests.LargeSummaryIsBounded` | 42.59 |
| `EvidenceDeletionGuardTests.Verifies_exact_legacy_deletion` | 38.01 |
| `EvidenceDeletionGuardTests.Rejects_changed_legacy_or_resurrected_paths` | 37.08 |
| `EvidenceDeletionGuardTests.Rejects_wrong_inventory` | 36.62 |
| `EvidenceDeletionGuardTests.Rejects_missing_extra_or_non_deletions` | 34.39 |
| `IncrementalSelectionSoundnessInvariantTests.Recorded_owner_map_status_matches_the_committed_map` | 27.34 |
| `LandGraphEvaluationTests.RefusingFixtureRejectsEveryRemainingFlag` | 26.10 |
| `EvidenceApprovedFixtureGuardTests.Deletion_inventory_preserves_approved_fixtures` | 24.06 |
| `LandGraphEvaluationTests.C1483_S2_GlobReachabilityRefuses` | 18.61 |

## Scripts

### Ten slowest classes

| Class | Cases | Total seconds |
| --- | ---: | ---: |
| `LiveLaneDiscoveryTests` | 7 | 228.48 |
| `LiveLaneCensusTests` | 6 | 200.85 |
| `AntiphonCliLauncherTests` | 69 | 160.81 |
| `ImpactedClassesSelectorTests` | 76 | 80.32 |
| `DerivedImpactIndexTests` | 26 | 71.64 |
| `NightlyWatchdogCoreTests` | 14 | 53.21 |
| `CacheFixtureCompletionTests` | 19 | 44.06 |
| `RunCheckpointSourceScriptTests` | 27 | 27.48 |
| `NightlyVerificationContractTests` | 40 | 24.17 |
| `NightlyRunParityTests` | 1 | 24.08 |

### Ten slowest cases

| Case | Seconds |
| --- | ---: |
| `LiveLaneDiscoveryTests.ScratchResidue` | 224.57 |
| `LiveLaneCensusTests.FullCensusUnchangedRefusesWithoutContext` | 200.79 |
| `DerivedImpactIndexTests.override_file_names_exist_and_are_undeclared` | 35.01 |
| `NightlyRunParityTests.Launcher_and_in_process_runs_match_on_fixture_roots` | 24.08 |
| `NightlyWatchdogCoreTests.C545_OutageKinds` | 23.53 |
| `NightlyWatchdogCoreTests.C545_SnapshotShape` | 16.77 |
| `DerivedImpactIndexTests.s1_replay_matches_declaration_and_index_edges` | 16.58 |
| `C0824BranchDeletionRecycleAuditTests.C0824_legacy_mirror_blocks_runner_refs_and_origin_kept` | 14.09 |
| `AntiphonCliLauncherTests.Postgres_snapshot_launcher_passes_every_parameter_and_its_strings_verbatim` | 13.00 |
| `AntiphonCliLauncherTests.Watchdog_observer_and_autostart_launchers_pass_their_parameters` | 11.59 |

## Failures

Expected failures from the brief

| Suite | Cause | Cases |
| --- | --- | ---: |
| Release | C1483_S5 | 1 |
| Release | Generated timing JSON | 1 |
| Release | Stale policy hash (downstream) | 7 |
| Release | Stale policy hash | 74 |
| Scripts | Stale catalog hash | 1 |
| Scripts | Stale input digest | 1 |
| Scripts | Stale policy hash (downstream) | 8 |
| Scripts | Stale policy hash | 95 |

Other failures and their first error lines

| Suite | Case | First error line |
| --- | --- | --- |
| Release | `RcInputOwnersMapTests.RealE2EParseMatchesRegex` | `ShouldAssertException: misses` |
| Scripts | `NightlyRunTests.C487_G001` | `ShouldAssertException: _rows.Where(r => !r.Ok).Select(r => r.Name)` |

The downstream stale-hash attribution uses the shared fixtures and validation paths. Release cut and admission cases use the same policy inputs as explicit stale-hash failures. Scripts' prerequisite cases use the copied policy and stop before launching the tools. The generated timing JSON case could find no `discoverySeconds` value for `scripts-all.timing.json`.

In the Release E2E parser case, the parser and regex counted 27 and 28 cases in `ClientPageTests.cs`. The Scripts `C487_G001` fixture expected Windows-style checkout paths to be refused before the simulated Git calls. Four paths reached those calls on Linux.

Both runners returned exit 2 for assertion failures and completed within the 60-minute budget. TRX files are in the worktree at `.antiphon/split-group1-times/release-3600/release.trx` and `.antiphon/split-group1-times/scripts-3600/scripts.trx`.

## Rerun

Set `suite` to `Release` for the first run and `Scripts` for the second. Use a fresh results directory for each run.

```sh
suite=Release
project="tests/Antiphon.Tests.$suite"
results="$PWD/.antiphon/split-group1-times/repro-$suite"

scripts/antiphon build-slot --label "split-group1-$suite-build" -- \
  dotnet build "$project" -nodeReuse:false --nologo
scripts/antiphon build-slot --label "split-group1-$suite-run" -- \
  dotnet run --project "$project" --no-build -- \
    --timeout 3600s --no-progress --no-ansi --report-trx \
    --report-trx-filename "$suite.trx" --results-directory "$results"
```
