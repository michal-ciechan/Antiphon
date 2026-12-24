# Why missed: deploy-local's restart flags after CARD-0427

rc qualification run 0c6601c5 (candidate rc-2026-12-23-66d8be764b17), Impact group 122:
`AntiphonCliLauncherTests.Deploy_local_and_its_root_verify_launcher_are_gone_and_the_steps_take_their_flags`
(tests/Antiphon.Tests/Scripts/Nightly/AntiphonCliLauncherTests.cs:1155) expected restart-apphost to receive
`(NoBuild, TimeoutSec, AllowWorktree, MaxWaitSec) = (True, 30, True, 600)` and got `(False, 30, False, 600)`.
Linux reproduces it; it is a stale expectation, not a product fault.

## Introducing commit/card

introducing commit/card: ebca73c9343f574c4bd27cc511f113fd7ac6fba3 (CARD-0427 R1 repair, on top of S2
fede09ae0386f59128f694b7382264a38c1641e3)

S2 relaunches through the "Antiphon AppHost" scheduled task, whose action is fixed, and restart-apphost refuses (exit 3)
`--no-build` and `--allow-worktree` without `--stop-only`. R1 made deploy-local refuse `--no-build` and a linked
`--allow-worktree` before any side effect and forward only `--timeout-sec` (`DeployLocal.RestartArguments`). The flags are
refused with a clear message, never silently ignored; the unit-49 test still pinned the old forwarding. The fix pins the
forwarded arguments and the restart-apphost usage line now shows the three switches as `--stop-only` companions.

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- 1452516d (round 1) and 3c93bc81 (round 2), plan docs/superpowers/plans/2026-12-24-card-0427-restart-apphost-task-handoff-plan.md,
  selection CP-1 `(AppHostRestartTaskHandoffTests*)|(AppHostRestartTests*)|(AppHostCommonTests*)`, CP-2
  `(DeployLocalTests*)|(AppHostWorktreeGuardTests*)`, CP-3 `DockerStackDocumentationTests`.

## Outside the selection

why the failing test was outside that selection (lane/category/path): Any lane, uncategorised unit test, path
tests/Antiphon.Tests/Scripts/Nightly/AntiphonCliLauncherTests.cs. It is the second caller of `DeployLocal.RestartArguments`;
the selection named only DeployLocalTests. `git grep RestartArguments -- tests` finds both.

## Cheapest pre-land check

`scripts/lib/Antiphon.Nightly/DeployLocal.cs` -> `/*/*/(DeployLocalTests*)|(AntiphonCliLauncherTests*)/*`

## Exemption

none
