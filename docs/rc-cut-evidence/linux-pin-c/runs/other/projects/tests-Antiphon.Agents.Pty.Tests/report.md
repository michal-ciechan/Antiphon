antiphon-checkpoints 20261228-075836-d26c
--- checkpoint report ---
run: 20261228-075836-d26c   manifest: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/manifest.resolved.yaml
commit: 7501a3243271c5f54ef7e415ed87eef1f628a957  branch: feat/card-task-589b2fed  worktree: /work/worktrees/ws-31-d3  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 7501a3243271c5f54ef7e415ed87eef1f628a957 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-antiphon.agents.pty.tests commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=ok filter=/*/*/(LiveClaudeDeliveryWiringTests*)|(LiveClaudeEvidenceWiringTests*)|(LiveClaudeExecutableWiringTests*)|(LiveClaudeIsolationWiringTests*)|(LiveClaudeStartupWiringTests*)|(ProcessSpawnLimitTests*)/* executed=20 passed=20 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-merge-subset-antiphon.agents.pty.tests/run.trx slot=granted waited=0s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=4901d67b3f61953904195b2e158904555563faa8b7474d6bb5f4df65a094d7ce
CHECKPOINT-TIMING CP-merge-subset-antiphon.agents.pty.tests waited=0s executed=9.334s wall=9.338s
PHASES CP-merge-subset-antiphon.agents.pty.tests slotWait=184s build=12.3167388s startup=2.2913657s testsWall=1.4287061s teardown=0.4239626s hostWall=4.1440344s
CHECKPOINT CP-invariants-antiphon.agents.pty.tests commit=7501a3243271c5f54ef7e415ed87eef1f628a957 build=reused filter=/*/*.Invariants/*/* executed=16 passed=16 failed=0 skipped=0 trx=/work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/rows/CP-invariants-antiphon.agents.pty.tests/run.trx slot=granted waited=56s dirty=0 source=7501a3243271c5f54ef7e415ed87eef1f628a957 sourceState=clean buildSource=verified sourceMode=strict trxSha256=6363f39dc0c53db2cdd5ac448dd55686befa98cd072a6cda0b801ce8854f18c4
CHECKPOINT-TIMING CP-invariants-antiphon.agents.pty.tests waited=56s executed=22.353s wall=78.402s
PHASES CP-invariants-antiphon.agents.pty.tests slotWait=56s build=0s startup=2.6816441s testsWall=15.8979262s teardown=0.2786169s hostWall=18.858187s
BUDGET wall=3961.599s execution=2241.172s admissionOnly=1720.426s
unlisted: none (the tool ran no other build or test command)
wall: 66m01s  sequential-equivalent: 1m27s  builds: 1  max-concurrent-builds: 1  rows: 2 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-31-d3/.antiphon/checkpoints/20261228-075836-d26c/projects/tests-Antiphon.Agents.Pty.Tests/report.md
verdict: GREEN exit=0
