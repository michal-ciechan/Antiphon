# CARD-2692: output distiller produces nothing; every request expires in dispatch-queue (2026-12-24)

Task cf040d51 (Investigate). Tree: `826028d22a` (master). Live server: `ba296189a`
(`GET /api/version`), `Delegation:OutputDistillerEnabled=True` from `source: default`, mode `Shadow`
(`GET /api/settings/catalog`). Read-only: no agent, setting, queue or task was changed.

## Verdict

Confirmed. The distiller's standing seat is wedged behind one Blocked Distill task. Nothing about the
45 s deadline, routing, model holds or seat limits is involved.

1. Between 2026-12-19 13:57:21Z and 14:14:57Z the desktop session runner adopted the distiller's live
   session `c653e354` (pty-host survived a runner restart). An adopted session reports dialog state
   `Unknown` for as long as it lives (`src/Antiphon.SessionRunner/SessionRunnerRuntime.RunnerSession.cs:150`,
   `known = !_adopted && ...`). The server then refuses every guarded write
   (`server/Application/Core/ProviderDialogObservationService.cs:42-50`), and the queue names it
   `Claude dialog observation unavailable: adopted session`
   (`server/Application/Services/DialogDeliveryAdmission.cs:22,43-44`). This is the parked CARD-1591.
2. Distill run `0f99f814` (for task 26f69556) was created at 14:14:40 and marked Dispatched at 14:14:44.
   Its brief, queue row `fb26e5e3` (seq 496), is still `Pending`, `deliveryAttempts 0`,
   `withholdReason "Claude dialog observation unavailable: adopted session"`
   (`GET /api/sessions/c653e354-.../messages`). At 14:24:50 brief recovery moved it to **Blocked**
   with `dispatch_brief_recovery_held` (`server/Application/Services/AgentTaskDispatcher.cs:3127`).
   It has no parent and no ReplyTo, so nobody was told.
3. A Blocked task holds a standing seat. The placement check counts `Blocked` as occupying the live
   session (`server/Infrastructure/Data/AgentTaskDispatcherStore.Queries.cs:896-905`, used at
   `AgentTaskDispatcher.cs:9159-9161`). The backlog gate does **not** count Blocked
   (`server/Infrastructure/Data/SpecialistTaskStore.cs:20-23`), so each new request still creates a run.
   Each run gets the event `Held: standing agent 'antiphon-output-distiller' is busy with task 0f99f814 (Blocked)`
   (for example run `30bd30cd`, 2026-12-24 02:54:24Z). After 45 s the runner cancels it as
   `DegradedExpired / dispatch-queue` (`server/Application/Services/SpecialistTaskRunner.cs:136-146`,
   `OutputDistillationService.cs:166-177`).
4. Parking is off (`BlockedTaskParking:Enabled=False`, catalog), and the session never changes
   generation (agent supervision `suspended: true`, session Running). Nothing ever releases the seat.

The screen confirms it. `GET /api/sessions/c653e354-.../buffer` shows an idle Claude prompt with an
empty composer, `done 13:57`, and `new task? /clear to save 147k tokens`. The brief was never typed.

## When it last worked, and what changed

- **Last run that produced output:** Distill `a5c1787a`, Succeeded 2026-12-19 13:57:21Z. The last
  ledger row with cost is `RejectedUnderCompressed` at 13:57:28Z. The last transcript record on
  `c653e354` is seq 1463 (TurnEnd) at 13:57:19Z.
- **Change:** a desktop runner restart that adopted `c653e354`. I reconstructed this from evidence; I
  did not see it in runner logs. Supporting facts: Check rows on the desktop seat stop dispatching from
  14:03:33 (`8bff929e`, `aed79f8f`, `64a0d9f3`, `01226435` all Canceled, never dispatched). The
  `antiphon-diagnose` session `d6a0b14f` has its last prompt at 13:45:17. Its first withheld note,
  at 14:25:16, has the same adopted-session reason.
- **Ruled out:** routing or model holds (the only hold is ClaudeCode `fable`; the seat runs `haiku`),
  runner capacity (desktop capacity 2, occupied 0), the deadline (next section), and a server restart
  (the running `ba296189a` dates from 2026-12-23 15:19Z, four days after the wedge).
- **The card's "since about 12-21" is wrong.** The daily ledger (differences of
  `/api/distillations/stats?since=`) shows cost $0 and no `RejectedUnderCompressed` from 2026-12-19
  14:00Z onward. Expiries: 59 on 12-19, 118 on 12-20, 40, 72 and 141 on the following days.

**It has happened twice before.** The seat was silent from 10-29 to 11-10 (session `067f9d0e`,
41 withheld rows from 2026-10-28 17:08Z) and from 11-13 to 12-08 (session `9f263c85`, 39 withheld rows
from 2026-11-12 10:48Z). Each time a Blocked `dispatch_brief_recovery_held` Distill row was left behind
(`42a4d154`, `82b2a13f`; also `9bfd6a80` on 10-14). Each silence ended only when the session died and a
fresh generation started (11-11 19:18Z; 12-08 21:28Z, then `c653e354` on 12-14 06:36Z). Dead sessions
now read `Claude dialog snapshot unavailable`, so the original sub-reason is lost. Since 2026-10-01 the
seat has had zero cost on about 44 of 85 days.

## Normal dispatch time against the 45 s deadline

Distill AgentTasks from 2026-12-08 21:00Z to 2026-12-19 14:10Z (`GET /api/agent-tasks?includeChecks=true`).
679 rows: 640 Succeeded, 39 Canceled.

| Measure | n | p50 | p90 | p99 | max |
|---|---|---|---|---|---|
| created → dispatched | 666 | 3.2 s | 9.5 s | 31.5 s | 41.3 s |
| created → completed (Succeeded) | 640 | 25.6 s | 46.1 s | 103 s | 217 s |

Dispatch fits easily inside 45 s. About 10.6% of completions (68 of 640) overrun it and are recorded as
`DegradedTimeout`. That is a minor, separate loss.

## Is it worth keeping? No. It has never saved a token.

- **All time:** 11,902 ledger rows, $69.67. **Applied 0. Shadowed 1** (2026-09-08, bundle `vf65140b2`,
  raw 2,302 chars, before `DistillMinChars` was 4,000). The rest: SkippedShort 7,440,
  DegradedExpired 2,147, RejectedUnderCompressed 1,620, DegradedTimeout 575, RejectedOverCompressed 81,
  DegradedHeld 37, DegradedUnavailable 1.
- **Last healthy window (12-08 21:28Z to 12-19 13:57Z):** 640 runs succeeded for $23.99, and the ledger
  shows **549 RejectedUnderCompressed and 0 passes**. The gate allows at most `min(1,500, 0.6 × raw)`
  chars (`OutputDistillationGate.cs:55-60`, `DelegationSettings.cs:1100-1103`). The current contract
  (v5, bundle `v55c8a63f`) writes far more. In the newest 200 rejected rows (12-17 to 12-19) the
  distilled length is p10 2,353, p50 2,914, minimum 1,948. **None was ≤ 1,500.**
- **Mode is Shadow.** A passing distillation is only recorded. It never replaces the caller's note, and
  in Shadow the note is not held either (`AgentTaskReplyService.cs:3133`,
  `AgentTaskLandNotificationService.cs:196`). So the card's stated effect ("orchestrators read full
  reports") is not new: they always have. The outage cost callers nothing. Its only cost is one
  cancelled AgentTask row and 45 s of 2 s polling per eligible report (about 25 to 140 a day).
- Keeping it would need three separate repairs before it saves anything: make the seat survive adoption
  (CARD-1591, parked after two unsafe attempts), retune the contract or the gate so outputs pass, then
  flip to Apply and measure. That is not a small fix.

**Recommendation: switch it off.**

## Smallest fix: switch off (operator setting, no code)

1. `PUT /api/settings/overrides` `{key:"Delegation:OutputDistillerEnabled", value:"false", scope:"server", reason:"CARD-2692"}`
   (operator token). The key is restart-only (`live: false` in the catalog; `SettingKeys.cs:87`), so it
   takes effect at the next server restart. With it off, `ShouldRequest` returns false
   (`OutputDistillationService.cs:56-60`). That means no request, no run and no ledger row, and
   completion notes stay byte-identical (`DelegationSettings.cs:1038`).
2. Activation: the ordinary production server restart (desktop `scripts/antiphon restart-apphost` from
   the main checkout, or `restart-linux-server` after the CARD-1744 window). No runner rollout and no
   migration.
3. Cleanup (operator, optional but tidy): cancel the stale Blocked Distill rows `0f99f814`, `82b2a13f`,
   `42a4d154` and `9bfd6a80` (`POST /api/agent-tasks/{id}/cancel`). Stop seat `1baf5f38`
   (`POST /api/agents/{id}/stop`). The withheld brief `fb26e5e3` belongs to a terminal task, so the next
   flush cancels it, or `DELETE /api/sessions/{id}/messages/{messageId}` removes it.

Verification rows (live, read-only):

| Row | Check | Pass |
|---|---|---|
| V-1 | `GET /api/settings/catalog`, key `Delegation:OutputDistillerEnabled` | `runningValue` False, override set, `pendingRestart` false |
| V-2 | `GET /api/distillations/stats?since=<restart>` once at least 10 tasks with reports ≥ 4,000 chars have settled | `total` 0 |
| V-3 | `GET /api/agent-tasks?includeChecks=true&since=<restart>` | no `role: Distill` row |
| V-4 | `GET /api/agent-tasks/{id}` for the cancelled rows; `GET /api/agents/1baf5f38-...` | Canceled; agent Stopped |

To make the switch-off durable (optional, a later Code task): set the default at `DelegationSettings.cs:1040`
to false, plus `docker-compose.server2-server.yml:103` and `docker-compose.server2-staging-server.yml:52`.
Add one settings-default assertion red before and green after.

## How the silence should have been noticed

- **Expiry raises no incident.** `OutputDistillationService.cs:210-212` enqueues an
  `OutputDistillerUnavailable` failure only for Timeout, Failed and Unavailable outcomes. The last
  incident on the seat is 2026-12-19 14:15:25Z (the `0f99f814` timeout). There has been nothing since,
  through more than 450 `DegradedExpired` rows (`GET /api/agents/1baf5f38-.../incidents`).
- **No health row for this seat.** `StandingSpecialistHealth` covers only the Check interpreter (one
  attention row, agent `be5d4502`). A row for "no distillation reached the gate in N hours while K
  requests arrived" would have fired within hours, in all three silences.
- **The signal that did fire was buried.** `PendingNotesAged` for `c653e354` (Warning, since
  2026-12-19 14:14:57Z) and for `d6a0b14f` sit among about 2,300 attention rows (840
  CallerNoteUndelivered, 740 LandOutcomeUnconfirmed, ...).
- **Nobody owns the Blocked run.** The Distill row has no parent and no ReplyTo, so its Blocked note
  goes to no one.

If the distiller is switched off, none of these needs building for it. They matter for the Diagnose
seat (below).

## Remaining uncertainties

- The runner restart is inferred from the bracket and the adopted-session reason. The desktop runner
  log would show `Adopted {Count} surviving pty-host session(s)`
  (`src/Antiphon.SessionRunner/Program.cs:256`) with the exact time, but it is not reachable from server2.
- For the October and November silences the original withhold sub-reason is unrecoverable (dead
  sessions now read `snapshot unavailable`). The pattern matches, but adoption is not proven for them.

## Not done, noted

- **`antiphon-diagnose` is wedged the same way** since 2026-12-19 14:25Z (session `d6a0b14f`, two
  adopted-session withholds). It deserves its own card. Unlike the distiller, Diagnose may be worth
  keeping.
- Fix idea, if the distiller were kept: cancel rather than Block a brief-recovery-held optional
  specialist run (Distill/Check/Diagnose with an execution deadline), so a lost brief cannot hold the
  seat.
- `docs/ops-http.md:777` documents `GET /api/sessions/{id}/queue`, which returns 404 (`route_not_found`).
  The live route is `GET /api/sessions/{id}/messages`.
- The CARD-0392 report cites `docker-compose.server2-server.yml:103` for the live switch. The live value
  actually comes from `source: default`, because the production server is the desktop AppHost.
