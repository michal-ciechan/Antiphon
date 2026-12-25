# CARD-2082 follow-up: invariant lane before and after the split

Measured on the Windows laptop (i9-13900H, 2026-11-30). Each run was the built test host with
`--treenode-filter "/*/*/*/*[Category=RepositoryInvariant]" --report-trx`, one at a time under the shared
heavy-build lock, so the hosts did not compete. "Duration" is the MTP run duration. "Test-seconds" is the
sum of the TRX per-test durations.

## Before: origin/master `9daec1380b`

| Project | Tests | Classes | Duration | Test-seconds |
|---|---:|---:|---:|---:|
| Antiphon.Tests | 627 (611 passed, 13 failed, 3 skipped) | 140 | 4m 37.8s | 1227.6 |

## After: this branch

| Project | Tests | Classes | Duration | Test-seconds |
|---|---:|---:|---:|---:|
| Antiphon.Tests.Invariants | 219 (218 passed, 1 failed) | 61 | 1m 39.7s | 149.0 |
| Antiphon.Tests | 373 (358 passed, 12 failed, 3 skipped) | 67 | 2m 27.4s | 493.6 |
| Antiphon.Server.Persistence.Tests, `Antiphon.Tests.Migrations` (no longer in the lane) | 35 (35 passed) | 12 | 8.3s | 58.0 |

627 = 219 + 373 + 35. The 35 migration and model cases leave the always-run lane. The
`persistence-model-checks` row of `tests/impacted-classes.json` selects them when `server/Migrations/**`,
`server/Infrastructure/Data/**` or `server/Domain/**` changes.

The invariant project builds in seconds once its references are built. It needs neither the
Antiphon.Tests build, the server nor PostgreSQL. Its 219 cases run in about 1m 40s.
PlanCoverageBindingInvariantTests is 121 of its 149 test-seconds. The Antiphon.Tests remainder fell from
4m 38s to 2m 27s. Run one after the other, the two hosts take about 4m 07s. Run as separate checkpoint
rows in parallel, the lane takes as long as the slower row, about 2m 30s.

The invariant classes of the other owning projects (Agents.Pty, E2E, GitInProcess, MarkdownPdf, Messaging,
PtyHost, Resilience, Server.Git, SessionRunner) did not change and were not re-measured.

## Failures present before and after

The same 13 cases fail on origin/master and on the branch. One of them,
StableBuildOutputDocumentationTests C1627, moved to Antiphon.Tests.Invariants. None is caused by the split:

- C1514LandingSplitBudgetTests.C1410_MeasuredCostGroups
- NativeLinuxPolicyWitnessTests.Policy_rows_require_pinned_attribute
- NativeLinuxPolicyWitnessMutationTests: Shipped_legacy_digest_is_pinned_across_checkout_line_endings (2 cases),
  New_exclusion_without_marker_fails, Lookalike_attribute_identity_is_rejected, Marker_pin_and_origin_are_enforced
- RcCoverageAdmissionTests.Windows_and_linux_obligations_remain_exact
- StableBuildOutputDocumentationTests.C1627_build_guidance_says_one_lease_per_build_never_around_a_loop (SKILL.md)
- RollingProductionMountInvariantTests.Shipped_v218_compose_has_eleven_bind_entries
- LiveLaneInventoryInvariantTests.EveryLiveGateHasDisposition
- HistoricalCheckpointCaseSelectionTests.C2082_Historical_rows_keep_their_expanded_cases. The CP-51 and
  CP-78 rows of the CARD-1610 plan miss cases that CARD-1729 phase 4 moved to Antiphon.Tests.Scripts.
- LiveLaneFingerprintInvariantTests.Stable_checkout_inputs
