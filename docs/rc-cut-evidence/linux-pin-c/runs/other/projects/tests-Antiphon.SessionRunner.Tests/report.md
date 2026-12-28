antiphon-checkpoints 20261228-075836-d26c
--- checkpoint report ---
run: 20261228-075836-d26c   manifest: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/manifest.resolved.yaml
commit: 7501a3243271c5f54ef7e415ed87eef1f628a957  branch: feat/card-task-589b2fed  worktree: /work/worktrees/ws-31-d3  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 7501a3243271c5f54ef7e415ed87eef1f628a957 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-sessionrunner commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=ok filter=/*/*/(C0824WorkspaceSlotCustodyTests*)|(C1677TempFamilyRegistryTests*)|(ProcessSpawnLimitTests*)/* executed=89 passed=89 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-sessionrunner/run.trx slot=granted waited=94s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=8c1065b4fbe3d7ed40d7cbb8bad3744fae50539767b745b29ffe8801185cbf32
CHECKPOINT-TIMING CP-merge-subset-sessionrunner waited=94s executed=42.234s wall=136.292s
PHASES CP-merge-subset-sessionrunner slotWait=276s build=13.7475795s startup=3.2095351s testsWall=30.5379378s teardown=0.7118047s hostWall=34.4592776s
CHECKPOINT CP-invariants-sessionrunner commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=reused filter=/*/*.Invariants/*/* executed=92 passed=92 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-invariants-sessionrunner/run.trx slot=granted waited=57s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=f4c5bb19a863678264c2452297b8802d5ef74341a1f6dde7ce7e38709fa0787a
CHECKPOINT-TIMING CP-invariants-sessionrunner waited=57s executed=7.731s wall=64.747s
PHASES CP-invariants-sessionrunner slotWait=57s build=0s startup=2.3614621s testsWall=0.5908243s teardown=0.3499156s hostWall=3.3022022s
BUDGET wall=3961.599s execution=2241.172s admissionOnly=1720.426s
unlisted: none (the tool ran no other build or test command)
wall: 66m01s  sequential-equivalent: 3m21s  builds: 1  max-concurrent-builds: 1  rows: 2 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/projects/tests-Antiphon.SessionRunner.Tests/report.md
verdict: GREEN exit=0
