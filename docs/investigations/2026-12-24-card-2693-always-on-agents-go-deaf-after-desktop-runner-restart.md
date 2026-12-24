# CARD-2693: always-on agents go deaf after a desktop runner restart (2026-12-24)

Task ccdef529 (Investigate). Tree: `826028d22a` (master). Live server: `ba296189a`
(`GET /api/version`). Read-only: no agent, session, queue, task or runner was changed, and no
message was sent. Live reads were taken at 2026-12-24 03:25 to 03:40Z.

## Verdict

Confirmed. When the desktop session runner restarts, it re-attaches each surviving pty-host and sets
`_adopted = true` (`src/Antiphon.SessionRunner/SessionRunnerRuntime.RunnerSession.cs:951`). From then on,
every dialog observation for that session reports `InputHistoryKnown = false` and state `Unknown`
(`:150`, `known = !_adopted && !_terminalInputUncertain && _backend == PtyHost`). The server refuses
every guarded Claude write on that basis (`server/Application/Core/ProviderDialogObservationService.cs:42-50`)
and names the queue reason `Claude dialog observation unavailable: adopted session`
(`server/Application/Services/DialogDeliveryAdmission.cs:22,43-44`). Nothing clears the flag while that
process lives. Only a new process does that: `StartAsync`, `AttachPaneAsync`
(`:498`) or a relaunch. The agent row stays `Running`, its session stays `Running`, and an operator
who talks to it through Remote Control still gets answers. Only Antiphon's own notes stop arriving.

Seven live desktop sessions have messages waiting behind this refusal. The adoption flag deafens three
more that have nothing waiting yet. school-revision-2 is **not** adopted today. It started after the last
runner restart, so the next restart will deafen it.

## 1. Live sessions refused because they were adopted

Source: `GET /api/agents` (18 live sessions), `GET /api/sessions/{id}/messages` (the orchestrator's queue
paged to the end with `since`), `GET /api/sessions/{id}/transcript?since=0`, and
`GET /api/session-runners/desktop/slots` for the process start times. "Last Antiphon note" means the last
transcript `UserPrompt` that carries an Antiphon note, brief or supervision marker.

| Agent (id) | Session | Process start | Last Antiphon note delivered | Waiting | Oldest waiting row | First row withheld after the last delivery |
|---|---|---|---|---|---|---|
| Antiphon-Orchestrator (`a392cbc4`) | `550246fe` | 12-14 21:56Z | 12-15 01:15:43Z (settings note) | **2,663** (2,658 at 0 attempts, 5 at 1-3) | 2026-11-11 17:50Z, System resume note carried from `b2f1a869` | 12-15 01:22:40Z, Check `[check 1f16cd30 #1]`. Newest is 12-24 03:30Z `[task f1940d0f done]` |
| antiphon-diagnose (`fe052653`) | `d6a0b14f` | 12-14 06:38Z | 12-19 13:45:17Z (brief `ba586cb7`) | 2 | 12-19 14:25:16Z, brief of Blocked task `eb875ee5` (labels for CARD-2622) | same |
| antiphon-output-distiller (`1baf5f38`) | `c653e354` | 12-14 06:36Z | 12-19 13:57:14Z (brief `a5c1787a`) | 2 | 12-19 14:14:57Z, brief of Blocked task `0f99f814` | same (CARD-2692) |
| Gym Stat Orchestrator (`cec87812`) | `4f71db42` | 12-15 01:10Z | 12-19 06:27:19Z (settings note) | 2 | 2026-12-10 06:12Z, resume receipt | 12-24 02:00:28Z, settings note |
| markdown-package Orchestrator (`6c35a617`) | `384d59ee` | 12-15 01:10Z | 12-19 06:27:26Z | 8 | 2026-09-17 20:29Z, Check | 12-24 02:00:29Z, settings note |
| slides Orchestrator (`d3f99dce`) | `b788e4ec` | 12-15 01:10Z | 12-19 06:27:21Z | 3 | 2026-10-26 06:42Z, System resume note | 12-24 02:00:28Z, settings note |
| ClaudeBot-Antiphon (`64edd581`) | `00898611` | 12-15 01:16Z | none in transcript | 1 | 2026-12-15 16:58Z, Supervision `/compact` | Reason shown is `Remote Control menu blocks input` (see below) |

Adopted, with nothing waiting: Torquay Leander (`ff20b0ef`, session `8c1d3da6`, operator-driven, last
prompt 12-23 23:00Z), and the idle orphan delegate seats task-4cb7da54 (`78f1c069`, started 12-20 08:44Z)
and task-7438fe05 (`39f9f96e`). Each reads `modalBlockedReason` "adopted session".

**school-revision-2** (`4b0550da`, session `02186e49`): `modalBlocked false`, nothing waiting. Its process
started 2026-12-23 17:07Z, after the last desktop runner restart, so the runner launched it and it is not
adopted. Its last prompts (22:58Z "Delete it") were typed by the operator. The next desktop runner restart
will put it in the same state as the rows above.

ClaudeBot-Antiphon: `Describe` checks a blocked screen before adoption
(`DialogDeliveryAdmission.cs:34-38`), and the Remote Control check comes earlier still
(`SessionMessageQueueService.DialogAdmission.cs:24-25`, an open RC modal episode). So a visible RC menu hides the adopted reason. The
process predates both later restarts. Automatic RC dismissal also needs `InputHistoryKnown`
(`SessionRunnerRuntime.RunnerSession.cs:170`). I infer that this seat is adopted. The public routes do not
show it directly.

Codex and Grok sessions (task-db58308e, task-a68a3e8c) carry no Claude dialog guard and are not affected.
None of the server2 live sessions is adopted.

### When the restarts happened (reconstructed)

- **12-19, between 13:57:14Z and 14:14:57Z.** This window brackets the Diagnose, Distiller and
  Gym/markdown/slides cut-offs (CARD-2692 report).
- **Between 12-20 13:44:30Z and 12-23 17:07Z.** task-4cb7da54 started at 12-20 08:44Z, last received a
  note at 13:44:30Z and is adopted now. school-revision-2 started at 17:07Z on 12-23 and is not adopted.
- **Antiphon-Orchestrator went deaf earlier, at 12-15 01:15-01:22Z.** The three orchestrators that started at
  01:10Z the same night kept receiving notes until 12-19, so adoption was not the cause that night. Its
  rows now read "adopted session" because a later durable withhold replaces `LastWithholdReason`
  (docs/session-runtime-invariants.md, CARD-0680 section). The 12-15 cause is not on a public route.
  `InputUncertain` is checked before `Adopted` (`DialogDeliveryAdmission.cs:39-44`), and a sticky
  `_terminalInputUncertain` would explain it. That is unproven.

An AppHost restart does not cause this. The runner and the pty-hosts survive it
(`docs/apphost-runbook.md:44`). Only a session-runner restart (`scripts/antiphon restart-session-runner`)
adopts.

## 2. What adoption loses, and whether it can be re-established

The runner keeps input custody only in memory, on the `RunnerSession` object:

- `_inputLog`: every byte the runner wrote. The adoption comment says "after a restart the input log is
  empty", `SessionRunnerRuntime.RunnerSession.cs` at the re-tail comment after `AdoptCoreAsync`.
- `_inputRevision`, `_terminalInputWriters`, `_terminalInputUncertain` and `_terminalComposerPending`.
- `_submittedInput` (`ClaudeSubmittedInputHistory`, the "two settled empty composers" proof).

The pty-host keeps the output stream (ANSI log and ring). It keeps no input record. `AdoptCoreAsync`
rebuilds the screen from the ANSI log (`RebuildInterpretationFromAnsiLog`), but it cannot tell whether
the composer holds unsent bytes that the old runner typed or that an operator typed through the runner
(`:1025-1060`). The guard's rule is never to type into a dialog or an operator's draft
(session-runtime-invariants, CARD-0680). Without custody it cannot prove either.

Ways to re-establish it:

- **Infer idle from the screen or the transcript.** This was tried twice under CARD-1591 and refused
  twice by Final Review. Round one found 3 unsafe writes out of 6 production probes. Round two found 12
  failed assertions out of 28: a Working screen, a dialog, an operator draft shaped like `Try "..."`, and
  prefix-matched Enter (CARD-1591 card text). Not safe.
- **Relaunch the same conversation.** `POST /api/agents/{id}/stop`, then `POST /api/agents/{id}/start {}`.
  The start reuses the same session id (`AgentControlService.cs:564-566`, `previous?.Id`), advances the
  generation and launches `claude --resume` in a new process that the runner owns, so `_adopted` stays
  false. Nothing is typed into the adopted composer. This is safe and already supported. It costs the
  process: any turn in flight dies, and an attached Remote Control client disconnects. On 2026-11-05 this
  path left Family `adopted: false` on the same session id (salvage plan D-5).
- **Keep custody across a restart.** The runner would record input on disk before each write and mark it
  clean after a confirmed submit, then read that record back on adoption. Adoption would then lose
  nothing. This needs a runner change and new guard proofs. It does not help the processes that are
  already adopted. Not small.

So the condition does not have to last for ever, but the only safe way out today is a relaunch.

## 3. Supported recovery today, keeping the conversation

Per seat. None of these routes reads the operator token: start and stop
(`server/Api/Endpoints/AgentEndpoints.cs:142-159`, runbook §2), Pending `DELETE`
(`SessionEndpoints.cs:132`) and task cancel (`AgentTaskEndpoints.cs:335`). An orchestrator may run them.

1. **Prune the backlog first.** After the relaunch, the flush types Pending rows in sequence order on the
   new Clear screen (salvage plan, ground truth "Re-launch would type the 340-note backlog"). Page
   `GET /api/sessions/{s}/messages?since=` to the end and `DELETE /api/sessions/{s}/messages/{m}` each
   stale row. There is no bulk route. Rows with attempts > 0 can also be deleted while they are Pending.
   A Sent row with a null verdict would need the operator-only abandon. None exists today; every row
   is Pending. For the Antiphon-Orchestrator that is about 2,660 deletes. Keep only what is still
   actionable.
2. If a Blocked specialist task owns the seat, cancel it first (`POST /api/agent-tasks/{id}/cancel`). For
   Diagnose that is `eb875ee5`. For the Distiller it is `0f99f814`, but CARD-2692 recommends switching the
   Distiller off.
3. `POST /api/agents/{id}/stop`. On an AlwaysOn agent this suspends supervision until a manual start
   (`docs/ops-http.md:729`).
4. `POST /api/agents/{id}/start` with body `{}`. Same session id, `--resume`, a new generation. This is
   not a switch, so `standing_resume_delivery_pending` and `standing_resume_work_in_flight` do not
   apply (`AgentControlService.cs:684-706`). The manual start clears the suspension.
5. Verify: `GET /api/agents/{id}` shows `liveSession.id` unchanged and `status Running`.
   `GET /api/sessions/{s}/messages` shows `modalBlockedReason` null. The next Antiphon note appears as a
   transcript `UserPrompt`, which is the delivery receipt.

Who runs it:

- **antiphon-diagnose** and the delegate seats: an orchestrator.
- **Antiphon-Orchestrator, ClaudeBot-Antiphon, Torquay Leander, the Gym/markdown/slides orchestrators and
  school-revision-2:** the operator chooses the time. The kill ends their live Remote Control
  conversation.
- **The Antiphon-Orchestrator** cannot do this to itself, because stop kills the caller before start. The
  operator, or another session, sends step 4.

## 4. Would CARD-2683's detection show it? No

`StandingRecovery.Current` (`server/Application/Core/StandingRecovery.cs:17-55`) returns null for this
state for three reasons:

- It skips `!agent.AlwaysOn` and `Suspended`. Diagnose and Distiller are `alwaysOn: false` with
  `suspended: true`.
- It fires only for a continuity hold, a Herdr hold, a liveness latch, or `Status == Failed`. Every
  adopted agent is `Running` with none of those.
- So none of the 7 rows above raises a `StandingAgentUnavailable` or `StandingContinuityDecision` item.
  The three live `StandingContinuityDecision` rows are other agents.

The signal that exists is `PendingNotesAged` (`AttentionService.cs:1823-1855`). Live, it has 5 rows
(`550246fe` 2,652, `384d59ee` 5, `b788e4ec` 2, `c653e354` 2, `d6a0b14f` 2), each a **Warning**, with no
alert key and no channel page. They sit among 2,247 attention items. It has two gaps:

- **It misses rows that were never charged.** The query requires `WithholdCount > 0`
  (`server/Infrastructure/Data/AttentionStore.Feed.cs:355-366`). A withhold is charged only when a flush
  is attempted, and an idle adopted session produces no event that triggers a flush. Gym (`4f71db42`)
  has 2 Pending rows and no `PendingNotesAged` row at all. markdown-package shows 5 of 8 and slides 2 of 3.
  The 12-24 02:00Z settings notes were never attempted.
- **It does not say "adopted" or name the recovery.** Its text is "The session queue names the
  withhold. Detection only".

**Smallest addition:** in `PendingNotesAged`:

- (a) Also count Pending rows with zero attempts and `CreatedAt` older than the age bound
  (900 s default) on a Running, non-Working session, even when nothing was charged.
- (b) When the session's current withhold reason is `AdoptedSession`, raise the item as **Error** with
  one channel alert per session generation, and guidance pointing at the §3 recipe.

This is server-only. No runner change and no migration.

## 5. Why CARD-1591 was parked, and whether that still holds

It was parked on 2026-10-27 after two failed Final Reviews (tasks `6a7fae42` and `c2dd203a`). Making an
adopted session writable from better observation produced reproduced unsafe writes. The baseline's
refusal is safe, and typing is the wrong channel for machine notices (card text).

**That still holds.** The code is unchanged: `RunnerSession.cs:150` and
`ProviderDialogObservationService.cs:42`. The reasons the reviews found are about screen inference,
and nothing since then gives the runner custody after adoption.

What happened since:

- The 2026-11-05 round landed the safe salvage pieces: distinct reasons (`DialogDeliveryAdmission.cs:18-24`),
  `WithholdCount` / `FirstWithheldAt` without charging attempts, `PendingNotesAged`, and the S1 Critical
  `ChannelInputWithheld` incident for channel rows (`8a1a60f685`, Review `2e0375f1` Clean).
- **S2 was planned and never built.** It was the stop-and-start relaunch of idle, channel-bound or
  orchestrator seats, with machine backlog suppressed, behind
  `Supervision:DeliveryVerification:DeadoptIdleBoundSessions` (default false). See
  `docs/superpowers/plans/2026-11-05-card-1591-salvage-plan.md` D-5 and D-6. `DeadoptIdleBoundSessions`
  and `AutoFlushSuppressedAt` have 0 hits in `server/` and `src/`.
- The card sits in Review with no task since 2026-11-05 (history rev 22).

Recommendation:

- Keep the typing approach parked for good.
- Close CARD-1591 as salvage-landed.
- Carry the relaunch question into CARD-2693. Today's evidence shows S2's eligibility rule (channel-bound
  or orchestrator bundle) would miss antiphon-diagnose.

## Recommendation: smallest fix

1. **Now, no code:** recover the seats with §3 before the release's runner restart, and run §3 again on
   every desktop Claude seat after it. That restart will adopt all of them, school-revision-2 included.
   - Diagnose: cancel `eb875ee5`, delete its 2 rows, then stop and start.
   - Distiller: switch it off (CARD-2692).
   - Antiphon-Orchestrator: the operator decides on pruning 2,663 rows, then stops and starts it.
   - Add the §3 recipe as a row to `docs/incident-runbook-standing-agent-recovery.md` (Docs task).
2. **Code, one small slice:** the §4 detection addition (a) and (b).

Not recommended now: S2 auto-relaunch, or keeping custody across the restart. Both are larger. Choose
between them after detection shows how often this recurs.

Verification rows for slice 2:

| Row | Kind | Test | Red before / green after |
|---|---|---|---|
| V-1 | unit, `AttentionService` | Running idle session, one Pending row 16 min old, 0 attempts, `WithholdCount` 0 | no item / one `PendingNotesAged` |
| V-2 | unit | Same row with `LastWithholdReason` = adopted session | Warning, no alert / Error, one alert key per session generation; a second pass raises no second alert |
| V-3 | unit | Row 5 min old; or session Working; or session Stopped | no item before and after (guard against over-firing) |
| V-4 | unit | Row delivered, or the session relaunched under a new generation | item and alert episode clear |
| V-5 | live, read-only, after activation | `GET /api/attention` | Error `PendingNotesAged` rows for every session in the §1 table still unrecovered, **including `4f71db42`** |

Activation: an ordinary production server restart. `scripts/antiphon restart-apphost` from the main
checkout on the desktop, or `restart-linux-server` after the CARD-1744 window. It does **not** restart
the session runner and does not adopt (`docs/apphost-runbook.md:44`). No migration.

## Remaining uncertainties

- The two runner restart times are reconstructed from the bracket of delivered and withheld rows and from
  process start times. The desktop runner log (`Adopted {Count} surviving pty-host session(s)`,
  `src/Antiphon.SessionRunner/Program.cs:256`) is not reachable from server2.
- The Antiphon-Orchestrator's withhold cause on 12-15 01:22Z is not recoverable from public routes.
- ClaudeBot-Antiphon is adopted by inference: its RC menu masks the reason.
- I did not run the §3 recipe (read-only brief). It is inferred from code and from the 2026-11-05 Family
  stop/start. The first use should be on antiphon-diagnose, with V-step 5 checked.
- Old Pending rows dated before the last delivery on Gym, markdown and slides (09-17, 10-26, 12-10) were
  skipped while newer rows were delivered. I did not establish why. They should be reviewed in §3 step 1.

## Not done, noted

- Fix idea for after detection: keep input custody across a runner restart (record before each write,
  mark clean after a confirmed submit) so adoption stops losing it.
- `OrchestratorInstructionsNotified` incidents (for example 12-23 23:58Z "notified") are recorded while
  the settings note itself is still Pending on an adopted session. The incident text overstates delivery.
- Orphan delegate seats task-4cb7da54 and task-7438fe05 (`orphan: true`, no owner task) still occupy
  desktop slots. They are housekeeping candidates. I did not act on them.
