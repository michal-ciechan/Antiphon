# Why the live-lane commission tests missed the checkpoint layout change

## Introducing commit/card

`936a8d126bc68c272d675ca5612a54bfcdc47083` implemented the
[December 21 warm-build decision](../agent-steering-log.md#2026-12-21---rc-checkpoints-warm-builds-tracked-files-only).
The commit names no separate implementation card. It changed the paths used by
the CARD-1545 isolation and evidence commissions while their test fake and
expected paths still treated manifest build names as directories.

## Approving reviews

The commit names no approving Review. The [review history checked for the same
commit](2026-12-22-why-missed-checkpoint-source-git-bounds.md#approving-reviews)
identified no matching task. Review scope and executed selection remain unverified.

## Outside the selection

Windows rc Impact run `23091e6c` at `48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff`
found three failures in the `antiphon-scripts-all` chunk. The unchanged Unit class
`tests/Antiphon.Tests.Scripts/Scripts/LiveLaneCommissionTests.cs` reproduced all
three on Linux at `df868211e8b5963e54e453478573426ba4ee2cf7` with only that class
selected. Each case has its own scratch repository.

The change left this test file untouched. The `nightly-live-lane` mapping in
[impacted-classes.json](../../tests/impacted-classes.json) covers the changed
library but selects only `LiveLaneRunnerTests` and `NightlyCoreGoldenTests`.
Neither exercises the fake checkpoint host. In both isolation cases the fake
wrote the PTY DLL under the manifest name while CP-18 used `bin/Debug/net9.0`.
The evidence case expected the same naming convention for CP-20 and CP-26,
whose build records now live in each project's `obj`.

## Cheapest pre-land check

`scripts/lib/Antiphon.LiveLane/LiveLaneCommission.cs` -> `/*/Antiphon.Tests.Scripts/LiveLaneCommissionTests/*`

Run the class in `tests/Antiphon.Tests.Scripts` on Linux. The fake host needs
no external process or provider.

## Exemption

None. The other note for this commit covers a PowerShell source capture fixture.
