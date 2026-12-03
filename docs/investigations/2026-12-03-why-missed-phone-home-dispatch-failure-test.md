# Why the phone-home dispatch failure test missed its failure receipt

## Introducing commit and card

CARD-1471 introduced the witness in `0aa1473a9fe5215f8db990db09ed83260b0d1ab0`. It drives two dispatcher ticks around an awaited mirror preparation and expects the second tick to write a terminal failure for an intentionally occupied agent slug.

Windows qualification run `c8c85af1`, candidate `rc-2026-12-07.10-3ecb45aa0c84`, failed that witness in `antiphon/ordinary-all-group-81` after 9.93 seconds. The supplied TRX failure message from `C:\Antiphon\releases\candidates\rc-2026-12-07.10-3ecb45aa0c84\logs\2026-12-03-0025-c8c85af1\antiphon-ordinary-all-group-81.trx` was:

> ShouldAssertException: task.Status should be AgentTaskStatus.Failed but was AgentTaskStatus.Queued

The assertion was in `C_dispatch_failure_reason_names_the_violated_constraint` at DispatchSave.cs line 223, rethrown at line 233. The earlier run `29c42b61` passed or carried the chunk at `a62c131c663e7b15d6bbdcc757e367a4a557247e`. The test partial, dispatcher, admission pass and failure writer are byte-identical at that pin and `3ecb45aa0c8458dfab95e1ff30b726fdc6348967`. The only commit touching the PhoneHomeTask or dispatcher files in that range, `bad6d6f73ff30ddad39c3af69dcece0f4cf39bf8` (CARD-1729), updates a source-landing fixture in a different method. The failing method builds its own dispatcher graph.

## Approving reviews

The retained CARD-1471 Code receipt shows CP-3 running this exact method and passing 1/1 on Linux at `90320c8c006cb887142a7f05f2eab34d526264dc`. The retained review-column inventory links the landed product fix `e7825b823c695945cb631f4248a41102dca5d686`. Neither record gives an approving Review ID, its Full or Interim scope, or its executed selection. The Code result establishes that the original check included the exact method. [CARD-1471 Code report](../../.antiphon/task-82104d2c.md) · [Review-column inventory](2026-11-08-review-column-housekeeping.md)

## Why the earlier run did not catch it

`WhenIdleAsync` waits for the preparer to leave its in-flight set. It also completes after a preparation error, so it establishes neither a committed mirror nor that the next pass reached the agent insert. The witness also depends on a wall-clock budget that was already present at both rc pins. Admission awaits the constraint-error handler, which has two seconds to record the fault and settle the task. If recording or settlement exceeds that budget, the handler catches the failure and a later pass can retry a recorded terminal fault. Two ticks leave no such opportunity.

The TRX reports the final status only. It cannot distinguish a missed claim, a preparation failure, or a diagnostic write that timed out. Host load could expose those real-time dependencies, but the 9.93-second duration alone cannot identify the phase. The history supports an inherited timing-sensitive fixture. It supplies no evidence of a dispatch regression in the compared range.

The repaired witness asserts that the first claim handed off to preparation, awaits the worker, and reads the persisted mirror before running admission in a fresh scope. It checks that admission saw exactly one storage failure before checking the saved status and reason. A test-controlled clock is scoped to the dispatcher so that wall time cannot expire the admission or diagnostic-write budget during this test. The queue and phone-home transport still use their clocks and ordinary I/O.

## Cheapest pre-land check

For the CARD-1782 impacted-class map, `server/Application/Services/AgentTaskDispatcher.Admission*.cs` → `/*/*/PhoneHomeTaskDispatchProjectionTests/*`. The narrow reproduction is `/*/*/PhoneHomeTaskDispatchProjectionTests/C_dispatch_failure_reason_names_the_violated_constraint`. This is an ordinary PostgreSQL and scripted phone-home test. The original Linux receipt already exercised this method. Asserting mirror readiness and the admission fault count makes a future failure identify the phase without expanding the selection.

## Exemption

None. The [October dispatch-save recurrence](2026-10-22-dispatch-save-failed-recurrence.md) concerns a live agent-slug collision. The December test deliberately creates that collision and checks the persisted failure reason.
