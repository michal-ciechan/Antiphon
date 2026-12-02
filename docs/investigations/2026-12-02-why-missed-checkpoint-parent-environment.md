# Why the checkpoint parent environment check failed in qualification

Windows qualification run `c9402bd1` at `1732062b9db6cf33b3421e1e7ea5115f6fb3d4b2`
failed `CheckpointFixtureGitEnvironmentTests.child_environment_isolated_without_changing_parent`
in `checkpoints/all-group-4`. The whole-process snapshot lost one variable. The
failure output identifies the count only. `PhaseJournalKillDiagnosticTests`
shows how another test in `Antiphon.Tests.Checkpoints` can remove an unrelated
process variable without acquiring an exclusive test slot.

## Introducing commit/card

CARD-1199 introduced the whole-process comparison in
`4175a84b3e1baafd1d8435ecc890a01ca15c1779`. The comparison is identical at the
earlier passing qualification pin `d116f09a5b625267b9d0f4a00f9ad740b6b8292d`,
the failing pin, and Debug base `e244277b4feae376a73e7b6be6b5e59b579fe652`.

## Approving reviews

The approving task, review scope and executed selection could not be verified
from local evidence. The [CARD-1199 plan](../superpowers/plans/2026-10-30-card-1199-windows-runnable-plan.md#checkpoints)
listed this Unit method and `real_driver_keeps_confinement_and_cancellation`
in CP-38 on both platforms.

## Outside the selection

The CP-38 selection covers the fixture and its driver. The unrelated process
variable cleanup needed to trip the original assertion was outside that
selection. The five-method class passed on server2 at the Debug base. Removing
an unrelated variable between snapshots then reproduced the same one-variable
count assertion on server2 at `2f7c3d5b541be636abef0e46d01b5f725e371c8f`.

## Cheapest pre-land check

`tests/Antiphon.Tests/Checkpoints/CheckpointFixtureGitEnvironment*.cs` -> `/*/*/CheckpointFixtureGitEnvironmentTests/*`

The class retains the deliberate removal and checks the fixture's Git, home,
and SDK variables after the child launches. It reproduces the parent change in
an isolated class row without serializing the checkpoint suite.

## Exemption

None.
