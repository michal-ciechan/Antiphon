antiphon-checkpoints 20261225-111410-eef0
--- checkpoint report ---
run: 20261225-111410-eef0   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.gitinprocess.tests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*/(InProcessGitCommandsTests*)|(LibGit2VsGitDifferentialTests*)|(LibGit2VsGitJunctionTests*)|(LibGit2VsGitWorkingTreeVerdictTests*)|(LibGit2VsGitWorktreeListTests*)/* executed=126 passed=126 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-antiphon.gitinprocess.tests/run.trx slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=209385bb10aef71aa28016bf287506483473618e52f7488b7aa8dd4cf64c2f9f
CHECKPOINT-TIMING CP-merge-subset-antiphon.gitinprocess.tests waited=0s executed=38.972s wall=38.976s
PHASES CP-merge-subset-antiphon.gitinprocess.tests slotWait=9s build=18.263166s startup=4.4350253s testsWall=28.6874097s teardown=0.7502526s hostWall=33.8726875s
SLOW CLASS Antiphon.Tests.Infrastructure.LibGit2VsGitWorkingTreeVerdictTests 89s tests=90 (CP-merge-subset-antiphon.gitinprocess.tests)
CHECKPOINT CP-invariants-antiphon.gitinprocess.tests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-invariants-antiphon.gitinprocess.tests/run.trx slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=142fb45839d2207aadf928079e496c8a60bc89a978373ce4e1835de1411091c6
CHECKPOINT-TIMING CP-invariants-antiphon.gitinprocess.tests waited=0s executed=14.722s wall=14.763s
PHASES CP-invariants-antiphon.gitinprocess.tests slotWait=0s build=0s startup=3.7974093s testsWall=4.4368865s teardown=0.4289711s hostWall=8.6632668s
BUDGET wall=2224.795s execution=2049.634s admissionOnly=175.161s
unlisted: none (the tool ran no other build or test command)
wall: 37m04s  sequential-equivalent: 0m53s  builds: 1  max-concurrent-builds: 1  rows: 2 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/projects/tests-Antiphon.GitInProcess.Tests/report.md
verdict: GREEN exit=0
