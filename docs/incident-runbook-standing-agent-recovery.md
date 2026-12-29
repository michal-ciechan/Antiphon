# Standing agent recovery

A standing agent that will not resume is a continuity hold. `Failed` by itself is not this incident. Read `supervision.continuityReason` on `GET /api/agents/{id}`, then the matching row in section 2. The six reasons are the whole enum in `server/Domain/Enums/RestartFailureKind.cs:11-19`.

Line numbers are this checkout at `27d445035e6533df3e4cc900bf1ffd28c1616424`. The server is `http://localhost:17202`. This runbook did not re-read the live desktop, the native Claude home, or channel settings.

Sources:

- Investigation: `docs/investigations/2026-12-23-card-2683-standing-agent-recovery-detect-failed-always-on-agents-recover-without-a-second-record-back-up-native-conversations-hotfix-activation.md` (CARD-2683, parent of this guide).
- Behaviour: [Standing conversation continuity](session-runtime-invariants.md#standing-conversation-continuity-card-0466) and [ops-http.md](ops-http.md) (the standing-continuity and history-selection paragraphs).
- Abandon: [antiphon-api.md](antiphon-api.md) at the `POST /api/sessions/{id}/messages/{messageId}/abandon` paragraph.

Product work that does not exist yet is CARD-2686 and CARD-2687. The notes marked **CARD-2685 native-missing start** describe the [CARD-2685](superpowers/plans/2026-12-23-card-2685-standing-agent-recovery-plan.md) change. It applies only once the served build is live with the landed CARD-2685 S2 commit, subject `CARD-2685 S2-green: native-missing plain Start opens a new conversation on the same agent` (pre-land branch commit `34a73a110f2f9a594d4a0abbce52faae2ce710ab`; landing rebases, so find the landed SHA with `git log --grep "CARD-2685 S2-green"` on the rc line). Check `GET /api/version` reports a SHA that has it as an ancestor. An older server still refuses the plain start with `standing_continuity_held` and returns no `startNotice`; that is the "not active" signal. Until then the surrounding text applies. This guide does not map those cards onto the investigation's open items. That mapping is unverified.

## 1. Recognise it

`GET /api/agents/{id}` (`docs/ops-http.md`, "One agent"). While `supervision.continuityHeldAt` is set, the decision is open. The fields are `continuityReason`, `continuitySessionId`, `continuityEvidence` and `continuityResumeFailures` (`server/Application/Dtos/AgentDtos.cs:266-270`).

Attention emits one Error item per hold, kind `StandingContinuityDecision`, whatever the agent status, whether AlwaysOn is on, and however old the hold is (`server/Infrastructure/Data/AttentionStore.Feed.cs:414-416`, `server/Application/Services/AttentionService.cs:2021-2028`). The headline for `NativeSessionMissing` is "Native conversation history missing: held, not retried". Every other reason is "Conversation recovery needs a decision: {reason}" (`server/Application/Core/AlwaysOnSeatRecoveryPolicy.cs:93-95`). The client refetches attention every 15 seconds, and also when SignalR invalidates the key (`client/src/api/attention.ts:353-362`). On 2026-12-23 an Error-filtered attention read took 56.865 seconds, so a slow feed is not evidence the hold is gone. Read the agent.

The hold incident itself is Info, kind `StandingContinuityHeld` (`server/Application/Services/StandingContinuityState.cs:37-42`). A missing native conversation does not also raise the interactive-launch Error: the launch queue returns before that alert when the failure is `ContinuityUnavailable` (`server/Application/Services/AgentSessionLaunchQueue.cs:131-137`). A refused or exhausted automatic fresh is different: the supervisor writes one Error incident `StandingAutomaticFreshRefused` and sets `AutomaticFreshAlertedHoldAt` before commit, then raises one Error alert. Later ticks do not raise it again for that same `continuityHeldAt`, even when routing failed (`server/Application/Services/AgentSupervisorService.cs:673-681,704-717,753-775`).

`continuityResumeFailures` counts `Unknown` and `LaunchOrProcessFailure` only. Infrastructure and `ContinuityUnavailable` do not increment it (`docs/session-runtime-invariants.md`, Standing conversation continuity). A Grok storage I/O failure is infrastructure, not missing history.

These are not this incident:

- `supervision.herdrFailureHeldAt` set. That is `409 herdr_supervision_held`. Acknowledge with `{"resetHerdrFailureHold":true}` on the same start route after the cause is repaired (`docs/ops-http.md`, the Herdr retry-hold paragraph). The continuity options do not clear it.
- `status: Failed` with `continuityHeldAt` null and `nextRestartAt` set. The supervisor is still on the backoff ladder. Leave it.
- A live `liveSession`. Start of an already-live agent is a no-op and does not clear a hold (`server/Application/Services/AgentControlService.cs:277-282`).

On 2026-12-23 every `/api/channels` row had null `alertMinSeverity`. An Error alert can "succeed" with zero destinations. Re-read the channel list before treating a quiet channel as a clear agent. Whether today's channels still look like that is unverified.

## 2. Decide

The decision is one POST. `POST /api/agents/{id}/start` requires a JSON body. No body is 400. `{}` inherits persisted settings and, while a hold is set, returns 409 `standing_continuity_held` (`docs/ops-http.md`, the start and standing-continuity paragraphs). The route does not read `X-Antiphon-Operator-Token` (`server/Api/Endpoints/AgentEndpoints.cs:142-149`). An orchestrator may call it. Automatic supervision may not select or discard history: that conflict is `standing_recovery_operator_required` (`server/Application/Services/AgentControlService.cs:222-223`). The code name is the automatic-caller refusal. It is not an operator-header check on this route.

Send exactly one of these. More than one is 422 `validation_failed`. The problem `detail` is "One or more validation errors occurred." The `errors.start` entry is "fresh, resumeSessionId and retryContinuity are mutually exclusive" (`AgentControlService.cs:213-214`, `server/Application/Exceptions/ValidationException.cs:16-22`).

```json
{"retryContinuity":true}
```

```json
{"resumeSessionId":"<owned-session-guid>"}
```

```json
{"fresh":true}
```

`retryContinuity` launches the current `persistentSessionId` again. `resumeSessionId` selects one owned Antiphon session. `fresh` creates a new session id and leaves the old row. A 200 means the launch was queued and the hold was cleared in that commit (`AgentControlService.cs:965-1017`). It does not mean the process is up. Section 4 is the check. The agent page buttons send the same three bodies (`client/src/features/agents/StandingSessionRecovery.tsx:39-42,56-57`).

Read history before a switch. `GET /api/agents/{id}/sessions?take=25&before={session-guid}` returns metadata only. `nextBefore` is the next cursor. GET does not adopt ownership. Start checks it again. Select a row whose `eligible` is true. `refusalCode` is why it is not (`AgentControlService.cs:1076-1109`).

Stop a live conversation before selecting another. A live or queued target is 409 `standing_resume_current_active` (`AgentControlService.cs:240-242`). `POST /api/agents/{id}/stop` kills the live session and suspends AlwaysOn supervision until a later manual start (`docs/ops-http.md`, the stop paragraph). An orchestrator may call stop. Do not stop unless that suspend is intended.

Any switch (fresh, or a `resumeSessionId` that is not the current pointer) refuses when the source queue has attempted pending input or a Sent row with a null verdict and at least one attempt (`AgentControlService.cs:684-703`). The code is `standing_resume_delivery_pending`. The message lists the ids and the two routes:

- Sent, unconfirmed: an operator POSTs `/api/sessions/{sessionId}/messages/{messageId}/abandon` with `X-Antiphon-Operator-Token` and `{"reason":"..."}`. The reason is 1 to 1000 characters. The row becomes Canceled, the verdict stays null, and the warning says the input may already have been delivered and is not recalled (`server/Api/Endpoints/SessionEndpoints.cs:218-228`, `server/Application/Services/SessionMessageQueueService.Abandon.cs:12-65`). An orchestrator may not call this.
- Pending: `DELETE /api/sessions/{sessionId}/messages/{messageId}` (`SessionEndpoints.cs:132-138`). No operator token. An orchestrator may call it. DELETE does not abandon a Sent row (`queue_abandon_not_unconfirmed` is the abandon refusal for Pending).

`GET /api/sessions/{id}/messages` lists Pending rows and Sent rows that have a null verdict and at least one attempt. On those Sent rows `deliveryUnconfirmed` is true (`server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs:448-468`).

Other refusals on the same POST, each leaving the hold in place because the commit did not happen:

| Code | What blocked it |
|---|---|
| `standing_resume_card_work_pending` | A card is queued or current. Resume and retry refuse. `fresh:true` does not take the standing-fresh path: it spawns that card (`AgentControlService.cs:329-357`) and the card branch does not clear `continuityHeldAt` (`:369-375`, latch clear at `:1488-1498`). Settle the card, then decide. |
| `standing_resume_work_in_flight` | A Dispatched, Working or Blocked task is open on an involved session. Supervised fresh also counts tasks on the agent (`server/Infrastructure/Data/AgentControlStore.cs:122-128`). |
| `standing_resume_owner_unproven` | Ownership is missing or contradictory. |
| `standing_resume_not_owned` | The row is stamped to another standing agent. |
| `standing_resume_incompatible` | Kind or working directory does not match. |
| `standing_resume_runner_changed` | The conversation is on another runner than the one the agent launches on now (CARD-2781). An unselected resume stores this as `TargetIncompatible`, and the evidence names both runners. Start fresh on the current runner, or select an earlier conversation from it if there is one. To use this one again, restore the agent's runner configuration (the `StandingAgentId` pin or the runner entry) and retry; no API changes the runner of an existing agent. |
| `standing_resume_target_active` | The row is not Stopped or Failed, a launch still owns it, or a remote runner still lists a live process of one of this agent's conversations (CARD-2787). The message then names the conversation, the runner and the route that stops it: `POST /api/sessions/{id}/kill`, or `POST /api/session-runners/{runner}/slots/{id}/release` with a `reason` and the operator token when the runner holds another generation than the row. Then retry. `acceptUnverifiedRunner` does not override it. An AlwaysOn agent starts by itself once the process is gone. |
| `standing_resume_ineligible` | Pool delegate, or the session has a card or a worktree. |
| `standing_resume_unsupported` | The launch kind is not Claude Code or Grok. |
| `standing_resume_runner_unavailable` | Runner liveness could not be listed: the local runner, or the runner of the current conversation (CARD-2787). Retry with the body that the message names when that runner is back; an AlwaysOn agent does so by itself. After a long outage its next attempt can be far away (the backoff doubles up to `Supervision:BackoffMaxSeconds`), so a manual start is quicker. If it will not come back, see the next row. |
| `standing_resume_runner_unverified` | The current conversation's runner is no longer configured or is retired, and nothing recorded the end of the conversation, so nobody can say whether the old process lives (CARD-2787). First make sure on that host that it is gone. Then send the body that the message names, for example `{"fresh":true,"acceptUnverifiedRunner":true}`, with the operator token in `X-Antiphon-Operator-Token` (403 `operator_token_required` without it). This accepts that both processes may work at the same time in the same files and accounts. Antiphon owes the old one a stop and sends it when the runner is back. |

Only never-attempted pending input moves, in source order, onto the target. Never-attempted means zero attempts and no delivery start, baseline, verdict, sent time, cancel time, or channel settlement (`server/Application/Services/StandingQueueSwitchPolicy.cs:7-11`). Rules-refresh rows are not in the move list (`AgentControlStore.cs:130-133`). Transcript and task history stay on the old row. A manual fresh does not set the automatic-fresh allowance flag. Only a committed supervised fresh does (`AgentControlService.cs:970-971`). `AutomaticFreshConsumed` is not on `GET /api/agents`. Read the `StandingAutomaticFreshStarted` or `StandingAutomaticFreshRefused` incident text.

`POST /api/operator/always-on/recover` and `scripts/antiphon recover-always-on` are operator-only. They resume AlwaysOn Herdr seats that are not already held, or they place `NativeSessionMissing`. A seat that already has any continuity hold is left alone (`held-continuity` or `held-native-session-missing`). The command never starts fresh and never kills (`server/Application/Core/AlwaysOnSeatRecoveryPolicy.cs:44-71`, `scripts/lib/Antiphon.Nightly/AlwaysOnRecovery.cs:14-18`). It is not the recovery for the six rows below. The 2026-12-23 agent was PtyHost.

| Reason | What it means | Command | Keeps | Loses | Who |
|---|---|---|---|---|---|
| `NativeSessionMissing` | The provider file for this session id is missing. Claude output containing `No conversation found with session ID:` is classified `ContinuityUnavailable` after infrastructure exceptions are excluded, and the supervisor holds instead of retrying or starting fresh (`server/Application/Services/AgentSessionService.cs:22,830-846,4098-4109`, `server/Application/Services/RestartFailurePolicy.cs:13-25`, `server/Application/Services/AgentSupervisorService.cs:316-320`). The stored failure sentence on the pty path is "Claude resume session was not found. Continue from last context in this worktree or start a new Claude session." (`server/Application/Exceptions/ResumeTargetMissingException.cs:12-15`). There is no backup or restore command. | `{"fresh":true}` or `{"resumeSessionId":"<other eligible owned id>"}` after the queue allows the switch. `{"retryContinuity":true}` launches the same id and fails again until the native file is back. Putting that file back is outside Antiphon. No procedure for it was verified. | The old Antiphon session row and its transcript. Eligible never-attempted pending input moves onto the new row. | The native file is not reconstructed. Same-id retry does not allocate a new id. A switch does not copy the JSONL. | Orchestrator for start. |
| `TargetMissing` | The current pointer is blank while owned history remains, or the session row for that pointer is gone (`AgentControlService.cs:1131-1150`). Plain text: "the conversation to resume no longer exists." | `{"resumeSessionId":"<id from GET .../sessions>"}` for a row that exists and is eligible. A selected id that is not a row is 404 and does not place this hold. `{"retryContinuity":true}` looks up the current pointer and holds again when the row is absent. | The selected row, its transcript, and eligible pending input moved onto it. | A missing row is not recreated. This path cannot rebuild native history an older same-id fallback already overwrote. | Orchestrator. |
| `TargetIncompatible` | Kind, working directory, or activity prevents reuse. On an unselected resume, `standing_resume_incompatible`, `standing_resume_target_active`, `standing_resume_unsupported` and `standing_resume_ineligible` are stored as this reason (`AgentControlService.cs:1154-1160`, `server/Application/Services/StandingSessionOwnership.cs:37-45`). | Repair the mismatch, stop a live target, then `{"retryContinuity":true}`. Or select an eligible row. Or `{"fresh":true}`. | Retry keeps the same session id once it is Stopped or Failed, the same kind, and the same cwd. | Fresh leaves the old row and starts a new id. Start does not kill an active target. | Orchestrator. Stop is the same caller and suspends AlwaysOn. |
| `OwnershipUnproven` | A name, a cwd, or knowing an id is not ownership. Proof is the stamped standing-agent id, or one unambiguous legacy pointer, task execution, or Crash / RestartScheduled / Recovered incident (`StandingSessionOwnership.cs:12-34`). Another stamp is `standing_resume_not_owned`, stored as this same reason on an unselected resume. Deleting the agent and creating the same name does not transfer the sessions. | Do not select the unproven row. `{"fresh":true}` is allowed when no pending input has to move and no Sent-unconfirmed row blocks the switch. Fresh checks ownership of the old row only when it moves pending input (`AgentControlService.cs:706-710`). | The old row stays where it is. The new session is stamped to this agent. | Unproven history cannot be selected and cannot be the source of moved input. | Orchestrator. No route stamps ownership by hand. |
| `RepeatedResumeFailure` | `continuityResumeFailures` reached `Supervision:ResumeFailureHoldAttempts` (default 5, 0 disables). Supervised resumes ended before healthy uptime. The hold does not mean the native file is missing. The evidence names the count, the last status and failure kind, and points at Crash incidents (`AgentSupervisorService.cs:812-828`). | Read `GET /api/agents/{id}/incidents`, repair the cause, then `{"retryContinuity":true}`. Select and fresh are the other two bodies. A human start resets `continuityResumeFailures` (`AgentControlService.cs:990-994`). | Retry keeps the same conversation. | Fresh starts a new id and keeps the old row. If the automatic allowance was already consumed, the incident text says `StandingAutomaticFreshRefused` with this reason. That is the exhausted episode, not a missing file. | Orchestrator. |
| `AutomaticFreshRefused` | Automatic fresh was refused before commit. The allowance is not spent and `nextRestartAt` is cleared. The durable causes are the queue veto, in-flight work, pending card work, ownership, and incompatibility (`AgentSupervisorService.cs:588-605,653-657`). Plain text: "the automatic fresh start was refused before it committed." | Read the messages, the card queue, and the session list. Clear the blocker, then one of the three start bodies. Pending DELETE is the cancel. Sent abandon is the operator route. | The source conversation and its transcript. Untouched pending rows stay until a switch is allowed to move them. | The hold itself discards nothing. Abandon cancels the Sent row and does not recall it. DELETE cancels a Pending row. | Orchestrator for start and Pending DELETE. Operator only for abandon. |

Same-id retry does not switch, so the delivery veto does not apply to `retryContinuity`. It still fails for `NativeSessionMissing` until the provider file exists.

**CARD-2685 native-missing start** (only on a build with the landed S2 commit, see the top of this guide). For `NativeSessionMissing` held on the agent's current `persistentSessionId`, the ordinary manual start succeeds: either `{}` or `{"fresh":true}`, which is also what the agent page's Start button sends. It opens a new conversation on the **same agent record**. No second agent and no abandon are needed. The server re-reads the hold under its reservation lock; if it changed meanwhile, a plain `{}` refuses `standing_resume_current_changed` and `{"fresh":true}` falls back to the ordinary fresh rules.

- Never-attempted Pending rows move to the new conversation once, in their original order.
- Unconfirmed Sent rows, and Pending rows with any delivery attempt, stay on the old session unchanged. They are not resent, not deleted and do not block. They remain listed with `deliveryUnconfirmed` until ordinary 30-day queue retention removes them.
- The response's `startNotice` says it is a new conversation and why, and names the moved count and the left-behind ids. The same sentence is appended to the `StandingFreshSelected` incident (clipped to the incident length; the full list stays in `GET /api/sessions/{old}/messages`). One Warning alert, source `agent-control`, title `StandingNativeMissingNewConversation`, dedup key `agent-control:native-missing:{agentId:N}:{incidentId:N}`, is raised after commit per accepted start. A replayed start finds the hold cleared and raises nothing. The alert is lost if the process dies between commit and raise; the incident remains.
- A queued or current card still refuses with `standing_resume_card_work_pending`.
- Automatic supervision still holds and never does this.
- Every other hold reason, `resumeSessionId` selection, and Fresh without this hold keep the delivery veto described above.
- Abandon stays operator-only. It is an optional disposition for a left-behind Sent row, no longer a precondition for this start.
- Destructive fence releases stay operator-only. Start never releases one.

## 3. Worked example, 2026-12-23

School-revision agent `0713b081-10b8-4ec2-8ebd-296e885b38f3`, session `d1880154-dd37-45d7-a705-a0ccbf4d8b03`. Times are UTC. The investigation records the GETs. This runbook did not repeat them.

A same-id retry was accepted at 15:34:00. The session was Failed at 15:34:05. Incident `4e45ef25-ace0-4d63-8cd7-1e4918ddb0ef` recorded `NativeSessionMissing` at 15:34:11. The card's resume text is exit 1 and `No conversation found with session ID`. Exit 1, a missing file on disk, and the absence of a backup are card evidence. The investigation could not read the desktop binding, the effective Claude home, or a deletion log. Those three are unverified.

The queue on that session, from `GET /api/sessions/{id}/messages`:

| Sequence | Id | Status | Attempts |
|---|---|---|---|
| 515 | `97e57376-2883-4d42-9fb7-066df6f9df1a` | Sent, `deliveryUnconfirmed` true | 1, last attempt 2025-10-25 04:56:35Z |
| 523 | `9deebc59` (prefix) | Pending | 0 |
| 524 | `5ff33843` (prefix) | Pending | 0 |
| 662 | `a4aefa39` (prefix) | Pending | 0 |

Row 515 alone blocks fresh and any other-id switch with `standing_resume_delivery_pending`. Same-id retry does not. (**CARD-2685 native-missing start:** once the landed S2 build is live, 515 no longer blocks a start of this held agent. A plain start would leave 515 on `d1880154…` and move only never-attempted Pending rows. Stop or retire `school-revision-2` first so two agents never run the same assignment. Running that recovery is a separate decision.) That retry ran and then held `NativeSessionMissing`. The three Pending rows are abbreviated in the investigation. Their full ids are unverified here.

The recovery that day did not abandon 515. It created a second agent. From 17:07, `school-revision-2` (`4b0550da-ab1e-411f-83fd-1e948604c3d5`) was Running on session `02186e49-b7b9-415b-9b62-01437752e06b`. The original stayed Failed, AlwaysOn, ClaudeCode, PtyHost, unsuspended, with no live session. The new record does not own the old transcript, the old queue, or the old native file.

`POST /api/agents` is the create (`server/Api/Endpoints/AgentEndpoints.cs:83-89`). No operator token. Copy every setting from `GET /api/agents/{oldId}` onto the body. Omit `preset`. A preset is not stored, and an omitted field falls through to the preset or the hard default (`server/Application/Services/AgentPresets.cs:84-97`).

`modelLevel` was missed that day. The new agent ran on the default level instead of the old one. Omitted `modelLevel` is stored as `High` (`AgentPresets.cs:91`, `server/Domain/Enums/AgentModelLevel.cs:8-16`). For Claude, High launches as the `opus` alias (`server/Application/Services/ModelLevelAliases.cs:33-39`). For Grok, every level launches as `grok-4.7` (`:46`). When `modelId` is blank, launch uses that level alias (`AgentControlService.cs:298-302`). The investigation does not record either agent's `modelLevel` or `modelId`. The two stored values from that day are unverified. The default is verified.

Set these on the create body from the old agent, not from memory: `workingDirectory`, `details`, `defaultWorkflowTemplateId`, `assignmentPolicy`, `modelLevel`, `tuiProfileId`, `modelId`, `replyStyle`, `sessionBackend`, `alwaysOn`, `remoteControlEnabled`, `autoCompactEnabled`, `autoCompactIdleMinutes`, `autoCompactContextPercent`, `boardId`, `bundleKeys`, `systemPromptAppend`, `herdrWorkspaceLabel`, `herdrTabLabel`, `runnerId`, `providerEndpointMode`, `providerEndpoint`. Use a new `name`. `kind` follows the TUI profile when one is set.

`launchEnv`, `policyRefreshMode` and `ownerLogin` are not on the create body. PATCH them after create (`server/Application/Dtos/AgentDtos.cs:360-427`). `pinClaudeImportMode` on that PATCH is operator-only. A task token is 403 `pin_caller_mismatch` (`AgentEndpoints.cs:107-113`). Create does not copy schedules. `GET /api/schedules?agentId=` shows each side (`docs/ops-http.md`). Recreating a schedule was not re-verified in this pass. No channel-clone route was confirmed. Whether school-revision-2 received the old channels is unverified.

GET the new agent before starting it. `modelLevel`, `modelId` and `configuredSelection` must match the old agent. A High level you did not intend is the miss, and the process will not announce it.

## 4. Verify it is really running

The start response and the Info incident "launch queued" (`StandingFreshSelected` or `StandingResumeSelected`) are acceptance. That commit sets the agent to Running before the process is ready (`server/Application/Services/AgentSessionService.cs:465-473`).

Poll `GET /api/agents/{id}`:

- `liveSession` is present only while the session is Starting, Running or Stopping (`AgentDtos.cs:32-34`). Require `liveSession.status` `Running`, `exitCode` null and `failureReason` null.
- `Starting` is still the launch. `Failed`, or a null `liveSession` with agent status `Failed`, means it did not stay up. If `continuityHeldAt` is set again, go back to section 2. A repeated `NativeSessionMissing` means the same-id retry still has no provider file.
- `supervision.continuityHeldAt` is null and `nextRestartAt` is null.
- `GET /api/agents/{id}/incidents?take=50` has no `StandingContinuityHeld` newer than this start.

`GET /api/sessions/{liveSession.id}/transcript` should show entries from this start. `working: false` means the composer is idle, not that the process is dead. `Details` is never typed as a prompt. An empty transcript on a cardless start is the idle shell. It is not proof the model answered, and it is not by itself proof of death. A queued input is delivered only when a later `UserPrompt` confirms it. Screen text is not that confirmation.

`liveSession.effectiveModelId` is the model this launch resolved. On a new record, compare it with the old agent's level or exact `modelId` before calling the seat recovered.

`InteractiveLaunchCompletedAt` is what the supervisor later uses for the healthy-uptime reset (`Supervision:HealthyUptimeResetMinutes`, default 10, `server/Application/Settings/SupervisionSettings.cs:25`). That timestamp is not on the agent DTO. A later `Recovered` incident is the reset, not the boot proof.

Do not use `recover-always-on` as the proof. It leaves a held seat alone.

## 5. Leave these alone

Do not `DELETE /api/agents/{id}`. That is a hard delete. It stops a live session first and returns 409 `agent_delete_session_live` if the process is still live. There is no archive.

Do not abandon the Sent row so that fresh will pass, unless an operator accepts that the input may already have been delivered. (**CARD-2685 native-missing start:** once the landed S2 build is live, this is no longer needed for a `NativeSessionMissing` hold on the current pointer. Use the plain start.)

Do not loop `retryContinuity` on `NativeSessionMissing`. The supervisor already stopped doing that.

Do not edit a native JSONL by hand from this guide. No export or restore command exists on this checkout.

## 6. Not in this guide

CARD-2686 and CARD-2687 are the planned follow-ups. They are not behaviour on this checkout. CARD-2685 is the native-missing start in section 2's **CARD-2685 native-missing start** note, live only once its landed S2 build is served: no backup, no restore, no supersession link and no second record (operator decision 2026-12-23: conversations may be let go after 30 days). The investigation's open items, still without a product command, are: a louder hold and a recovery alert that still fires when no channel qualifies, an orchestrator path that records supersession while abandonment stays operator-only, a check of the runner's verified native path with a private export or restore, and a rehearsed one-fix activation. This file does not specify any of that.

## 7. Adopted sessions

**Not yet tried on a live agent.** This recipe comes from the CARD-2693 investigation (`docs/investigations/2026-12-24-card-2693-always-on-agents-go-deaf-after-desktop-runner-restart.md`, section 3). It is inferred from code and from the 2026-11-05 Family stop and start. Use it first on antiphon-diagnose and check step 5 before using it on a seat the operator talks to.

A session-runner restart (`scripts/antiphon restart-session-runner`) re-attaches each surviving pty-host and marks it adopted. From then on every guarded Claude write is refused with the queue reason `Claude dialog observation unavailable: adopted session`. The agent and its session stay `Running`, and Remote Control still answers. Only Antiphon's own notes stop arriving. An AppHost restart does not adopt. Nothing clears the flag while that process lives. Do not try to make it writable from the screen: CARD-1591 tried that twice and Final Review found unsafe writes both times.

Recognise it: attention shows an Error `PendingNotesAged` item for the session, and the supervisor raised one Error alert titled "Stopped receiving messages: ..." for that session generation. Several sessions stranded at the same moment share one alert. `GET /api/sessions/{s}/messages` shows `modalBlockedReason` "Claude dialog observation unavailable: adopted session". A visible Remote Control menu can hide that reason.

Recover one seat, keeping its conversation:

1. **Look at the backlog.** After the relaunch the flush types the waiting Pending notes, in sequence order, on the new idle screen. Antiphon's own notes that are then older than 24 hours are not typed: [one line takes their place](ops-http.md#one-line-instead-of-old-notes-at-a-restart-card-2878). Prune first to cancel younger ones too, when `Delegation:FoldWithheldNotesAfterHours` is 0, or when you start into an older conversation (`resumeSessionId`) and no "Stopped receiving messages" alert was raised: that start has no sign that the notes were withheld, and types them all. Run `scripts/antiphon delegate prune-inbox --session {s}` for the counts, then the same command with the printed `--confirm` value and a `--reason`. It cancels only stale notes of Antiphon that were never typed. The agent itself can run it without `--session`; for another session it needs the operator token. [What stays and why](ops-http.md#cancel-a-sessions-stale-notes-in-one-call-card-2878). `DELETE /api/sessions/{s}/messages/{m}` remains for single rows. A Sent row with a null verdict needs the operator-only abandon.
2. If a Blocked specialist task owns the seat, cancel it first with `POST /api/agent-tasks/{id}/cancel`.
3. `POST /api/agents/{id}/stop`. On an AlwaysOn agent this suspends supervision until a manual start. Any turn in flight dies and an attached Remote Control client disconnects.
4. `POST /api/agents/{id}/start` with body `{}`. It reuses the same session id, launches `claude --resume` in a new process the runner owns, and advances the generation. The manual start clears the suspension.
5. Verify: `GET /api/agents/{id}` shows `liveSession.id` unchanged and `status` `Running`. `GET /api/sessions/{s}/messages` shows `modalBlockedReason` null. The next Antiphon note appears as a transcript `UserPrompt`, which is the delivery receipt. The new generation clears the alert episode; a later runner restart raises a new one.

Apart from step 1 for another session, none of these routes reads the operator token, so an orchestrator may run them. Who chooses the time:

- Delegate seats and seats with no operator conversation: an orchestrator.
- Orchestrators, channel-bound and operator-driven seats: the operator, because stop ends their live Remote Control conversation.
- **An orchestrator cannot restart itself.** Stop kills the caller before it can send start. The operator, or another session, sends step 4.

After a release that restarts the desktop session runner, every desktop Claude seat started before it is adopted. Run this section again for each one.
