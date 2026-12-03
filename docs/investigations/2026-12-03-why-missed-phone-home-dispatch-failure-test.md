# Why the phone-home dispatch failure test missed its failure receipt

## Introducing commit and card

CARD-1471 introduced the witness in `0aa1473a9fe5215f8db990db09ed83260b0d1ab0`. It drives two dispatcher ticks around an awaited mirror preparation and expects the second tick to write a terminal failure for an intentionally occupied agent slug.

Windows qualification run `c8c85af1`, candidate `rc-2026-12-07.10-3ecb45aa0c84`, failed that witness in `antiphon/ordinary-all-group-81` after 9.93 seconds. The supplied excerpt from `C:\Antiphon\releases\candidates\rc-2026-12-07.10-3ecb45aa0c84\logs\2026-12-03-0025-c8c85af1\antiphon-ordinary-all-group-81.trx` contains the full assertion message.

> ShouldAssertException: task.Status should be AgentTaskStatus.Failed but was AgentTaskStatus.Queued

The assertion was in `C_dispatch_failure_reason_names_the_violated_constraint` at DispatchSave.cs line 223, rethrown at line 233. The earlier run `29c42b61` passed or carried the chunk at `a62c131c663e7b15d6bbdcc757e367a4a557247e`. The test partial, dispatcher, admission pass and failure writer are byte-identical at that pin and `3ecb45aa0c8458dfab95e1ff30b726fdc6348967`. The only commit touching the PhoneHomeTask or dispatcher files in that range, `bad6d6f73ff30ddad39c3af69dcece0f4cf39bf8` (CARD-1729), updates a source-landing fixture in a different method. The failing method builds its own dispatcher graph.

## Approving reviews

CARD-1471 Review `8c58151b-5b6a-4d29-a9d6-75b257ce71d4` approved `22295e630351660568b43005ba13249da74f2315` as Clean, Final/Full (evidence `e949954c-41a8-4bfc-9e98-176ff48643c1`). Its report records checkpoint run `20261022-105833-b10a`, with CP-1 passing all three dispatch-save lifecycle cases, CP-2 passing all five runner projection cases, and CP-3 passing this exact failure-reason method. The separate Code receipt also passed CP-3 at `90320c8c006cb887142a7f05f2eab34d526264dc`. [Checkpoint selections](../superpowers/plans/2026-10-22-card-1471-dispatch-slug-plan.md) · [CARD-1471 Code report](../../.antiphon/task-82104d2c.md)

## Why the earlier run did not catch it

`WhenIdleAsync` waits for the preparer to leave its in-flight set. It also completes after a preparation error, so it establishes neither a committed mirror nor that the next pass reached the agent insert. The witness also depends on a wall-clock budget that was already present at both rc pins. Admission awaits the constraint-error handler, which has two seconds to record the fault and settle the task. If recording or settlement exceeds that budget, the handler catches the failure and a later pass can retry a recorded terminal fault. Two ticks leave no such opportunity.

The failure-receipt budget and retry handling already existed at the earlier rc pin. The TRX reports the final status only, so the exact phase remains unconfirmed. A missed claim, a preparation failure, or a diagnostic write that timed out can all produce this symptom. The matching source and earlier passing checks point to an inherited timing-sensitive fixture. Desktop load is a plausible trigger. The 9.93-second duration measures the whole test, including setup.

The repaired witness asserts that the first claim handed off to preparation, awaits the worker, and reads the persisted mirror before running admission in a fresh scope. It checks that admission saw exactly one storage failure before checking the saved status and reason. A test-controlled clock is scoped to the dispatcher so that wall time cannot expire the admission or diagnostic-write budget during this test. The queue and phone-home transport still use their clocks and ordinary I/O.

## Cheapest pre-land check

For the CARD-1782 impacted-class map, `server/Application/Services/AgentTaskDispatcher.Admission*.cs` → `/*/*/PhoneHomeTaskDispatchProjectionTests/*`. The narrow check is `/*/*/PhoneHomeTaskDispatchProjectionTests/C_dispatch_failure_reason_names_the_violated_constraint`. This ordinary PostgreSQL and scripted phone-home test already ran in the original Review. The additional phase checks make a future failure identify where the fixture stopped.

## Repair verification

Linux built `Antiphon.Tests` once through the host build slot at `7d8d5bc7e451a2a9543c7dca1405bf73a840e5e8`. The exact method passed once, then passed all ten fresh-process repetitions using the same build. The 11 TRX results report 0 failures and 0 skips, with test durations from 6.61 to 15.49 seconds. The only pre-fix result for this incident is the supplied Windows red. These Linux results measure the revised fixture, and the next Windows qualification will check it on the host that reported the failure.

## Exemption

None. The [October dispatch-save recurrence](2026-10-22-dispatch-save-failed-recurrence.md) concerns a live agent-slug collision. The December test deliberately creates that collision and checks the persisted failure reason.
