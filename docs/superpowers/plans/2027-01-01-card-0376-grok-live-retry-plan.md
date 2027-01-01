# CARD-0376 · Show Grok's first retry during the turn

**Keep open.** Log one `GrokRetryObserved` event per prompt. Operators can filter [runner logs](../../logs.md) by session ID before the turn ends. Master `1352d72eaa16b9971a7dbf0aa5fd1fc9995c6e8a`, one card revision, no linked fix. Earlier branch `feat/card-task-6dbc3d0c` contains triage only.

## Ground truth

| September assumption | Current behavior |
|---|---|
| Retries disappear | `git log -Sretrying` finds `d9f78664`. `GrokTranscriptNormalizer.FromRetryState` saves count and fallback reason for error TurnEnd. December's `bf0fe0bc` changed tool results. Retries still emit zero parts. |
| One Thinking note is harmless | `BootReplyWatch.IsModelReply` and `BootReplyStore.FindAnsweredAsync` count Thinking. A fake answer suppresses delegate and standing boot alerts at 8/20 min and loses detection-only protection (CARD-1151/1156). Actual error TurnEnd counts too. |
| Thinking advances progress | `TaskProgressPolicyUnitTests.Thinking_never_counts_as_progress` gives 20 rows, zero fingerprints. One extra row can tip 5 to 6 in 45 min, enabling TaskProgressStalled after 30 min without novelty. Catch-up still precedes reporting. |
| Silence clocks agree | Thinking counts as Working and moves `TaskDeadlinePolicy` to ModelWait, potentially replacing a 90 min ToolCall clock with 20 min. Separately, PTY output updates `RunAttemptStallDetector`'s LastEventAt (5 min default). Neither proposal adds PTY output. |
| A note might confirm delivery or reply | Thinking consumes sequence space but fails `ConfirmCandidates` and supplies no channel AssistantText. Preserve complete owning UserPrompt receipts. `ChannelReplyDurabilityTests` pins transport loss notification at death and transient 5xx remaining owed. Notifications group by conversation. |

**Fixture comparison.** In `Fixtures/grok-transport-error.jsonl`, prompt +0, 15 retries +1…15 s (zero prompt IDs on retries), failed +16, TurnEnd +17. Applying the predicates just before completion gives 1/2/16 rows for outside/first Thinking/every Thinking. Only outside keeps boot waiting (`BootReplyWatchTests.any_model_produced_row_past_the_prompt_answers_the_watch`). None stalls in 17 s. Only the burst alone meets the six-row gate if still Working at 30 min.

## Decisions

**D-1.** Use the existing Information log. All outside options preserve these signals. Session state requires expiry and generation handling. `/api/diagnostics/session-state` gives aggregate counters. A per-session route adds runner transport and reads. Defer both. An app indicator needs a Storybook suggestion and operator choice first.

**D-2.** Allow only session ID, positive attempt if known, and connection or generic provider retry using existing status-first transport classification. Capacity also retries. Exclude raw text, IDs from Grok and URLs.

## Slices

1. **S1 red.** Add two `C0376_` cases to `tests/Antiphon.SessionRunner.Tests/GrokTranscriptTailerTests.cs`. Capture the first event before appending the rest. Assert one event, unchanged prompt/end identities, sequences and 15-retry suffix. Replay silently then append another prompt with a capacity retry lacking attempt. Require a fresh safe event. Both fail on missing observations.
2. **S2 green.** Return a separate observation from the existing parse in `src/Antiphon.SessionRunner/GrokTranscriptNormalizer.cs`. Arm on emitted UserPrompt, consume on first retrying, disarm on failed or any completion. Preserve accumulation. Only `GrokTranscriptTailer.cs` logs. Keep terminal scans silent. Document lookup in `docs/logs.md`.

**Existing tests affected.** Keep zero-part tests. [CARD-1782](../../../tests/impacted-classes.json) selects `test-fixture-cleanup` and `pty-host-fixture`. Windows qualification owes `tests/Antiphon.Tests.Tui` filter `/*/*/(Card1277PtyHostFixtureTests*)/*`. No migrations, DTOs, routes, operation labels, remote scripts or statement budgets change.

## Known issues

Re-tail consumes history silently through initial file length using line-end offsets. A retry already present at first poll may be missed. The event records onset only.

## Performance budget

Any OS, serial, native output, `TUNIT_DISABLE_JSON_REPORT=true`. [CARD-2449 CP-2](2026-12-19-card-2449-plan.md) Linux `fe5e32fe2d`, load 21–41, n=1 proxy p95 53 s build, 2 s tests, 270 s admission. Budget 10 s full class. Share fixture bytes, isolate files and tailers, <1 s each setup, append/observe and disposal. Bounded polling, no deadline sleeps, child processes, DB, containers, app or network.

Allow 19 min excluding slots including 10 min solution build. Isolated index rebuild 28–37 s (`DerivedImpactIndexInvariantTests`). Target 2× p95, provisional for guards, new cases and Windows. Retain SHA, host/load, roster, waits, build, startup, I/O, body and cleanup with TRX under `.antiphon/checkpoints/`. Reprice from first runs. Debug over 30 min.

### Checkpoints

Push each slice. Use SHA-bound rows with automatic slots. Separate serial gates via `scripts/antiphon build-slot` for `scripts/antiphon regenerate-derived-impact-index` before final commit and one `dotnet build Antiphon.sln -p:RunAnalyzers=true` on final SHA.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | TimeoutMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---:|---|
| CP-1 | S1 | tests/Antiphon.SessionRunner.Tests | red | `/*/*/GrokTranscriptTailerTests/C0376_*` | D-2 | Two missing events | 2 | 2 | 11 | true |
| CP-2 | S2 | tests/Antiphon.SessionRunner.Tests | green | `/*/*/GrokTranscriptTailerTests/*` | D-1, D-2 | All pass | 39 | 2 | 11 | true |
| CP-3 | S2 | tests/Antiphon.Tests.Invariants | index | `/*/*/(DerivedImpactIndexInvariantTests*)\|(TestFixtureCleanupGuardTests*)\|(DockerStackDocumentationTests*)/*` | Index, cleanup, logs | All pass | 28 | 2 | 5 | true |
| CP-4 | S2 | tests/Antiphon.Tests | plan | `/*/*/PlanCheckpointClassSelectionGuardTests/*` | Selectors | All pass | 4 | 2 | 5 | true |
