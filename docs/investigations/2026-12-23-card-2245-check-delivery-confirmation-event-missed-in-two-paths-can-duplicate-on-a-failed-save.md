# CARD-2245 — Check delivery confirmation event missed in two paths, can duplicate on a failed save

**Confirmed on master.** Five scenarios lost the task-specific Information event. A sixth logged twice for one queue ID without resubmitting. All three controls behaved as expected. Keep the card open for Plan.

Antiphon card `329f1c49-9943-4071-a897-6a08a4e899d6` has one revision (dispatch) and no verdict. Review `0dc6eadd` reported the gaps on CARD-0269 at `35834c9172f3e47f77ac6193b6c99e78d0d10e52`. The queue, store and direct tests match between the measured checkout `838c22611bcf65b7258976dfaf32d1e3f9c90ea4` and fetched master `38ad95b984fceef0b4593afe9fa08a8f14605910`. CARD-1892's uncertain-input recovery (`4e4362beccf9b0be06c191990c4d323656809dad`) predates CARD-0269. CARD-2301 (`de0148c95cbedaa60bf29b194e7f3ec8cbe575d7`) changed nightly restart planning. Neither supersedes this card.

## Reproduction and verification rows

A temporary slot-gated probe used `BridgeQueueHarness`, isolated PostgreSQL and the real queue service. It [enqueued WhenIdle Checks](../../server/Application/Services/AgentTaskCheckService.cs#L236) or [seeded one prior attempt](../../tests/Antiphon.Tests.Support/TestHelpers/BridgeQueueHarness.cs#L661) for late recovery. Fresh contexts read back each queue row. Counts use the [handoff test's Information fields](../../tests/Antiphon.Tests/Application/CheckNoteDeliveryHandoffTests.cs#L710) for queue, task, session and `UserPrompt`.

IDs are unique prefixes within the run. Q and U denote complete `QueuedUserPrompt` and `UserPrompt` matches with their stored sequence numbers. The [fake terminal's awaited callback](../../tests/Antiphon.Tests.Support/Agents/FakeAgentProtocolAdapter.cs#L582) saved both timestamped records before polling in the mixed inline cases.

| Path | Queue ID | Transcript evidence | Persisted verdict | Events observed | Expected |
| --- | --- | --- | --- | ---: | ---: |
| Ordinary inline | `e9a0f6e4` | U2 | Delivered | 1 | 1 |
| Queued only | `c70537d3` | Q2 | Delivered | 0 | 0 |
| Partial submission | `3fac1990` | Q2, first 70 characters of U3 | Delivered | 0 | 0 |
| Inline, sequence floor 1 | `3a496112` | Q2, U3 | Delivered | 0 | 1 |
| Inline, empty baseline | `472428e7` | Q1, U2 both after attempt start | Delivered | 0 | 1 |
| Attempted Pending row, flush | `8de1a226` | Q2, U3 | LateConfirmed | 0 | 1 |
| Send Now from Pending, zero prior attempts | `54c15659` | U2 | Delivered | 0 | 1 |
| Screen delivery then spill reconciliation | `ab71d8d9` | Empty then U1 | Delivered → LateConfirmed | 0 → 0 | 0 → 1 |
| Failed late save then fresh flush, cumulative | `ea44df6a` | Same U2 on both reads | Pending with null verdict → Sent with LateConfirmed | 1 → 2 | 0 → 1 |

## Why the counts diverge

Line numbers below refer to [SessionMessageQueueService.cs](../../server/Application/Services/SessionMessageQueueService.cs) and [SessionMessageQueueStore.Queue.cs](../../server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs).

- **First match wins.** The store orders both candidate sets by sequence and admits both kinds for ordinary Checks (383–405, 479–487). The service returns the first complete match (4914–4932, 5101–5122). The queue correctly diagnosed Q in all three mixed full cases. Only that kind reaches the reporter via inline confirmation (4695–4702, 3110–3112), Enter-only recovery (3839–3841) or late recovery (3346–3354, 3390). The reporter requires U, identifiable text and a Check task ID or parseable key (4170–4183).
- **Two missing calls.** Late recovery skips a fresh Send Now row (1743, 3334–3336). Send Now then selects U and saves Delivered (1871–1884). Spill reconciliation reads only U (store 328–337), verifies the whole submitted text, clears the retained body and saves LateConfirmed (3187–3225). Neither calls the reporter. The [spill fixture](../../tests/Antiphon.Tests.Support/TestHelpers/DeliveredSpillFixture.cs#L101) used Check origin with task ID and key set before flush. Submission count stayed at one.
- **Event precedes persistence.** Late recovery logs at 3390 before saving at 3402. A one-shot EF interceptor threw before the first [verdict write](../../server/Infrastructure/Data/SessionMessageQueueStore.cs#L73). The second `FlushSessionAsync` opened a fresh scope (2142–2149, 2670) and found the same attempted Pending row `ea44df6a-9fe4-4d47-ad25-ecfd73e75588`. Both events carried task `888b25a1-2ff4-4e28-a54e-857b6334f10b`. Attempts stayed at one with zero new submissions.

These observations establish the logging defect. Production frequency, prompts arriving in a later poll and the October `NoComposerEvidence` screen state remain unmeasured. The [server owns the queue](../../server/Composition/AntiphonComposition.cs#L1347). A future repair needs [server activation on the containing rc](../orchestration-loop.md#L433) and no runner rollout. This report requires neither.

## Not done, noted

Keep the selected diagnostic kind, account separately for a complete U in the same results and use the existing Check reporter after successful verdict saves only. Preserve retry, suppression, delivery and `NoComposerEvidence` behavior. The direct test class is `CheckNoteDeliveryHandoffTests`.
