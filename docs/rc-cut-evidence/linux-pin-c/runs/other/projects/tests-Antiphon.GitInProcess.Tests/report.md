antiphon-checkpoints 20261228-075836-d26c
--- checkpoint report ---
run: 20261228-075836-d26c   manifest: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/manifest.resolved.yaml
commit: 7501a3243271c5f54ef7e415ed87eef1f628a957  branch: feat/card-task-589b2fed  worktree: /work/worktrees/ws-31-d3  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 7501a3243271c5f54ef7e415ed87eef1f628a957 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.gitinprocess.tests commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=ok filter=/*/*/(InProcessGitCommandsTests*)|(LibGit2VsGitDifferentialTests*)|(LibGit2VsGitJunctionTests*)|(LibGit2VsGitWorkingTreeVerdictTests*)|(LibGit2VsGitWorktreeListTests*)/* executed=132 passed=132 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-antiphon.gitinprocess.tests/run.trx slot=granted waited=0s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=e13d03f13c5054345160bebe5bd71b7b3553524a7e99d4fd63ea7585b896b600
CHECKPOINT-TIMING CP-merge-subset-antiphon.gitinprocess.tests waited=0s executed=18.542s wall=18.546s
PHASES CP-merge-subset-antiphon.gitinprocess.tests slotWait=80s build=16.3741658s startup=2.7322074s testsWall=11.5138676s teardown=0.6828966s hostWall=14.9289713s
CHECKPOINT CP-invariants-antiphon.gitinprocess.tests commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=reused filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-invariants-antiphon.gitinprocess.tests/run.trx slot=granted waited=108s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=12cb3944e721ea98d85becd057bd7bd2b28ea8d8d070ce637e10404591ec730c
CHECKPOINT-TIMING CP-invariants-antiphon.gitinprocess.tests waited=108s executed=35.407s wall=143.462s
PHASES CP-invariants-antiphon.gitinprocess.tests slotWait=108s build=0s startup=4.0267069s testsWall=25.3060581s teardown=0.703688s hostWall=30.0364531s
BUDGET wall=3961.599s execution=2241.172s admissionOnly=1720.426s
unlisted: none (the tool ran no other build or test command)
wall: 66m01s  sequential-equivalent: 2m42s  builds: 1  max-concurrent-builds: 1  rows: 2 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/projects/tests-Antiphon.GitInProcess.Tests/report.md
verdict: GREEN exit=0
