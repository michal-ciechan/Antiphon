antiphon-checkpoints 20261225-120920-7e83
--- checkpoint report ---
run: 20261225-120920-7e83   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-120920-7e83/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-cut-LandNonCodeSkipTests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*/LandNonCodeSkipTests/* executed=130 passed=130 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-120920-7e83/rows/CP-cut-LandNonCodeSkipTests/run.trx slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=841782b7c1abc5b4be6d9de96e868458f13efc5ecf0e6e2ee107ce8eff433ed2
CHECKPOINT-TIMING CP-cut-LandNonCodeSkipTests waited=0s executed=293.686s wall=293.697s
PHASES CP-cut-LandNonCodeSkipTests slotWait=0s build=52.2008203s startup=34.1800591s testsWall=246.1014214s teardown=7.0799556s hostWall=287.3614355s
SLOW CLASS Antiphon.Tests.Application.LandNonCodeSkipTests 245s tests=130 (CP-cut-LandNonCodeSkipTests)
BUDGET wall=352.584s execution=352.583s admissionOnly=0.000s
unlisted: none (the tool ran no other build or test command)
wall: 5m52s  sequential-equivalent: 4m53s  builds: 24  max-concurrent-builds: 1  rows: 1 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-120920-7e83/report.md
verdict: GREEN exit=0
