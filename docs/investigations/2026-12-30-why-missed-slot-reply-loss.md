# Why a recovered slot request broke two broker tests

During the 30a repairs, the Linux Checkpoints run on `fbc7f30677ad2e8ff4da56ef5228f3d5d839ebf6`
failed two Unit cases. One delay ran from probe recovery before the first lease
existed. The other test recorded an invalid 200 grant with zero CPUs for the
sibling after 15 seconds. A second POST can be the original holder asking again.

## Introducing commit/card

CARD-0833 (`eb9a5cee9ec0f48178ff66e15fc274fdc5f1c8c9`) corrupted the grant
after the first POST. CARD-2862 (`fba473a161054baa530b3dbe5db434ed0fe747e6`)
used the client's shared delay as proof that a busy broker had replied.
The same callback also handles transport recovery.

## Approving reviews

CARD-0833 Final Review `2787b080` was Full. It ran the two slot classes
(21 tests) for its controls, 88 named executions and 3,680 Unit cases.
Full Review `8fe3eff3` ran [CP-2 through CP-10](../superpowers/plans/2026-12-29-cache-and-receipt-repairs.md#checkpoints),
including `CheckpointSlotContractTests` and `CheckpointSourceExecutionTests`
in CP-3. It repeated the slot class five times and checked PID, start time
and zero CPU mutations.

## Outside the selection

The selected broker tests in `tests/Antiphon.Tests/Checkpoints/` assumed
the first probe and first grant arrived on their first attempt. The fixture
can now lose either reply after the real in-process broker responds.
The holder case checks every request on both sides of the first successful
acquisition and releases only after a busy response. The invalid grant case
arms the bad response only when the first holder has its valid lease.

## Cheapest pre-land check

`tools/Antiphon.Checkpoints/Slots/BuildSlotClient.cs` → `/*/*/CheckpointSlotContractTests/*`.

## Exemption

None.
