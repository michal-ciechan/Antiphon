# Delivery verification alerts reach the operator (2026-12-25)

Task db56673e (Investigate). This task has no card. Read-only on the desktop. No agent, session, queue row, or runner was changed, and nothing was resent. No build and no test.

Live server at the read: `1.0.0+ba296189a7474b67865caabbe439722dfc591226` (`GET /api/version`). `2b9eac4f3d46bdf20ae8150b6f98e6d046c1d122` (CARD-2742, 2026-12-25 18:03Z) is not an ancestor of that SHA. Window: 2026-12-22 through the log extract ending 2026-12-25 18:29Z. Queue and transcript reads followed that extract.

The Telegram line is one fixed title. It does not name a sender called "agent supervision". The words are `AgentSupervisorService` writing `Title: $"{kind}: agent supervision"` for every incident (`server/Application/Services/AgentSupervisorService.cs:1018`). The sentence after the dash is `DeliveryVerdict.NoTranscriptRecord`, described as "the submitted prompt never became a transcript record" (`SessionMessageQueueService.Describe`, `server/Application/Services/SessionMessageQueueService.cs:4146`), plus the idle fate "The message has been returned to the queue." (`:5795`).

Two things produce that sentence. They are different.

The repeats are the standing label worker `antiphon-diagnose` (`fe052653`), Claude, desktop, session `1b9cdab2` (and, on 2026-12-24, the session before it, `f47515d5`). `DiagnoseService` dispatches a LABELS brief (`DiagnoseService.cs:124-127`, goal from `Diagnosis.BuildLabelsGoal`). The first submit redraws the terminal and does not become a UserPrompt within 30 seconds. The alert fires. About a minute later the same brief is delivered once, and the Diagnose task succeeds. Nothing is waiting on that session now.

The other pages are a 144-character idle `/compact` (`ContextCompactionService.CompactTriggerBody`, measured 144 characters) sent while a task session is being stopped. The task brief itself had already been delivered. The compact is then canceled or left pending on a dead session. Those pages are noise. Messages to a session whose agent row is already gone are logged and do not page.

One opening brief really never became a transcript record: message `f845890f` on session `d88c021e` (task `6233c92f`, Review, canceled). That page is a Warning with different wording. It is the CARD-2742 shape, and that fix is not in the running server.

Do not stop `antiphon-diagnose`. It is Running, its label tasks succeeded, and its queue has nothing pending.

## What was counted

Server logs `C:\src\Antiphon\server\logs\antiphon-20261222.log` through `antiphon-20261225.log`, the warning `Delivery to session … failed verification`. 59 lines: 1 on Dec 22, 1 on Dec 23, 32 on Dec 24, 25 on Dec 25. Every line has `working=false`, `killed=false`. `parked=1` only on the third failure of session `c774e248`. `refundedAttempts=1` only on `d88c021e`.

22 of the 59 name `agent=<none>`. `HandleDeliveryFailureAsync` records an incident only when the agent row is still there (`SessionMessageQueueService.cs:5784`). Those 22 did not page.

`Alerts` rows whose title is exactly `DeliveryVerificationFailed: agent supervision`, created since 2026-12-22: 39. That is the 37 warnings that still had an agent, plus session `de4b6d12` (the handler threw before the summary warning; the alert row was stored) and session `c5e9f9f7` (a Warning, then the brief was marked delivered). Incident rows are fewer because deleting a task agent cascades its incidents. The alert row keeps the agent id.

| Slice | Log warnings | Telegram rows |
|---|---:|---:|
| antiphon-diagnose | 16 | 16 |
| Other named task agent | 21 | 21, plus de4 and c5e9 |
| Agent already gone | 22 | 0 |
| Kind Claude | 57 | 38 |
| Kind Codex | 1 (`1a073ded`, no page) | 1 (`c5e9f9f7`) |
| Kind Grok | 0 | 0 |
| Host desktop (no RunnerId) | diagnose 16, plus the desktop task sessions below | diagnose 16, plus `c774e248` ×3, `e93d578c` ×1, `c5e9f9f7` ×1 |
| Host server2 | the rest of the task sessions | 18 |

Desktop task sessions in the log, besides diagnose: `1a073ded` (Codex), `c13b9b66`, `d79fc5ef`, `b849b6e4`, `c774e248`, `854231da`, `e93d578c`. All other task sessions are `RunnerId=server2`. All of them are Claude except the two Codex sessions.

No attention row is stored for this kind. `ParkedMessage` is computed from pending rows at `MaxDeliveryAttempts` and from Sent rows with a null verdict (`AttentionStore.Feed.cs:321-334`). One row in this set is parked: `053d413d`. A fleet count in the same query also saw 10 parked-pending, 130 Sent-without-verdict, and 3944 pending rows. That pending pile includes the older adopted-session backlog from CARD-2693. It was not classified here, and it is not this Telegram line.

## antiphon-diagnose

Agent `fe052653-dfbb-4eae-aae3-8726a5157341`, name `antiphon-diagnose`, status Running, `AlwaysOn` false, no `RunnerId` (desktop). Persistent session `1b9cdab2-183a-44b8-9264-164dce3b12ea`, Claude, Running since 2026-12-24 15:13:38Z, not ended. The previous seat `f47515d5` is Failed, ended 2026-12-24 15:05Z. This is a new process after the deaf adopted session `d6a0b14f` in the CARD-2693 note.

Since 2026-12-24 the queue on `1b9cdab2` has 164 rows: 161 Delegation briefs whose body contains `LABELS for` and starts with the task envelope, 1 Supervision compact, 2 System. 161 Diagnose tasks on that session, every one status Succeeded. The server diagnose worker sends these. An orchestrator does not.

Transcript since 2026-12-22: 169 UserPrompt rows and 242 TurnEnd rows, last of each at 2026-12-25 17:13Z. Every hour of Dec 25 through 17:00Z has both. The seat is answering.

Each label brief that paged, and the one compact:

| Alert (UTC) | Message | Chars | Queue now | Transcript |
|---|---|---:|---|---|
| 12-24 09:17, 10:44, 11:55, 13:34 on `f47515d5` | four Delegation briefs | 2486, 3025, 4641, 2213 | Sent, Delivered, 2 attempts | queue verdict Delivered; head match not re-counted on this ended session |
| 12-24 18:27 | `1d165a4a` | 1946 | Sent, LateConfirmed, 1 attempt, verdict 18:28:55Z | 1 UserPrompt holds the body's head |
| 12-25 01:24 | `5c4dffd7` | 1834 | Sent, Delivered, 2 attempts, 01:24:55Z | 1 hit |
| 12-25 04:04 | `c728a832` | 3802 | Sent, Delivered, 04:05:12Z | 1 hit |
| 12-25 10:05 | `41d6b63b` | 2059 | Sent, Delivered, 10:05:35Z | 1 hit |
| 12-25 11:15 | `18bbaa05` | 5040 | Sent, Delivered, 11:15:57Z | 1 hit |
| 12-25 11:35 and 11:36 | `c1639548` compact | 144 | Canceled, NoTranscriptRecord, 2 attempts | 0 hits. Not delivered |
| 12-25 12:14 | `3e190b22` | 2841 | Sent, Delivered, 12:14:52Z | 1 hit |
| 12-25 12:24 | `05c048c0` | 2341 | Sent, Delivered, 12:25:00Z | 1 hit |
| 12-25 12:54 | `59bd73a5` | 2307 | Sent, Delivered, 12:55:14Z | 1 hit |
| 12-25 16:16 | `335aafd6` | 5732 | Sent, Delivered, 16:16:23Z | 1 hit |
| 12-25 16:18 | `797a2a1c` | 3716 | Sent, Delivered, 16:18:43Z | 1 hit |

"1 hit" means exactly one UserPrompt in the minute before create through 10 minutes after the verdict contains the first 48 characters of that queue body. Delivered once. The log for each of these says the screen did advance and nothing was submitted, after up to 3 Enter presses, inside 30 seconds (`SessionMessageQueueService.cs:4825-4832`). Enter presses do not retype (`:4626-4630`). The second attempt is a later flush: `SentAt` is about a minute after create, and the verdict is Delivered, not LateConfirmed, so the first submit was still absent after the grace and the later submit matched. The 1946-character brief is the exception: LateConfirmed on the original attempt, 99 seconds after create, and the alert had already been stored.

Zero pending rows on `1b9cdab2`. The 144-character compact is the one diagnose message that was not delivered. It was canceled.

This is not the CARD-2693 adoption refusal. Adoption withholds the write and lands as missing composer evidence. These failures happen after Enter, the screen redraws, and the next attempt's text matches.

## Task sessions, including the 14:08 stop

On these sessions the Delegation brief (thousands of characters) is Sent with verdict Delivered. The failure is one 144-character Supervision compact at the end. `working=false` on the warning. A `StopRequested` / `StopReturned` from `AgentTaskReplyService` sits within seconds of the failure, and `TerminationSource` on the sessions checked is SystemRequest. Many earlier 144-character compacts on the same session were canceled at enqueue because the session was working (`SessionMessageQueueService.cs:1039-1048`, log "Canceled Supervision compact … session is working").

When the agent row is already unbound, the warning says `agent=<none>` and there is no Telegram. When the task agent still exists, the Error page fires, the row is put back to Pending, and `CancelPendingSupervisionLockedAsync` (`:2294-2310`) later cancels pending compacts. The page has already gone out. The compact is not the work.

The two sessions in the caller's lead:

- `ab3b4c0f`, task `10bbcb36`, Code, CARD-2737, Succeeded 14:08:06Z. Claude, server2. Brief delivered (6945 characters) at 13:06Z. Compact `2f94cd3e` (144) created 14:08:01Z, NoTranscriptRecord at 14:08:54Z, still Pending. StopRequested 14:08:25Z, StopReturned 14:08:29Z, session EndedAt 14:08:29Z. The confirm log says the stop cut it to 1 Enter. `agent=<none>`, so this one did not page. The compact is still not delivered, on a stopped session.
- `de4b6d12`, task `0f1998f9`, Investigate, CARD-2742, Succeeded 14:07:11Z. Claude, server2. Brief delivered (4130 characters) at 13:43Z. One UserPrompt in the transcript, at that time. Compact `45e7249d` created and SentAt 14:07:34Z, verdict still null. StopRequested 14:07:55Z, StopReturned 14:08:00Z, EndedAt 14:07:56Z. At 14:08:00 the log is "Failed to handle delivery verification failure" (the catch at `SessionMessageQueueService.cs:5851`), so the summary warning never printed. An Error alert was stored at 14:08:00 anyway. Its detail is the composer-evidence sentence plus "returned to the queue", so it is the same title and a different reason from the sentence in the question. The compact has no confirming UserPrompt.

Closing the session is the cause of the task-session pages. It is not the cause of the diagnose pages. Diagnose stays Running and is not in a stop.

## Messages still not delivered

| Message | Session | What | State |
|---|---|---|---|
| `f845890f` | `d88c021e` | 7135-char Delegation brief | Sent, attempts 1, verdict null. No UserPrompt and no TurnEnd in the transcript. Task `6233c92f` (Review) Canceled 13:37Z. Warning page at 13:28Z, attempt refunded. This is the lost brief. |
| `053d413d` | `c774e248` | 389-char Delegation | Pending, NoTranscriptRecord, 3 attempts, parked. Three pages 13:29–13:31Z on Dec 24, the last one `parked=1`. Tasks on that session (CARD-0096, CARD-0097) already Succeeded. Still pending on a stopped desktop session. |
| `5caa2d06` | `ffb9e7ba` | 666-char Delegation | Pending, NoComposerEvidence, attempts 1, verdict 13:48Z. The session's other brief (5110 characters) was Delivered. Task succeeded. No page (`agent=<none>`). Still pending. |
| `2f94cd3e` | `ab3b4c0f` | 144-char compact | Pending, NoTranscriptRecord. No page. Session stopped. |
| `45e7249d` | `de4b6d12` | 144-char compact | Sent, verdict null. Paged at 14:08:00Z as composer-evidence. Session stopped. |
| `5572c97c` | `dcade899` | 144-char compact | Pending, NoComposerEvidence, 2 attempts. No page. Task CARD-2140 succeeded. |
| `732a7c03` | `1a073ded` | 787-char Supervision | Pending, NoComposerEvidence. Codex, desktop, Dec 22. Task CARD-2646 Failed. No page. |
| `c1639548` | `1b9cdab2` | 144-char compact | Canceled, NoTranscriptRecord, 0 transcript hits. Two pages. Not queued anymore. |

`c5e9f9f7` (Codex, desktop, stopped 2026-12-23 08:19Z, no standing agent) has one queue row, `2a68839e`, 660-char Delegation, Sent, Delivered at 08:05:31Z after a Warning at 08:04:47Z. That brief arrived. It is not the quoted sentence.

Every other failure row in the set is a 144-character compact that ended Canceled after the page or after a silent warning. The task brief on that session is Delivered.

## Suspects

- Busy in a long turn. Ruled out for the page itself. Every warning line is `working=false`. Earlier in the same hour, compacts are canceled because the session is working, and those cancels do not page. `de4b6d12` had working-canceled compacts from 13:54Z to 14:05Z, then the failing compact was submitted once the session was idle, into the stop.
- A prompt-recall dialog covering the box. No `ModalBlocked` verdict in this set. The diagnose log says the screen redrew. A dialog that withholds the write is a different verdict (`ModalBlocked`, `Describe` at `:4153`).
- The transcript written later than the wait. One diagnose brief (`1d165a4a`) late-confirmed inside a couple of minutes. The other fourteen label briefs that paged are verdict Delivered on a second attempt, with exactly one matching UserPrompt, so the first submit was still absent when the grace ended. The 30-second wait is `TranscriptConfirmTimeoutSeconds` (`:4646`, log at `:4825`). CARD-0055 requires a UserPrompt, and a redraw is not delivery (`docs/session-runtime-invariants.md`, the CARD-0055 bullet). That rule is what keeps these rows from being marked Sent. The page is the extra part: it fires before the retry.
- A Grok or Codex transcript shape. No Grok session is in the set. The two Codex sessions are `1a073ded` (silent composer-evidence compact, still pending) and `c5e9f9f7` (brief delivered after a Warning). The quoted sentence is Claude.
- An old unused session getting the same scheduled prompt. Diagnose is in use: 161 succeeded label tasks and a rising transcript. The failing bodies are different lengths, not one stuck scheduled row. Origin on the label briefs is Delegation, not Scheduled.
- "Agent supervision" as the sender. The title is static (`AgentSupervisorService.cs:1018`). The diagnose sender is `DiagnoseService`. The 144-character sender is the idle auto-compact in `ContextCompactionService`.

## What the operator needs, and the three cards

Page when a Delegation brief is still undelivered after the retry: `f845890f` (never started) and `053d413d` (parked). `5caa2d06` is the same class and did not page only because the agent row was already gone.

Stay quiet when the next attempt delivers the same body, which is every diagnose label page in this window, and when the body is a Supervision compact on a session that is stopping or already stopped. `ab3b4c0f` already stays quiet because the agent is gone. `de4b6d12` paged because the agent row was still there for the few seconds of the stop.

CARD-2742, In Progress, "A task can sit for ever with its instructions typed but not submitted." That is the composer-evidence / typed-but-unsent brief (`f845890f`, and the silent composer-evidence compacts). Its fix `2b9eac4f` is not in the running server. It does not cover the quoted NoTranscriptRecord sentence, which is the diagnose retry and the end-of-task compact.

CARD-2736, Review, "Switch on the line for red tests on master in the attention list." Not this alert.

CARD-2379, Review, "A long user PATH silently disables the Aspire client and the public ingress." Not this alert.

CARD-1259 (Done) recorded the older "ingestion lags, verifier fails at 30 seconds" shape. The live diagnose misses that stayed absent through the grace are a swallowed or non-matching first submit, with a redraw, and a second submit that matches.

## Not done, noted

Skip the Error page in `SessionMessageQueueService.HandleDeliveryFailureAsync` when every failing row is a Supervision compact or the session is already stopping (the raise is the `agent is not null` branch at `server/Application/Services/SessionMessageQueueService.cs:5784`), and stop titling every incident `agent supervision` at `AgentSupervisorService.cs:1018`. Nothing to stop right now: `antiphon-diagnose` (`fe052653`, session `1b9cdab2`) is the seat whose first submit often misses and whose retry delivers, and it is healthy.

## Uncertainties

The log extract ends at 2026-12-25 18:29Z. A later failure is outside this census. Head-match counts were run for the eleven exception rows on `1b9cdab2`, not for the four delivered retries on the ended session `f47515d5` (those rest on the queue verdict Delivered). The 5-minute alert dedup was not traced; the 11:35Z and 11:36Z diagnose rows both have `SuppressedCount` 0. The fleet pending count was not opened row by row.
