# The attention fixture relied on prior runner recovery

Windows Impact run `9bdb52ca` at `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`.

## Introducing commit/card

`4eb3d4b266a36b7dea4c79acbed56bab7512d230` (CARD-2546) added the upgrade case to a shared two-runner fixture.

## Approving reviews

`380320d8` ran Full on server2. CP-2 passed seven C2546WorkspaceSlotObservationTests and four C2440WorkspacePoolVisibilityTests. That review returned Found on an enum collision. A subsequent approving review was not verified.

## Outside the selection

`antiphon-ordinary-all-group-96` reached PendingRunnerSessionInventory.Read through AttentionService. The loopback host lacks an AppDbContext registration for pending inventory. A class run can leave both inventories recovered. This case now establishes both explicitly as the neighboring attention case does. Run the method first in an isolated host.

## Cheapest pre-land check

`tests/Antiphon.Tests/Application/C2546WorkspaceSlotObservationTests.cs` → `/*/*/C2546WorkspaceSlotObservationTests/UpgradeKeepsRefusalsAndStuckReleasesOffTheFirstPage`

## Exemption

None.
