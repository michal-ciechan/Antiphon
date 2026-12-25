# Why missed: messaging send-timeout tests counted posts behind a 500 ms wall clock

Windows release run f97c799e (candidate rc/2026-12-23 at `6b8fcd0f48d5866b084e93deb6539fef304314ee`, group
`messaging-ordinary-all-group-1`, about 06:58Z on 2026-12-25): `SlackResilienceTests.Send_retries_after_an_http_client_timeout`
in `Antiphon.Messaging.Tests` failed with `fake.PostMessageCalls should be 2 but was 3`. It passed in the earlier runs.
Debug task 1a15f455. CARD-1781.
Owner: [why-missed write-up](../orchestration-loop.md#why-missed-write-up-card-1781).

This was a test timing fault, not a product fault. The test gave the adapter `new HttpClient { Timeout = 500 ms }` and stalled
the first `chat.postMessage` for 5 s. That timeout covers every attempt, not just the first. On a busy computer the retry's
normal answer also took more than 500 ms, timed out as well, and the third attempt succeeded. That makes three posts, and
`SendTextAsync` (`src/Antiphon.Messaging.Slack/SlackChannelAdapter.cs`, the `maxAttempts` loop) allows
`1 + SendRetryAttempts` = 3. The product stayed inside its promise. The Telegram twin
(`TelegramResilienceTests.Send_retries_after_an_http_client_timeout`, `fake.SendCalls.ShouldBe(2)`) had the same shape.
A 1.5 s second answer reproduces both as `should be 2 but was 3` (commit `f5565fb9fc8c8db3513ca5116b808b2aebdbf0ef`).

The fix (test-only, `ccbe7332f337630e97fb2985a731263c10c9ca0e` plus the exception-shape correction after it) is
`TimeOutFirstRequestHandler`. Once the fake has counted the first matching request, it cancels that request and throws
what a real client timeout throws: a TaskCanceledException with an inner TimeoutException while the caller token is not
cancelled. Later requests run under the default timeout. The send tests keep the 1.5 s second answer and still assert
exactly one retry. The two receive-timeout neighbours use the same handler. A product mutant that treats that exception as
shutdown (`catch (OperationCanceledException)` without the token guard in `TryPostJsonAsync`) turns the Slack send test red.

## Introducing commit/card

introducing commit/card: e7c3664d9991b2c2a78f4f11e49faac0e4fce2d2 (CARD-0107 S1, Slack, 2026-08-20), modelled on
a7438bbc132e6362e8b49b94936d1f0e5525e9c7 (the 2026-07-31 Telegram ingress-timeout fix, which added the Telegram twin).
Neither file changed in the 6b8fcd0f48 cut. The flake was latent for four months and needed a host slow enough that a
loopback round trip took more than 500 ms.

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- Not retrieved for commits that old. Any selection that ran these classes passed, because on an idle host the retry
  answers in tens of milliseconds.

## Outside the selection

why the failing test was outside that selection (lane/category/path): it was not outside it. The class runs in the
messaging ordinary group (`tests/Antiphon.Messaging.Tests/SlackResilienceTests.cs`) on every rc. A selection miss is not
the cause. The cause is a test whose verdict depends on the machine's speed: an exact attempt count behind a real
sub-second `HttpClient.Timeout`. One green run cannot show that.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`tests/Antiphon.Messaging.Tests/*ResilienceTests.cs` -> `/*/*/(SlackResilienceTests*)|(TelegramResilienceTests*)/*`

Review rule: when a test asserts an exact attempt or call count, a real short client timeout must not end any attempt
except the one it means to time out. End that attempt on an event, as `TimeOutFirstRequestHandler` does.

## Exemption

none. A related cause is a short real `HttpClient.Timeout` racing a stub:
[2026-11-17-why-missed-c545-telegram-transport-timeout.md](2026-11-17-why-missed-c545-telegram-transport-timeout.md).
