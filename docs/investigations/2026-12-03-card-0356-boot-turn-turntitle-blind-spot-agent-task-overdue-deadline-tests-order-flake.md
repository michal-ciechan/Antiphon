# CARD-0356 — Boot-turn TurnTitle blind spot + AgentTaskOverdueDeadlineTests order flake

Investigated 2026-12-03 against `origin/master` at `65ad5a7c18504d7dbd41d5749ae0e2ea0eac5665`.

**Both mechanisms remain.** D3 still delays detection of an unanswered boot prompt when the newest transcript entry is a title. With default clocks, the task can miss its eight-minute warning, first appear in boot attention after 192 minutes, and first write a warning event after 240 minutes. CARD-1151 changed the eventual outcome to detection-only. D4's original test was replaced when CARD-1151 retired automatic alias holds for boot stalls. The replacement still reads the shared `ClaudeCode/fable` hold and can fail on a row owned by another test.

## Stored evidence

- `scripts/antiphon card get CARD-0356 --board Antiphon` returned Backlog card `6e818ef6-bc5b-4f7b-b15f-ba8bd1cdd85a` with both findings deferred from the CARD-0312/CARD-0353 landing at `b896be317f101530307f6d408a9d54f858c19236`. `scripts/antiphon card history CARD-0356 --board Antiphon` returned one revision, a label-only edit at `2026-11-26T19:05:33.277056Z`.
- `scripts/antiphon delegate status ccde86c3` returned the stored September 4 review. Its D3 records 9 of 888 sessions with a prompt having a title immediately after it and before the first model row, all ClaudeCode. Its D4 records one failure in five runs when the original test ran with `AttentionServiceTests`, and two isolated passes. The review session `5743f403-d6a5-4413-9bf8-df19a475b29e` returned HTTP 200 with zero retained normalized entries when queried. The counts are from the stored review.

## D3 — The title still hides the short clock

The stored review establishes the input order `UserPrompt → TurnTitle → first model row`. Follow its prefix, before any model row arrives, on an active task with an accepted prompt at dispatch and a newer title by sequence and effective timestamp:

1. The working-state query treats the real prompt as activity and the title as neither activity nor a turn end. The shared boot predicate independently ignores titles as model replies and finds the accepted prompt at or after the launch clock. `server/Infrastructure/Data/TranscriptWorkingStateQuery.cs:16-43`, `server/Application/Services/BootReplyWatch.cs:91-104,209-219,247-287`.
2. The deadline policy picks the title as the last entry. The phase classifier gives it `Ceiling` with a zero phase limit, so the branch that reads the boot facts and arms `BootModelWait` is skipped. The remaining boot read is **after** the ceiling's 80% preview gate. `server/Application/Services/TaskDeadlinePolicy.cs:58,106-113,192-230,264-274,292-307,365-383`.
3. With the shipped 8-minute boot wait, 20-minute operator wait and 240-minute role ceiling, there is no task boot verdict at minute 8 or 20. At minute 192 (240 × 0.8), the fallback can first supply the boot facts to attention, already at `NeedsOperator`. The dispatcher requires a breached verdict, so at minute 240 it can first persist `BootStallNeedsOperator` after rechecking the transcript and ownership. A disabled ceiling leaves the title-only tail without a verdict on this path. The session watchdog can recognize the same rows, but stands down for an active delegate task. `server/Application/Settings/DelegationSettings.cs:500,525,574,1235`, `server/Application/Services/BootStallPolicy.cs:129-163`, `server/Application/Services/AttentionService.cs:1281-1287,3694-3706`, `server/Application/Services/AgentTaskDispatcher.cs:4202-4204,4267-4283`, `server/Application/Services/BootReplyWatchdogService.cs:218-233`.

`b8d9e0b9465976f5e4bcff96893cea7e461ece68` introduced the model-wait gate. CARD-1151's `df305f5373302e83e6b9208f67eb48e166081614` added the late boot-facts read and detection-only handling, `3124c2d8b3e2702328c9337b109d79d42b59b615` restricted boot episodes to accepted prompts, and `67b40444ad6c6204897e7eab8a9ad1ad70e5e6ff` removed the old automatic failure/stop/retry and alias-hold path. The late read preserves detection-only at the ceiling for the title case. The early timing gap predates those changes.

The shipped tests cover a prompt-only task reaching the boot deadline and an unclassified title arming zero ordinary phase time. The session-watch fixture stores `UserPrompt → QueueEnqueue → TurnTitle` and expects one overdue result for a standing agent. A separate fixture expects the watch to stand down for an open task. `tests/Antiphon.Tests/Application/TaskDeadlinePolicyTests.cs:139-158,279-297`, `tests/Antiphon.Tests/Application/BootReplyWatchdogTests.cs:224-250`.

## D4 — The replacement kept the shared-state dependency

`a24cf43e97fe5e93892a00a1c1b7b95373f9c3d6` renamed the method to `repeated_boot_detections_never_hold_the_model` and flipped the second assertion to expect no hold, matching CARD-1151. Both assertions still query every uncleared row for the same kind and alias. Frontier Claude resolves to `fable`. The attention test inserts a `ClaudeCode/fable` hold with `ClearedAt` unset in the same default fixture database. While that row is present, the first assertion's `AnyAsync` is true and the second query can return the attention test's row, without either overdue sweep writing a hold. This reconstructs the interference using the current seed and predicates. `server/Application/Services/ModelLevelAliases.cs:31-37,64-69`, `tests/Antiphon.Tests/Application/AgentTaskOverdueDeadlineTests.cs:569-602,1144`, `tests/Antiphon.Tests/Application/AttentionServiceTests.cs:1019-1043,2566,3493-3528`, `tests/Antiphon.Tests/TestHelpers/TestDbFixture.cs:66-81`, `tests/Antiphon.Tests/TestHelpers/TestDbFixtureLifecycle.cs:401-408`.

The 2026-10-30 CARD-1610 CP-22 receipt records 36/36 passing for the overdue class alone on `192f642b2b0a5d23f9f9e33112adb8c43efe579d`. It gives no mixed-class flake rate. `docs/investigations/2026-10-30-card-1610-s2s3-verification-debug.md:520`.

## Other structural findings

- The overdue test's `finally` deletes all rows for the shared alias, including cleared history and rows seeded by other tests. The first assertion is outside that cleanup block. `tests/Antiphon.Tests/Application/AgentTaskOverdueDeadlineTests.cs:582-612`.
- The renamed test checks holds, incidents and task status without requiring a boot warning for either task. It can pass with both sweeps skipping detection. `tests/Antiphon.Tests/Application/AgentTaskOverdueDeadlineTests.cs:569-606`.

## Remaining uncertainties

The timeline is a source reconstruction under default clocks, with an unchanged title tail and no other ownership or recovery gate blocking detection. The current incidence of prolonged title-only tails and the current mixed-class failure rate are unmeasured. No application build or test run was performed.

## Not done, noted

D3 (S) — In `TaskDeadlinePolicy.cs`, preserve timely boot detection for an accepted unanswered prompt with a title tail, with `TaskDeadlinePolicyTests` as the direct witness and the ordinary phase and detection-only behavior as regression risks. D4 (S) — Isolate the hold state of the replacement scenario in `AgentTaskOverdueDeadlineTests.cs`, with that class as the direct witness and verified detection on both tasks as the coverage risk.
