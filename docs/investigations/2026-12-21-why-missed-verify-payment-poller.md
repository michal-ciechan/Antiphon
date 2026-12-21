# The payment witness counted decisions from the shared host

Windows Impact run `9bdb52ca` at `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`.

## Introducing commit/card

`34c3b26ca6306aa977be68176edc34f7fb9bcc51` introduced the CARD-2309 takeover witness with a shared decision queue.

## Approving reviews

`9e23ec80` returned Found at Interim. The follow-up `b3886089` approved Final/Full for CARD-2644 on server2. [CP-2](../superpowers/plans/2026-12-20-card-2644-verifier-payment-recovery-plan.md) selected C2309_V* and C2644_pg* including all four takeover combinations (22 passes).

## Outside the selection

`antiphon-ordinary-all-group-123` case 230914 observed the two expected two-question calls, then four seven-question and four five-question batches. OnlyFixtureRun scopes the explicit executors. The hosted poller can still process other work against the shared fake. The TRX does not identify those callers. Capture every decision from the two passes in their own execution context. Both exact call-count checks and the full payment and claim assertions remain in place.

## Cheapest pre-land check

`tests/Antiphon.Tests/Review/ReviewEndToEndFakes.cs` → `/*/*/ReviewEndToEndApiTests/*`

## Exemption

None.
