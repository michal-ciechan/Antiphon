# The heartbeat admission probe depended on real free space

Windows Impact run `9bdb52ca` at `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`.

## Introducing commit/card

`98c1a9733bfa6faaf406636515152a01050dc404` (CARD-2440) staged one open quarantine before expecting the branch refusal. `766366ec2e679b3f69209aa651cbedd4e6ee6619` (CARD-2541) owns the volume floor.

## Approving reviews

`8aa1db50` approved Final/Full on server2. [CP-2](../superpowers/plans/2026-12-19-card-2440-plan.md) ran four C2440WorkspacePoolVisibilityTests, CP-4 ran 45 client cases and the review covered 86 guards.

## Outside the selection

`antiphon-ordinary-all-group-100` got workspace_slot_pool_degraded. With one open quarantine at a maximum of one the disk check precedes the held branch. The floor is the greater of 20 GiB and 10% of capacity. The desktop had about 32 GiB free on a 2 TB volume at diagnosis. No original disk measurement is implied. The test now asserts both outcomes using FakeDisk on the same ledger path and leaves recovery and heartbeat publication with the real dispatcher.

## Cheapest pre-land check

`src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs` → `/*/*/C2440WorkspacePoolVisibilityTests/*`

## Exemption

None.
