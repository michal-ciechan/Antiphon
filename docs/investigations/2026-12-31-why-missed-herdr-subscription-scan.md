# Why the Herdr schema test missed events.subscribe

## Introducing commit/card

CARD-0872 commit `60dc8ee55a70cb8a8ae90e9875c2a87504dfece6` inlined the
request ID in `HerdrClient.SubscribeEventsAsync`. The client still opens
the stream. The schema test looked for a local named `requestId` before
the method literal. Its source scan found 25 methods on the parent and
24 from that commit through release `886848cee520617220d77cbe670f5cad3fd7d460`
and the December 31 candidate `ca59dbae43b94eeeeb06d4a7cff39791798111db`.

## Approving reviews

- `3d93667a` (Full, round 1) ran [CP-4 through CP-12](../superpowers/plans/2026-12-29-runner-faults.md#checkpoints)
  and requested repairs.
- `44b8480a` (Full, round 2) approved the repair after running
  [CP-4, CP-7 through CP-9 and CP-14 through CP-16](../superpowers/plans/2026-12-29-card-0872-reply-repair.md#checkpoints).

## Outside the selection

CP-4 covered transport, client, profile, event pump and fake listener tests.
CP-15 added callers and contract tests. Neither selected the offline Unit
class in `tests/Antiphon.Herdr.Tests/HerdrSchemaTests.cs`. The
[`herdr` suite](../../tests/test-execution-policy.json) is manual.

## Cheapest pre-land check

`src/Antiphon.SessionRunner.Herdr/HerdrClient.cs` → `/*/*/HerdrSchemaTests/*`
in `Antiphon.Herdr.Tests`. The [impact index](../../tests/derived-impact-index.json)
already records this dependency. Include the class in the client checkpoint.

## Exemption

None.
