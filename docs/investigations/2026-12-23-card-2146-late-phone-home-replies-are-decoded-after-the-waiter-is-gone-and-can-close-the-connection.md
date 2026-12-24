# CARD-2146 — Late phone-home replies are decoded after the waiter is gone and can close the connection

**Confirmed, still open.** An expired receipt reply reached the server's JSON decoder and broke an unrelated Health request on the same socket. The receive path at probe commit `29d5afd4cded88d830438c16666adbc2b19ea742` is unchanged on fetched master `f7711d3bf63da4c272a30c1b9fe1ff36882fe114`. Landed commit `565db5d3d2fee7df3b374381ac519397b2611278` covers live receipt waiters only. No superseding fix found.

## Loopback evidence

One Linux build-slot run (lease `a36a75d8-2e9f-4427-ad3a-5bc26f9a6729`, 212 s including build) used a temporary probe and six fresh `PhoneHomeTestHost` connections (`tests/Antiphon.Tests.Support/TestHelpers/PhoneHomeTestHost.cs:73-78,251-266,489-493,523-539`). The peer held Transcript and Health. After observing the receipt request, the probe awaited caller cancellation, counted waiters, then sent Health and waited for the peer to see it. The peer sent the original epoch and request ID in a fragmented v1 Result, then answered Health. Live controls skipped cancellation.

The 5 MiB case sent 80 × 64 KiB of text. The canary was valid JSON with `"statusCode":"decode canary"` where the frame expects `int?` (`src/Antiphon.SessionRunner.Contracts/PhoneHomeContracts.cs:767-777`). The control used 200. In V-1 a five-second caller timer expired before the reply arrived.

```text
mode=deadline canary=True frameBytes=5243016 waitersBeforeHealth=0 waitersWithHealth=1 transcript=cancelled@5004ms health=phone_home_connection_closed_in_flight reason=receive_fault:JsonException sameLive=False
```

| Other verification rows | Frame bytes | Transcript outcome | Health on original connection |
|---|---:|---|---|
| V-2 · Live receipt, same canary | 5,243,016 | 413 `phone_home_message_too_large` | Result |
| V-3 · Cancelled receipt, valid | 5,243,004 | Cancelled | Result |
| V-4 · Cancelled receipt, short canary | 65,672 | Cancelled | Closed in flight, `receive_fault:JsonException` |
| V-5 · Live ordinary Transcript, valid | 5,243,004 | Result, 5,242,880 characters | Result |
| V-6 · Cancelled receipt, valid but over 16 MiB | 16,777,340 | Cancelled | Closed in flight, `phone_home_message_too_large` |

## Why it happens

1. The five seconds cover the whole receipt observation (`server/Application/Services/AgentSessionRuntime.ReceiptReadiness.cs:54-60,105-107,201-203`). The server requests `page = 1` and flags the waiter. Cancellation removes the ID while the socket keeps reading (`server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerClient.cs:517-527`, same directory `PhoneHomeLiveConnection.cs:439-440,463-466,504-525,634-643`).
2. `src/Antiphon.SessionRunner.Contracts/PhoneHomeFraming.cs:43-85,94-111` checks the wire limit on every fragment. Only above 4 MiB does it inspect the first 512 bytes for a Transcript result. Without a matching live receipt waiter, `IsReceiptResult` returns false (`PhoneHomeLiveConnection.cs:1016-1017`). The stream keeps growing and `Decode` deserializes the frame including its payload. Smaller frames go straight to decode. Limits are in `SessionRunnerContracts.cs:452-457` and `PhoneHomeContracts.cs:17,721-724` in the same contracts directory.
3. A valid unmatched result is discarded **after** decode (`PhoneHomeLiveConnection.cs:679-684`). A JSON error escapes first. The endpoint records the fault, disconnects and disposes the connection, failing outstanding waiters (`server/Api/Endpoints/SessionRunnerEndpoints.cs:522-549,554-573`, `PhoneHomeLiveConnection.cs:857-874,1012-1014`).

## History and limits

Antiphon card `e6d1c1c1-c700-48e6-b9da-e98ddcf99dc0` has no verdict. Revision 1 moved it to InProgress on 2026-12-23. Stored Review `66828b6f` finding 4 and task `3068d504` row `CP-Inherited-Late-Reply` record the earlier failure. The witness in `tests/Antiphon.Tests/Application/StandingResumeReceiptReadinessTests.Repair.cs:167-196` at `7ee58e5b598210a7839ecff837a98085c8849894` was removed in `479e52587a0d0c1e96de638ee9f8a350ea790d4a`. Today's `StandingResumeReceiptReadinessTests.Pages.cs:227-261,275-291` covers a live oversized reply and peer abort.

The canary demonstrates decoding. Size alone below the wire cap did not disconnect Health. Current runners recognize paging and budget rows (`src/Antiphon.SessionRunner/PhoneHomeCommandDispatcher.cs:475-476,1372-1376`, `src/Antiphon.SessionRunner.Abstractions/TranscriptEntries.cs:25-53`). Production frequency and cancellation during a partially received frame remain unmeasured.

Only the server passes the waiter predicate. The runner uses the other overload (`src/Antiphon.SessionRunner/PhoneHomeConnectionService.cs:371`, `PhoneHomeFraming.cs:31-35`). A server receive change requires a server restart when the changed rc activates, with no runner rollout. This report needs neither (`docs/orchestration-loop.md:712`).

## Not done, noted

Drain expired results on the server before payload decoding, keeping the wire limit and same-connection Health check.
