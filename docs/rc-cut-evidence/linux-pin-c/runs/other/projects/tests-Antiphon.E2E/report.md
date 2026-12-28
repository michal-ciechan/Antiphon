antiphon-checkpoints 20261228-075836-d26c
--- checkpoint report ---
run: 20261228-075836-d26c   manifest: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/manifest.resolved.yaml
commit: 7501a3243271c5f54ef7e415ed87eef1f628a957  branch: feat/card-task-589b2fed  worktree: /work/worktrees/ws-31-d3  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 7501a3243271c5f54ef7e415ed87eef1f628a957 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-invariants-e2e commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=reused filter=/*/*.Invariants/*/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-invariants-e2e/run.trx slot=granted waited=170s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=2681ff931378f4ad0b8f406b9f59f950928c1c1087c02b97a3f7b7bcb63de25f
CHECKPOINT-TIMING CP-invariants-e2e waited=170s executed=8.990s wall=179.089s
PHASES CP-invariants-e2e slotWait=190s build=29.7953212s startup=2.7873133s testsWall=0.1313421s teardown=0.5214542s hostWall=3.4401096s
CHECKPOINT CP-merge-subset-e2e commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=ok filter=/*/*/(ContractSnapshotTests*)|(LandDeliveryFixtureProbeTests*)/* executed=27 passed=27 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-e2e/run.trx slot=granted waited=182s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=471c8afb356410880dc28037af4141762bf83eb5d314fe02ebceaf3d68635363
CHECKPOINT-TIMING CP-merge-subset-e2e waited=182s executed=93.722s wall=275.879s
PHASES CP-merge-subset-e2e slotWait=182s build=0s startup=2.5541894s testsWall=78.1958633s teardown=2.367973s hostWall=83.1180253s
SLOW CLASS Antiphon.E2E.ContractSnapshotTests 72s tests=8 (CP-merge-subset-e2e)
BUDGET wall=3961.599s execution=2241.172s admissionOnly=1720.426s
unlisted: none (the tool ran no other build or test command)
wall: 66m01s  sequential-equivalent: 7m34s  builds: 1  max-concurrent-builds: 1  rows: 2 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/projects/tests-Antiphon.E2E/report.md
verdict: GREEN exit=0
