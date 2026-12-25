antiphon-checkpoints 20261225-111410-eef0
--- checkpoint report ---
run: 20261225-111410-eef0   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.agents.pty.tests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*/(ProcessSpawnLimitTests*)/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.agents.pty.tests/run.trx slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=397ccfb86d97d2a9675e4a7a16fa7288f0a757e1880f5dbafc23c5c0112bf8bf
CHECKPOINT-TIMING CP-merge-subset-antiphon.agents.pty.tests waited=0s executed=11.589s wall=11.596s
PHASES CP-merge-subset-antiphon.agents.pty.tests slotWait=26s build=25.9091699s startup=5.1119281s testsWall=0.0475215s teardown=0.6525037s hostWall=5.8119532s
CHECKPOINT CP-invariants-antiphon.agents.pty.tests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*.Invariants/*/* executed=16 passed=16 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-invariants-antiphon.agents.pty.tests/run.trx slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=04627f2c3cf89d23118b557206d1909e500c2c3d7e06d541c4455fb45db597d1
CHECKPOINT-TIMING CP-invariants-antiphon.agents.pty.tests waited=0s executed=30.688s wall=30.699s
PHASES CP-invariants-antiphon.agents.pty.tests slotWait=0s build=0s startup=4.6021424s testsWall=21.5080456s teardown=0.3184288s hostWall=26.4286167s
BUDGET wall=2224.795s execution=2049.634s admissionOnly=175.161s
unlisted: none (the tool ran no other build or test command)
wall: 37m04s  sequential-equivalent: 0m42s  builds: 1  max-concurrent-builds: 1  rows: 2 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/projects/tests-Antiphon.Agents.Pty.Tests/report.md
verdict: GREEN exit=0
