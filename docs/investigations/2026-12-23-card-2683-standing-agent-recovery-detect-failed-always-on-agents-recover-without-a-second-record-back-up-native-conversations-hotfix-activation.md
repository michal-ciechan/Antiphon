# CARD-2683 · Standing agent recovery

**Confirmed.** Attention shows the hold. Missing native history suppresses a launch alert. No channel accepted Error at inspection. One unresolved delivery blocks Fresh on the same agent. CARD-2680 fixed the workspace refusal.

Read-only reconstruction on `origin/master` at `eaa2fd9feecd1dcdd0bcecc27ec62e414ebf68a1`. Live `/api/version` returned `ba296189a7474b67865caabbe439722dfc591226` with `land-v2`. Paths use Services for `server/Application/Services`, Data for `server/Infrastructure/Data` and Runner for `src/Antiphon.SessionRunner`.

## Incident evidence

GETs on 2026-12-23, 18:54–19:01 UTC. School-revision agent `0713b081-10b8-4ec2-8ebd-296e885b38f3`, session `d1880154-dd37-45d7-a705-a0ccbf4d8b03`. Times UTC, incident IDs abbreviated.

| Time | Stored evidence |
|---|---|
| November 11 | CARD-2683 revision 1 and Debug transcript `1eb6f8e8-a24f-48a0-a13f-6375c7046927` entry 4 report the first AutomaticFreshRefused hold. Oldest of 16 rows in `/api/agents/{id}/incidents?take=200` is November 27. Default retention is 30 days (`server/Application/Settings/SupervisionSettings.cs:51–52`). |
| December 23, 12:27–12:46 | `0491cd01` records same-ID retry. Crash rows `bb124ae5`, `349992fc`, `8be86053`, `bcfbea89` name `workspace_reserved`. Debug entries 12 and 49 capture `antiphon-20261223.log:63558,63748,64412`. Entry 53 shows the hold cleared. |
| 13:08:18 | `66a526de` recorded a new Info hold, `AutomaticFreshRefused`. Error `06245acd-da7a-4091-9210-b1165f241a5c` followed 34 ms later and named three Pending IDs. |
| 15:34:00–15:34:11 | `e7096be6` accepted another retry of the same ID. History shows it ended Failed at 15:34:05. `4e45ef25-ace0-4d63-8cd7-1e4918ddb0ef` recorded `NativeSessionMissing` at 15:34:11. |
| 17:07:16 onward | `/api/agents` shows school-revision-2 (`4b0550da-ab1e-411f-83fd-1e948604c3d5`) Running on `02186e49-b7b9-415b-9b62-01437752e06b`. The original is Failed (AlwaysOn, ClaudeCode, PtyHost, unsuspended) with no live session, card work or scheduled restart. |

## A · Attention, alerts and delivery are distinct

- At 19:00, 3 of 10 AlwaysOn agents were Failed, all held. At 18:55, `/api/attention?minSeverity=Error` took 56.865 s. Of 874 items, this agent had CapacityRecoveryExhausted at 28, RecentCriticalIncident for the refusal at 837 and StandingContinuityDecision for missing history at **859**. An earlier unfiltered GET exceeded my 25 s deadline.
- The Error item with evidence and agent link comes from a non-null hold regardless of status, AlwaysOn or incident age. Failed alone does not trigger it. Items sort by severity then age (`Data/AttentionStore.Feed.cs:414–416`, `Services/AttentionService.cs:282,364–365,2021–2029`). The client polls every 15 s. Cockpit shows six Broken or suspect rows (`client/src/api/attention.ts:358–364`, `client/src/features/attention/attentionVisuals.ts:152–155,470–473,582–585`, `client/src/features/home/cockpit/Overview.tsx:248,274–276`). No browser check.
- Claude’s missing-ID output on resume maps to ContinuityUnavailable after excluding infrastructure failures (`Services/AgentSessionService.cs:22,465–473,533–537,830–846,4098–4109`, `Services/RestartFailurePolicy.cs:13–25`). `Services/AgentSessionLaunchQueue.cs:55–64,131–143` explicitly skips the interactive Error because it expects Attention to cover it. `Services/StandingContinuityState.cs:24–43` clears the restart and writes Info. Supervision returns before normal Crash handling (`Services/AgentSupervisorService.cs:178–185,316–352`).
- For refused or exhausted automatic Fresh, the supervisor commits an Error and deduplication marker **before** raising the alert. Later ticks skip it even if routing failed (`Services/AgentSupervisorService.cs:655–663,673–681,704–717,753–775`).
- At 19:00:23 all eight `/api/channels` rows had null `alertMinSeverity` and digest disabled. The list is unfiltered. Error needs a qualifying threshold. Routing can succeed with zero destinations and the digest pager requires Critical (`Data/ChatChannelStore.cs:13–18`, `Data/ChannelAlertStore.cs:16–20`, `Services/ChannelAlertRouter.cs:43–63`, `Data/IncidentPageStore.cs:10–23`). Historical settings, alert persistence and provider receipts are unknown.

## B · Same-agent recovery and authority

`GET /api/sessions/{id}/messages` returned four System rows without truncation.

| Sequence | ID | Status | Attempts | Last attempt |
|---|---|---|---:|---|
| 515 | `97e57376-2883-4d42-9fb7-066df6f9df1a` | Sent, deliveryUnconfirmed true | 1 | October 25, 04:56:35.990723 |
| 523 | `9deebc59` | Pending | 0 | null |
| 524 | `5ff33843` | Pending | 0 | null |
| 662 | `a4aefa39` | Pending | 0 | null |

**515 remains Sent.** Of 1,680 `/api/sessions/{id}/transcript` entries, three UserPrompts were timestamped at or after its attempt. None matched the trimmed body exactly. Batched delivery remains possible. Interrupted retry defaults to 60 minutes. The switch block has no age limit (`Services/QueueAttention.cs:53–65`, `server/Application/Settings/SupervisionSettings.cs:471`, `Data/AgentControlStore.cs:130–139`).

- `POST /api/agents/{id}/start` invokes manual Start without an operator-header check. Retry current, select owned history and Fresh are mutually exclusive (`server/Api/Endpoints/AgentEndpoints.cs:138–149`, `Services/AgentControlService.cs:190–192,212–244`, `client/src/features/agents/StandingSessionRecovery.tsx:39–46,56–65`). Operator-only `recover-always-on` covers Herdr and preserves continuity holds (`server/Api/Endpoints/OperatorEndpoints.cs:61–74`, `server/Application/Core/AlwaysOnSeatRecoveryPolicy.cs:56–71`).
- Same-ID retry avoids switching. On a switch, row 515 alone triggers `standing_resume_delivery_pending` because it is Sent with a charged attempt and no verdict (`Services/AgentControlService.cs:684–710`). The 13:08 Error lists only Pending IDs. Several conflicts map to that hold. Its exact cause needs the exception log (`Data/AgentSupervisorStore.cs:107–113`, `Services/AgentSupervisorService.cs:588–605,691–703`).
- The three Pending rows are candidates. Transfer requires non-rules input, zero attempts and no baseline, delivery timestamps, verdict or settlement. Some fields are absent from the DTO. Supervised Fresh additionally excludes producer-bound input and missing history (`Services/StandingQueueSwitchPolicy.cs:7–11`, `Services/StandingRestartEscalationPolicy.cs:12–48`).
- Fresh requires an inactive source. Cardless Fresh creates a new session with the original owner, moves eligible input in order, repoints the agent and clears the hold. It retains history and logs both IDs in StandingFreshSelected, without required reason, recovery revision or supersession link. Commit precedes launch (`Services/AgentControlService.cs:564–615,775–789,853–856,877–891,942–969,1006–1019`, `server/Application/Dtos/AgentDtos.cs:446–492`). Manual Start can spawn pending card work. The assignment check gates selected history and supervised Fresh (lines 329–358,686–688).
- `POST /api/sessions/{id}/messages/{messageId}/abandon` requires the operator token and a 1–1,000 character reason. It atomically cancels and audits, preserving the null verdict. It cannot recall input. Pending cancellation is separate (`server/Api/Endpoints/SessionEndpoints.cs:218–228`, `Services/SessionMessageQueueService.Abandon.cs:16–65`, `docs/antiphon-api.md:508–523`).

### Workspace admission is already repaired

[CARD-2680, lines 7–20](2026-12-23-card-2680-standing-agent-launch-is-refused-by-the-retirement-fence-of-an-unrelated-completed-tasks-worktree-school-revision.md) traced a cwd-only match. `GET /api/agent-tasks/f1a2101f-7b95-4f15-ace6-934dc735e827` confirms another session, Succeeded October 27. Cardless launches without worktree ID now consider only session-bound tasks. Real overlaps still refuse (`Services/AgentSessionService.cs:4250–4296`, `Data/AgentSessionStore.cs:422–428`, `Data/WorkspaceReservationJournal.cs:61–68`).

Worktree-retirement POST declares no further use. DELETE revokes that declaration before claim or intent. Neither clears an arbitrary fence. Task tokens have scope limits. Standing session credentials resolve without a parent task. Runner retention execute explicitly requires the operator (`server/Api/Endpoints/AgentTaskEndpoints.cs:30–32,193–196,253–278,693–701`, `Services/AgentTaskService.cs:245–253`, `Services/TaskWorktreeRetirementService.cs:100–119,275–305,773–780`). Completion can deliberately leave a historical fence (`Services/WorkspaceUseAdmission.cs:57–60`). No reservation ID or release receipt was established. This unrelated case needs no release.

## C · Native history

Launch `CLAUDE_CONFIG_DIR` wins over runner environment then the runner user’s `.claude`. The card identifies `%USERPROFILE%\.claude\projects\C--src-school-revision\d1880154-dd37-45d7-a705-a0ccbf4d8b03.jsonl`. Encoded cwd is a hint. Claude can choose another UUID, so discovery needs ownership evidence (`src/Antiphon.SessionRunner.Abstractions/NativeSessionHomes.cs:64–77`, `Runner/TranscriptTailer.cs:14–26,773–822,1134–1140`).

The runner stores path and binding method in a sidecar and prunes unknown sessions’ sidecars after 14 days (`Runner/SessionRunnerRuntime.RunnerSession.cs:722–745,1082–1090,1591–1606`, `Runner/TranscriptSidecar.cs:161–172`, `Runner/SessionRunnerRuntime.cs:1804–1830`). DB retention targets normalized rows. Normalization skips records and truncates tool data (`Data/DataRetentionStore.cs:141–153`, `src/Antiphon.SessionRunner.Abstractions/TranscriptNormalizer.cs:49–84`). Neither cleanup deletes native JSONL. Native range reads require task and attempt ownership (`Runner/NativeTranscriptRanges.cs:17–32`).

Herdr checks the UUID at resume and distinguishes thrown I/O errors (`src/Antiphon.SessionRunner.Herdr/NativeResumeGuard.cs:61–83`). Here all three `/api/agents/{id}/sessions?take=25` rows were Stamped and eligible, including the failed target. Eligibility checks ownership, compatibility and activity (`Services/AgentControlService.cs:1095–1109`, `Services/StandingSessionOwnership.cs:12–45`). I found no standing-agent startup or heartbeat inventory or whole-file backup and restore command.

**Inference.** Entry 1680 was TurnEnd on October 27 at 05:11 UTC, 57 days before retry. [Claude Code cleanup](https://code.claude.com/docs/en/settings-reference#cleanupperioddays) defaults to 30 days with background removal after startup for ordinary CLI sessions. That fits December but November 11 was only 15 days later. Transcript time cannot establish file age. Exit 1, disk absence and no backup are card evidence only. Desktop binding, effective home, settings, CLI version, deletion logs and backup inventory were unavailable. A changed home, different binding or external cleanup remains possible.

## D · Scope of the desktop activation

- From CARD-2680’s deployed `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`, `git rev-list --count` gives **435** commits through fix `57052eadbd9ff55a99efa608947a87915aea3ea4`, **439** through the observed build. The fix’s three server files were identical on the prior build and fix parent. This supports textual portability only. `git diff --name-status` shows two added migrations outside the fix, `20261221164917_AddReviewFindingEventSyncFailure` and `20261221191001_AddWorkspaceDiskAlertStates`. DB application and snapshot unverified.
- `git ls-remote` placed `rc/2026-12-23` at `95bba0b43df923f75d8920bf5df1f9eb0e8c66f5`, 412 commits beyond the old build and 27 behind the observed one. Policy covers reviewed rc picks with prerequisite checks. A different base needs a release-owner decision. Startup-path changes add Windows proof and restore rehearsal (`docs/orchestration-loop.md:712–718`, `docs/release-gates.md:618–634,657–681,957–964`).
- `deploy-local --report` compares EF history. Startup applies migrations. `postgres-snapshot` supports target-specific verification and a scratch drill. Server2 uses its own context and plain mode (`docs/apphost-runbook.md:178–191`, `docs/database-migrations.md:40`, `scripts/lib/Antiphon.Nightly/PostgresSnapshotRun.cs:34–52,443–467,590–605,629–640`).
- `restart-apphost --expected-server-sha` checks canonical HEAD. It cannot select a commit. Controls include clear lands and locks, independent shell, exit 0, health, exact version, capability and feature checks, and reviewed forward revert for attributable startup failure (`scripts/lib/Antiphon.Nightly/AppHostRestart.cs:120–126,252–276`, `docs/orchestration-loop.md:40–51`, `docs/apphost-runbook.md:111–123,209–213,304–321,458–484`). No combined script or rehearsal receipt found.

## E · Runbook coverage

Only `docs/incident-runbook-server2-dispatch.md:1–5,200–211` matches the runbook glob. The reasons come from `server/Domain/Enums/RestartFailureKind.cs:11–19`.

| Hold | Existing distinction |
|---|---|
| NativeSessionMissing | Retry needs native history. Switching to owned history or Fresh faces the queue veto. |
| TargetMissing | The pointer or session row is absent. Explicit history selection uses a known owned ID. |
| TargetIncompatible | Kind, cwd or activity prevents reuse. Retry depends on compatibility. |
| OwnershipUnproven | A name or cwd cannot transfer history. Ownership proof is required for selection and moving pending input. |
| RepeatedResumeFailure | Inspect failed generations before retry. The hold alone does not establish lost history. |
| AutomaticFreshRefused | Reservation failed before commit. Inspect source messages, execution and card work, and ownership. |

These distinctions span `Services/AgentControlService.cs:1127–1162`, `Services/AgentSupervisorService.cs:588–605,820–828`, `docs/ops-http.md:677–701,890–909` and `docs/antiphon-api.md:508–523`. No single incident guide ties them to blockers, authority and verification after acceptance.

## Not done, noted

Prioritize separate cards in order — **A** highlight holds and route a recovery alert, **E** consolidate triage, **B** audit orchestrator recovery and supersession while keeping abandonment and destructive releases operator-only, **C** check the runner’s verified path and privately export or restore its file, **D** rehearse one-fix activation with a snapshot.
