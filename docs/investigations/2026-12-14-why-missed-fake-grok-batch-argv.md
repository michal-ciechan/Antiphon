# Why missed: fake grok batch argv

rc29 qualification run daa6eec6 failed `ReviewCliProfileProcessTests.A_grok_profile_runs_its_executable_with_permission_mode_dontAsk` on the Windows lane. The batch records argv with a parenthesized `if`/`else`. cmd.exe expands `%1` when that block is parsed, and a `)` in an argument closes the block. The prompt file and the working directory are temp paths and come before `--no-subagents` and `--disable-web-search`. This Linux run records argv with the shell script and the method passed. cmd.exe is not installed here.

## Introducing commit/card

introducing commit/card: 8682a5129e4af9c3f72847bf07b6458f398c0d34 (CARD-2241)

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- The commit message names no review task. The desktop triage file is not on this runner, so the approving review's scope and selection were not verified here. The [CARD-2241 plan](../superpowers/plans/2026-12-10-card-2241-grok-review-cli-profile-plan.md) names this method as the process witness and says the Windows variant is a batch file. The commit author is the server2 runner.

## Outside the selection

why the failing test was outside that selection (lane/category/path): Windows, Unit, `tests/Antiphon.Tests/Review/ReviewCliProfileProcessTests.cs`

The Linux shell script quotes `"$@"` and records every flag. A Linux run of the class cannot execute `fake-grok.cmd`.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`tests/Antiphon.Tests/Review/ReviewCliProfileProcessTests.cs` -> `/*/*/ReviewCliProfileProcessTests/*`

The class filter catches the dropped flags only on Windows.

## Exemption

none
