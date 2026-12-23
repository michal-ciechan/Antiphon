# Why the C2607 restart fixture inherited the qualification build mode

## Introducing commit/card

CARD-2607 commit `b6d426a7aea46edf50596176ff456e6d32c485b2` began
executing the received restart with `NightlyTests.Run` in
`C2607_RestartAttemptMatchesExecutor`. The simulated parent left
`RcBuildMode` unset, so it inherited the outer qualification's
[build mode](../release-gates.md#opt-in-rc-impact-build-scope).

The fixture's Git delegate returns the expected SHA for the selection check.
Selected Impact also requests `git rev-parse HEAD` through the process
launcher. The recording launcher returns success without stdout. That
alone triggers `rc-build-source-moved` before dispatch.

## Approving reviews

CARD-2607 Reviews `500aa635`, `240d72a6` and `ec01e3c4` each recorded
Final/Full scope and Found. The card has no approving Review outcome.
Each ran CP-1 and CP-2 with
`/*/*/(C2607ImpactReleaseTests*)|(RcImpactSelectionTests*)/*` and passed
all 11 cases in each row.

## Outside the selection

The ordinary Integration method in
`tests/Antiphon.Tests/Scripts/C2607ImpactReleaseTests.cs` ran in those
rows. None recorded an outer selected build. On the pin from Windows run
`23091e6c`, group 128, Linux reproduced the same refusal with
`ANTIPHON_RC_BUILD_MODE=selected`. Changing only the mode to `clean` passed
the same method on the same build of `48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff`.
The refusal gives no evidence that the actual rc checkout moved.

## Cheapest pre-land check

`tests/Antiphon.Tests/Scripts/C2607ImpactReleaseTests.cs` →
`/*/Antiphon.Tests.Scripts/C2607ImpactReleaseTests/*` with the outer
mode set to `selected`. The focused reproduction after building is

```sh
ANTIPHON_RC_BUILD_MODE=selected scripts/antiphon build-slot --label c2607-restart -- \
  dotnet run --project tests/Antiphon.Tests --no-build -- \
  --treenode-filter '/*/Antiphon.Tests.Scripts/C2607ImpactReleaseTests/C2607_RestartAttemptMatchesExecutor'
```

## Exemption

None. The [earlier launcher case](2026-12-04-why-missed-nightly-launcher-rc-build-mode.md)
covered PowerShell argument defaults. This failure occurs in the in-process executor.
