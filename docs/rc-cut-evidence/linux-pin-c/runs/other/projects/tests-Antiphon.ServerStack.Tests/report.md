antiphon-checkpoints 20261228-075836-d26c
--- checkpoint report ---
run: 20261228-075836-d26c   manifest: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/manifest.resolved.yaml
commit: 7501a3243271c5f54ef7e415ed87eef1f628a957  branch: feat/card-task-589b2fed  worktree: /work/worktrees/ws-31-d3  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 7501a3243271c5f54ef7e415ed87eef1f628a957 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-RemoteScriptContractTests commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=ok filter=/*/*/RemoteScriptContractTests/(C0995_Deploy_temp_checks_host_absence_before_checkout*)|(C1105_Deploy_parent_orders_checkout_and_boot_files_before_recycle*)|(C849_Deploy_ordering_contract_is_pinned*)|(C849_Deploy_temp_names_saved_import_when_seed_is_missing*)|(C849_Deploy_temp_observes_inaccessible_docker_mountpoints_with_sudo*) executed=5 passed=5 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-RemoteScriptContractTests/run.trx slot=granted waited=0s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=6f52e7d2034eb469c36eaed44b037844967ee1cf476e0e2ca7656306638c60d5
CHECKPOINT-TIMING CP-merge-subset-RemoteScriptContractTests waited=0s executed=9.313s wall=9.366s
PHASES CP-merge-subset-RemoteScriptContractTests slotWait=268s build=18.369796s startup=2.7669173s testsWall=0.7942074s teardown=0.2942019s hostWall=3.8553267s
CHECKPOINT CP-merge-subset-antiphon.serverstack.tests commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=reused filter=/*/*/(LinuxSharedCompilerPolicyTests*)/* executed=10 passed=10 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-antiphon.serverstack.tests/run.trx slot=granted waited=54s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=fea978639de82319a549c4f636440c4ef2497e384532c5723fac079ce7aefa90
CHECKPOINT-TIMING CP-merge-subset-antiphon.serverstack.tests waited=54s executed=13.612s wall=68.786s
PHASES CP-merge-subset-antiphon.serverstack.tests slotWait=54s build=0s startup=6.7981964s testsWall=0.0819158s teardown=1.2027773s hostWall=8.0828895s
CHECKPOINT CP-invariants-antiphon.serverstack.tests commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=reused filter=/*/*.Invariants/*/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-invariants-antiphon.serverstack.tests/run.trx slot=granted waited=59s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=e8c3b01040f2621eb65333910d9e3b948d677e99d25ffb28f52a638463dd5bcf
CHECKPOINT-TIMING CP-invariants-antiphon.serverstack.tests waited=59s executed=11.658s wall=71.603s
PHASES CP-invariants-antiphon.serverstack.tests slotWait=59s build=0s startup=5.1555177s testsWall=0.2260295s teardown=0.4971953s hostWall=5.8787423s
BUDGET wall=3961.599s execution=2241.172s admissionOnly=1720.426s
unlisted: none (the tool ran no other build or test command)
wall: 66m01s  sequential-equivalent: 2m29s  builds: 1  max-concurrent-builds: 1  rows: 3 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/projects/tests-Antiphon.ServerStack.Tests/report.md
verdict: GREEN exit=0
