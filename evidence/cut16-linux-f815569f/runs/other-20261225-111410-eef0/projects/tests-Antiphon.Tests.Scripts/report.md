antiphon-checkpoints 20261225-111410-eef0
--- checkpoint report ---
run: 20261225-111410-eef0   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.tests.scripts commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*/(AppHostRestartTests*)/* executed=35 passed=35 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.tests.scripts/run.trx slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=6d42b9362f7921b5e1970e3d2e0e848eb47a07a740fd5250da582d02356194f8
CHECKPOINT-TIMING CP-merge-subset-antiphon.tests.scripts waited=0s executed=12.886s wall=12.899s
PHASES CP-merge-subset-antiphon.tests.scripts slotWait=9s build=67.4710758s startup=3.3626136s testsWall=4.1959201s teardown=0.504861s hostWall=8.0633947s
CHECKPOINT CP-cut-DelegateWatchScriptTests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*/DelegateWatchScriptTests/* executed=44 passed=44 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-cut-DelegateWatchScriptTests/run.trx slot=granted waited=13s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=84a83011d47151fe8847cc526b05b0d2dc68367d6e885e06728090a3757f2ead
CHECKPOINT-TIMING CP-cut-DelegateWatchScriptTests waited=13s executed=8.940s wall=21.962s
PHASES CP-cut-DelegateWatchScriptTests slotWait=13s build=0s startup=3.4002859s testsWall=0.5105019s teardown=0.4616114s hostWall=4.3723991s
CHECKPOINT CP-cut-RcFailureHistoryTests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*/RcFailureHistoryTests/* executed=4 passed=4 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-cut-RcFailureHistoryTests/run.trx slot=granted waited=2s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=a9c6a8bad7de4e601097f2896ac8b7453e2385863a3469904c49e5e1d9a0e61a
CHECKPOINT-TIMING CP-cut-RcFailureHistoryTests waited=2s executed=11.291s wall=13.298s
PHASES CP-cut-RcFailureHistoryTests slotWait=2s build=0s startup=2.2823513s testsWall=4.3329099s teardown=0.3866298s hostWall=7.0018909s
BUDGET wall=2224.795s execution=2049.634s admissionOnly=175.161s
unlisted: none (the tool ran no other build or test command)
wall: 37m04s  sequential-equivalent: 0m48s  builds: 1  max-concurrent-builds: 1  rows: 3 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/projects/tests-Antiphon.Tests.Scripts/report.md
verdict: GREEN exit=0
