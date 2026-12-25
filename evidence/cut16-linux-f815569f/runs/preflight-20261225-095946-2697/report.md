antiphon-checkpoints 20261225-095946-2697
--- checkpoint report ---
run: 20261225-095946-2697   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-095946-2697/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-invariants-merge-main commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/Antiphon.Tests.Invariants/(TestLaneCategoryGuardTests*)|(DerivedImpactIndexInvariantTests*)|(PlanCheckpointClassSelectionGuardTests*)/(every_test_class_is_tagged_unit_xor_integration*)|(source_census_reports_the_real_untagged_class_among_fixture_text*)|(committed_index_matches_the_builder*)|(merge_process_names_the_regenerate_step*)|(solution_build_produces_the_regenerate_driver*)|(Plan_checkpoint_rows_select_declared_test_classes_or_are_retired*) executed=6 passed=6 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-095946-2697/rows/CP-invariants-merge-main/run.trx slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=a01a81cb78d134b7c049bec35585d6097f55efad9ba1004fe7a33cf830c73ce6
CHECKPOINT-TIMING CP-invariants-merge-main waited=0s executed=92.256s wall=92.276s
PHASES CP-invariants-merge-main slotWait=0s build=425.0272682s startup=19.0585178s testsWall=65.3727325s teardown=0.4782912s hostWall=84.9095405s
CHECKPOINT CP-invariants-merge-cleanup commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-095946-2697/rows/CP-invariants-merge-cleanup/run.trx slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=9db99512a9406db725cf71de8d856766ca87be3f457363d7d4dd34196cf87b83
CHECKPOINT-TIMING CP-invariants-merge-cleanup waited=0s executed=18.956s wall=18.960s
PHASES CP-invariants-merge-cleanup slotWait=0s build=21.1851789s startup=3.594705s testsWall=9.9418064s teardown=0.3168605s hostWall=13.8533713s
BUDGET wall=563.268s execution=563.265s admissionOnly=0.003s
unlisted: none (the tool ran no other build or test command)
wall: 9m23s  sequential-equivalent: 1m51s  builds: 2  max-concurrent-builds: 1  rows: 2 green 0 red 0 skipped
PROJECT tests/Antiphon.Tests verdict=GREEN exit=0 rows=1 receipt=projects/tests-Antiphon.Tests/report.json
PROJECT tests/Antiphon.Tests.Invariants verdict=GREEN exit=0 rows=1 receipt=projects/tests-Antiphon.Tests.Invariants/report.json
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-095946-2697/report.md
verdict: GREEN exit=0
