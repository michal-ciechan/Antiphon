antiphon-checkpoints 20261225-111410-eef0
--- checkpoint report ---
run: 20261225-111410-eef0   manifest: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/manifest.resolved.yaml
commit: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0  branch: feat/card-task-f815569f  worktree: /work/worktrees/ws-29-d7  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-cut-C0824WorkspaceSlotResetTests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=ok filter=/*/*/C0824WorkspaceSlotResetTests/* executed=48 passed=48 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-cut-C0824WorkspaceSlotResetTests/run.trx slot=granted waited=17s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=ff9dbaaa0e9d74260bbe6e8f88aca5601335af45ca1eecb196713b0720139d3e
CHECKPOINT-TIMING CP-cut-C0824WorkspaceSlotResetTests waited=17s executed=39.148s wall=56.295s
PHASES CP-cut-C0824WorkspaceSlotResetTests slotWait=95s build=42.8624957s startup=5.0075613s testsWall=26.8839836s teardown=0.5647559s hostWall=32.456301s
CHECKPOINT CP-merge-subset-sessionrunner commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*/(C0824WorkspaceSlotCustodyTests*)|(C1677TempFamilyRegistryTests*)|(ProcessSpawnLimitTests*)/* executed=85 passed=85 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-merge-subset-sessionrunner/run.trx slot=granted waited=37s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=1ea4ea961f22ea9bec6add5fa3d3a7701e8ff88b518ebacd7be2e0669f95f806
CHECKPOINT-TIMING CP-merge-subset-sessionrunner waited=37s executed=54.030s wall=91.295s
PHASES CP-merge-subset-sessionrunner slotWait=37s build=0s startup=5.0306724s testsWall=40.0283343s teardown=0.9462511s hostWall=46.0052578s
CHECKPOINT CP-cut-C0824WorkspaceSlotRehomeTests commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*/C0824WorkspaceSlotRehomeTests/* executed=36 passed=36 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-cut-C0824WorkspaceSlotRehomeTests/run.trx slot=granted waited=21s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=fca5cdc7581548788334defc18e985fd4ab0923342a29c9787fb20e5885b13fd
CHECKPOINT-TIMING CP-cut-C0824WorkspaceSlotRehomeTests waited=21s executed=94.214s wall=124.440s
PHASES CP-cut-C0824WorkspaceSlotRehomeTests slotWait=21s build=0s startup=67.0214185s testsWall=21.4001736s teardown=0.2502999s hostWall=88.6718917s
CHECKPOINT CP-invariants-sessionrunner commit=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 build=reused filter=/*/*.Invariants/*/* executed=91 passed=91 failed=0 skipped=0 trx=/work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/rows/CP-invariants-sessionrunner/run.trx slot=granted waited=18s dirty=0 source=5e425c31706ea94f9b7a6c8b13304d8bac7e2ec0 sourceState=clean buildSource=verified sourceMode=strict trxSha256=b8f3ec5cc087b0b39c25a46c404f6ac30c43a1baa1819904c2babbcc003d94e9
CHECKPOINT-TIMING CP-invariants-sessionrunner waited=18s executed=9.938s wall=27.966s
PHASES CP-invariants-sessionrunner slotWait=18s build=0s startup=3.6921344s testsWall=1.2917778s teardown=0.7851701s hostWall=5.7690824s
BUDGET wall=2224.795s execution=2049.634s admissionOnly=175.161s
unlisted: none (the tool ran no other build or test command)
wall: 37m04s  sequential-equivalent: 4m59s  builds: 1  max-concurrent-builds: 1  rows: 4 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-29-d7/.antiphon/checkpoints/20261225-111410-eef0/projects/tests-Antiphon.SessionRunner.Tests/report.md
verdict: GREEN exit=0
