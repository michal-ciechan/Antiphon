# CARD-2440 · Cold reset targets

The [investigation](../../investigations/2026-12-23-card-2440-cold-reset-quarantines-server2-workspace-slots-and-stalls-all-dispatch.md)
records a retired runner advertising cached slot support. In `WorkspaceSlots.Run`, skip rows with
`unavailableReason` equal to `retired` during the existing `--all-runners` selection.
`SessionRunnerCatalogue.IneligibleReason` gives retirement precedence over drain.
Keep other slot-capable rows, explicit targets and post-reset gates unchanged.

## Performance budget

Use the CARD-2503 estimates for this class, provisional until the two CP-1 receipts
are available (CARD-1404). Allow 10 minutes to build and 2 for the driver, including
under one second for the new in-process cases. Each owns one token file and a recording
transport, with zero child processes, network calls, shared setup or sleeps on either OS.
CP-2 reuses the green build. Allow 2 minutes for CP-3's separate project and 1 for its driver.
Keep checkpoint deadlines unchanged. Record slot waits separately from build and run time
in `.antiphon/checkpoints/<run-id>/report.json` and durations in each row's TRX.

## Verification design

- V-1. Two capable rows, one live and one retired while draining. Require just the live POST,
  the post-reset summary and exit 0. Before the fix expect the extra POST to fail this test.
- R-1. Naming the same retired runner sends the POST directly and reports HTTP 503,
  `phone_home_unavailable` and exit 1. A drain alone still surfaces errors in the existing mixed case.
- R-2. Inspect the diff for unchanged quarantine and degraded exit checks. Run the matched
  test category, fixture cleanup and nightly impact rows once at the fixed SHA.
- PC-1 (pending SourceLanding Mutation). Remove the retirement skip. Run only
  `/*/*/C1960WorkspaceSlotsScriptTests/Cold_reset_all_runners_skips_a_retired_runner_with_cached_slot_support`,
  require the extra POST failure, restore and run the same method green.

### Checkpoints

Run CP-1 at the test commit, then CP-1 through CP-3 at the fix. Inspect fresh TRX for every method and argument.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | tests/Antiphon.Tests -> bin-c2440-reset/ | targets | `/*/Antiphon.Tests.Scripts/C1960WorkspaceSlotsScriptTests/*` | V-1, R-1 | C1960WorkspaceSlotsScriptTests | 16 | 12 |
| CP-2 | S1 | CP-1 | impact | `/*/*/(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(TestLaneCategoryGuardTests*)/*` | R-2 | LiveLaneRunnerTests, NightlyCoreGoldenTests, TestLaneCategoryGuardTests | 39 | 2 |
| CP-3 | S1 | tests/Antiphon.Tests.Invariants -> bin-c2440-cleanup/ | cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | R-2 | TestFixtureCleanupGuardTests | 1 | 3 |
