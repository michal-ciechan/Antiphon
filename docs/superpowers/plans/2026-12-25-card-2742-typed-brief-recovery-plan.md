# CARD-2742: a typed brief that is never submitted (plan)

Date: 2026-12-25. Stage: Plan (task `c329ca88`), branch `feat/card-task-c329ca88` from
`9fa0067433616f9de06bb005a6c8d55528afe98e`. Card: CARD-2742 (`b4f2dabc`). Evidence base:
[the investigation](../../investigations/2026-12-25-card-2742-instructions-typed-not-submitted.md)
(session `d88c021e`, task `6233c92f`), plus the desktop server log lines in the caller's refinement.
Line numbers are from `9fa006743`. A `## Verification design` is included, so the next stage is Code.

## Outcome

The 9-minute hang had two causes. **First, the same brief was typed twice. This broke "a text is
never typed twice", and the code shows how.** A second paste of an identical body expands Claude's
`[Pasted text #1]` placeholder. On a 120x30 screen the expanded 70-line composer has no top rule,
so every Claude keystroke guard reads `Unknown`. That is the second cause, and it makes the first
one permanent.

Four slices, each landable on its own, in this order:

| Slice | What | Why first/last |
|---|---|---|
| **S0** | A refunded typed attempt is still typed: read the composer before any re-type | Removes the producer seen here; tiny |
| **S2** | One Error incident when a typed, unconfirmed row is held behind a dialog withhold for 80 s | The only voice when everything else is blocked |
| **S3** | A Claude session with no transcript re-presses Enter while its box still holds the draft | The card's acceptance test |
| **S1** | Read a Claude composer that is taller than the screen | Defence in depth for the state S0 stops creating; touches the runner guard |

Writing long briefs to a file was weighed as a possible S0 (§D-5). It does not remove the cause,
so it is not part of this card.

## The refinement answered: had the text been sent when `NoComposerEvidence` came back?

**Yes, always.** Every `NoComposerEvidence` that `DeliverAsync` returns comes after the body's
`SendInputAsync` returned. The pre-byte refusals return other verdicts:

- `ModalBlocked` at `SessionMessageQueueService.cs:4298-4299` and `:4477-4480`;
- `BackendUnreachable` at `:4486-4495`;
- `ForbiddenBody` and `SpillBodyMissing` before or at the write.

The three `NoComposerEvidence` returns are:

- `:4550`, the 15 s evidence timeout after typing;
- `:4596`, `SubmitWithheld`: the submitting Enter was refused with `observation-unknown` or `modal-blocked`;
- `:4598-4606`, **any other refusal of the submitting Enter**: `stale-observation`, `missing`,
  `unknown` and so on. Its own comment says "The body has custody … Never refund, Esc or retype it".

Then `HandleDeliveryFailureAsync` **refunds** it anyway (`:5621-5641`, CARD-0103). The refund needs
three things: baseline null, `DeliveryAttempts > 0`, and age under 8 minutes. It sets
`DeliveryAttempts` back to 0 and leaves the row `Pending`. Its comment is wrong where it says
"NoComposerEvidence means the body never rendered".

The next pass reaches the retry branch at `:2964-2977`, which reads the composer and presses Enter
only for a body that is still standing. **That branch is gated on `DeliveryAttempts > 0`.** The
refund just made that 0, so the branch is skipped, the row is stamped as a fresh attempt
(`:2995-3003`) and the body is typed again.

The d88c021e timeline fits only this path:

| UTC | Event | Source |
|---|---|---|
| 13:28:01.88 | brief row inserted | queue row `createdAt` |
| ~13:28:02–05 | attempt A types the body; `[Pasted text #1 +69 lines]` renders (frames 7–10, `Clear`) | investigation replay |
| 13:28:15.308 | `failed verification (NoComposerEvidence) … refundedAttempts=1` | desktop log |
| 13:28:16.35 | attempt B stamped (`deliveryAttempts=1`, as the row shows), and the **body is typed again** | queue row |
| ≤13:28:18.87 | second identical paste expands #1, then frames 11–12 read `Unknown` | replay, ansi.log mtime |
| 13:28:20.236 | `Submit Enter … was withheld (observation-unknown)`: custody `Sent`/null (CARD-2488) | desktop log |

Attempt A's `NoComposerEvidence` came 13.4 s after the row was created. That is less than the
15 s evidence timeout (`SupervisionSettings.cs:339`; no override in any appsettings). So it was
not `:4550`. It was the generic refusal catch at `:4598`: the body had been typed and seen, and
the submitting Enter was refused for a reason that keeps no custody. `stale-observation` is the
likely reason, because the runner refuses when Claude's output sequence moves between the
observation and the write (`AgentSessionRuntime.cs:2355-2358`, `:2427-2435`). That catch does not
log the reason. S0 adds it, so the next case names it. The fix does not depend on which reason it was.

## Ground truth

| The card, brief or investigation assumes | The code at `9fa006743` | Consequence |
|---|---|---|
| The Enter was lost or came too early ("stalled disk") | The Enter was **refused**: `observation-unknown` at 13:28:20.236. Two other sessions on the volume were writing | S3 is still the card's acceptance, but it did not cause this hang |
| U1: something unknown expanded the placeholder | A refunded attempt skipped the composer check and typed again (above) | S0 |
| "A text is never typed twice" holds for refunded attempts | The refund (`:5627-5636`) plus the gate (`:2964`) break it for any kind | S0 changes the gate, not the refund |
| CARD-1505 makes a collapsed paste Enter-only | Only when `DeliveryAttempts > 0` (`C1505_*` seed `deliveryAttempts: 1`) | The S0 red test is the same seed with 0 |
| Codex has the same hole | No. Pointer recovery keys on `LastDeliveryStartedAt != null` (`:2369`, and the `legacy-refunded-stamp` case in `SessionMessageQueueCodexPointerTests`) | S0 adopts that predicate. Codex is unchanged |
| Nothing pressed Enter later because recovery could not read the box | `ReadDialogWithholdAsync` (`:2587-2592`) returns before fresh/interrupted recovery, and the expanded box is `Unknown` (`ClaudeScreen.cs:136-142`) | S1 reads that box; S2 speaks while it is held |
| The 80 s `input-delivery-unknown` incident would have fired | Only for kinds without a composer reader (`:3562-3610`). Its feed filter (`AttentionStore.Feed.cs:423-427`) is kind-agnostic and drops it once no `Sent`/null row remains | S2 reuses the incident, and the feed's existing auto-clear covers it |
| On a session without a transcript, a swallowed Enter is re-pressed | Claude's positive submit is any output sequence advance (`:4759-4765`), which stops re-Enters (`:4848-4850`) and gives a screen-only `Delivered` at 30 s | S3 |
| Long briefs are already spilled | Only below the kind's ceiling. Codex, Grok and every other non-Claude kind always spill (`PtyDeliveryCeilings.ForAgentKind`, `:104-111`, ceiling 0). Claude on UnixPty and modern ConPTY types up to 43,200 B inline (`DelegationSettings.cs:250`, `:276`). The Claude **channel** path spills anything Claude would collapse (`TypedBodySpill.ClaudeChannelCollapses`, CARD-2133) | §D-5 |
| CARD-0121 covers re-typing into a composer that may hold a collapsed paste | It is in Review with only a plan (`d1693f6eeb`). Its steps are written against the same `DeliveryAttempts > 0` branch | S0 is the narrow subset. CARD-0121 keeps the deaf-TUI case (Known issues) |

## Decisions

**D-1. S0 changes which rows the retry branch reads, not the refund.** At `:2964-2966` the
condition becomes "a row in the run was typed in this generation":
`LastDeliveryStartedAt != null && !DeliveryGenerationChanged(m, generation)`. A row qualifies
whether its attempt was charged or refunded. The rest of the branch is unchanged:

- `BoxOccupied`/`HeadOccupied` → Enter only (`EnterOnlyConfirmLockedAsync`);
- not readable → defer;
- `Clear` on two settled reads → type as today.

Pre-byte refunds (`:3122-3134`, ModalBlocked/BackendUnreachable) already clear
`LastDeliveryStartedAt`, so a body that never left is never held. Also, `:4598` logs `ex.Reason`.

*Rejected:*

- Stop refunding a post-body `NoComposerEvidence`. That brings back CARD-0103's waking-TUI parks,
  the whole budget spent inside one 48–200 s stall.
- Make `:4598` return `SubmitWithheld`. That covers the refused-Enter shape only, not the `:4550`
  timeout shape.
- A new per-row "typed" column. `LastDeliveryStartedAt` is already that fact, and it survives the
  `HandleDeliveryFailureAsync` revert (`:5598-5609` touches only `Status`/`SentAt`).

**D-2. S0 leaves the held-back and canceled-typing sites alone** (`:2369`, `:2391`). A refunded
row has 0 attempts, so it is always deliverable and is the run head, never a held-back row. A
refunded row canceled while its body still stands is a different text typed on top, not the same
text twice (Known issues K-2).

**D-3. S2 reuses `RecordUnknownInputAttentionAsync`, from the dialog-withhold branch.** When
`ReadDialogWithholdAsync` holds a pass (`:2587`), call it with `LoadInterruptedSentRunAsync`
(`:3612-3630`: `Sent`/null, typed 80 s to 60 min ago, one run). The method already gates on
`InterruptedAttemptAge`, dedups durably per attempt start (`HasIncidentSinceAsync`) and records
`DeliveryTransportFailed`/Error with `input-delivery-unknown`. Add an optional `heldBy` argument.
When it is set, the message reads:

> "Typed input is still unconfirmed after the transcript deadline: the screen reads '{heldBy}', so
> Enter is withheld. Recovery presses Enter only, never retypes, once the composer reads again.
> Orchestrator decision required."

The composerless text stays as it is. No write, no charge, no kill.

*Rejected:*

- A new incident kind or reason, which would need a new attention filter and a new clear path.
- Raising it from the dispatcher's 10-minute watchdog, which is too late and is a different owner.

**D-4. S3 does not latch a positive submit for Claude on the unobservable path while its box still
holds a draft.** In the Claude branch at `:4759-4765`, when `!observable && kind == ClaudeCode`,
recompute on every poll:

    sawPositiveSubmit = sawSequenceAdvance && boxHolds != true

`boxHolds` comes from the existing `TryReadComposerRegion` + `ClaudeScreen.ComposerContentIsEmpty`
on a fresh snapshot: true when the box is readable and not empty, false when readable and empty,
null when unreadable or there is no snapshot.

- `null` keeps today's advance rule.
- `mayReEnter` (`:4848-4850`) is unchanged, so re-presses run every 7 s up to `SubmitAttempts` (3).
- At the deadline, a box still holding the draft has `sawPositiveSubmit == false`. The existing
  `:4817-4822` then returns `NoSubmitOutput`: the same verdict Grok and Codex get under
  CARD-0299/0342 (`:4790-4803`).
- The observable path, Grok and Codex are untouched.

*Rejected:*

- Custody (`Sent`/null) at the deadline. That invents a second meaning for `SubmitWithheld`, while
  `NoSubmitOutput` already has its owner (CARD-0299 S2 relaunch, attempt charge, park).
- Setting Claude's `JudgesSubmitFromComposer` on. `SubmitEvidence.IsEmptiedComposer` compares body
  text, and a collapsed placeholder shows none.

**D-5. Spilling long Claude briefs to a file (the "fourth step") is not S0 and not in this card.**

*Does it remove the cause?* No. The cause is that a refunded attempt is typed again. A pointer
is typed again just the same.

- Claude's brief pointer (`DelegationReportFormatter.BuildBriefPointer`, `:975-`) is 15–25 lines.
  That is more than two newlines, so it is itself collapsed (CARD-2133's rule), and a second paste
  still expands it. On a 30-row screen the expansion would usually fit, so recovery could read the
  box. It would then press Enter on a **doubled** pointer.
- Only a one-line pointer of ≤800 chars, like `TypedBodySpill.ClaudeChannelReference`, avoids the
  collapse altogether.

*Which sessions:*

- Codex, Grok and every non-Claude kind: no change. Their ceiling is already 0.
- Claude on an inbox conhost before build 26300: already spills at 900 B.
- Claude on UnixPty or the modern ConPTY: affected. That is server2, where this ran, and the
  modern desktop.

*What it would cost or break:*

- **Receipts.** Check tasks with a `SpecialistInputPolicy` must stay full-inline; they already
  return before the gate, so they are unaffected. The CARD-0491 complete-`UserPrompt` receipts
  concern refinements, so they are unaffected. Anything that reads the brief from the transcript's
  first `UserPrompt` would see a pointer instead.
- **Prompt matching.** The pointer becomes the matched body. Its head carries the
  `[antiphon-task:]` marker, so identity holds; this is the path Codex, Grok and the inbox conhost
  already prove. A one-line pointer would need a new form for Claude.
- **Other hosts.** A runner-bound session stages the file through `RemoteSpillCourier` into
  `runnerCwd/.antiphon/task-<id>-brief.md`. If staging fails, that is only a warning, and the
  pointer is still typed (`AgentTaskDispatcher.cs:7200-7210`). Today that exposure is Codex/Grok
  only; it would extend to every Claude task. A desktop session writes into the task worktree's
  `.antiphon/`, which Antiphon gitignores but other repositories may not.
- **The delegate.** One extra file read per task.

*Recommendation:* not now. If the operator wants it, a separate card with a one-line Claude brief
pointer.

**D-6. S1 adds a separate reader rather than widening `ClaudeScreen.TryReadComposer`.** That
method has five callers, including `ClaudeSubmittedInputHistory.cs:25`,
`RemoteControlRecoveryService.cs:617` and `CodexPointerComposerEvidence.cs:7/11`.
`TryReadOverflowedComposer(screen, out tail)` is called in exactly two places:

- `ClaudeDialogObservation.Observe`, after `TryReadComposer` fails (`:33`), gives the overflow
  reading `Clear` only when `SlashPaletteCarriesAnotherDialog` finds no known dialog or warning.
  It keeps the overflow marker on the runner's cached observation.
- Queue admission (Review e01a03a6 D-3) reads the overflow tail from the rendered screen
  paired with that same Clear observation. A waiting, never-typed row gets the durable
  screen-unknown hold before a write attempt. Send-now returns the reason from that read.
  The queue excludes those rows from any Enter-only recovery batch.
- `SessionMessageQueueService.Expectations.cs:355-359` `TryReadComposerRegion`, giving a non-empty
  tail and so `BoxOccupied`.

The non-empty tail prevents a re-type in recovery. A never-typed row bypasses that check (V-4).
At the conditional write, the runner and `FakeAgentProtocolAdapter` therefore admit only an exact
`"\r"` on this reading for `DialogIntent.None`. Every other ordinary input still gets
`observation-unknown`, including a new body, Escape and repeated Enter. Explicit dialog actions
keep their own layout and key checks. No field crosses the wire.

The bottom chrome is exactly `TryReadComposer`'s (rule row, at least one recognised hint row, no slash
suggestion), **and** there is no rule row anywhere above the bottom rule, **and** every non-blank
row above it starts with at least two spaces, with no row starting `❯`/`>`, **and** at least three
such rows.

*Rejected:*

- Server-only reading. The runner's guard (`SessionRunnerRuntime.RunnerSession.cs:136-190`) would
  still refuse the Enter.
- Sending the expected tail in the conditional-input contract. That is a contract change and a
  runner-version gate, for a state S0 stops producing.

**D-7. Slices land separately, in the order S0, S2, S3, S1.** S0 alone stops this incident's
producer. S1 needs a runner deploy (D-6), and until then the runner's guard keeps refusing safely.

## Slices

### S0: a refunded typed attempt is not a fresh one

- `server/Application/Services/SessionMessageQueueService.cs`:
  - add `private static bool TypedInGeneration(SessionQueuedMessage m, DateTime generation)` beside
    `DeliveryGenerationChanged` (`:2343`);
  - use it at `:2964-2966` (D-1);
  - `:4598` catch → `catch (ProviderDialogInputRefusedException ex)` with one `LogWarning` naming
    `ex.Reason`;
  - correct the refund comment at `:5612-5618` to say "the body may have rendered; the next pass
    reads the composer first (CARD-2742)".
- Test: new `tests/Antiphon.Server.SessionQueue.Tests/Application/C2742RefundedTypingTests.cs`
  (V-1..V-4).
- Docs: `docs/session-runtime-invariants.md` near `:1469-1475` (CARD-1505 paragraph), one sentence:
  "a refunded attempt is still a typed attempt; the retry reads the composer before any re-type".

### S2: say so once while a typed row is held behind a withhold

- `SessionMessageQueueService.cs`:
  - `:2587-2592`: before `return TemporaryBlock()`, load `LoadInterruptedSentRunAsync` and, if
    it is non-empty, call `RecordUnknownInputAttentionAsync(sessionId, held, ct, flushWithhold.Text)`;
  - `:3581-3608`: add an optional `heldBy` argument that selects the D-3 text.
- Test: new `tests/Antiphon.Server.SessionQueue.Tests/Application/C2742UnconfirmedTypingAlarmTests.cs`
  (V-5..V-8).
- Docs: `docs/session-runtime-invariants.md` `:1911` paragraph, one sentence.

### S3: a session without a transcript re-presses Enter while the draft stands

- `SessionMessageQueueService.cs` `:4759-4765` (D-4). Add a small
  `ClaudeBoxHoldsDraftAsync(sessionId, ct)` returning `bool?`, in `Expectations.cs` beside
  `ClassifyTypedComposerAsync`.
- Test: new `tests/Antiphon.Server.SessionQueue.Tests/Application/C2742SwallowedEnterTests.cs`
  (V-9..V-12). Re-pin the two existing methods named in the impacted table.
- Docs: `docs/session-runtime-invariants.md` `:1823`. "Only when … the screen showed a submit
  signal" gains: "for Claude, a readable box that still holds the draft is not a submit signal".

### S1: read a composer taller than the screen

- `src/Antiphon.Agents.Pty/ClaudeScreen.cs`: extract the bottom-chrome loop of `TryReadComposer`
  (`:85-133`) into a private helper that both methods share, and add `TryReadOverflowedComposer`
  (D-6).
- `src/Antiphon.Agents.Pty/ClaudeDialogObservation.cs:33-50`: the overflow arm.
- `SessionRunnerRuntime.RunnerSession.CheckDialogInput` and `FakeAgentProtocolAdapter` use the
  observation's `RefusesOverflowInput` at admission (Review 81aa3f77).
- `server/Application/Services/SessionMessageQueueService.Expectations.cs:355-359`: the overflow arm.
- Fixture: new `tests/Antiphon.Agents.Pty.Tests/C2742OverflowedComposerFixtures.cs`. It holds two
  C# raw-string screens, frame 10 (placeholder, `Clear`) and frame 12 (final, `Unknown` today),
  rendered at 120x30 by the investigation's appendix replay from
  `/state/session-runner/d88c021ee352477a86425cedd410f683.ansi.log` (14,147 B, still present on
  server2).
  - Commit only the two rendered screens, never the raw ANSI.
  - Replace the task short id `6233c92f` with `ffffffff` everywhere. That keeps the column widths
    and keeps a live-looking `[antiphon-report:…]` token out of the source tree.
  - Secret check, done at plan time on the whole raw log:
    `grep -aoiE "bearer|password|secret|token=[^ ]+|api[_-]?key|https?://[^ \"]+"` returned
    **zero** hits.
  - Code repeats that grep on the committed fixture file and runs `scripts/antiphon evidence-diff`.
  - The visible text is the tail of a Review brief (reporting contract, report and finding
    tokens) and Claude's footer.
- Tests:
  - new `tests/Antiphon.Agents.Pty.Tests/C2742OverflowedComposerTests.cs` (V-13..V-17);
  - new `tests/Antiphon.Server.SessionQueue.Tests/Application/C2742OverflowRecoveryTests.cs` (V-18).

## Verification design

All are fake-driven, portable and Any lane. They use `ClaudeDialogFixture.CreateBridgeAsync`
(dialog guard plus Claude chrome) and the existing `FakeAgentProtocolAdapter` seams:

- `BeforeConditionalAdmission` + `SnapshotSequence` produces `stale-observation`;
- `SwallowSubmits`, `PrimeComposer` and `RenderedScreenOverride` shape the screen;
- `OnSubmitted` writes a timestamped `UserPrompt`.

"Pre-first-turn" means no transcript rows. A seeded "typed" row sets `lastDeliveryStartedAt` and
`lastDeliveryGeneration` to the current generation.

| V | Test (new unless noted) | Setup → assertion | Red before |
|---|---|---|---|
| V-1 | `C2742RefundedTypingTests.C2742_Refused_first_enter_on_a_fresh_session_is_finished_by_enter_only` | Non-always-on, pre-first-turn. First `\r` refused with `stale-observation`. Enqueue, then `FlushSessionAsync` → body typed **once** in `Inputs` and `ConditionalInputs`, then `\r`; `SubmittedBodies == [body]`; one `UserPrompt`; verdict `Delivered`; not killed | body typed twice |
| V-2 | `…C2742_Refunded_collapsed_paste_presses_enter_without_retyping` | Seed Pending, `deliveryAttempts: 0`, typed in current generation, no baseline; collapsed placeholder on screen → `Inputs == ["\r"]`, `Delivered` | retyped |
| V-3 | `…C2742_Refunded_attempt_with_a_clear_composer_still_retypes` | As V-2 with `PrimeComposer("")` → `[body, "\r"]` (control: the hold is not "any prior attempt") | passes both |
| V-4 | `…C2742_Never_typed_row_is_not_held_by_an_occupied_composer` | `lastDeliveryStartedAt: null`, attempts 0, placeholder on screen → typed as today (control: S0 holds only typed rows) | passes both |
| V-5 | `C2742UnconfirmedTypingAlarmTests.C2742_Typed_row_held_by_a_withhold_records_one_error` | Seed `Sent`/null, attempts 1, started now−81 s; screen overridden to the S1 final fixture text (or any `Unknown` screen) → exactly one `DeliveryTransportFailed`/Error, `input-delivery-unknown`, message names the withhold; `Inputs` empty; not killed | no incident |
| V-6 | `…C2742_A_second_held_pass_does_not_repeat_the_error` | V-5, flush twice → still one | no incident |
| V-7 | `…C2742_A_young_typed_row_records_nothing` | Started now−10 s → none | passes both |
| V-8 | `…C2742_A_withhold_with_no_typed_row_records_nothing` | Only a Pending row → none | passes both |
| V-9 | `C2742SwallowedEnterTests.C2742_Claude_without_transcript_resubmits_a_swallowed_enter_once` (**card acceptance**) | Pre-first-turn, `SwallowSubmits = 1` → `Inputs == [body, "\r", "\r"]`; `SubmittedBodies == [body]`; one `UserPrompt`; receipt `ConfirmedBy == Transcript`; no `DeliveryUnverified` | `[body, "\r"]`, screen verdict |
| V-10 | `…C2742_Claude_without_transcript_empty_box_after_enter_is_not_re_pressed` | First Enter submits, box empty → `[body, "\r"]` | passes both |
| V-11 | `…C2742_Claude_without_transcript_draft_still_standing_is_NoSubmitOutput` | `SwallowSubmits = 99` → three `\r`, verdict `NoSubmitOutput`, no screen `Delivered` | screen `Delivered` |
| V-12 | `…C2742_Claude_without_transcript_unreadable_box_keeps_the_advance_rule` | Screen without Claude chrome → today's single-Enter screen verdict | passes both |
| V-13 | `C2742OverflowedComposerTests.C2742_Final_d88c021e_screen_reads_clear_with_an_occupied_box` | Frame 12 → `Observe(...).State == Clear`; `TryReadOverflowedComposer` true with a non-empty tail | `Unknown` |
| V-14 | `…C2742_Placeholder_frame_reads_as_before` | Frame 10 → `Clear`, `TryReadComposer` true, content `[Pasted text #1 +69 lines]` | passes both |
| V-15 | `…C2742_Overflowed_body_under_a_dialog_is_not_clear` | Frame 12's rows with each existing dialog fixture (trust, permission, effort, from `ClaudeDialogObservationTests.DialogFixtures`) spliced above the chrome → `Blocked` or `Unknown`, never `Clear` | passes both |
| V-16 | `…C2742_Overflow_without_a_hint_row_stays_unknown` | Frame 12 minus the hint row → `Unknown` | passes both |
| V-17 | `…C2742_Rows_without_the_composer_indent_stay_unknown` | Frame 12 with a row at column 0, a prompt glyph or a second rule → `Unknown` | passes both |
| V-18 | `C2742OverflowRecoveryTests.C2742_Interrupted_overflowed_composer_presses_enter_only` | Claude, `Sent`/null, started now−4 min, screen = frame 12 → `Inputs == ["\r"]`, one `UserPrompt`, verdict `Delivered` by transcript, attempts unchanged semantics per CARD-0501 | `Inputs` empty |
| V-19 | `C2742UnconfirmedTypingAlarmTests.C2742_A_held_row_the_transcript_confirms_records_nothing` | S2 repair, transcript confirms a held row → no Error | S2 before late confirmation |
| V-20 | `ClaudeDialogInputGuardTests.C2742_Overflowed_composer_admits_only_a_single_enter` | Frame 12 → body, body plus Enter, double Enter, CRLF, LF and Escape refused, child receives only `"\r"` | S1 wrote the body |
| V-21 | `C2742OverflowRecoveryTests.C2742_Never_typed_row_cannot_append_to_an_overflowed_draft` | Frame 12, fresh Pending row, two flushes → one durable screen-unknown hold with first timestamp, no conditional write, draft intact, zero attempts and no start | S1 typed over the draft, then the runner-only guard left no hold |
| V-21 send-now | `…C2742_Send_now_reports_an_overflowed_draft_as_screen_unknown` | Frame 12, one read → screen-unknown text, Pending with one durable hold and no conditional write | raw observation-unknown |
| V-21 batch | `…C2742_Only_the_typed_draft_is_confirmed_when_a_new_note_waits_in_the_same_batch` | Refunded draft and new note in the same conversation → one Enter confirms the draft alone, waiting note stays Pending with one hold | extra Enters on a combined body |
| V-22 | `C2742OverflowedComposerTests.C2742_Overflowed_body_above_a_slash_palette_is_not_clear` | Frame 12 body above highlighted `/clear` → no overflow, never `Clear` | control for removing the slash guard |
| V-23 | `C2742OverflowedComposerTests.C2742_Overflow_requires_three_non_blank_indented_rows` | Two indented rows separated by a blank → `Unknown`, a third non-blank row → overflow | control for removing the minimum |

A test that cannot go red is a stub, and the controls (V-3/4/7/8/10/12/14..17) are labelled as
such. Red is a failed assertion at the named line, never a build error or zero discovered tests.

### Existing tests affected (impacted classes)

| Slice | Class / methods | Expected |
|---|---|---|
| S0 | `SessionMessageQueueUnreadableDialogTests/*` (6 methods, 7 cases) | unchanged; `A_submit_refused_for_another_reason_still_kills` stays the observable twin of V-1 |
| S0 | `SessionMessageQueueWedgedHeadTests/*` (45 methods incl. `C1505_*`) | unchanged |
| S0 | `SessionMessageQueueDeliveryVerificationTests` CARD-0103 family `A_pre_first_turn_*`, `The_refund*`, `A_refunded_*` (7) | unchanged. `A_refunded_message_survives_more_sweeps_than_the_attempt_cap_allows` renders nothing (`EchoTypedInputToScreen = false`), so the box reads empty and it keeps 10 types. If it changes, stop and report: it pins CARD-0103 |
| S2 | `SessionMessageQueueInterruptedAttemptTests/*` (18 methods), `SessionMessageQueueUnreadableDialogTests/*` | unchanged; the withheld-custody cases are younger than 80 s |
| S3 | `SessionMessageQueueDeliveryVerificationTests.A_session_with_no_transcript_entries_keeps_the_legacy_screen_only_verdict`, `.Claude_unobservable_keeps_advance_based_screen_verdict_after_settled_baseline` | **re-pinned**: with Claude chrome and a held draft they now see three Enters and `NoSubmitOutput`. Rename to the new rule, or move the old expectation onto an unreadable-box screen (as V-12) and keep the name |
| S3 | same class `Codex_unobservable_*` (4), `Grok_unobservable_*` (3), `A_pre_first_turn_*` (4) | unchanged |
| S1 | `ClaudeScreenTests/*`, `ClaudeDialogObservationTests/*` (18 cases) | unchanged |
| S1 | `Antiphon.SessionRunner.Tests/ClaudeDialogInputGuardTests/*` (18 cases) | V-20 exercises ordinary input at the runner write boundary. Only one CR passes on overflow. V-21 covers fresh queue delivery. Ordinary readable boxes retain V-4. |

No migration, public DTO, route, operation label, remote script function or statement budget changes.

### Checkpoints

Portable **Any** lane. Do not pass `--runner` or `--platform`. At plan time `GET /api/runner-defaults`
(revision 2) gave global runner `server2`, and `GET /api/session-runners` listed one Linux and one
Windows runner. Each filter's operands were checked against the roster: no other class starts
with `C2742Refunded`, `C2742Unconfirmed`, `C2742Swallowed`, `C2742Overflow`,
`SessionMessageQueueUnreadableDialogTests`, `SessionMessageQueueWedgedHeadTests` or
`SessionMessageQueueInterruptedAttemptTests`. Inside `SessionMessageQueueDeliveryVerificationTests`
(and its `.C561` partial) the method prefixes select exactly the counts in Min.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S0-red | `tests/Antiphon.Server.SessionQueue.Tests -> bin-c2742-s0-red/` | s0-red | `/*/Antiphon.Tests.Application/C2742RefundedTypingTests/*` | V-1..V-4 | 4 executed; V-1, V-2 fail on the retype assertion; V-3, V-4 pass; 0 skipped | 4 | 6 |
| CP-2 | S0-green | `tests/Antiphon.Server.SessionQueue.Tests -> bin-c2742-s0-green/` | s0-green | `/*/Antiphon.Tests.Application/C2742RefundedTypingTests/*` | V-1..V-4 | 4 passed, 0 failed or skipped | 4 | 6 |
| CP-3 | S0-green | `tests/Antiphon.Server.SessionQueue.Tests -> bin-c2742-s0-green/` | s0-impact | `/*/Antiphon.Tests.Application/(SessionMessageQueueUnreadableDialogTests*)\|(SessionMessageQueueWedgedHeadTests*)/*` | impacted S0 | all passed, 0 failed or skipped; record the exact count | 51 | 4 |
| CP-4 | S0-green | `tests/Antiphon.Server.SessionQueue.Tests -> bin-c2742-s0-green/` | s0-refund | `/*/Antiphon.Tests.Application/SessionMessageQueueDeliveryVerificationTests/(A_pre_first_turn_*)\|(The_refund*)\|(A_refunded_*)` | impacted S0 | 7 passed, 0 failed or skipped | 7 | 3 |
| CP-5 | S2-red | `tests/Antiphon.Server.SessionQueue.Tests -> bin-c2742-s2-red/` | s2-red | `/*/Antiphon.Tests.Application/C2742UnconfirmedTypingAlarmTests/*` | V-5..V-8 | 4 executed; V-5, V-6 fail on the single-incident assertion; V-7, V-8 pass; 0 skipped | 4 | 6 |
| CP-6 | S2-green | `tests/Antiphon.Server.SessionQueue.Tests -> bin-c2742-s2-green/` | s2-green | `/*/Antiphon.Tests.Application/C2742UnconfirmedTypingAlarmTests/*` | V-5..V-8 | 4 passed, 0 failed or skipped | 4 | 6 |
| CP-7 | S2-green | `tests/Antiphon.Server.SessionQueue.Tests -> bin-c2742-s2-green/` | s2-impact | `/*/Antiphon.Tests.Application/(SessionMessageQueueInterruptedAttemptTests*)\|(SessionMessageQueueUnreadableDialogTests*)/*` | impacted S2 | all passed, 0 failed or skipped; record the exact count | 24 | 4 |
| CP-8 | S3-red | `tests/Antiphon.Server.SessionQueue.Tests -> bin-c2742-s3-red/` | s3-red | `/*/Antiphon.Tests.Application/C2742SwallowedEnterTests/*` | V-9..V-12 | 4 executed; V-9, V-11 fail on the Enter-count/verdict assertion; V-10, V-12 pass; 0 skipped | 4 | 6 |
| CP-9 | S3-green | `tests/Antiphon.Server.SessionQueue.Tests -> bin-c2742-s3-green/` | s3-green | `/*/Antiphon.Tests.Application/C2742SwallowedEnterTests/*` | V-9..V-12 | 4 passed, 0 failed or skipped | 4 | 6 |
| CP-10 | S3-green | `tests/Antiphon.Server.SessionQueue.Tests -> bin-c2742-s3-green/` | s3-impact | `/*/Antiphon.Tests.Application/SessionMessageQueueDeliveryVerificationTests/(A_session_with_no_transcript_entries_*)\|(Claude_unobservable_*)\|(Codex_unobservable_*)\|(Grok_unobservable_*)\|(A_pre_first_turn_*)` | impacted S3 | 13 passed (2 re-pinned), 0 failed or skipped | 13 | 3 |
| CP-11 | S1-red | `tests/Antiphon.Agents.Pty.Tests -> bin-c2742-s1-pty-red/` | s1-pty-red | `/*/Antiphon.Agents.Pty.Tests/C2742OverflowedComposerTests/*` | V-13..V-17 | 5 executed; V-13 fails on the `Clear` assertion; V-14..V-17 pass; 0 skipped | 5 | 3 |
| CP-12 | S1-red | `tests/Antiphon.Server.SessionQueue.Tests -> bin-c2742-s1-queue-red/` | s1-queue-red | `/*/Antiphon.Tests.Application/C2742OverflowRecoveryTests/*` | V-18 | 1 executed, fails on `Inputs == ["\r"]`; 0 skipped | 1 | 6 |
| CP-13 | S1-green | `tests/Antiphon.Agents.Pty.Tests -> bin-c2742-s1-pty-green/` | s1-pty-green | `/*/Antiphon.Agents.Pty.Tests/(C2742OverflowedComposerTests*)\|(ClaudeScreenTests*)\|(ClaudeDialogObservationTests*)/*` | V-13..V-17, V-22..V-23, impacted S1 | 25 passed, 0 failed or skipped | 25 | 3 |
| CP-14 | S1-green | `tests/Antiphon.Server.SessionQueue.Tests -> bin-c2742-s1-queue-green/` | s1-queue-green | `/*/Antiphon.Tests.Application/C2742OverflowRecoveryTests/*` | V-18, V-21 including send-now and batch, both mixed versions | 6 passed, 0 failed or skipped | 6 | 6 |
| CP-15 | S1-green | `tests/Antiphon.SessionRunner.Tests -> bin-c2742-s1-runner/` | s1-runner | `/*/Antiphon.SessionRunner.Tests/ClaudeDialogInputGuardTests/*` | V-20, impacted S1 | 18 passed, 0 failed or skipped | 18 | 6 |

Plan-time import (`9fa006743` tool, 78 s build) accepted all 15 rows; its only notes were the expected CLASS-OWNER warnings for the five new classes.

Validate first: `scripts/antiphon checkpoints import --plan docs/superpowers/plans/2026-12-25-card-2742-typed-brief-recovery-plan.md --out .antiphon/checkpoints/c2742.yaml`.
Run each slice's rows once per pushed SHA:

    scripts/antiphon checkpoints run --plan <plan> --rows CP-n[,CP-m] --expected-source-sha "$(git rev-parse HEAD)"

Use `checkpoints wait <run-id> --max-wait 570s` on exit 75, and never two runs in one worktree.
The red rows run at the committed red-test commit, the green rows at the fix commit. A slice's
green rows share one build. Keep fresh TRX and confirm that each executed identity is on this
roster.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards) and
[R1–R11](../../test-performance-standards.md).

**Measured at plan time**: `9fa006743`, server2 (Linux, 24 CPUs), load 21–55, one sample each, so no p95 yet.

| Step | Wall | Notes |
|---|---:|---|
| `Antiphon.Server.SessionQueue.Tests` build | 176 s (99 s in slot) | cold-ish native output |
| `SessionMessageQueueWedgedHeadTests` + `SessionMessageQueueInterruptedAttemptTests` run | 161 s wall, TUnit 125 s | 87 cases |
| `Antiphon.Agents.Pty.Tests` build | 43 s | incremental after the queue build |
| `ClaudeScreenTests` + `ClaudeDialogObservationTests` run | 29 s wall, TUnit 2.3 s | 18 cases |

- **Per-case cost.** About 1.4 s per queue case (`NotInParallel("MessageQueue")`, one cloned DB per
  test from `TestDbFixture`'s once-per-session template). Pty screen cases take about 0.1 s.
  - New queue cases with a 30 s confirm window run on the harness's scaled clock, and the
    re-Enter cases use the existing `rePressMargin` settings. Budget 5 s per S3 case and 3 s
    for the others.
  - Each new queue case is 0/0/0 child processes (setup/product/teardown) on both OSes. Pty
    screen cases are pure functions, also 0/0/0.
- **Rows.** A queue row is one build (≤ 6 min loaded) plus a driver of ≤ 2 min. Allow **10 min**
  per queue row and **5 min** per Pty row; one row's p95 is unmeasured.
  - The `SessionRunner.Tests` build is unmeasured. Allow 6 min provisionally.
  - Row timeouts: 10 min (queue, SessionRunner) and 5 min (Pty), about 2x the loaded sample.
  - A slice's green group, three rows on one build, costs about 14 min.
  - The whole card is about 75 min of checkpoint wall across four SHAs. That is past 30 min only
    as a sum of separate runs; no single run, row or selection is past 30 min.
- **Deadlines and setup.** Every product deadline exercised runs on the existing fake clock (evidence
  15 s, confirm 30 s, re-Enter 7 s, interrupted age 80 s), so host speed decides nothing. No new
  test timeout and no product deadline change. Keep the assembly's `ParallelLimiter<ProcessSpawnLimit>`.
  Do not co-schedule with `Antiphon.Tests` or a Pty fakeclaude run.
- **Recording.** Keep ignored `.antiphon/checkpoints/<run-id>/` receipts, TRX, build and console
  logs. Record SHA, load, counts and per-case durations. Any row observed over 30 min goes to a
  Debug task with that evidence before a rerun.

## Waiting sessions (CARD-1083 checklist)

No slice adds a waiting state. A held typed row (S2) is a queue defer, and the session keeps its
seat. With parking disabled (`BlockedTaskParking:Enabled` false) nothing releases it
automatically. The only clock is the dispatcher's `FailNeverStartedAsync` at
`DeliveryFailTimeoutMinutes` (10), which fails the task and kills the session; that is unchanged.
S2 makes the hold visible at 80 s.

## Risks

- **R-1 (S0).** More composer reads before a re-type: one snapshot, plus a second settled read when
  the first is empty, at most `PostEvidenceSettleMs` (500 ms) per refunded retry. That is
  negligible against the 60 s sweep.
- **R-2 (S3).** A transient empty-box frame during a redraw can suppress one re-Enter. Recomputing
  on every poll (no latch) bounds that to a single 500 ms poll. Claude's verdict changes from a
  false screen `Delivered` to `NoSubmitOutput` when the draft stands after 3 Enters, which brings
  CARD-0299 S2's relaunch to Claude cold delegates. That is the same owner and limit Grok and Codex use.
- **R-3 (S1).** An unrecognised dialog that matches all the overflow rules could read `Clear`.
  A guarded Enter could activate it or submit another person's draft. The tail cannot prove
  ownership. V-15..V-17 and V-22..V-23 cover known shapes. V-20 and V-21 prevent a fresh body
  from being appended to an overflowed draft. V-21 also pins the durable hold on a new row
  and the separation of that row from a typed batch. The exception for a single Enter applies only to
  ordinary guarded input. It supplies no delivery receipt.
- **R-4 (S1 activation).** Roll out the **server before the runner**. With the old runner,
  the server sees `Unknown`, retains CARD-2488 custody and raises the S2 Error once for an
  overdue unconfirmed attempt. Upgrading the runner first creates a silent window until the
  server catches up. The new runner reports `Clear`, bypassing the S2 alarm, while the old
  server cannot read the overflowed box and leaves the typed row alone. On that pairing a new
  body is still refused at the runner without a server-side withhold record. The mixed-version test
  models that unreadable box and V-13 verifies the old reader on frame 12. With both upgraded,
  V-18 recovers by Enter only. Verify both versions on each host after the qualifying rc.
- **R-5 (overlap).** CARD-0121 (Review, plan only) edits the same retry branch (`:2964-2977`). Its
  Code must adopt `TypedInGeneration` instead of `DeliveryAttempts > 0`.

## Known issues (not fixed here)

- **K-1. A refunded attempt into a deaf TUI is still re-typed.** The body was typed while Claude
  painted but did not drain stdin (`:4550`, 15 s with no evidence). The composer then reads empty
  twice, so S0's retry gets `Clear` and types again. Claude may later render both copies. This is
  exactly CARD-0121's open probe; S0 makes it no worse than today. The readiness probe (CARD-0103 S1)
  narrows the window.
- **K-2. A refunded typed row that is then canceled while its body stands.**
  `CanceledTypingBlocksTheComposerAsync` (`:2391`) still keys on `DeliveryAttempts > 0` for
  non-pointer kinds, so the next row may be typed on top. That is a different text, not a double;
  it is left to CARD-0121.
- **K-3.** Whether attempt A's refusal was `stale-observation` or another non-custody reason cannot
  be read from today's log. S0's log line names it from now on.

## Estimate

| Slice | Code | Checkpoint wall |
|---|---:|---:|
| S0 | 0.25 day | ~30 min (CP-1..4) |
| S2 | 0.25 day | ~16 min (CP-5..7) |
| S3 | 0.5 day | ~16 min (CP-8..10) |
| S1 | 0.5 day | ~25 min (CP-11..15) |

Total about 1.5 days of Code.

## Defaults

D-5 is stated under a default: long Claude briefs stay inline in this card. The operator may ask
for a separate card. Nothing else needs a decision.
