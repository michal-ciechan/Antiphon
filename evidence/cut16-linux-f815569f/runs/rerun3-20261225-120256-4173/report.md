antiphon-checkpoints 20261225-120256-4173
--- checkpoint report ---
run: 20261225-120256-4173   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-120256-4173/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-invariants-antiphon.tests.invariants commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*.Invariants/*/* executed=296 passed=296 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-120256-4173/rows/CP-invariants-antiphon.tests.invariants/run.trx slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=64f375390e660bdf534ab3dce686f29563007a55f06aab6ad2d761baf3e37bfa
CHECKPOINT-TIMING CP-invariants-antiphon.tests.invariants waited=0s executed=133.257s wall=133.267s
PHASES CP-invariants-antiphon.tests.invariants slotWait=0s build=16.3315487s startup=6.1375402s testsWall=121.4887045s teardown=0.769636s hostWall=128.3958804s
SLOW CLASS Antiphon.Tests.Invariants.PlanCoverageBindingInvariantTests 100s tests=3 (CP-invariants-antiphon.tests.invariants)
BUDGET wall=155.795s execution=155.795s admissionOnly=0.000s
unlisted: none (the tool ran no other build or test command)
wall: 2m35s  sequential-equivalent: 2m13s  builds: 24  max-concurrent-builds: 1  rows: 1 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-120256-4173/report.md
verdict: GREEN exit=0
