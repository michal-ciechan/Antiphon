# CARD-2399 compaction stops and the standing-orchestrator restart loop

Date: 2026-12-10. Checkout: `origin/master` `4170e7165a64ec1c6509231a3ff36ecd42f94fd1` (`fix(compaction): track idle, cooldown, and fullness as rows are stored`). Board reads are live. The runner snapshot files the card cites (`C:\src\ClaudeBot\temp\orch-cap-0601\*.json`) and the desktop database are not on this runner, so those field values are the card text, not a re-read.

## Outcome

CARD-2399 is three defects. The 10–20 minute restart loop is symptom 1: a confirm-loop re-Enter that the runner refuses because the transcript sequence already moved is recorded as `NoComposerEvidence` and kills an AlwaysOn session whose server-side working read is still false. It is not the CARD-0079 compaction-continuation stop, and the 159.4% fullness figure does not make that kill decision.

## What is still open, and what is on master

`scripts/antiphon card search 'compaction' --board Antiphon --all` returned 59 cards. Not Done:

| Card | Column | Relation to this loop |
|---|---|---|
| CARD-2399 | Backlog | The three symptoms below. Open. |
| CARD-0311 | Review | Context fullness as a diagnostic when a session seems dead. Slices are on master (`853891f569`, `ea11303bd9`); the card is not closed. It does not stop a session. |
| CARD-0416 | Review | Prove a Grok rules refresh across two real auto-compactions. Open verification, Grok only. No `CARD-0416` commit on `origin/master`. |
| CARD-0317 | Review | Prompt-cache TTL and keep-warm cadence. Title is not a compaction stop. Body not re-read. |
| CARD-2232, CARD-2283, CARD-2295, CARD-1149, CARD-1729, CARD-0703, CARD-0775, CARD-1914, CARD-1911 | Backlog / InProgress / Review | Search hit the word. Titles are trace UI, test-file permissions, launch refusal, the solution split, Herdr rules, runner deploy, and server CPU. Not compaction-stop defects. Bodies not re-read. |

Fixed on current `origin/master`, with the commit that carries the behaviour:

| Card | Column | On master |
|---|---|---|
| CARD-0079 | Done | Compaction-continuation stop, resume, and caller receipt. `3cdd3975f7` (scope vetoes), `cdcf774a7e` (caller receipt). Discovery still loads only `StandingSpecialistSeats.Role` (`CheckCompactionContinuationStore.cs` lines 21–23). `CompactionContinuationPolicy.Evaluate` reads no fullness. It cannot stop Antiphon-Orchestrator. |
| CARD-1754 | Done | `3aff03d0fa` loads only the judged compaction window. Performance follow-up, not a stop change. |
| CARD-1821 | Done | `181d47b338`, `be3924c48a`. A sibling `end_turn` after a compaction continuation does not floor a newer housekeeping final. Tests `6ab77dcf84`, `19c3aba695`. |
| CARD-1473 | Not in the compaction search (title has no "compaction") | `922a327305` skips a sibling `end_turn` that shares a response tool. Ancestor of master. CARD-1821 is the residual and is Done. |
| CARD-1924 | Done | Stale Grok compaction recovery expected a new body after a receipt-only flush. Landed test history on master includes `285855b27e` (`test(debug): flush Grok refresh after receipt-only recovery`). The why-missed note cites repair `13c17adc217a897c1246f48ff69c5f567deabf0f`, which is a commit object but not an ancestor of this master (land rebase). The test `Captured_native_boundary_reaches_one_durable_refresh_without_idle_input` is on master in `GrokRulesCompactionRecoveryTests.cs`. |
| CARD-0509 | Done | 2026-09-13 orchestrator restart loop was context overflow plus `Fresh: false` resume of an oversized transcript. The actionable remainder was CARD-0510 (`0d7e6af701`, one bounded fresh standing recovery per episode). That is a different loop from symptom 1. |
| CARD-0082, CARD-0041, CARD-0153, CARD-0157, CARD-0178 | Done | Idle auto-compact, compaction working/idle housekeeping, stall-is-not-a-kill, Grok fullness, and the null-fullness badge. Present. Idle default is 480 minutes and 50% (`ContextCompactionSettings.cs` lines 16–19). |

`4170e7165a` stores idle, cooldown, and fullness facts as rows are ingested. The sweep reads those facts (`ContextCompactionService.cs` lines 229–254). It does not change the delivery-kill predicate.

## Symptom 1 — why the incident says composer evidence was missing

The incident text is produced in one place. `Describe(NoComposerEvidence)` is `required composer evidence was not observed` (`SessionMessageQueueService.cs` line 4227, `BootPromptDeliveryHistory.cs` line 10). `Restarting the session` is appended only when the kill predicate is true (lines 5890–5891). The kill is:

```
AlwaysOn && !working && !allSupervision && !preFirstTurn && !persistBlind
&& verdict is not ForbiddenBody, LocalCommandNotAccepted, or BackendUnreachable
```

(`SessionMessageQueueService.cs` lines 5786–5791), then `KillGenerationAsync` (lines 5910–5933). `working` is `TranscriptWorkingStateQuery` over the server database (lines 6185–6207), not the TUI spinner.

Claude queue input is conditional (`AgentSessionRuntime.SendInputAsync`, lines 2471–2479). The runner writes only when `LastSequence` still equals `ExpectedLastSequence` (`SessionRunnerRuntime.SendConditionalInputAsync`, lines 1538–1541 and the pre-I/O fence at lines 1560–1572). A miss returns `StaleObservation` and writes zero bytes. `RequireWritten` turns every non-Written outcome into `ProviderDialogInputRefusedException` (`ProviderDialogObservationService.cs` lines 49–54).

The queue treats the two writes differently:

- A refused **body** becomes `ModalBlocked` (lines 4566–4569). No kill. `ModalBlocked` is defined as not a failure ( `DeliveryVerdict.cs` lines 21–25).
- A refused **Enter**, including a confirm-loop re-Enter, is inside the `try` that starts at line 4590. The catch at lines 4668–4672 maps every `ProviderDialogInputRefusedException` to `NoComposerEvidence` and drops the reason.

The confirm loop re-presses Enter. Defaults: evidence timeout 15s, re-Enter interval 7s, submit attempts 3, transcript confirm 30s (`SupervisionSettings.cs` lines 337, 406, 412, 420). On an observable baseline the re-Enter is unconditional even after the runner sequence has already advanced (lines 4891–4898, send at 4937). The comment at 4930–4933 says a second Enter is a no-op if the first submit emptied the composer. For Claude it is not a no-op: the sequence fence refuses it.

That refusal is exactly the card's snapshot, read against the code:

- `SubmittedInput` is non-null only after the Enter write set `SubmitRevision` and the runner transcript has exactly one complete matching `UserPrompt` (`ClaudeSubmittedInputHistory.Read`, lines 69–81; `ProviderDialogObservation.SubmittedInput`). The first Enter landed.
- Dialog `State` and `ScreenState` value 1 are `ProviderDialogState.Clear` (`ProviderDialogObservation.cs` line 3: `Unknown=0, Clear=1, Blocked=2`). Clear means `TryReadComposer` succeeded, or the last line was a working spinner that itself contains "esc to interrupt" (`ClaudeDialogObservation.Observe`, lines 33–55).
- An empty composer between the rules with a `/rc` footer is the layout `IsWrappedHintCommandRow` already accepts (`ClaudeScreen.cs` lines 373–390), pinned for Claude Code 2.1.310 by `ClaudeDialogObservationTests`. Clear on that screen means the badge was not an unrecognized row.
- "Ebbing…" is the working spinner. `LastSequence` is moving, so the re-Enter's observed sequence is stale.
- The server working read is still false when those rows have not been ingested. Auto `CompactBoundary`, the continuation prompt, and local-command rows are housekeeping, neither activity nor an end (`TranscriptWorkingState.cs` lines 69–87), so a compaction boundary does not by itself keep the session working. The kill then runs, and the handler comment at lines 5704–5709 is wrong for this catch: it says `NoComposerEvidence` means the body never rendered and Enter was withheld.

The pre-submit evidence timeout (lines 4597–4635) can emit the same incident, but it withholds Enter, so this attempt would not set `SubmittedInput`. The card's "submittedInput set" plus the model working selects the re-Enter path. That selection is only as good as the card's reading of the JSON. Those files were not opened here.

The `/rc` badge and a Sonnet 5.5 / CLI 2.1.340 parser gap are the wrong cause for this incident. A parser miss makes the dialog `Unknown` (0). The body write is then refused before any byte and recorded as `ModalBlocked`, which does not say "composer evidence" and does not restart. A new unrecognised footer row would look like that, and the captured frames were state 1.

Stale **screen** snapshots are not required. Composer evidence for the body is `ComposerDeliveryEvidence.IsVisible` on the rendered screen (lines 5199–5215) and had to succeed before the first Enter. What is stale is the **server transcript** used for confirmation and for `ReadWorkingAsync`, relative to the runner. Symptom 2 is that lag made total.

The 10–20 minute spacing is the kill plus resume, not the 7 second re-Enter and not the 10 minute CARD-0079 threshold. The card's other session had a 3.1 GB transcript and could not resume. This session's size was not measured here.

## Symptom 2 — observation stopped at 05:48

Separate. The card says `lastSeenAt` froze for every already-live standing session at 05:48:16, queues showed `Claude dialog snapshot unavailable`, and `GET :17204/sessions/{id}/snapshot` still returned a valid `runtimeEpoch`. Only a session launched after 05:48 was observed. AppHost in that window flapped session-runner and fake-gateway `Running`/`RuntimeUnhealthy`. Restart-apphost at ~06:05 restored observation and left the runner. Those logs were not opened here. A frozen server ingest makes symptom 1 fire on every subsequent delivery, because the confirm loop never sees the UserPrompt and the working read stays false. It does not explain the kills from 23:36 through 00:44, which are the same incident text before this outage. `RepeatedResumeFailure` at 00:44 is the supervisor continuity hold after those kills, not a fourth mechanism.

## Symptom 3 — TUI frozen on /remote-control

Separate. Session `b2f1a869` stuck on the Remote Control Continue dialog, keys ignored, stop never finished, transcript 3.1 GB so resume was impossible. Gym Stat `4f71db42` has had `/remote-control` in the composer with the slash menu open since 12 Nov; Enter/Esc via the input route do nothing; `RemoteControlArmSuppressed` every 8 minutes.

`RemoteControlArmSuppressed` is `SessionHealthService.WatchRcAsync` (lines 210–227): the bridge was never armed, so a typed `/remote-control` maintenance request is queued. That is an unarmed-bridge warning, not the delivery-verification kill. The provider contract already records that a `/remote-control` local command writes no `UserPrompt`, and that confirming it as a UserPrompt used to kill AlwaysOn agents (`ProviderContractCatalog.cs` lines 90–93, CARD-0354). Symptom 1's text is composer evidence, not "never became a transcript record", so this is not that old loop. A slash palette or Remote Control dialog that ignores Enter/Esc is the overlay/menu path. Not re-run against a live TUI here.

## 159.4% fullness

The log line is `SessionContextUsage.Compute` when `fullness > 1.0` (lines 118–123). Claude's contract ceiling is configured, with no self-reported number (`ProviderContractCatalog.cs` lines 52–55). `ContextWindowSettings.DefaultContextTokens` is 200_000 (line 11). No `ModelOverrides` entry for `claude-sonnet-5-5` exists in code. The `[1m]` substring is the only larger-window pattern the tests use, and this model id does not contain it.

Claude occupancy is `input + cacheRead + cacheCreation + output` of the newest usage row (`SessionContextUsage.TokensOf`, lines 438–444). The JSONL fields are disjoint (`TranscriptNormalizer.GetUsage`, lines 336–348; the Codex normalizer states Anthropic's three are disjoint, unlike Codex). 159.4% of 200_000 is about 318,800 tokens. The warning means that sum exceeded the configured ceiling. The live usage row was not read, so the split across the four fields is unknown. A usage row that large was stored, so the API reported more tokens than 200_000. Whether Sonnet 5.5's real window is larger than 200_000 is not written down in this repo. The ceiling used for the log is the 200_000 default, and it is below the reported sum.

The warning does not stop, kill, or compact by itself. `Compute` runs on session read, which matches "on every GET". Fullness is compared with the auto-compact percent only after the session is running, not working, idle for `IdleMinutes`, and outside cooldown (`ContextCompactionService.cs` lines 217–254). Defaults are 480 minutes and 50%. 159% passes the percent check and does not pass an 8 hour idle check. This agent's `AutoCompactIdleMinutes` override was not read. `CompactionContinuationPolicy` does not read fullness. CARD-0153's rule stands: a fullness figure is not a kill.

## Smallest slice that stops the restart loop

`server/Application/Services/SessionMessageQueueService.cs`, the confirm-loop catch at lines 4668–4672 together with the observable re-Enter at lines 4896–4937. A re-Enter refused as `StaleObservation` after the runner sequence has already advanced must not become `NoComposerEvidence`, and must not reach `KillGenerationAsync`.

Test: `tests/Antiphon.Tests/Application/SessionMessageQueueDeliveryVerificationTests.cs`. `SessionMessageQueueDeliveryVerificationTests.C561.cs` already pins that a handed-in `NoComposerEvidence` verdict kills and says "Restarting the session" (`C561_a_no_composer_evidence_verdict_with_a_mark_keeps_the_card_0103_rules`). The missing witness is the confirm loop itself: first Enter written, runner sequence advanced, re-Enter returns `StaleObservation`, incident does not say composer evidence was missing, `KillGeneration` is not called.

Collision, fetched 2026-12-10:

- CARD-2145 task `5f12aed8`, tip `e38d5268f03326ee040526d5a74424df8dc72d86`, is in Review. Against master it changes `SessionMessageQueueService.DispatchBrief.cs`, `LaunchHandoffDeadlineTests.cs`, and its plan. It does not change `SessionMessageQueueService.cs` or `AgentSessionRuntime.cs`. A slice in the main queue file does not overlap that diff. It is the same partial class, so a same-area hold is a dispatch rule, not a git conflict.
- CARD-2398 task `b6eb5014`, tip `daa61bf3d837bdfee4dc82483fcfcdb2dd2756dc`, is InProgress. It changes the phone-home heartbeat (`PhoneHomeLiveConnection.cs`, `PhoneHomeConnectionService.cs`, contracts, settings, two test files). It does not change the queue service, `AgentSessionRuntime.cs`, or `SessionRunnerRuntime.SendConditionalInputAsync`. The card's orchestrator is PtyHost. Leaving the slice in the queue service stays off that path.
- Neither branch edits `AgentSessionRuntime.cs`. The slice does not need that file. Other open Code tasks were not enumerated.

## Not done, noted

Do not map a confirm-loop `StaleObservation` re-Enter to `NoComposerEvidence` or kill; witness it in `SessionMessageQueueDeliveryVerificationTests`.

## Unverified

- `C:\src\ClaudeBot\temp\orch-cap-0601\*.json` and the desktop incident rows were not opened. The mechanism uses the card's reading of them.
- AppHost logs for the 05:48 flap were not opened.
- This orchestrator's transcript byte size and `AutoCompactIdleMinutes` were not read.
- No live Claude 2.1.340 screen was captured. The `/rc` parser pin on master is the 2.1.310 fixture.
