antiphon-checkpoints 20261225-155749-e239
--- checkpoint report ---
run: 20261225-155749-e239   manifest: /work/worktrees/ws-25-d9/.antiphon/checkpoints/20261225-155749-e239/manifest.resolved.yaml
commit: ac430b2136b95d525827fead9a718a3127a83e21  branch: feat/card-task-a654f1d4  worktree: /work/worktrees/ws-25-d9  host: Debian GNU/Linux 12 (bookworm) cores=24
source: ac430b2136b95d525827fead9a718a3127a83e21 state=clean buildSource=verified sourceMode=strict
CHECKPOINT CP-merge-subset-tests-land-1 commit=ac430b2136b95d525827fead9a718a3127a83e21 build=ok filter=/*/*/(AgentTaskLandNotificationRecoveryTests*)/* executed=49 passed=49 failed=0 skipped=0 trx=/work/worktrees/ws-25-d9/.antiphon/checkpoints/20261225-155749-e239/rows/CP-merge-subset-tests-land-1/run.trx slot=granted waited=0s dirty=0 source=ac430b2136b95d525827fead9a718a3127a83e21 sourceState=clean buildSource=verified sourceMode=strict trxSha256=b1c74dcb4cbd09e24fd1fad6aee2dc563c934be4b10510ec490d83616eb9e0f7
CHECKPOINT-TIMING CP-merge-subset-tests-land-1 waited=0s executed=178.724s wall=178.758s
PHASES CP-merge-subset-tests-land-1 slotWait=0s build=40.4816585s startup=38.2831454s testsWall=126.4774623s teardown=7.0082009s hostWall=171.768808s
SLOW CLASS Antiphon.Tests.Application.AgentTaskLandNotificationRecoveryTests 126s tests=49 (CP-merge-subset-tests-land-1)
CHECKPOINT CP-cut-C2531HeldSyncDebtTests commit=ac430b2136b95d525827fead9a718a3127a83e21 build=reused filter=/*/*/C2531HeldSyncDebtTests/* executed=8 passed=8 failed=0 skipped=0 trx=/work/worktrees/ws-25-d9/.antiphon/checkpoints/20261225-155749-e239/rows/CP-cut-C2531HeldSyncDebtTests/run.trx slot=granted waited=99s dirty=0 source=ac430b2136b95d525827fead9a718a3127a83e21 sourceState=clean buildSource=verified sourceMode=strict trxSha256=f8591b4c95e67c2206869fdeb21dd4e91152a68b672e82837c472ae34350e70e
CHECKPOINT-TIMING CP-cut-C2531HeldSyncDebtTests waited=99s executed=85.545s wall=184.850s
PHASES CP-cut-C2531HeldSyncDebtTests slotWait=99s build=0s startup=17.1379884s testsWall=58.0643891s teardown=4.0096533s hostWall=79.2120302s
SLOW CLASS Antiphon.Tests.Api.C2531HeldSyncDebtTests 398s tests=8 (CP-cut-C2531HeldSyncDebtTests)
CHECKPOINT CP-cut-AntiphonCliLauncherTests commit=ac430b2136b95d525827fead9a718a3127a83e21 build=reused filter=/*/*/AntiphonCliLauncherTests/* executed=49 passed=49 failed=0 skipped=4 trx=/work/worktrees/ws-25-d9/.antiphon/checkpoints/20261225-155749-e239/rows/CP-cut-AntiphonCliLauncherTests/run.trx slot=granted waited=42s dirty=0 source=ac430b2136b95d525827fead9a718a3127a83e21 sourceState=clean buildSource=verified sourceMode=strict trxSha256=5a1b79b1b9d5031280ea43862691f28431e313f5121dff6a1a303c0efeb40113
CHECKPOINT-TIMING CP-cut-AntiphonCliLauncherTests waited=42s executed=146.353s wall=188.382s
PHASES CP-cut-AntiphonCliLauncherTests slotWait=42s build=0s startup=7.8662941s testsWall=134.326735s teardown=0.6248076s hostWall=142.8178368s
SLOW CLASS Antiphon.Tests.Scripts.Nightly.AntiphonCliLauncherTests 133s tests=49 (CP-cut-AntiphonCliLauncherTests)
CHECKPOINT CP-cut-LandNonCodeSkipTests commit=ac430b2136b95d525827fead9a718a3127a83e21 build=reused filter=/*/*/LandNonCodeSkipTests/* executed=130 passed=130 failed=0 skipped=0 trx=/work/worktrees/ws-25-d9/.antiphon/checkpoints/20261225-155749-e239/rows/CP-cut-LandNonCodeSkipTests/run.trx slot=granted waited=55s dirty=0 source=ac430b2136b95d525827fead9a718a3127a83e21 sourceState=clean buildSource=verified sourceMode=strict trxSha256=132368ae95a6e496e7372ff2f152a7dc52fb45bbd2987ab71c45587ead93725e
CHECKPOINT-TIMING CP-cut-LandNonCodeSkipTests waited=55s executed=222.876s wall=277.928s
PHASES CP-cut-LandNonCodeSkipTests slotWait=55s build=0s startup=17.1239543s testsWall=187.9290886s teardown=13.1512046s hostWall=218.2042474s
SLOW CLASS Antiphon.Tests.Application.LandNonCodeSkipTests 187s tests=130 (CP-cut-LandNonCodeSkipTests)
CHECKPOINT CP-cut-C2607ImpactReleaseTests commit=ac430b2136b95d525827fead9a718a3127a83e21 build=reused filter=/*/*/C2607ImpactReleaseTests/* executed=6 passed=6 failed=0 skipped=0 trx=/work/worktrees/ws-25-d9/.antiphon/checkpoints/20261225-155749-e239/rows/CP-cut-C2607ImpactReleaseTests/run.trx slot=granted waited=73s dirty=0 source=ac430b2136b95d525827fead9a718a3127a83e21 sourceState=clean buildSource=verified sourceMode=strict trxSha256=7a394f59188065eab47050c760a2ae44f03c2090c17aefd40cc664adfbd48d74
CHECKPOINT-TIMING CP-cut-C2607ImpactReleaseTests waited=73s executed=95.410s wall=168.650s
PHASES CP-cut-C2607ImpactReleaseTests slotWait=73s build=0s startup=13.5155489s testsWall=76.8724239s teardown=0.424344s hostWall=90.8123168s
SLOW CLASS Antiphon.Tests.Scripts.C2607ImpactReleaseTests 76s tests=6 (CP-cut-C2607ImpactReleaseTests)
BUDGET wall=581.927s execution=548.510s admissionOnly=33.417s
unlisted: none (the tool ran no other build or test command)
wall: 9m42s  sequential-equivalent: 16m38s  builds: 24  max-concurrent-builds: 1  rows: 5 green 0 red 0 skipped
outputs: none
evidence: /work/worktrees/ws-25-d9/.antiphon/checkpoints/20261225-155749-e239/report.md
verdict: GREEN exit=0
