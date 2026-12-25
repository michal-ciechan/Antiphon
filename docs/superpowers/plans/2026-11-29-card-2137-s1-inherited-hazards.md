# CARD-2137 S1 inherited hazards

## Late phone-home results are decoded after their request expires

**Draft follow-up card** — Drain expired phone-home result frames before materializing their payloads.

At pre-slice commit `3f06ea10355901a6e498719e5aa244edb9512ea6`, the standing Claude receipt observation already gave its transcript request five seconds. The phone-home request removed the waiter at cancellation and the frame reader still assembled and deserialized the reply under the 16 MiB wire cap. The receive loop discarded the result after decoding. See `AgentSessionRuntime.ReceiptReadiness.cs:38-54`, `PhoneHomeLiveConnection.cs:445-464,524,554-558` and `PhoneHomeFraming.cs:28-52` at that commit.

The reviewed slice adds a 4 MiB limit while a receipt waiter exists. A late legacy reply to the same observation still reaches the generic 16 MiB decoder after the waiter disappears. See `PhoneHomeFraming.cs:53-85` and `PhoneHomeLiveConnection.cs:455-457,899-900` at `260edbf1cf2865e2937540ff15928ebee6daf620`.

The follow-up should read result coordinates from a bounded frame prefix and drain expired results under the wire limit. A loopback witness should expire a transcript request, send an oversized legacy result, and confirm that the server reads Health on the same connection without decoding the expired payload.
