antiphon-checkpoints 20261225-111410-eef0
--- checkpoint report ---
run: 20261225-111410-eef0   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-invariants-e2e commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*.Invariants/*/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-invariants-e2e/run.trx slot=granted waited=65s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=498a448fce3580eee71b93eed6be6529a1cce9b8afd23eadcbff8d8472ff75a8
CHECKPOINT-TIMING CP-invariants-e2e waited=65s executed=6.629s wall=71.701s
PHASES CP-invariants-e2e slotWait=67s build=27.2017031s startup=2.751641s testsWall=0.1210931s teardown=0.5074856s hostWall=3.3802197s
CHECKPOINT CP-merge-subset-e2e commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*/(ContractSnapshotTests*)/* executed=8 passed=8 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-e2e/run.trx slot=granted waited=0s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=aa76f8a09ebfdd18b36a2d06b0768aade106d513b28e422cc91e94657a2b0805
CHECKPOINT-TIMING CP-merge-subset-e2e waited=0s executed=105.085s wall=105.138s
PHASES CP-merge-subset-e2e slotWait=0s build=0s startup=3.3402167s testsWall=93.7648283s teardown=1.9533239s hostWall=99.0583691s
SLOW CLASS Antiphon.E2E.ContractSnapshotTests 93s tests=8 (CP-merge-subset-e2e)
CHECKPOINT CP-cut-AntiphonAppFixtureHostPathTests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*/AntiphonAppFixtureHostPathTests/* executed=4 passed=4 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-cut-AntiphonAppFixtureHostPathTests/run.trx slot=granted waited=66s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=2c1a7dd663ecd75815458b409e360515c4dad03f15537a170b91451faf27b596
CHECKPOINT-TIMING CP-cut-AntiphonAppFixtureHostPathTests waited=66s executed=154.351s wall=220.787s
PHASES CP-cut-AntiphonAppFixtureHostPathTests slotWait=66s build=0s startup=3.8281827s testsWall=145.2257067s teardown=0.6451982s hostWall=149.6990874s
SLOW CLASS Antiphon.E2E.Fixtures.AntiphonAppFixtureHostPathTests 145s tests=4 (CP-cut-AntiphonAppFixtureHostPathTests)
BUDGET wall=2224.795s execution=2049.634s admissionOnly=175.161s
unlisted: none (the tool ran no other build or test command)
wall: 37m04s  sequential-equivalent: 6m37s  builds: 1  max-concurrent-builds: 1  rows: 3 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/projects/tests-Antiphon.E2E/report.md
verdict: GREEN exit=0
