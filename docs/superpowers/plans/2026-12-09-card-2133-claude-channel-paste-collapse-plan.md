# CARD-2133 Claude channel paste collapse — one-line inbox reference

Plan only. Source checked at `d15cb34c1d0ab0424664fd24490bc29861cfd34b`. Investigate delegate `b3cdcadd` (session `c93240c1`) confirmed the gap is still open on that tip. This is the smallest safe change from that report. It is not the full replacement in [the landed CARD-2133 design](2026-11-28-card-2133-family-channel-input-spill-delivery-plan.md).

No structural split. The change stays in `server/Application/Services`. No new project, migration, public DTO, route, operation label, or setting. This plan does not add or change a session that waits for input.

## Ground truth

| What the card assumes | What this tip does |
|---|---|
| Claude Code 2.1.327 collapses a bracketed paste above 800 UTF-16 units, or above `clamp(rows - 10, 0, 2)` newline boundaries. | That rule is not implemented in this tree. `PastePlaceholderModel` collapses only when opted in, and then at 6 lines. |
| Two short one-line channel messages already cross it. | Channel batch budget is unlimited (`SessionMessageQueueService.cs:2888-2890`). Two or more messages become `ChannelPromptFormat.FormatBatch` (`SessionMessageQueueService.cs:2917-2922`, `ChannelPromptFormat.cs:55-58`). Two one-line bodies are five lines and four `\n`. |
| Spill them and type a short reference. | Spill runs only when UTF-8 size exceeds `SingleWriteMaxBytes` (`SessionMessageQueueService.cs:390-391`). Modern and Unix ceilings are 86,400 (`DelegationSettings.cs:266`, `:284`). A harness with no delivery profile uses the inbox 1,024 (`DelegationSettings.cs:214`). `ChannelBatchingTests.cs:65-69` pins the inline batch. |
| The current pointer is safe to reuse. | For Claude, `BuildPointer` is multi-line (`TypedBodySpill.cs:144-163`), so it crosses the same newline rule. A write failure returns the original body (`TypedBodySpill.cs:64-68`). |
| Reply routing must keep the ordered bytes. | `IsSpillPointer` (`ChannelPromptCorrelation.cs:57-60`) and `HoldGeneratedSpillBytes` (`SessionMessageQueueService.cs:232-236`) both require the headline `YOUR MESSAGE IS NOT IN THIS MESSAGE.` `IsOwnedSpillPointer` (`:365-367`) requires `.antiphon/inbox/<id:D>.md`. A spilled run stores that pointer on every member (`:3014-3015`) and holds the composed bytes. |
| Family A already withholds Enter on an opaque paste. | `5c31cdc23b0bd4b34f1da8ac0d6dee67ae5c3fc6` and `015f590d5861b9a1be2af4ba7360f097cee6f98a` are not ancestors of this tip. Composer evidence on master still treats `[Pasted text #N]` as delivery evidence. |

## Decisions

- **D-1. Predicate, Claude channel only.** After newline normalization (`ReplaceLineEndings("\n")`), spill when `AgentKind` is `ClaudeCode`, the body carries a channel marker, and either `string.Length` is over 800 or the `\n` count is over 2. `string.Length` is UTF-16 code units. Rejected: counting runes, counting only raw `\n` (a lone `\r` would slip through), and applying the predicate to UI, Delegation, or any non-Claude kind.
- **D-2. Newline limit is 2 because that is the maximum of `clamp(rows - 10, 0, 2)`.** The server does not read terminal height. A taller terminal never collapses sooner than 2 newlines. Rejected: reading `AgentSession.Rows` (the column is not the live TUI height) and using 0, which would spill every channel line that contains a newline.
- **D-3. One fixed reference line. Do not call `BuildPointer`.** The line is exactly:

  `[antiphon-channel:<head id:N>] YOUR MESSAGE IS NOT IN THIS MESSAGE. Read .antiphon/inbox/<head id:D>.md in full before you do anything else.`

  One physical line, no trailing newline, 186 UTF-16 units for every id, under both limits. It starts with the head marker, contains `TypedBodySpill.PointerHeadline`, and contains `InboxRelativePath` of that same id, so `IsSpillPointer` and `HoldGeneratedSpillBytes` keep the composed bytes and the reply binder still sees one UserPrompt. The file bytes are the composed batch, unchanged, so member order stays the `FormatBatch` order. Rejected: the multi-line pointer; putting the channel envelope on the line (a long title can push the reference over 800 UTF-16 and collapse the reference itself). The envelope stays in the file.
- **D-4. Fail closed on this path only.** A missing cwd, a local write failure, or a remote session whose courier cannot take the bytes does not return the composed paste. `TypedBodySpill.Fit` lines 64-68 stay as they are for UI and non-Claude spills. The new writer throws `TypedBodySpill.ClaudeChannelSpillRefusedException`. `DeliverNextLockedAsync` catches that exception only, logs it, leaves the rows Pending, types nothing, and returns `FlushResult.Failed`. The immediate enqueue sites (`SessionMessageQueueService.cs:1169`, `:1734`) let it propagate so they cannot fall through into `DeliverAsync`. Rejected: typing the original paste, and raising a new incident kind.
- **D-5. Same inbox path as today.** Local cwd: this process writes `.antiphon/inbox/<head id:D>.md` under the session cwd. `RunnerCwd` set: this process writes nothing, and the phone-home stage carries the composed bytes at that relative path (`SessionMessageQueueService.cs:429-445`). `File.WriteAllText` may still overwrite. Making the file immutable belongs to the full replacement. Rejected: a new path, a new JSON record, and `ANTIPHON-CHANNEL-SPILL`.
- **D-6. Check the predicate before the byte early-return.** A Claude channel body that is also over `SingleWriteMaxBytes` takes the one-liner, because the multi-line pointer would collapse. Non-Claude and non-channel bodies keep today's byte gate and `BuildPointer`. Residual, accepted: a Claude channel body at or under both collapse limits can still be over the inbox 1,024-byte ceiling and then take the multi-line pointer. On the modern and Unix 86,400 ceilings that residual cannot happen, because 800 UTF-16 units are at most 2,400 UTF-8 bytes.
- **D-7. Short-terminal gap is accepted.** `clamp(rows - 10, 0, 2)` is 0 or 1 when the terminal has fewer than 12 rows. A paste with one or two newlines and length at or under 800 stays inline and can still collapse there. The server has no live height to match. Rejected: spilling every channel paste, which is the full replacement's D-1.
- **D-8. Telemetry stays out.** The card asks for batch-size and threshold-crossing counts. This dispatch does not add them. Rejected for this slice: capping or splitting batches, and one message per paste. Both change framing that reply routing already settled.

## Slice

One slice. Production edits:

| File | Change |
|---|---|
| `server/Application/Services/TypedBodySpill.cs` | Add the predicate, the exact line builder, and `ClaudeChannelSpillRefusedException`. Leave `Fit` and `BuildPointer` in place. |
| `server/Application/Services/SessionMessageQueueService.cs` `SpillQueueBodyAsync` (`:369-459`) | When the marker is present, load kind, cwd, and `RunnerCwd` before the byte return. On a Claude collapse, write or stage, then return the one-liner. Refuse instead of returning `body`. |
| `DeliverNextLockedAsync` | Catch only the new exception around that spill and return `Failed` without stamping Sent. |

The composed string passed into `SpillQueueBodyAsync` is the string the predicate sees. The flush already passes the head's opening marker (`:2951-2952`).

Test edits, in the fix commit, because they pin today's pointer or today's inline batch:

- `tests/Antiphon.Tests/Application/ChannelBatchingTests.cs:65-69`. Three short Claude channel lines submit the one-liner for the head id. The submitted body contains neither batch heading. The inbox file holds the three messages in order. Rows are still Sent. The assertion that fails once the one-liner lands and this pin is still the old batch is `body.ShouldBe(...)` at `:65`. `:64` `ShouldHaveSingleItem` still passes.
- `tests/Antiphon.Tests/Application/SessionMessageQueueSpillTests.cs:119` and `:169-170`. The typed Claude channel pointer no longer starts with the envelope. It is the one-liner. The file still contains both messages and `BatchCurrentMarker`. `:118` and the headline half of `:168` still pass. `File_write_failure_types_the_original_and_raises_oversize` is a UI body and stays on the inline fallback.
- `tests/Antiphon.Tests/Application/ChannelPromptCorrelationTests.cs` `C584_InlineBatch` (`:263`) and `C584_SpilledBatchAndRetry` (`:294`). Two pending channel messages now spill. The typed body is the head one-liner, the file is still `FormatBatch` of the marked originals, both rows store that pointer, and replay of the pointer still settles both. `:262` and `:295` still pass, because the one-liner keeps the head marker and the headline. The machine-note row in `C584_InlineBatch` stays unsettled. The direct `SpillQueueBodyAsync` call at `:344` has no `[antiphon-channel:` marker, so it stays on `BuildPointer` and `:352` stays. `C584_WhitespaceCollision` delivers each short line on its own enqueue and stays inline.
- `tests/Antiphon.Tests/Application/SessionMessageQueuePtyIntegrationTests.cs:389` and `:392`. Windows-only. The `SUBMITTED:` wait stops requiring `BatchContextMarker`, the UserPrompt becomes the one-liner, and the inbox file holds the batch. This class is not a checkpoint row. The edit is so the Linux build of the test project stays honest; execution is owed on Windows.

New class `ChannelPasteCollapseSpillTests`, same folder, `[Category("Integration")]` and `[NotInParallel("MessageQueue")]`, using `ClaudeDialogFixture` the way `ChannelBatchingTests` does. Ten methods. The exact red assertion on this tip, and the two controls that are already green, are in Verification design.

First commit is the new class only (S1). Second commit is the production change plus the pin updates above (S2).

## Existing tests affected

No migration, public DTO, route, operation label, remote script, or statement-budget edit. The new session projection runs only when a channel marker is present.

`server/Application/Services/SessionMessageQueueService.cs` is on the [CARD-1782 impacted-classes table](../../../tests/impacted-classes.json) rows `input-delivery-uncertainty` and `e2e-unknown-input-hold` (`AgentTaskLandDeliveryE2ETests/C488_ReviewDeliveryCrashMatrix_Batch4`, Windows only). Those classes are the rc and Merge obligation for this hub file. They are not rows in this plan.

## Performance budget

Portable Integration lane. CP-1 and CP-2 each build the server and persistence graph once, in the worktree's native output, through the host build slot. CP-3 through CP-5 reuse the CP-2 build. No AppHost, production runner, provider CLI, or new container. Postgres is the assembly template; each test clones through the existing harness. The new class shares that harness and adds no fresh-start witness.

GET `/api/runner-defaults` on 2026-12-09 returned revision 2, global runner `server2`. GET `/api/session-runners` the same day: `server2` is draining and not accepting work; `server2-temp` (linux) and `desktop` (windows) are accepting. Checkpoints omit `--runner` and `--platform`. Nothing here needs an OS pin. The Windows pty edit is not a row.

Measured samples, not this SHA: [2026-11-30 build census](../../investigations/2026-11-30-dev-loop-speed.md) records `Antiphon.Tests` build median 507 s and p90 784 s (n=105), and a narrow row at about 12 s startup plus 9 s execution. [2026-08-21 per-test bodies](2026-08-21-card-0110-test-timings.csv) sum to about 8 s for `ChannelBatchingTests` and about 3 s for the spill methods that existed then. `ChannelPromptCorrelationTests` is absent from that census. No p95 at `d15cb34c`.

| Phase | Provisional allowance |
|---|---|
| Slot admission | Separate from the row. Exit 4 is not run. |
| Restore and build | Reported on its own. Census median about 8.5 min, p90 about 13 min. |
| Postgres, host, migrations | Already in the shared template. Clone and seed sit inside the harness. Allow 1 min for the first clone in a row. |
| Body and teardown | CP-1 through CP-4: under 1 min of test body from the old samples. CP-5: unmeasured Slow class, allow 5 min. |

A row observed over 30 min stops for Debug with the receipt. It is not a reason to widen a timeout. The checkpoint importer derives each row kill as `max(15, 3 * EstimatedMinutes)`. The Cost section sets those estimates. There is no p95 at `d15cb34c`, so none of them is 2× a measured p95. Record phases in the ignored checkpoint receipt. Unknown phases stay unknown.

## Verification design

Citations below were read on this tip (`d15cb34c`). S1 runs red. S2 runs green. Head mode, `--expected-source-sha` the commit under test. Do not OR these classes: they are Integration, not Unit.

### Inspection

- `ChannelPromptFormat.FormatBatch` (`ChannelPromptFormat.cs:50-58`) returns five lines and four `\n` for two one-line bodies. Two short channel messages therefore cross D-2. | V-1, V-11
- `SessionMessageQueueService` batch budget is `int.MaxValue` for channel (`:2888-2890`); the flush composes with `FormatBatch` (`:2917-2922`) and passes the head opening marker (`:2951-2952`). | V-1
- `SpillQueueBodyAsync` (`:369-460`) returns the body at `:390-391` when UTF-8 size is at or under `SingleWriteMaxBytes`. Inbox default is `PtySingleChunkBytes` 1,024 (`DelegationSettings.cs:214`, applied at `:330-332`). Modern and Unix ceilings are 86,400 (`:266`, `:284`). An ASCII body of length 801 is typed whole today. | V-2, V-3, G-5
- `TypedBodySpill.BuildPointer` (`:144-163`) stays multi-line for Claude because `RequiresJoinSafeDelivery` is false for `ClaudeCode`. A local write failure with no `ApiFallback` returns the original at `:64-68`. The remote branch passes `ApiFallback: relative` (`:429-445`), so today's over-ceiling remote path still returns a pointer when the courier is absent. | G-1, G-2, G-7, G-9
- `IsSpillPointer` (`ChannelPromptCorrelation.cs:57-60`) requires the opening marker, `PointerHeadline`, and `InboxRelativePath` of that same id. `HoldGeneratedSpillBytes` (`:232-236`) requires the headline and `IsOwnedSpillPointer` (`:365-367`). A spilled flush stores the pointer on every member (`:3014-3015`). | G-1, G-4, G-8
- `DeliverNextLockedAsync` does not catch a spill refusal today. The idle enqueue await (`:1169`) and the SendNow await (`:1734`) do not either. | V-5, V-8
- Changed tests read: `ChannelBatchingTests` (10 methods), `SessionMessageQueueSpillTests` (7), `ChannelPromptCorrelationTests` (24, no `[Arguments]`), `SessionMessageQueuePtyIntegrationTests` Windows skip at `:277`. Nearest fixture: `ClaudeDialogFixture.CreateBridgeAsync` → `BridgeQueueHarness`. | all V/R

### Delivery inventory

Producer: `SpillQueueBodyAsync`, from the flush (`DeliverNextLockedAsync`) and from idle enqueue (`:1169`). Destination: the fake adapter's submitted body, plus either the inbox file under session `Cwd` or a `RemoteSpillCourier` stage. Persistence: on success the member `Body` values become the one-liner and the head's `RemoteSpillBody` keeps the composed batch; status becomes Sent only after that. Recovery: `ClaudeChannelSpillRefusedException` leaves the rows Pending and submits nothing. Receipt: `InsertTurnAsync` writes a `UserPrompt` whose text is the typed line, and the dispatcher settles both channel rows. Sent, queue insert, and ack are not receipt. Substitute, declared: this class does not host a pty. The Windows method at `:382-392` is the real `SUBMITTED:` / file `UserPrompt` path and is outside these rows. Busy: `MarkWorkingAsync`, then `OnTurnEndAsync`. Already eligible: idle `WhenIdle` enqueue. Crash: blocked inbox, missing cwd, no courier.

### Proves it works now

Reference line, every id, 186 UTF-16 units, no `\n`: `[antiphon-channel:{head:N}] YOUR MESSAGE IS NOT IN THIS MESSAGE. Read .antiphon/inbox/{head:D}.md in full before you do anything else.`

Harness for every new method: `ClaudeDialogFixture`, Claude channel, batching on, no delivery profile (inbox 1,024). Bodies that must be under that ceiling are ASCII. Count `string.Length` and `\n` on the marked composed string, after `ReplaceLineEndings("\n")`.

- V-1: two one-line messages, held with `MarkWorkingAsync`, flush to one reference, file and `RemoteSpillBody` keep `FormatBatch` order, one `UserPrompt` of that reference settles both. | queue + file + dispatcher | `Two_short_lines_spill_to_one_inbox_reference_and_keep_order` | `submitted.ShouldBe(reference)`
- V-2: marked length 801, zero newlines, idle enqueue. | `:1169` | `An_801_unit_single_line_spills_to_the_same_reference` | `submitted.ShouldBe(reference)` and the file equals that marked line
- V-3: marked body has exactly three `\n` and length at or under 800, idle. | `:1169` | `A_three_newline_body_spills_to_the_same_reference` | `submitted.ShouldBe(reference)`
- V-4: short pair, `RunnerCwd` set, courier registered. | phone-home | `Remote_cwd_stages_phone_home_bytes_and_writes_nothing_locally` | `submitted.ShouldBe(reference)`; no inbox file under `Cwd` or `RunnerCwd`; staged body equals the composed batch
- V-5: short pair, `.antiphon` is a file, flush. | `DeliverNextLockedAsync` | `A_blocked_inbox_write_does_not_type_the_paste` | `SubmittedBodies.ShouldBeEmpty()` and both rows Pending
- V-6: short pair, `Cwd` empty, flush. | same | `A_missing_cwd_does_not_type_the_paste` | `SubmittedBodies.ShouldBeEmpty()`
- V-7: short pair, `RunnerCwd` set, courier not registered, flush. | same | `A_remote_session_without_a_courier_does_not_type_the_paste` | `SubmittedBodies.ShouldBeEmpty()`
- V-8: one 801-unit line, idle, `.antiphon` is a file. | `:1169` must propagate | `An_idle_blocked_write_does_not_fall_through_to_deliver` | `SubmittedBodies.ShouldBeEmpty()` and the row stays Pending
- V-9: an over-ceiling Claude channel body uses the same one-liner and the reply still settles. | spill class | `A_large_channel_message_spills_and_the_pointer_still_settles_the_reply` after the `:119` pin | `ChannelReplySettledAt` is set and `ShouldStartWith(envelope)` is gone
- V-10: inline-batch and spilled-batch pins store the head one-liner, the file is still `FormatBatch`, replay settles both, the machine note stays unsettled. | correlation class | `C584_InlineBatch`, `C584_SpilledBatchAndRetry` | `:263` and `:294` updated; settlement assertions unchanged
- V-11: three short lines in `ChannelBatchingTests` submit the head one-liner; the file holds the three marked bodies in order; rows Sent. | batching class | `Multiple_pending_channel_messages_coalesce_into_one_batched_delivery_all_rows_sent` | `:65` `ShouldBe` becomes the reference

On this tip the red assertion is the one named on V-1 through V-8. V-1's file check is also false today (`File.Exists` on `InboxAbsolutePath(cwd, head:D)`), and it is the local-cwd witness. V-9 through V-11 pass on this tip and fail after S2 if the pin is not updated. The exact current lines are in the slice list above.

### Guards the regression

- R-1: a short marked line, and a second marked line of length exactly 800 with zero newlines, stay inline and write no inbox file. | `A_short_single_line_stays_inline` | `submitted.ShouldBe(marked)` and `File.Exists(inbox).ShouldBeFalse()`. Already green. An exactly-800 line is the `>` versus `>=` pin; a much shorter line would not catch it.
- R-2: a marked body with exactly two `\n` and length at or under 800 stays inline. | `A_body_with_exactly_two_newlines_stays_inline` | `submitted.ShouldBe(marked)`. Already green. V-1's batch has four newlines, so it does not pin the bound at 2. V-3 does, from the other side.
- R-3: a UI write failure still types the original and raises oversize. | `File_write_failure_types_the_original_and_raises_oversize` | `SubmittedBodies.ShouldBe([body])` at `:200`
- R-4: each whitespace-collision line is delivered on its own enqueue and stays inline. | `C584_WhitespaceCollision` | `OpeningMarker` values differ at `:197`, and one reply settles only the first row
- R-5: UI and Now-mode spill pins stay on `BuildPointer` or inline. | `A_large_ui_whenidle_message_spills_and_the_row_stores_the_pointer`, `A_small_ui_body_is_typed_whole_with_no_spill_file`, `Now_mode_oversize_types_the_pointer_and_persists_no_queue_row`, `A_small_now_mode_body_is_typed_whole_with_no_spill_file`

### Guard inventory

- G-1: D-3 exact one-liner, headline plus that head's inbox path. | PC-1
- G-2: D-4 refusal does not type the composed paste (blocked write, missing cwd, no courier). | PC-2
- G-3: D-5 remote path writes no file in this process. | PC-3
- G-4: held bytes are the ordered composed batch. | PC-4
- G-5: D-6 collapse check runs before the byte return, so an 801-unit line under 1,024 still spills. | PC-5
- G-6: D-2 newline count is over 2. | PC-6
- G-7: `Fit` `:64-68` still returns the original for a UI write failure. | PC-7
- G-8: stored `Body` is the typed pointer, so one complete `UserPrompt` settles both channel rows and not the machine note. | PC-8
- G-9: a registered courier stages the composed bytes. | PC-9

Excluded, not missing: a non-Claude channel session. No changed fixture has one, and this slice does not retarget `ClaudeDialogFixture`. D-1's `AgentKind.ClaudeCode` comparison is a diff check. D-7 (terminal under 12 rows), the D-6 inbox-ceiling residual, and inbox overwrite stay accepted and untested. `:1734` is the same uncaught `SpillQueueBodyAsync` await as `:1169`; V-8 covers that call shape. Do not add a catch there.

### Positive controls

Post-land Mutation, one method filter each, break then restore. Code runs V/R only.

- PC-1: break G-1 by deleting `PointerHeadline` from the line builder. `Two_short_lines_spill_to_one_inbox_reference_and_keep_order` red at `submitted.ShouldBe(reference)`.
- PC-2: break G-2 by catching `ClaudeChannelSpillRefusedException` and returning the composed body. `A_blocked_inbox_write_does_not_type_the_paste` red at `SubmittedBodies.ShouldBeEmpty()`.
- PC-3: break G-3 by writing the inbox file under session `Cwd` when `RunnerCwd` is set. `Remote_cwd_stages_phone_home_bytes_and_writes_nothing_locally` red at `File.Exists(localInbox).ShouldBeFalse()`.
- PC-4: break G-4 by storing only the head member in `RemoteSpillBody`. `Two_short_lines_spill_to_one_inbox_reference_and_keep_order` red at `head.RemoteSpillBody.ShouldBe(composed)`.
- PC-5: break G-5 by moving the collapse check back under the `:390` return. `An_801_unit_single_line_spills_to_the_same_reference` red at `submitted.ShouldBe(reference)`.
- PC-6: break G-6 by requiring more than three newlines. `A_three_newline_body_spills_to_the_same_reference` red at `submitted.ShouldBe(reference)`.
- PC-7: break G-7 by throwing `ClaudeChannelSpillRefusedException` from `Fit`'s write-failure path. `File_write_failure_types_the_original_and_raises_oversize` red at `SubmittedBodies.ShouldBe([body])`.
- PC-8: break G-8 by skipping `m.Body = body` when the flush spilled. `C584_InlineBatch` red at `(await RowAsync(h, a)).ChannelReplySettledAt.ShouldNotBeNull()`.
- PC-9: break G-9 by skipping `Stage`. `Remote_cwd_stages_phone_home_bytes_and_writes_nothing_locally` red at the staged-body `ShouldBe(composed)`.

### Acceptance notes

- Bind the reply to a complete `UserPrompt` of the stored one-liner (`PromptSubmissionMatch.IsCompleteIn`). `InsertTurnAsync` is the substitute in V-1. Do not treat Sent as delivery. `Normalize` drops a trailing newline, so a newline can still match and still be a paste Claude collapses. The typed string itself has no `\n`.
- Failing closed means throw `ClaudeChannelSpillRefusedException`. Do not use `Fit`'s `ApiFallback` on this path. The flush catches only that exception, does not stamp Sent, and returns `FlushResult.Failed`. `:1169` and `:1734` let it propagate.
- The marker is `[antiphon-channel:`, the opening marker or the `channelMarker` argument. It is not the Telegram envelope. The producer-stage call at `ChannelPromptCorrelationTests.cs:344` has neither and stays on `BuildPointer`.
- Measure length and newlines on the marked composed string. The marker is 52 UTF-16 units: the 51-character `[antiphon-channel:{id:N}]` token plus the following space. An 801-unit witness includes it.
- D-7's short terminal stays accepted. Family A and CARD-2136 stay out of scope. Do not widen the predicate to UI, Delegation, or a non-Claude kind.

### Out of scope

- `SessionMessageQueuePtyIntegrationTests` execution. Every cited method skips off Windows. The pin is compile-only on Linux. Ordinary scope does not include it.
- CARD-1782 `input-delivery-uncertainty` and `e2e-unknown-input-hold`. rc and Merge, not rows here.
- Family A, CARD-2136, non-Claude and non-channel spills, telemetry, batch splitting.

### Existing tests affected

`ChannelPasteCollapseSpillTests` (new), `ChannelBatchingTests`, `SessionMessageQueueSpillTests`, `ChannelPromptCorrelationTests`, and the Windows pin in `SessionMessageQueuePtyIntegrationTests`. No migration, public DTO, route, operation label, remote script, or statement-budget edit. The CARD-1782 rows named above stay the rc and Merge obligation for this hub file.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Server.Channels.Tests -> bin-c2133a/` | paste-collapse-red | `/*/Antiphon.Tests.Application/ChannelPasteCollapseSpillTests/*` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, V-8, R-1, R-2 | 8 failed, 2 passed, 0 skipped | 10 | 15 |
| CP-2 | S2 | `tests/Antiphon.Server.Channels.Tests -> bin-c2133b/` | paste-collapse | `/*/Antiphon.Tests.Application/ChannelPasteCollapseSpillTests/*` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, V-8, R-1, R-2 | all listed, 0 failed | 10 | 15 |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-c2133-regression/` | channel-batching | `/*/Antiphon.Tests.Application/ChannelBatchingTests/*` | V-11 | all listed, 0 failed | 10 | 2 |
| CP-4 | S2 | `tests/Antiphon.Server.SessionQueue.Tests -> bin-c2133-spill/` | queue-spill | `/*/Antiphon.Tests.Application/SessionMessageQueueSpillTests/*` | V-9, R-3, R-5 | all listed, 0 failed | 7 | 2 |
| CP-5 | S2 | CP-3 | prompt-correlation | `/*/Antiphon.Tests.Application/ChannelPromptCorrelationTests/*` | V-10, R-4 | all listed, 0 failed | 24 | 10 |

CP-1 is the required red observation: exit 1, 10 executed, the eight spill and refusal methods failed at the assertions named above, R-1 and R-2 passed. Fix the test only if a method does not compile or does not reach that assertion. CP-2 through CP-5 reuse nothing across S1, because the source changed. CP-3, CP-4, and CP-5 reuse the CP-2 build.

### Cost

- Ordinary V/R floor (Code) = 15+15+2+2+10 = 44 minutes. Estimates are provisional: no p95 at this SHA. Build rows use 15 so the derived kill stays at the 45-minute advisory (`3 * 15` is not over 45) and above the cited build p90 of about 13 minutes. No-build rows use 2 minutes against a sample of about 12 seconds of startup plus under 10 seconds of body. CP-5 uses 10 minutes, twice the unmeasured 5-minute allowance for that Slow class; its derived kill is 30 minutes.
- Reusing CP-2 for three rows avoids three median builds of about 8.5 minutes, about 25 minutes against five separate builds.
- PC floor (Mutation) = 9 cycles × 4 minutes provisional (incremental build, one method red, restore, same method green) = 36 minutes. Each filter is `/*/*/ClassName/ExactTestMethod`.
- Total = 44 + 36 = 80 minutes. A whole-table run derives `max(30, 2 * 44 + 10)` = 98 minutes. Do not set a lower `--total-timeout`.
- R10: each new test starts no child process. The harness clones the assembly Postgres template in process and types through the fake adapter. No seam or budget gap to send back to Plan.

## Risks

- A reference that omits the headline or the head id's inbox path drops `RemoteSpillBody` and the reply binder cannot match the UserPrompt. The line above is the whole contract.
- Falling back to the composed paste on a write error types the collapsing batch. D-4 is the guard.
- Newline limit 2 misses a terminal shorter than 12 rows. D-7 states that gap.
- The 800 / `clamp(rows - 10, 0, 2)` figures are the card's Claude Code 2.1.327 measurement. This plan does not re-measure a live binary.
- An overwrite of an existing inbox file is unchanged.
- The inbox-ceiling residual in D-6 remains for a multibyte Claude channel body that is at or under both collapse limits and over 1,024 UTF-8 bytes.

## Restart and activation

Server code only. No schema and no setting. A process that is already running keeps today's inline paste until that process is replaced. Publishing to master does not restart the hosts. Activation is a separate server restart on the host that is serving, checked after publication.

## Complexity

Low. One slice, two production files, one new test class, and four existing test pins. No new subsystem.

## Out of scope

- Family A receipt work on `feat/card-task-242908a8` and `feat/card-task-af0f7b5c`, and CARD-2136. Neither cited commit is on this tip.
- The landed plan's full replacement: spill every Claude channel attempt, `ChannelInputSpill`, the `ANTIPHON-CHANNEL-SPILL` line, a new submit RPC, and retiring Family A.
- Batch telemetry, batch splitting, and one-message-per-paste delivery.
- Non-Claude channel pastes, UI spills, and Delegation spills.
- Re-measuring Claude Code 2.1.327.
