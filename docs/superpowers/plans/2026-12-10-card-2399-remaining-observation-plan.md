# CARD-2399 remaining symptoms: frozen observation and a stuck /remote-control screen

## Problem and evidence

Symptom 1, the stale confirm-loop Enter recorded as missing composer evidence, is on `origin/master` as `99a0f7d7a85a1071b823254ac5a409229cdb1e2d`. This plan does not reopen it. The investigation is [docs/investigations/2026-12-10-card-2399-compaction-stops.md](../../investigations/2026-12-10-card-2399-compaction-stops.md). The brief named `docs/investigations/card-2399-compaction-stops.md`; that path is not on master. The dated file is.

Read on 2026-12-10 against `origin/master` `74cc6ed980e361a9239cc8a4f7f447b6e1ff26c5`. The remote-control, dialog-admission, health-watch, and runner-read files below are identical to this branch tip `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`. Queue line numbers are the post-S1 master file.

`GET /api/runner-defaults` and `GET /api/session-runners` were not read. This worktree's `127.0.0.1:17202` refused the connection. The plan does not name a fleet host and does not pin `--runner` or `--platform`.

Complexity is **not a code change**. Both remaining symptoms have an exact server-side refusal path. Neither has the desktop log or the rendered screen that would choose among the causes already owned by other cards. A slice written now would guess.

This is not a structural change. No new owner, no migration, no route, no settings change.

## Ground truth

| Claim | What the code does | Verdict |
|---|---|---|
| Symptom 1 is still open. | `99a0f7d7a` is an ancestor of `origin/master`. A `StaleObservation` re-Enter after the sequence moved stays in the confirm loop ([SessionMessageQueueService.cs](../../../server/Application/Services/SessionMessageQueueService.cs) 4956–4972 on master). | Landed. Not this plan. |
| A frozen server ingest still ends as `NoTranscriptRecord` and can kill. | The observable deadline returns `NoTranscriptRecord` at 4899. `HandleDeliveryFailureAsync` kills an AlwaysOn idle session at 5824–5827 unless the verdict is `ForbiddenBody`, `LocalCommandNotAccepted`, or `BackendUnreachable`. Grace confirm (5630) only helps if a later pull finds the row. | Still true after S1. Not a slice until measurement M-2 shows the runner had the `UserPrompt`. |
| "Claude dialog snapshot unavailable" means the server read failed or came back empty. | [DialogDeliveryAdmission.cs](../../../server/Application/Services/DialogDeliveryAdmission.cs) 26–32 maps a null observation, a wrong session id, or an empty `RuntimeEpoch` to `SnapshotUnavailable`. [ProviderDialogObservationService.cs](../../../server/Application/Core/ProviderDialogObservationService.cs) 13–20 turns any non-caller failure, including a timeout, into null inside 2 seconds. | The queue text. It is not a cached old screen. |
| A direct runner snapshot can succeed while that server read fails. | Server GETs go through [AdmittedReadHandler.cs](../../../src/Antiphon.Resilience/AdmittedReadHandler.cs) 114–117. A full limiter throws "The read attempt limit was reached." [appsettings.json](../../../server/appsettings.json) 105–106 sets `MaxConcurrentAttempts` 32, and [ResiliencePipelineCache.cs](../../../src/Antiphon.Resilience/ResiliencePipelineCache.cs) 346–349 queues zero. A client that calls port 17204 directly does not take that permit. | The split the card describes. The 05:48 trigger is not in these files. |
| `LastSeenAt` for a live session moves when output is observed. | [AgentSessionRuntime.cs](../../../server/Application/Services/AgentSessionRuntime.cs) `ObserveOutputAsync` 182 calls `RecordActivityAsync` 2775–2808. The write is skipped inside `ActivityWriteMinIntervalMs` (default 1000, [AgentSessionSettings.cs](../../../server/Application/Settings/AgentSessionSettings.cs) 88). A launch stamps `LastSeenAt` on its own path. | A shared stop of output events freezes already-live rows together. A launch after that stop looks like the only observed session. |
| The event pump does not catch up while it is blocked on one session, and silence reconnects. | [SessionRunnerEventPump.cs](../../../server/Application/Services/SessionRunnerEventPump.cs) 199–204 awaits `SyncTranscriptAsync` per listed session before live events. [SessionRunnerHttpClient.cs](../../../server/Infrastructure/Agents/SessionRunner/SessionRunnerHttpClient.cs) 1110–1138 cancels the stream after `EventStreamIdleTimeoutSeconds` (90 in appsettings line 82) of silence, and the pump reconnects. | A half-open stream is already handled. A catch-up that never returns is not. Whether 05:48 was that catch-up is unmeasured. |
| Operator Enter/Esc on Claude uses intent `None`. | [AgentSessionRuntime.cs](../../../server/Application/Services/AgentSessionRuntime.cs) `SendInputAsync` 2476–2479 builds the conditional request with the default intent. [SessionRunnerRuntime.RunnerSession.cs](../../../src/Antiphon.SessionRunner/SessionRunnerRuntime.RunnerSession.cs) 183–187 admits that intent only when the dialog state is `Clear`. Esc is admitted only as `RemoteControlDismiss` when [ClaudeRemoteControlMenu.cs](../../../src/Antiphon.Agents.Pty/ClaudeRemoteControlMenu.cs) `AllowsDismiss` is true (13–22 and 178). | On a recognized management menu, the input route refuses Esc. The watch is the dismiss path. |
| One dismiss attempt is permanent for that episode. | [RemoteControlRecoveryService.cs](../../../server/Application/Services/RemoteControlRecoveryService.cs) 435–436 returns the stored result once `DismissalIntentAt` is set. | CARD-0528 already owns this. |
| `RemoteControlArmSuppressed` every 8 minutes is the unarmed cycle. | [SessionHealthService.cs](../../../server/Application/Services/SessionHealthService.cs) 210–227 records the incident when it reserves an arm. Probe interval 60s, 5 probes, then settle 3 minutes ([SupervisionSettings.cs](../../../server/Application/Settings/SupervisionSettings.cs) 291–305). 5 minutes plus 3 minutes is 8 minutes. The reserve happens before the arm is typed. | The cadence is the setting. It does not prove a key was sent. |
| A slash palette whose highlight differs from the draft is `Unknown`, and the captured matching palette is `Clear`. | [ClaudeDialogObservation.cs](../../../src/Antiphon.Agents.Pty/ClaudeDialogObservation.cs) 36–40. `C1833_HighlightedCommandMustEqualDraft` and `C1833_BlockingDialogWithAPaletteIsNotClear` in [ClaudeDialogObservationTests.cs](../../../tests/Antiphon.Agents.Pty.Tests/ClaudeDialogObservationTests.cs). | The live Gym Stat screen was not captured, so it is not known which side it is on. |
| 159.4% fullness stops the session. | The investigation: newest Claude usage row summed over the 200000 default, logged on read, idle auto-compact still requires 480 minutes. | Cosmetic. One note below. Not a slice. |

## Decisions

- D-1. No production edit in this plan. Symptom 2's refusal path is real, and its 05:48 trigger was not opened (AppHost health flap, the 32-permit limiter, or a catch-up that did not return). Symptom 3's input refusal is real for a menu the recognizer already accepts, and the live CLI 2.1.340 screen was not captured. Rejected: mapping operator Esc to `RemoteControlDismiss` inside `SendInputAsync`. That helps only a screen `AllowsDismiss` already accepts, and it would ship against a fixture while the stuck session might be a slash palette or an unrecognized menu.
- D-2. Do not change the `NoTranscriptRecord` kill at 5824. S1 left that path on purpose. A kill change is justified only after M-2 shows the runner transcript contained the `UserPrompt` while the server row was missing. Rejected: treating every snapshot failure as `BackendUnreachable`. A missing snapshot and a missing transcript row are different claims, and the second is already what the confirm loop reports.
- D-3. Do not change `Resilience:Http:MaxConcurrentAttempts` or the zero queue. CARD-2400 owns the leaked readers that fill those 32 permits and explicitly leaves the limiter. If M-1 shows the limiter text at 05:48, symptom 2's trigger is that card.
- D-4. The 159.4% line stays a log. No `ModelOverrides` entry for `claude-sonnet-5-5`. Rejected: a ceiling override in this plan. The figure is not an input to either remaining symptom.
- D-5. CARD-0528 keeps the one-shot `DismissalIntentAt` gap. CARD-2292 keeps the arm state machine. This plan does not add a third arm or dismiss predicate on top of those.
- D-6. No new session that waits for input. Parking stays disabled (CARD-1083). Nothing in this plan adds a release deadline.
- D-7. Code, when a later plan exists, rebases onto `origin/master` and never merges `origin/master` into the task branch. This plan branch stays fast-forward-only from `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`.

### Operator defaults

No operator choice is required to dispatch the measurement. The defaults above are D-1 through D-7. The measurement does not restart a host and does not send keys to a live session.

## What is already owned

| Card | What it owns | What this card must not edit |
|---|---|---|
| CARD-2400 | Exit watcher in `RunnerTerminalSession`, running brief recovery in `AgentSessionService` around 1399, the delivery-watchdog and reconciler handoff cap, one Grok snapshot retry. The 06Z–11Z desktop read-limit saturation. | Those methods. The 32-permit limiter. `SessionMessageQueueService` (that card leaves it to CARD-2399). |
| CARD-2402 | The Bypass Permissions warning. The check-interpreter session named in this card's "other observations". | `RunnerTerminalSession.cs` and the bypass key path. |
| CARD-0528 | `TryDismissIdleUnderLockAsync` once `DismissalIntentAt` is set (435–436). | That early return, unless M-4 shows a different residue. |
| CARD-2292 | Interrupted `/remote-control` arm, `MaintenanceSlotActive`, and the stopped-session policy refresh. | `RemoteControlRecoveryService` arm transitions and `SessionMessageQueueService` near the arm flush. |
| CARD-2291 | `PlaceOnStandingAgentAsync` and the warm-handoff token lines named in its plan. | `AgentTaskDispatcher.cs` 6976–6995 and 9236–9244, and `PlaceOnStandingAgentAsync` at 9387. |
| CARD-2145 | Dispatcher hazards. S3 is the post-claim handoff bound. The landed 60-second send bound is in `SessionMessageQueueService.DispatchBrief.cs`, not the confirm loop. | `AgentTaskDispatcher.cs` handoff and `DispatchBrief.cs`. |

## Measurement, in order

These are not code slices. Each one answers a question the current tree cannot answer. Stop at the first answer that assigns the symptom to a card above.

### M-1. What stopped server reads at 05:48

Read the desktop AppHost and server logs from 05:40 to 06:10 on 2026-12-10, without copying secrets. Record timestamps for `RuntimeUnhealthy` on session-runner and fake-gateway, `The read attempt limit was reached`, `The read circuit is open`, `Session runner event stream disconnected`, and `Transcript catch-up`. Record whether the frozen `LastSeenAt` values are the same instant or only the same minute.

- Limiter text, and no earlier health flap: symptom 2's trigger is CARD-2400. No CARD-2399 slice.
- Health flap while the runner port still answered, and the server client did not recover until the AppHost restart: the residue is the server client's recovery, and it needs its own card only if the log shows the resource was healthy again while reads still failed.
- Catch-up started and the next "Transcript catch-up completed" is absent until the restart: the residue is a catch-up that blocks the pump (event pump 199–204). That is the only symptom-2 code slice this evidence would justify, and it is not designed here.

### M-2. Whether the kill after S1 would still have been wrong

For one session frozen at 05:48, compare the runner snapshot's `LastSequence` and transcript with the server's max stored sequence at that time. Run this only if the desktop rows still exist.

- Runner has the `UserPrompt` and the server does not: the `NoTranscriptRecord` kill at 5824 is the residue of symptom 2 after S1. A later plan can say the confirm deadline must not kill while a live runner read is failing. Do not write that plan from the card text alone.
- Both sides missing the row: the kill is the existing confirm contract. Symptom 2 did not cause it.

### M-3. What the stuck screen actually is

Capture the rendered screen of a session that is still on `/remote-control` (Gym Stat `4f71db42` if it is still that screen). Do not send a key. Classify the capture with `ClaudeRemoteControlMenu.Classify` and `ClaudeDialogObservation.Observe`.

- `AllowsDismiss` true: the watch should already send one Esc. Continue to M-4. Do not add an input-route mapping (D-1).
- Remnant or `Unknown`, including a slash palette whose highlight is not the draft: there is no dismiss owner. A later slice needs this capture as the fixture before any key is chosen. Guessing Esc for every `Unknown` screen is the refusal CARD-1541 kept.
- The Bypass Permissions warning: that is CARD-2402. Stop.

### M-4. Whether the episode already gave up

For the captured session, read the open `RemoteControlModalEpisodes` row: `DismissalIntentAt`, `DismissalResult`, `Resolution`.

- `DismissalIntentAt` set and the menu still present: CARD-0528. No new slice.
- No episode, and M-3 said the menu is present: the watch did not detect it. That is a residue only after the capture shows the literals the classifier missed.
- `WithheldWorking`, `WithheldUnboundTranscript`, `WithheldPartialScreen`, or `read-failure`: report that result. A read-failure is M-1's limiter or a dead client, not a new dialog parser.

### M-5. Whether the 8-minute incident typed anything

For the same session, pair each `RemoteControlArmSuppressed` with the arm row's `MaintenanceResult`. The 8-minute spacing matches 5 probes plus the 3-minute settle. A result of requested or withheld means the incident fired at reserve time and the command was not submitted. `SubmissionStarted` left active is CARD-2292.

## Performance budget

No-test plan. There is no code slice, so there is no test selection, no project graph, no container, no migration, no host startup, and no checkpoint row. M-1 through M-5 are log and row reads plus one snapshot classification. They start no AppHost and no runner. Expected wall per step is a single read, not a suite; there is no measured p95 because no suite runs. No timeout is set or widened. Build-slot wait does not apply. Nothing here is over 30 minutes, so no Debug task is owed for duration.

A later plan that adds a test must state selection, phases, once-per-run setup, the results path, and a timeout of about twice the measured p95 before Code. [Performance standards](../../testing-and-build.md#performance-standards).

## Checkpoints

The closed set has zero rows. There is no `### Checkpoints` table, so the checkpoint importer has nothing to run. A green empty manifest would hide that. TestDesign is not the next stage. A red witness is not invented for a screen that was not captured.

## Mutation pack

None. Cost floor is zero production lines and zero test lines. A later slice's positive controls stay method-scoped on the test that witnesses that slice. No pack is named now, because a pack written against a guessed method would mutate the wrong refusal.

## 159.4% fullness

Cosmetic relative to these two symptoms. The investigation's account stands: the newest Claude usage row summed over the configured 200000 ceiling, logged from `SessionContextUsage` on read, and it does not stop or kill the session. No override is added.

## Out of scope

- Re-planning or reverting `99a0f7d7a`.
- The `NoTranscriptRecord` kill, until M-2.
- The 32-permit limiter, the exit watcher, and brief recovery (CARD-2400).
- Bypass Permissions (CARD-2402).
- `DismissalIntentAt` (CARD-0528) and the arm state machine (CARD-2292).
- `AgentTaskDispatcher.cs` ranges owned by CARD-2145 and CARD-2291.
- A `claude-sonnet-5-5` context ceiling.
- Sending Esc, Enter, or `/remote-control` to a live session as part of this measurement.

## Rebase

This branch was cut at `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`. Master at plan time is `74cc6ed980e361a9239cc8a4f7f447b6e1ff26c5`. This plan does not rebase. A later Code branch rebases onto `origin/master` and does not merge it (D-7).
