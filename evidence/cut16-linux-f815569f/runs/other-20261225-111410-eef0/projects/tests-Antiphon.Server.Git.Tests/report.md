antiphon-checkpoints 20261225-111410-eef0
--- checkpoint report ---
run: 20261225-111410-eef0   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.server.git.tests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*/(GitIndexLockTests*)/* executed=11 passed=11 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.server.git.tests/run.trx slot=granted waited=21s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=72832d69137503107db80bf21fd0a35e74972e650de5b7a2afd975589f0efc72
CHECKPOINT-TIMING CP-merge-subset-antiphon.server.git.tests waited=21s executed=13.054s wall=34.129s
PHASES CP-merge-subset-antiphon.server.git.tests slotWait=50s build=14.739702s startup=6.065913s testsWall=0.0756364s teardown=0.5323207s hostWall=6.67387s
CHECKPOINT CP-invariants-antiphon.server.git.tests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-invariants-antiphon.server.git.tests/run.trx slot=granted waited=19s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=7a2775a88bcb7cd95fb3d69f7fd78ba47328c807e8445c9f981368f826d0eb34
CHECKPOINT-TIMING CP-invariants-antiphon.server.git.tests waited=19s executed=17.951s wall=36.970s
PHASES CP-invariants-antiphon.server.git.tests slotWait=19s build=0s startup=3.6504685s testsWall=6.2483341s teardown=0.64092s hostWall=10.5397226s
BUDGET wall=2224.795s execution=2049.634s admissionOnly=175.161s
unlisted: none (the tool ran no other build or test command)
wall: 37m04s  sequential-equivalent: 1m11s  builds: 1  max-concurrent-builds: 1  rows: 2 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/projects/tests-Antiphon.Server.Git.Tests/report.md
verdict: GREEN exit=0
