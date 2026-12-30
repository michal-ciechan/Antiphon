# Why the Linux slot holder check saw its parent's session

The Linux Scripts run during the 30a repairs saw the parent's session in
field 6 of the new holder's proc stat record. The assertion failed before
the test could check pipe closure.

## Introducing commit/card

CARD-2810 (`d5a846fec4f3aeb84d2e804936db37b4c313101c`) starts `setsid cat`
and immediately reads the second holder's session ID in
`tests/Antiphon.Tests.Scripts/Scripts/LinuxBuildSlotPhaseTests.cs`.
The process can already exist when the setsid program has yet to run.

## Approving reviews

I found no approving Review tied to that change. The card's later Full
Review `fc51a3b8` checked a different repair, with 13 touched classes,
`ScriptHarnessLinuxOwnershipTests` and two invariant selections. It supplies
no evidence of a delayed session change.

## Outside the selection

This Linux-only Unit test usually observes the new session by chance.
Delaying exec of the real setsid program exposes the race on demand.
The existing live phase now bounds the wait for the correct session ID.
The holder must still exit within 1.5 seconds of pipe closure, disappear
from proc and do so before the phase exits.

## Cheapest pre-land check

`scripts/lib/Antiphon.Nightly/LinuxSlotHolder.cs` → `/*/*/LinuxBuildSlotPhaseTests/*`
on Linux with delayed startup of `setsid cat`.

## Exemption

None.
