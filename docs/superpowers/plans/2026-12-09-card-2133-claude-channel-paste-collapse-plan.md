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

- `tests/Antiphon.Tests/Application/ChannelBatchingTests.cs:65-69`. Three short Claude channel lines submit the one-liner for the head id. The submitted body contains neither batch heading. The inbox file holds the three messages in order. Rows are still Sent.
- `tests/Antiphon.Tests/Application/SessionMessageQueueSpillTests.cs:119` and `:169-170`. The typed Claude channel pointer no longer starts with the envelope. It is the one-liner. The file still contains both messages and `BatchCurrentMarker`. `File_write_failure_types_the_original_and_raises_oversize` is a UI body and stays on the inline fallback.
- `tests/Antiphon.Tests/Application/ChannelPromptCorrelationTests.cs` `C584_InlineBatch` (`:261-263`) and `C584_SpilledBatchAndRetry` (`:294`). Two pending channel messages now spill. The typed body is the head one-liner, the file is still `FormatBatch` of the marked originals, both rows store that pointer, and replay of the pointer still settles both. The machine-note row in `C584_InlineBatch` stays unsettled. `C584_WhitespaceCollision` delivers each short line on its own enqueue and stays inline.
- `tests/Antiphon.Tests/Application/SessionMessageQueuePtyIntegrationTests.cs:382-392`. Windows-only. The UserPrompt and the `SUBMITTED:` wait become the one-liner, and the inbox file holds the batch. This class is not a checkpoint row. The edit is so the Linux build of the test project stays honest; execution is owed on Windows.

New class, same folder, `[Category("Integration")]` and `[NotInParallel("MessageQueue")]`, using `ClaudeDialogFixture` the way `ChannelBatchingTests` does:

| Method | What goes red on this tip |
|---|---|
| `Two_short_lines_spill_to_one_inbox_reference_and_keep_order` | Two one-line messages are typed as `FormatBatch`. After the fix: one submitted line, the exact reference, no batch heading, file under the session cwd equals the composed batch with the first message before the second. |
| `An_801_unit_single_line_spills_to_the_same_reference` | A marked single line of length 801 and no newline is under 86,400 bytes and under the inbox 1,024, so it is typed whole today. After the fix it takes the same one-liner and the file holds that line. |
| `A_short_single_line_stays_inline` | Control. One short line, no newline, stays the marked body, and no inbox file is written. This method is already green on the base. The class still goes red on the methods above. |
| `Remote_cwd_stages_phone_home_bytes_and_writes_nothing_locally` | Set `RunnerCwd` to a different directory and register `RemoteSpillCourier`, as `C584_SpilledBatchAndRetry` does. Today a short pair is typed inline and nothing is staged. After the fix this process creates no inbox file, the staged body equals the composed batch, and the typed line is the reference. |
| `A_blocked_inbox_write_does_not_type_the_paste` | `.antiphon` is a file, as in the UI write-failure test. Today the short pair is typed inline. After the fix the adapter submits nothing and both rows stay Pending. |

First commit is the new class only. Second commit is the production change plus the pin updates above.

## Existing tests affected

No migration, public DTO, route, operation label, remote script, or statement-budget edit. The new session projection runs only when a channel marker is present.

`server/Application/Services/SessionMessageQueueService.cs` is on the [CARD-1782 impacted-classes table](../../../tests/impacted-classes.json) rows `input-delivery-uncertainty` and `e2e-unknown-input-hold` (`AgentTaskLandDeliveryE2ETests/C488_ReviewDeliveryCrashMatrix_Batch4`, Windows only). Those classes are the rc and Merge obligation for this hub file. They are not rows in this plan.

## Performance budget

Portable Integration lane. The test project builds the server and persistence graph once per checkpoint row, in the worktree's native output, through the host build slot. No AppHost, production runner, provider CLI, or new container. Postgres is the assembly template; each test clones through the existing harness. The new class shares that harness and adds no fresh-start witness.

GET `/api/runner-defaults` on 2026-12-09 returned revision 2, global runner `server2`. GET `/api/session-runners` the same day: `server2` is draining and not accepting work; `server2-temp` (linux) and `desktop` (windows) are accepting. Checkpoints omit `--runner` and `--platform`. Nothing here needs an OS pin. The Windows pty edit is not a row.

Measured samples, not this SHA: [2026-11-30 build census](../../investigations/2026-11-30-dev-loop-speed.md) records `Antiphon.Tests` build median 507 s and p90 784 s (n=105), and a narrow row at about 12 s startup plus 9 s execution. [2026-08-21 per-test bodies](2026-08-21-card-0110-test-timings.csv) sum to about 8 s for `ChannelBatchingTests` and about 3 s for the spill methods that existed then. `ChannelPromptCorrelationTests` is absent from that census. No p95 at `d15cb34c`.

| Phase | Provisional allowance |
|---|---|
| Slot admission | Separate from the row. Exit 4 is not run. |
| Restore and build | Reported on its own. Census median about 8.5 min, p90 about 13 min. |
| Postgres, host, migrations | Already in the shared template. Clone and seed sit inside the harness. Allow 1 min for the first clone in a row. |
| Body and teardown | CP-1 through CP-4: under 1 min of test body from the old samples. CP-5: unmeasured Slow class, allow 5 min. |

Expected wall per row stays under 20 min at the census median and under 30 min at the cited p90 plus CP-5's allowance. A row observed over 30 min stops for Debug with the receipt. It is not a reason to widen a timeout. Provisional kill timeouts, about twice the median-build-plus-body envelope and below the p90-plus-body line that would cross 30 min: 22 min for CP-1 through CP-4, 26 min for CP-5. Record phases in the ignored checkpoint receipt. Unknown phases stay unknown.

## Verification design

Commit and push the new class, then run CP-1 and confirm the four spill assertions fail because the body is still inline. `A_short_single_line_stays_inline` may pass on that commit. Then commit the fix and the pin updates, and run CP-2 through CP-5 green. One isolated build and one filter per row. Head mode, `--expected-source-sha` the commit under test. Do not OR these classes: they are Integration, not Unit.

### Checkpoints

| CP | When | Project | Filter | Min | Expect | EstimatedMinutes |
|---|---|---|---|---:|---|---:|
| CP-1 | New-class commit | `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Application/ChannelPasteCollapseSpillTests/*` | 5 | at least one failed; the short-line control may pass | 15 |
| CP-2 | Fix commit | `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Application/ChannelPasteCollapseSpillTests/*` | 5 | 0 failed | 15 |
| CP-3 | Fix commit | `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Application/ChannelBatchingTests/*` | 10 | 0 failed | 15 |
| CP-4 | Fix commit | `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Application/SessionMessageQueueSpillTests/*` | 7 | 0 failed | 15 |
| CP-5 | Fix commit | `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Application/ChannelPromptCorrelationTests/*` | 24 | 0 failed | 18 |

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
