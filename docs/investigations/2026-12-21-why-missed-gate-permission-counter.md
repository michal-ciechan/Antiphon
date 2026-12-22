# Two list queries shared a permission counter

Windows Impact run `9bdb52ca` at `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`.

## Introducing commit/card

`3bed7d9116dd72b511f301de4317f0da69bec8ce` (CARD-2570) counted all calls on the list path. `6c42b715423f3ee03e40be2bb0e0cde97f0f3944` (GitHub #333) added the competing search.

## Approving reviews

`76b299c5` approved Final/Full on server2. [CP-2](../superpowers/plans/2026-12-18-card-2570-review-latest-gate-plan.md) ran ten gate methods including C2570_list_projects_selected_gate_rights. CP-4 ran 16 client cases. The GH333 search was outside that method list.

## Outside the selection

In `antiphon-ordinary-all-group-123` the GH333 query ran from 11:58:28.394 to 11:58:29.362 UTC within the overlapping C2570 interval of 11:58:28.395 to 11:58:30.742. Both use the same path, repository and default viewer on a class-shared host. The counter now checks the explicit repo query and still requires one lookup per viewer.

## Cheapest pre-land check

`tests/Antiphon.Tests/Review/ReviewBotRoundLimitGateHoldTests.cs` → `/*/*/ReviewBotRoundLimitGateHoldTests/*`

## Exemption

None.
