# Why missed: consumer identity timed the host's first request

## Introducing commit/card

`9873d888794498017385b392fafedfb8971523ac` (CARD-0410) added the endpoint and
its [V-26 check](../superpowers/plans/2026-09-06-card-0410-gateway-consumer-group-plan.md).
The stopwatch started after `CreateClient()` but before the host had served any request.
It included first-use routing and middleware, the consumer GET and JSON parsing.
The handler reads two options and builds a DTO in memory.

## Approving reviews

The [implementation record](../superpowers/reviews/2026-09-06-card-0410-implementation-report.md)
for task `6ec07844` records a pass with `/*/*/ChannelConsumerIdentityEndpointTests/*`.
No separate approving review, scope or review selection was identifiable in the tracked evidence.

## Outside the selection

The Integration test was **inside** the original selection. Its single elapsed value
could not distinguish cold host cost from consumer work. Windows rc run `691dca88`
at `64dd138bc8ebd278a3a109c36a5e33d272416233`, ordinary group 94, recorded
2,383.05 ms against the 2 s guard, 7.526 s for the whole test and one failure in 237.

At `dcf2593597770e41db123400754fa294b9162464`, two fresh Windows runs of
`/*/*/ChannelConsumerIdentityEndpointTests/Returns_effective_overrides_and_only_allowlisted_fields`
used one build. The factory clears health check registrations. Each run requested
`/health` once, then timed the first and only consumer request through JSON parsing.

| Run | First GET /health | Consumer GET and parse | Test duration |
| --- | ---: | ---: | ---: |
| 1 | 2,136.0 ms | 12.4 ms | 13.138 s |
| 2 | 2,078.5 ms | 41.9 ms | 9.977 s |

The cold request alone exceeded two seconds both times. The measurements do not
attribute the exact share to routing, JIT or host load. Both runs passed with
the original V-26 bound. Two observations cannot establish a p95. The test logs
both phases for later qualification runs.

## Cheapest pre-land check

`tests/Antiphon.Tests/Application/ChannelConsumerIdentityEndpointTests.cs` -> `/*/*/ChannelConsumerIdentityEndpointTests/*`

## Exemption

None. [CARD-1137](2026-10-08-card-1137-warmup-remedy.md) documents a similar
first-request cost in a separate runner fixture.
