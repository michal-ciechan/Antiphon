# CARD-2742: a task can sit for ever with its instructions typed but not submitted

Date: 2026-12-25. Stage: Investigate (task `0f1998f9`), branch `feat/card-task-0f1998f9` from
`e194417bbda83c6221e77768bf39c8e597effd9f`. Read-only; no fix was designed or written.
Subject: task `6233c92f` (Review, Claude Code 2.1.327 on Opus), session
`d88c021e-e352-477a-8642-5cedd410f683`, runner server2.

## Verdict

**Root cause confirmed** for the 9-minute silence, reproduced from stored evidence.

The composer on a 120x30 screen held the whole 70-line brief **expanded**, so the composer's top
border was off the screen. Claude's dialog classifier then reads the screen as `Unknown`
(`ClaudeScreen.TryReadComposer` needs the top rule). Every Claude keystroke is guarded by that
reading. So the submitting Enter was refused (CARD-2488 `SubmitWithheld`) and the row stayed
`Sent` with no verdict.

Every later queue pass meets the same `Unknown` reading in `ReadDialogWithholdAsync`. That check
comes before the fresh and interrupted Enter-only recovery, so nothing pressed Enter and nothing
raised an incident. The screen could never become readable again: Claude was idle and drew
nothing more after 13:28:18.87.

At 10 minutes the dispatcher would have **failed the task and killed the session** ("Boot prompt
was never delivered"), not repaired it. Nothing else acts at 15 or 20 minutes.

The "stalled disk" guess on the card is not supported. Two other Claude sessions on the same host
and volume wrote 131 and 37 transcript records during 13:28–13:37.

One uncertainty remains (U1): what put the same body into the composer a second time, which is
what expands a `[Pasted text #1]` placeholder. The repair below does not depend on it.

## Evidence

### Stored rows and files (all read 2026-12-25 ~13:45–14:05Z)

| Source | Fact |
|---|---|
| `GET /api/agent-tasks/6233c92f` | dispatched 13:27:44.61, completed (Canceled) 13:37:05.00, `expectedDurationMinutes` 10, `nextCheckAt` 13:37:44.61, runner `server2` |
| `GET /api/sessions/d88c021e…/messages` | one row `f845890f`: `Origin=Delegation`, body 7135 chars / 69 newlines, `status=Sent`, `deliveryAttempts=1`, `createdAt` 13:28:01.88, `lastDeliveryStartedAt` 13:28:16.35, `deliveryUnconfirmed=true`, `modalBlocked=true`, `withholdReason="Claude dialog screen unknown"` |
| `SessionMessageQueueStore.Queue.cs:446-451` | the snapshot lists a `Sent` row only when `DeliveryVerdict == null`, so the attempt **has no verdict**. It was never screen-Delivered (that stamps `Delivered`) and never `NoTranscriptRecord` |
| `GET /api/sessions/d88c021e…/transcript` | `entries: []`, `lastSequence: 0` |
| `/state/session-runner/transcripts/d88c021e….json` | `firstInputAtUtc` 13:27:59.35 (the readiness probe), `transcriptPath: null`, `nativeConversationId: null` |
| `/state/session-runner/d88c021e….ansi.log` | 14,147 bytes, **mtime 13:28:18.87**: Claude's last output, 2.5 s after the attempt stamp |
| `/tmp/antiphon-pty-hosts/logs/d88c021e….log` | child launched 13:27:47.47; `Child exited (code 0, signal 9, reason KilledByRequest)` 13:37:04.42 |
| runner log `session-runner-20261225.log` | 13:28:59 and 13:33:59 "refusing every transcript candidate"; 13:37:07 "the child exited without ever producing a transcript … although input was delivered" |
| `/state/claude/history.jsonl` | no entry for this session or its marker. Claude appends one line per submitted prompt (`[Pasted text #1 +N lines]`). Other sessions on the host have entries, including this task's restart `192f3a03` at 13:42:44 |
| other transcripts on `/state/claude` | `ab3b4c0f` wrote 37 records 13:30:03–13:36:57; `e3f4d464` wrote 131 records 13:28:45–13:33:35 |
| clock skew | API `Date` header against the server2 clock at 14:03:19: under 1 s |

### The screen, replayed

The raw ANSI log was replayed through the production `TerminalScreen` and
`ClaudeDialogObservation` / `ClaudeScreen.TryReadComposer` (scratch console referencing
`src/Antiphon.Agents.Pty`, one build-slot build). The program is in the Appendix. Frames are
split at the cursor-show `ESC[?25h` that closes each Claude render.

```
frame  1: state=Clear   composerRead=True  content='Try "edit ReviewService.cs to…"'
frame  4: state=Clear   composerRead=True  content='zzd88c021e'          (readiness probe token)
frame  6: state=Clear   composerRead=True  content='Try "edit …"'          (probe cleared with Ctrl+U)
frame  7: state=Clear   composerRead=True  content='[Pasted text #1 +69 lines]'
frame 10: state=Clear   composerRead=True  content='[Pasted text #1 +69 lines]'
frame 11: state=Unknown composerRead=False content=''   (whole brief expanded in the composer)
frame 12: state=Unknown composerRead=False content=''   (final; same at 120x40)
```

The final screen is the tail of the brief, then the composer's bottom rule, then
`⏵⏵ bypass permissions on (shift+tab to cycle) · install gh for PR status`. The top rule and the
`❯` row are gone. This is an **open draft**, not a submitted message: the composer footer is still
under it, and there is no spinner, no "esc to interrupt" and no user-message line.

## The path from typing to confirmation (code as of `e194417bb`)

1. **Who inserts and starts delivery.** `SessionMessageQueueService.EnsureDispatchBriefAsync`
   (`SessionMessageQueueService.DispatchBrief.cs:30-163`) inserts the Delegation row under the
   per-session gate. Callers are the dispatcher (`AgentTaskDispatcher.cs:9375`) and launch readiness
   (`AgentSessionService.cs:864`, `:1368`, `:1470`); dispatch and readiness may race, and the gate
   plus the task/attempt/generation fence serialize them. After commit it calls
   `DeliverNextLockedAsync` under a **60 s handoff deadline** (`DispatchBrief.cs:44`, `:156-161`).
2. **Admission gates before any byte** (`SessionMessageQueueService.cs:2518-2592`): session
   Running, runner reachable, Grok rules, herdr state, then `ReadDialogWithholdAsync`
   (`SessionMessageQueueService.DialogAdmission.cs:18-28` → `DialogDeliveryAdmission.Describe`,
   `DialogDeliveryAdmission.cs:26-47`). For Claude a screen classified `Unknown` yields
   `"Claude dialog screen unknown"` and the pass returns `TemporaryBlock` (`:2587-2592`).
3. **Attempt stamp** (`:2988-3012`, stamp at `:3003`): `Status=Sent`, `SentAt`, `DeliveryAttempts++`,
   `LastDeliveryStartedAt`, generation and baseline are written **before** typing
   (13:28:16.35 here). Baseline is unobservable: there are no transcript rows.
4. **Typing** (`DeliverAsync`, `:4276-4598`): one bracketed paste (`:4474-4480`). For Claude
   **every** write, body and Enter alike, is a runner `ConditionalInput` gated by the runner's own
   dialog reading (`AgentSessionRuntime.cs:2343-2361`;
   `SessionRunnerRuntime.RunnerSession.cs:136-190`: `Unknown` → `ObservationUnknown`, zero bytes).
5. **Composer evidence** (`WaitForComposerEvidenceAsync`, `:5142-5159`): poll every 500 ms for up to
   `EvidenceTimeoutSeconds` 15 (`SupervisionSettings.cs:339`). A new `[Pasted text #N]` index counts.
   Without evidence, CARD-0137 S5 sends Esc once and re-types (`:4514-4545`); otherwise
   `NoComposerEvidence` withholds Enter.
6. **Settle and the one submitting Enter** (`:4549-4562`): `PostEvidenceSettleMs` 500 (max 3 s),
   20 ms, then `"\r"` through the same guard (`:4555-4562`). **Who presses Enter: the queue, here, once.**
   A guard refusal of `ObservationUnknown` or `ModalBlocked` is caught at `:4584-4597` →
   `NoComposerEvidence` with `SubmitWithheld`. The flush keeps the row `Sent` with a null verdict
   (`:3152-3158`, CARD-2488): "recovery settles it from the transcript or presses Enter only once
   the composer reads again".
7. **Who waits for the UserPrompt** (`WaitForTranscriptConfirmAsync`, `:4637-4935`), only after a
   written Enter. `TranscriptConfirmTimeoutSeconds` is 30, `ReEnterIntervalSeconds` 7,
   `SubmitAttempts` 3 (`SupervisionSettings.cs:408-422`). With **no transcript file** (unobservable
   baseline) it searches by wall clock from `UnobservableBaselineConfirmClockToleranceSeconds` 30
   before typing (`:4404-4412`) and pulls the runner transcript every second (`:4834-4840`). For
   Claude, "positive submit" is `sawSequenceAdvance` (`:4758-4764`): any output after the settled
   baseline. That stops re-Enters on the unobservable path (`:4848-4850`). At 30 s: positive →
   **screen-only `Delivered`** plus a `DeliveryUnverified` Warning (`:4806-4815`, `:3953-3990`);
   otherwise `NoSubmitOutput` (`:4817-4822`). A thrown transport error or cancellation (for example
   the 60 s handoff deadline) keeps `Sent`/null (`:3047-3066`, `InputDeliveryUncertainException.Is`).
8. **Later passes**: turn-end, stranded sweep (`StrandedAgeSeconds` 60) and direct flushes all enter
   `DeliverNextLockedAsync`. Fresh recovery covers rows younger than `InterruptedAttemptAge`, which
   is 30 + 20 + 30 = 80 s (`:4158-4162`, `:2602-2620`). Interrupted recovery covers 80 s to 60 min
   (`InterruptedAttemptWindowMinutes`, `:2622-2641`, `:3612-3630`). Both run
   `RecoverDeliveryRunLockedAsync` (`:3638-`): late-confirm from the transcript, then
   `ClassifyTypedComposerAsync`; a non-empty Claude box means Enter only (`:3700`, `:3740-3790`;
   `SessionMessageQueueService.Expectations.cs:244-275`). **Both sit behind step 2's withhold**, and
   `RecoverDeliveryRunLockedAsync` itself returns `Nothing` while modal-blocked (`:3651`).
9. **Clocks outside the queue**:
   - The `NeverStarted` attention row: Error, after 2 min with no transcript row
     (`AttentionService.cs:53`, `:995-1017`). It is pull-only and generic.
   - The 80 s `input-delivery-unknown` Error incident is raised only for kinds **without** a
     composer reader (`HoldComposerlessUnknownLockedAsync`, `:3562-3610`; CARD-1892). Claude never
     gets it.
   - The boot-reply watch (CARD-0312) arms only from a transcript-confirmed boot prompt
     (`BootReplyWatch.cs:274-304`).
   - The dispatcher's `FailNeverStartedAsync` at `DeliveryFailTimeoutMinutes` 10
     (`AgentTaskDispatcher.cs:2509-2800`; setting `DelegationSettings.cs:502`).

## What happened, step by step

| Time (UTC) | Event | Evidence |
|---|---|---|
| 13:27:44.61 | dispatched; launch generation accepted | task row, generation file |
| 13:27:47.47 | Claude child started (UnixPty, 120x30) | pty-host log |
| 13:27:59.35 | readiness probe `zzd88c021e` typed and cleared | sidecar `firstInputAtUtc`, frames 4–6 |
| 13:28:01.88 | brief row inserted | queue row |
| 13:28:16.35 | attempt 1 stamped `Sent` | queue row |
| ≤13:28:18.87 | body rendered as `[Pasted text #1 +69 lines]` (Clear), then the **same body expanded** in the composer (Unknown) | frames 7–12, ansi.log mtime |
| ~13:28:19 | submitting Enter met an `Unknown` screen: refused with zero bytes, `SubmitWithheld`, row `Sent`/null | null verdict, no history line, no transcript, idle Claude |
| 13:28:19 → 13:37:04 | every pass held at `ReadDialogWithholdAsync` (`:2587`) before recovery; no Enter, no charge, no incident | live `withholdReason` is still `"Claude dialog screen unknown"` |
| ~13:29:45 on | `NeverStarted` Error row in `/api/attention` (by code; not verifiable after cancel) | `AttentionService.cs:995-1017` |
| 13:37:04 | orchestrator cancelled; child SIGKILLed | pty-host log, stop-intent file |

**Why nothing happened for 9 minutes.** The only Claude path that presses Enter for a typed,
unconfirmed attempt is the CARD-2488/CARD-0501 recovery. It runs only after the dialog withhold and
only on a readable composer. A composer taller than the screen is never readable
(`ClaudeScreen.cs:136-142`), and an idle Claude never redraws to change that. CARD-2488 assumed the
composer would "read again". It never does in this shape.

The attention side had no specific alarm:
- the `input-delivery-unknown` incident skips kinds with a composer reader;
- `DeliveryUnverified` is raised only on the screen-Delivered path;
- the pending-note alert counts never-typed rows only;
- the boot-reply watch needs a transcript prompt.

Only the generic `NeverStarted` row existed, and nothing pushes it to the caller.

**At 10, 15, 20 minutes.** The next dispatcher tick after about 13:37:44 would run
`FailNeverStartedAsync`. `started` is false (no turn prompt). The CARD-1149/1150 debt deferral does
not apply, because the brief is `Sent` with attempt 1 (`AgentTaskDispatcher.cs:2943-2955`).
`TryRecoverBindRefusalAsync` finds no file, and the session is not Working. So the task **Fails**
with "Boot prompt was never delivered: 10 minutes after dispatch the session wrote no turn prompt
of either kind for this task (…)", the session is **killed**, and the caller gets the failure. That
is a notification but not a repair, and the brief is never submitted. At 15 and 20 minutes the
task is already terminal. Without that watchdog, the state is permanent: interrupted recovery would
age out at 60 minutes, still blocked.

## Uncertainties

- **U1: what expanded the placeholder.** A second identical paste expands `[Pasted text #1]`. This
  is measured in CARD-0103 run 3 ("paste 2 expanded #1"; quoted in
  `docs/superpowers/plans/2026-10-22-card-0121-composer-clear-before-retype-plan.md`). The
  candidates, each checked:
  - (a) The CARD-0137 S5 Esc-and-retype (`:4514-4545`). It needs a 15 s evidence timeout, but
    Claude's output ended 2.5 s after the stamp and the clock skew is under 1 s. **Not this.**
  - (b) A transport duplicate. `PhoneHomeLiveConnection` does not replay in-flight frames, the
    runner `WriteCoreAsync` has no retry, and an `Unknown` acknowledgement becomes IOException
    (uncertain, never refunded; `ProviderDialogObservationService.cs:66-72`). **No path found.**
  - (c) A refunded earlier write retyped at 13:28:16. A refund happens only for pre-byte refusals
    (`:3120-3140`). **No path found.**
  - (d) Claude itself: either it expands a placeholder when Enter arrives (then hangs before writing
    history, which is H1 below), or it re-emits a paste split across reads on a starved process.
    **Unmeasured.**
- **U2: was the Enter refused (M1) or written (H1)?** Both end in the observed state, and the
  9-minute mechanism and the repair are the same.
  - M1 fits a null verdict, no history line, idle CPU, and a draft (not a submit) on screen.
  - H1 needs Claude to expand on Enter and then stall before its history and transcript writes. It
    also needs the confirm loop to have thrown or been cancelled before its 30 s deadline, because
    a completed loop would have stamped screen-`Delivered`.
- **What would resolve U1/U2.** The desktop server log for session `d88c021e` between 13:28:00 and
  13:29:30. Look for:
  - `Submit Enter for session … was withheld (observation-unknown)` (M1);
  - `Input delivery unknown for session …` (H1: thrown or cancelled confirm);
  - `Overlay recovery restored composer evidence` or `produced no composer evidence` (S5);
  - the `queue.delivery-confirm` phase timing.

  A headed real-Claude canary would also resolve them: paste one 70-line body, then (i) Enter and
  (ii) the same paste split into two writes 200 ms apart under `nice`/cgroup CPU starvation, and
  record whether the placeholder expands.

## Earlier cards: what they left open

- **CARD-0312** (boot liveness, 5th rung; Done) arms only once a prompt is in the transcript. A brief
  that is typed but never becomes a UserPrompt arms nothing; the 10-minute fail is its only backstop.
- **CARD-1151** (boot-stall tail stops a Working session; Done) made the boot stall a detection
  state for Working sessions with a prompt. This session was never Working and had no prompt, so
  it did not apply. It leaves nothing open for this shape.
- **CARD-1905** (Review) clears the 80 s `input-delivery-unknown` incident on a late UserPrompt.
  That incident exists only for composer-less kinds, so Claude's unconfirmed typed attempt has no
  incident at all. If S2 below extends it to Claude, CARD-1905's clear must cover it.
- **Also relevant:**
  - CARD-2488 kept custody on a withheld Enter but assumed the composer would read again.
  - CARD-1892 scoped the 80 s incident to composer-less kinds.
  - CARD-0121 recorded that "run 2 of the repro expanded a 36-line body into a 30-row screen" and
    widened the *standing-body* predicate for it. The dialog classifier and
    `ClaudeScreen.TryReadComposer` never learned that shape.

## Smallest safe repair (proposal for Plan; not designed further here)

All three slices keep the rules of `docs/session-runtime-invariants.md`: the transcript stays the
delivery proof, no body is typed twice (Enter only), and nothing answers a dialog blindly.

- **S1: read an overflowed composer.** Files: `src/Antiphon.Agents.Pty/ClaudeScreen.cs:80-149`, read
  by `ClaudeDialogObservation.cs:33-50` and `Expectations.cs:252`.
  - **Rule:** when no rule row exists above the bottom composer rule, and all of these hold, return
    a non-empty composer whose head is off screen:
    - the existing hint-row rules below the bottom rule hold;
    - `ClaudeBlockingPromptDetector` finds nothing;
    - every row from the screen top to the bottom rule is composer interior (the 2-column indent,
      no choice markers).
  - **Effect:** the dialog reading becomes `Clear`, so the guarded Enter is allowed, and
    `ClassifyTypedComposerAsync` returns `BoxOccupied`. The existing CARD-2488/0501 recovery then
    late-confirms and presses **Enter only**, within `MaxDeliveryAttempts` and then parks.
  - **Why it is safe:** it can never read "empty", so it grants no retype.
  - **Tests (`Antiphon.Agents.Pty.Tests`):** the trimmed `d88c021e` replay as a fixture. It is
    `Unknown` today (red) and `Clear` plus `BoxOccupied` afterwards. Negatives: an overflowed body
    under a trust, permission or effort dialog stays `Blocked`/`Unknown`, and the slash palette is
    unchanged. Run the existing `ClaudeDialogObservationTests` and `ClaudeScreen` tests.
  - Estimate: 0.5 day.
- **S2: say so in the attention list.** Files: `SessionMessageQueueService.cs:2587-2592` and
  `:3580-3610`.
  - **Rule:** when a pass is held by a dialog withhold and the session has a typed `Sent`/null row
    older than `InterruptedAttemptAge`, record the existing `input-delivery-unknown` Error incident
    (deduplicated per attempt start). No write, no charge.
  - **Test (`SessionMessageQueueInterruptedAttemptTests`):** a Claude row `Sent`/null with an
    `Unknown` screen for 81 s gives exactly one incident and zero inputs.
  - Estimate: 0.25 day.
- **S3: the card's acceptance, "a swallowed first Enter submits exactly once".** File:
  `SessionMessageQueueService.cs:4758-4764`, `:4848-4850`.
  - **Gap:** on the unobservable (no transcript file) Claude path any redraw counts as submitted.
    So a swallowed Enter followed by a footer redraw takes screen-`Delivered` at 30 s and is never
    re-pressed.
  - **Rule:** for Claude, a readable composer that still holds content is not a positive submit
    (the same shape as the CARD-0299/0342 Grok/Codex rule). Re-press every 7 s up to
    `SubmitAttempts`.
  - **Test (`SessionMessageQueueDeliveryVerificationTests`):** a fake that drops the first `\r` on a
    fresh Claude session with no transcript rows. Assert one body write, two `\r`, one UserPrompt,
    verdict `Delivered` by transcript.
  - Estimate: 0.5 day.

Total about 1.25 days of Code. **Plan first**, because S1 changes the input guard that the runner
also uses (`CheckDialogInput`) and needs real-Claude dialog fixtures.

Not done, noted: a pty taller than the brief, or a spill pointer instead of a 7 KB inline paste,
would also avoid the overflow. That is a design choice for Plan.

## Appendix: replay program

Scratch console (not committed): `net9.0`, `ProjectReference` to
`src/Antiphon.Agents.Pty/Antiphon.Agents.Pty.csproj`, built with
`scripts/antiphon build-slot --label card-2742-replay -- dotnet build <csproj>`.

```csharp
using Antiphon.Agents.Pty;
var ansi = File.ReadAllText(args[0]);             // /state/session-runner/d88c021e….ansi.log
var screen = new TerminalScreen(120, int.Parse(args[1]));
foreach (var frame in ansi.Split("\u001b[?25h"))
{
    screen.Feed(frame + "\u001b[?25h");
    var text = screen.GetScreenText();
    Console.WriteLine($"{ClaudeDialogObservation.Observe(text).State} {ClaudeScreen.TryReadComposer(text, out var c)} '{c.Split('\n')[0]}'");
}
```
