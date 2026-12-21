# Verify store rejected the walk cost rebase

Windows Impact run `9bdb52ca` at `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`.

## Introducing commit/card

`49b3c127813cac558562c05fd92e8d1eb087b8f6` (CARD-2638) added the call before saving a walk.

## Approving reviews

`c6c40358` approved Final/Full on server2. [CP-3 and CP-4](../superpowers/plans/2026-12-20-card-2638-stopped-cost-lost-update-plan.md) ran Phase9ReviewWalkStoreTests and ReviewWalkUnitTests. CP-6 through CP-9 covered cost regressions, guards, cleanup, model and retirement.

## Outside the selection

`server-review-all` had 48 failed ReviewVerifyUnitsTests rows. The separate `RunningWalkStore` proxy in the review test project throws on an unknown method. There were 45 direct RebaseRunCostAsync exceptions and three cancellation assertions reporting NotSupportedException. The walk and persistence tests use other stores. The proxy has no stored total, so it now completes the rebase, as on master.

## Cheapest pre-land check

`server/Application/Review/Execution/ReviewWalk.cs` → `/*/*/ReviewVerifyUnitsTests/*`

## Exemption

None.
