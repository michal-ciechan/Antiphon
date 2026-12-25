antiphon-checkpoints 20261225-111410-eef0
--- checkpoint report ---
run: 20261225-111410-eef0   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-invariants-antiphon.tests.invariants commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*.Invariants/*/* executed=296 passed=295 failed=1 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-invariants-antiphon.tests.invariants/run.trx slot=granted waited=88s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=94d079c39731d146da3ec78cd85c6e27c9090029df43d730868b64cdc6ac2883
CHECKPOINT-TIMING CP-invariants-antiphon.tests.invariants waited=88s executed=140.319s wall=228.519s
PHASES CP-invariants-antiphon.tests.invariants slotWait=174s build=18.1869242s startup=4.3682155s testsWall=128.9027165s teardown=0.8802889s hostWall=134.1512208s
FAILED Antiphon.Tests.Invariants.ShellFixtureLineEndingContractTests.Shell_scripts_are_forced_lf_by_gitattributes (CP-invariants-antiphon.tests.invariants) -> rows/CP-invariants-antiphon.tests.invariants/failures.md
SLOW CLASS Antiphon.Tests.Invariants.PlanCoverageBindingInvariantTests 108s tests=3 (CP-invariants-antiphon.tests.invariants)
BUDGET wall=2224.795s execution=2049.634s admissionOnly=175.161s
unlisted: none (the tool ran no other build or test command)
wall: 37m04s  sequential-equivalent: 3m48s  builds: 1  max-concurrent-builds: 1  rows: 0 green 1 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/projects/tests-Antiphon.Tests.Invariants/report.md
verdict: RED exit=1
