antiphon-checkpoints 20261225-111410-eef0
--- checkpoint report ---
run: 20261225-111410-eef0   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.resilience.tests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*/(DatabaseReadResilienceTests*)|(HttpReadResilienceTests*)|(HttpResilienceRegistrationTests*)|(ResilienceBudgetTests*)|(ResilienceCircuitTests*)|(ResilienceOptionsAndTelemetryTests*)|(ResiliencePredicateTests*)/* executed=60 passed=60 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.resilience.tests/run.trx slot=granted waited=49s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=e83c6823c6ebd4bd42d65cadfa33e690c0cc2adc8388bf3ec95ed96d7f5fbe9e
CHECKPOINT-TIMING CP-merge-subset-antiphon.resilience.tests waited=49s executed=48.922s wall=98.044s
PHASES CP-merge-subset-antiphon.resilience.tests slotWait=49s build=20.8056484s startup=20.8861025s testsWall=19.2730778s teardown=3.3963788s hostWall=43.5555591s
CHECKPOINT CP-invariants-antiphon.resilience.tests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*.Invariants/*/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-invariants-antiphon.resilience.tests/run.trx slot=granted waited=13s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=446bc319739b5f94bc001b350f51ccac2725e643ca2a806455f6fa5a76084080
CHECKPOINT-TIMING CP-invariants-antiphon.resilience.tests waited=13s executed=11.573s wall=24.614s
PHASES CP-invariants-antiphon.resilience.tests slotWait=13s build=0s startup=3.3511259s testsWall=1.4326641s teardown=0.6662527s hostWall=5.4500425s
BUDGET wall=2224.795s execution=2049.634s admissionOnly=175.161s
unlisted: none (the tool ran no other build or test command)
wall: 37m04s  sequential-equivalent: 2m02s  builds: 1  max-concurrent-builds: 1  rows: 2 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/projects/tests-Antiphon.Resilience.Tests/report.md
verdict: GREEN exit=0
