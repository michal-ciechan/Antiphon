# CARD-1038 — Grok initialization cleanup and PC-274 crash/reattach

**Confirmed verification gap. Keep open for Plan.** No test on master exercises recovery of the original Running Grok recipient with a committed rules receipt, acknowledgement (ACK) withheld and launch ownership gone. CARD-1892 changed how cancellation behaves. PC-274 remains unqualified.

Antiphon board history (`scripts/antiphon card history CARD-1038 --board Antiphon`) shows dispatch of `0baab999` at revision 1 and labels at revision 2, with no closure verdict. The failed delegate reported no edits. CARD-1029 revision 11 (`01a10e37-b373-793c-9c4a-6aeeaad1b9f8`) records 21/21 ordinary results and explicitly defers PC-274. CARD-1078 revision 1 still names CARD-1038 as its prerequisite.

## Why recovery misses the pending state

Paths below use `server/Application/Services/` and `tests/Antiphon.Tests/Application/` unless qualified.

* The launch queue registers ownership before launch and releases it in `finally` (`AgentSessionLaunchQueue.cs:55-66,113-121,204-207`). The fixture uses this same owner (`tests/Antiphon.Tests.Support/TestHelpers/BridgeQueueHarness.cs:351-353`). While ACK is held, concurrent recovery returns at `GrokRulesRefreshService.cs:38`. Recreating the fixture waits for launch to finish before reattaching (`CodexCliDeliveryWorld.cs:182-190,219-241`).
* Startup saves Running before initialization (`AgentSessionService.cs:713-725`). The task insert happens only after Ready (`GrokRulesRefreshService.cs:162-179`). The old post-save exception hit cleanup in **4/4** Grok cases, all with `recipientKilled=True` (report `da3d1bd30427cdc194e7eb57a7ff4d6d260a8848:.antiphon/task-70cdf499.md:170,211`). The fixture's `InvalidOperationException` still reaches cleanup, which requests a generation kill locally or records a remote kill intent (`CodexCliDeliveryWorld.cs:269-291`, `AgentSessionService.cs:445-447,537,828-839,962-993,1031-1044`).
* Since CARD-1892, Running launches retain the process on uncertain input, including cancellation. Caller cancellation propagates. Queued launch passes `CancellationToken.None` (`server/Application/Exceptions/InputDeliveryUncertainException.cs:13-19`, `AgentSessionService.cs:792-798`, `AgentSessionLaunchQueue.cs:205-207`). This narrows the October diagnosis.
* Recovery reconciles and reloads before the Ready check at `GrokRulesRefreshService.cs:60`. The brief producer enqueues by `SourceTaskId` for an active task without a brief (lines 190–208). Pending independently blocks ordinary delivery (`server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs:286-293`), so an early insert can leave the terminal quiet. [PC-274, line 532](../superpowers/plans/2026-10-04-card-1029-control-qualification.md) targets Ready widened to include Pending. Its expected count is **zero task-linked queue rows after recovery and before ACK**.

## Measured on Linux

Gated Debug build of `tests/Antiphon.Tests` at `f2b0681bebf5f4ea3bc2defbd3f937f88193c6c3` succeeded in 15m14s with 2,623 warnings and zero errors. Two gated `dotnet run --no-build` selections passed with zero failures or skips. The relevant sources were unchanged on refreshed master `5e57aac60395103d54984b0787fa7a61a8d3d1da`.

| TUnit filter | Result and boundary |
|---|---|
| `/*/*/GrokRulesReadyOrderingTests/Ambiguous_input_preserves_launch_and_waits_for_transcript*` | 3/3 in 54.5s. Timeout, cancellation and disconnect retained the generation, Running/Pending, one Sent rules attempt and null verdict. This test inserts transcript entries and calls reconcile directly (`GrokRulesReadyOrderingTests.cs:89-137`). |
| `/*/*/CodexCliObservationGapTests/C1029_Per_kind_receipts*` (CP-5 selection) | 1/1 in 81.9s. PC-263 counts zero rows before ACK during launch. Both recovery call sites run after ACK. PC-273 checks one original row. All four post-commit cases observe the save without throwing (`CodexCliObservationGapTests.cs:34-93,117-157`). |

For example, `c1038-receipts.trx:64,69,71` records remote task `daca171c-8b82-47d4-97da-0d2d094a2fb0`, queue `610bb3d6-09d1-4572-8899-a0f7544729ea`, `recipientKilled=False` and `receipt=complete submits=1`. The assertion reads one matching UserPrompt above the attempt floor (`CodexCliObservationGapTests.cs:764-781`).

Across C# tests, both direct `RecoverSessionAsync` calls are in CP-5 (lines 85, 154). The sole `RecoverActiveAsync` call starts from an acknowledged launch (`GrokRulesCompactionRecoveryTests.cs:84-86,127`). The owned crash worker launches Codex (`tests/Antiphon.Tests/TestHelpers/CodexStartupDeliveryWorker.cs:88-94,281-283`). Grok resume seeds an existing brief (`AgentSessionInterruptedLaunchResumeTests.cs:49-67`).

Survival across actual server death before ACK and PC-274 detection remain unproved. Mutation stays paused. No server restart or runner rollout is needed for this tests/docs scope.

## Not done, noted

Plan the test-only owned server crash and same-recipient reattachment for PC-274 under [P-1, lines 724–746](../superpowers/plans/2026-10-04-card-1029-inert-observation-verification-gaps-plan.md), preserving production cleanup and ownership.
