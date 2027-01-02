# Inspecting agents, boards and live sessions over HTTP

CARD-0667 S4b changes only the **orphan sweep** release contract described below:
`POST /api/session-runners/{runnerId}/slots/release-orphans` retains operator authentication
and its required reason, but uses conditional discovery instead of force release. Its response
adds `candidates`, `deferred` and per-seat `dispositions`; `released` counts confirmed
removals only. The sweep processes at most 32 inventory seats per request. With
`TerminalRunnerSeatRelease:AutomaticEnabled=false` (the shipping default), it is a no-op.
Unsupported peers and uncertain evidence stay deferred. Explicit single-seat operator force
release is unchanged. The existing slot job separately recovers legacy intents and attention,
then performs bounded conditional discovery when enabled; no new scheduler is introduced.

For CARD-0719 quota refusals, inspect the task's `SubscriptionQuotaExceeded` failure
code and Blocked event, its session transcript's API-error class and captured
`apiErrorTimeZoneId`, and the `(kind, modelAlias)` availability hold. Automatic
holds are `AutoDetected`; `ResetAtUtc` is the parsed instant and `DisabledUntil` is
the reset plus two minutes. Old runners omit timezone evidence, so dated reset text
gets an explicitly estimated finite hold. A Manual hold retains its deadline.
Clearing or expiring a hold does not requeue a blocked delegate.

The operator's map of the surface an orchestrator actually reaches for: which agents exist, what
they are running, which boards and cards are open, and what a live session is doing. It is
deliberately short and it is not the route map — [antiphon-api.md](antiphon-api.md) is that, and
`server/Api/Endpoints/*.cs` plus `src/Antiphon.SessionRunner/Program.cs` are the authority over
both. Cards are worked through `scripts/antiphon card` (`server/Bundles/board-api.md` for the raw card
API); nothing here replaces that.

For process logs, Hangfire history, server2 container output, deployment-evidence gaps and
transcript retention, see the authoritative [log-source inventory](logs.md).

Use `GET /api/pipeline-definitions` to list shared stage pipelines and
`scripts/antiphon pipeline-definition` to inspect, clone, revise, or select one for a board or project.
Board and project detail responses expose the effective pipeline and its source.
For desktop Postgres query totals, use the
[pg_stat_statements query and reset commands](logs.md#desktop-postgres-query-statistics).

**Do not grep `MapGet` to find a route.** The one route this page cannot give you is a route this
page says does not exist.

Landing timeline events carry nullable `landingOperationId`, `landingPublication`,
`landingCleanup` and `landingMode` snapshots. `LandingCleanup` updates an existing publication
without counting another one. Legacy events have null snapshots and grant no cleanup authority.

## Two processes, two prefixes

Mixing them is how sessions get 404s that look like a broken server.

| Process | Base | Prefix |
|---|---|---|
| Antiphon server (Aspire) | `http://localhost:17202` | `/api/...` |
| Session-runner (production) | `http://localhost:17204` | `/sessions/...` — **no `/api`** |

Simple mode serves the server on `17281`; an E2E run owns its own **random** runner port, never
17204. Resolve the base the way the scripts do — `$env:ANTIPHON_API`, falling back to
`http://localhost:17202` — and send `$env:ANTIPHON_TASK_TOKEN` as the `X-Antiphon-Task-Token`
header when it is set. Inside a running agent session both are already in the environment.

Absence evidence (CARD-1153) is runner-only:
POST /sessions/{id}/absence-evidence/prepare and POST /sessions/{id}/absence-evidence are runner routes without /api; ordinary session and transcript GETs still return 404 for a never-created ID.
Both POSTs are signed with the key in [agent-credentials.md](agent-credentials.md#runner-absence-evidence-key-card-1153).
Whether a runner offers them is the `sessionAbsenceEvidenceV1` feature on its `GET /capabilities`.
The hold rule is in [session-runtime-invariants.md](session-runtime-invariants.md); the route map
is in [antiphon-api.md](antiphon-api.md#4-the-session-runners-own-api-internal).

### ChatGPT / Codex as an external orchestrator (CARD-0398)

Run `scripts/antiphon delegate create --capability <name> …` from the approved checkout. The named Delegation Capability authenticates a caller without a session token. Do not read capability files, dump the environment for tokens or edit `Delegation:AllowedRoots`. Reports land on the bound card. Poll `scripts/antiphon delegate status <id>` or the card thread.

The operator issues the capability on Windows with `scripts\antiphon.cmd capability issue --name <n> --roots <checkout>`, the successor to `capability.ps1`. Issue, rotate and revoke read the owner-only operator credential file for the server at `ANTIPHON_API`. Set `ANTIPHON_OPERATOR_TOKEN_FILE` to an absolute local path to override its location. The credential must be a private regular file with one link and at most 4 KiB. The default is `%LOCALAPPDATA%\Antiphon\operator-token` on Windows and `$XDG_DATA_HOME/antiphon/operator-token` on Unix, with `~/.local/share` as the fallback data directory. List and grant lookups send no credential. Use the current copy from the server under the [operator credential custody procedure](agent-credentials.md#operator-token-card-0653-card-0658).

Issue takes absolute roots on the server and displays the submitted paths after the response matches their normalized values. Issue and rotate store the bearer in a Windows CurrentUser DPAPI blob and print the capability name and destination path. Use the stored name's exact spelling for `delegate --capability`. The CLI refuses to write a destination whose name differs from an installed blob only by case. Issue and rotate share a lock per destination through publication. Rotation by name takes that lock before looking up the grant. Issue and rotate refuse before making a request on Unix.

For an active grant, revoke confirms success with a credential-free GET by grant ID after the POST. The GET must show the same grant as revoked. If confirmation fails, run `capability list` to check the grant's state before retrying. An already revoked grant can retain its historical revocation timestamp. If response validation or the local DPAPI write fails after an issue or rotation, inspect the grant with `capability list`, then explicitly rotate or revoke it to recover. Update the CLI and install the current operator credential file before activating the server change.

`--orchestrator --kind Codex` stays 422. Codex remote control stays `409 remote_control_refused`. Exhausted quota returns `409 subscription_quota_low`.

### Claude held

During a Claude-wide hold, pass `--kind Codex` or `--kind Grok` explicitly for Worker or stage work. Omitting the kind selects `ClaudeCode` and returns `409 model_disabled`. Orchestrators require ClaudeCode. A named Codex AlwaysOn session can also delegate through its session token (`MayDelegate`) via `POST /api/sessions/{id}/messages`. Neither path changes `Delegation:AllowedRoots`.

## The jobs you have

CARD-0959 adds nullable `codexCliVersion`, `codexCliVersionCheckedAtUtc`,
`codexCliVersionError` and `codexCliVersionStale` to the existing runner catalogue
and remote status responses. These describe the default installed Codex launcher,
independently of build SHA, capacity and connection liveness. Checked-at is the
completed probe attempt time; reads and heartbeats do not renew it. A successful
observation is fresh through exactly fifteen minutes, a fixed display threshold.
CARD-1031 permits a valid stdout version alongside the fixed `stderr_output` or
`output_truncated` advisory in the legacy `codexCliVersionError` field. These two
advisories permit freshness; skew and malformed fingerprints still override them.
Other errors, or absent/invalid versions or attempt times, remain unknown. Only
complete retained stdout lines count after truncation; stderr never supplies a
version and its raw content is never returned or logged. Nonzero exit and timeout
remain failed observations. Wire members and types are unchanged: an old server
can show the new version/advisory with null freshness until its reader is updated.
Old runners' missing fields still mean unknown. This feeds CARD-1023's observation
data and introduces no compatibility or admission policy.
Stale is null without a valid successful observation. A timestamp more than one
minute in the future reports `clock_skew`; a malformed non-null launcher fingerprint
reports `launcher_mismatch`. Unknown peer error text becomes `probe_unavailable`.
Version and attempt time remain the received observations. Disconnect retains
display evidence while dispatch eligibility follows the existing connection rules.
An accepted registration clears CLI evidence from the previous epoch.

The internal runner `POST /capabilities/codex-cli-version` accepts only executable,
resolution cwd, PATH/PATHEXT and recognized `codex.js` prefix. It has a matching
phone-home operation and performs a bounded, auth-free, version-only probe.
Descriptor strings are limited to 32,768 characters each; invalid inputs return
unknown evidence before process start. Default probes run before registration and
every five minutes. `GET /capabilities` reads memory. Launcher fingerprints stay
on internal capability/probe DTOs and are absent from catalogue/status projections.
There is no new server public probe endpoint. Create, retry, dispatch and warm reuse
stay advisory and start no diagnostic version probes. A cold Codex launch is refused
with HTTP 409 `codex_cli_model_unsupported` when the selected launcher's CLI
observation is fresh and fingerprint-matched and older than the model's catalog floor:
0.169.1 for exactly `gpt-6.2-sol` or `gpt-6.2-astra`, 0.177.3 for exactly
`gpt-6.3-astra` (CARD-2437). Unknown, stale, skewed, unparsable
or non-Codex observations fail open and never refuse. `FailureCode` stays null. The
message names the model, the floor and the observed version.
Existing auth/model/placement rules remain independent. Activate reporting runners
first, then server readers; older runners display unknown without a CLI gate. See the active
[implementation and verification plan](superpowers/plans/2026-10-03-card-0959-runner-codex-version-plan.md).

CARD-1817: the runner's `GET /repository-maintenance` (port 17204, no `/api`) is the last
bounded repository gc pass, null until one finishes. The same payload rides the phone-home
heartbeat onto `GET /api/session-runners/{runnerId}/status` as `repositoryMaintenance`, and
that field is omitted when it is null.

CARD-0415 adds `GET`/`PUT /api/agents/{id}/specialist-routing` and
`POST /api/agents/{id}/specialist-routing/revalidate` for the configured standing Check owner.
`scripts/antiphon specialist-routing inspect|set|revalidate --agent <guid>` uses these shapes and reads a
fresh revision before writes. `set --candidates 'ClaudeCode/High,Codex/Low'` declares ordered pairs;
the first pair must match the actual primary. `set --disable` retains an existing list.
These endpoints expose declared pairs, retained candidate readiness/refusal reasons and durable
logical health. Reconciliation creates separate typed Claude alternate seats. Revalidate rotates
one bounded qualification authorization; the worker still requires verified CLI capability and
an idle authorized generation before its two semantic probes. A successful write does not mean
ready or activated. The production capability catalog is currently empty and authenticated
acceptance remains pending. Codex rows report PendingDependency CARD-0167. See the
[continuation evidence](investigations/2026-09-09-card-0415-continuation-evidence.md) before claiming
the chain is available. Durable `StandingSpecialistHealth` Attention survives incident pruning;
readiness or qualification alone cannot resolve a real-service outage.

Registered `X-Antiphon-Caller` labels (CARD-2004). The header is trimmed and lowercased before the match. Any other value is not a label, and the raw header is not stored, logged, or returned. The same list is `AgentTaskGetPollMetrics.RegisteredLabels`.

| Header | Stored label |
|---|---|
| `delegate.ps1` | `delegate.ps1` |
| `status-snapshot.ps1` | `status-snapshot.ps1` |
| `checkpoint-task.ps1` | `checkpoint-task.ps1` |
| `card.ps1` | `card.ps1` |
| `board-watch` | `board-watch` |
| `useAgentTask` | `useagenttask` |

The `delegate`, `status-snapshot`, `checkpoint-task` and `card` commands (`scripts/antiphon delegate`, `scripts/antiphon status-snapshot`, `scripts/antiphon checkpoint-task` and `scripts/antiphon card`, which kept the `delegate.ps1`, `status-snapshot.ps1`, `checkpoint-task.ps1` and `card.ps1` labels of the scripts they replaced) send their row on every server call. `Antiphon.Nightly.AntiphonCaller` refuses any other value and does not copy it into the header or the error. `board-watch` is registered and has no script. The client `useAgentTask` drawer does not send the header.

| Need | Method | Path |
|---|---|---|
| Unarchived agents, including workers marked for review | GET | `/api/agents` |
| Every agent, with its live session | GET | `/api/agents?includeArchived=true` (archived workers have a non-null `workerArchivedAt`) |
| The agents the list pages show (CARD-2932) | GET | `/api/agents?hideStoppedWorkers=true` — even with `includeArchived=true`, leaves out stopped task workers (stopped pool delegates, the per-task `task-…` agents); everything else as `/api/agents` |
| Session-state cache/process diagnostics (CARD-0701) | GET | `/api/diagnostics/session-state` - cache hits/loads/faults/evictions/pressure, ingest calls and committed rows, tagged EF read-attempt counters, process CPU/memory/GC, live/unknown counts, resolved driver/provider versions and sanitized pool flags. `promptSpan` adds the prompt-span outcome counters (bypass, cold, hit, tail, full read after a failed proof, too large to store) and the prompt-cache entry and character counts (CARD-1987). Metadata only; does not pull transcripts. |
| Database rate (CARD-1987) | GET | `/api/diagnostics/db-rate?minutes=60` - `minutes` is 1-1440, default 60; out of range is 400. Rollups for 1/5/15/60 minutes, the per-minute series, top statements, per-tag rates, gap reasons, in-process command rates, sampled call sites, and transaction rates. No SQL text. `available` is false, with `unavailableReason`, while `pg_stat_statements` is not installed (GitHub #83). |
| Agent-task detail polls (CARD-1972) | GET | `/api/diagnostics/agent-task-polls` counts `GET /api/agent-tasks/{id}` since this process started. A caller may send `X-Antiphon-Caller` only when the trimmed, lowercased value is one of the registered labels in the table above. Any other header is not a label, and the raw header is not stored, logged, or returned. With no registered header, a task token already resolved on that request counts as `kind:<AgentKind>`, a capability token as `capability:<name>` when that stored name is an ASCII letter plus up to 63 letters, digits, `.`, `_` or `-` (not a guid, not 32 or more hex characters, and not the word `unknown`) or else `capability`, and a session token with no task as `session`. Anything left is `unknown`. `kind:*`, `session`, and bare `capability` have their own slots and are not displaced. Named capability labels, and registered header labels, each stop at 64; a further new label increments `overflow` and is not stored. The body is `startedAt`, `total`, `unknown`, `overflow`, and `callers` (`label`, `count`), highest count first. No token, task id, or SQL. `GET /api/agent-tasks` (the list) is a different route and is not counted. |
| One agent | GET | `/api/agents/{id:guid}` |
| Runner catalogue (CARD-0710, CARD-0727) | GET | `/api/session-runners` lists desktop plus every configured `PhoneHomeRunner:Runners` entry (production: `server2` and `server2-temp`, the same values and the same phone-home secret): platform, availability, capacity and occupancy. One entry's failure does not drop the others. Available rows may include `herdr` with the last validated server's `version`, `protocol`, `observedAtUtc` and `profile` (verification, close replay, optional capabilities and learned unsupported methods). Pipeline runners share this observation. The time records the ping, even when a later method failure updates the profile. Absence means unknown. The desktop row keeps its last good capabilities after a probe that times out, is throttled or hits an open circuit, for up to `PhoneHomeRunner:DesktopCapabilitiesGraceSeconds` (default 180, `0` turns it off), and `platformObservedAt` then shows when that answer was read; a refused connection, an HTTP error or a bad body makes the row stale at once (CARD-1424). An id that is not in the map is 404. |
| Hosts list (CARD-0718) | GET | `/api/hosts/stats` lists desktop and configured runners with their latest sample, 1/5/15/30-minute rollups, Antiphon counts, and `live` / `stale` / `offline` / `unsupported` state. `stale` keeps the last values; unknown values stay null, never zero. The Hosts page subscribes to `HostStatsUpdated` in SignalR group `hosts`. |
| Host budgets (CARD-0654) | GET / PUT | `GET /api/hosts` lists local and configured runner limits, occupancy, availability, revision and last reason. `PUT /api/hosts/{hostId}/budget` takes `{ "maxInFlight": 3, "reason": "reserve capacity" }`; null clears the override, 0 drains new dispatch, and the permitted range is 0–512. An unknown host is 404. Lowering a budget holds new work; it does not stop running sessions. Budget writes are operator actions; an orchestrator reads the limits and does not change them on its own initiative. `GET /api/hosts/{hostId}/occupancy-samples?from=&to=&limit=` is the read-only occupancy audit for that host (CARD-1079): newest first, default window the last 24 hours, `limit` defaults to 500 and caps at 2000. An unknown host is 404. There is no write route. |
| Runner capacity (CARD-0654) | GET / PUT | `/api/session-runners/{runnerId}/capacity` shows the runner's declared capacity, that runner's server bound, effective budget and occupancy. PUT takes `{ "capacity": 6, "reason": "operator adjustment" }`, pushes the value to a live runner, and returns 409 when the runner is unavailable or cannot apply it. The runner persists a successful change across restarts. A timed-out push records a Warning incident; if a later heartbeat reports the applied value, reconciliation records an Info incident for the capacity change. |
| Host series (CARD-0718) | GET | `/api/hosts/{hostId}/stats/series?metric=cpu&window=30m` returns runner-memory points; `metric` is `cpu`, `load`, or `memory`, and `window` is `1m`, `5m`, `15m`, or `30m`. Unknown host is 404; bad metric/window is 400; unavailable runner is 409. Tasks are a current count, not a series metric. |
| Runner defaults (CARD-0710) | GET / PUT | `/api/runner-defaults` is the live global and per-kind host preference. `Delegation:DefaultRunnerId` is import-only after revision 1. PUT needs the current `expectedRevision`, a complete `kindDefaults` array, a reason, and `provenance: Human`. |
| Role policy (CARD-0097) | GET | `/api/role-policy` lists each routable role's RolePolicy entry, its active stage-wide pin (`stagePin`) and `effective`: a projection of that pin's first candidate filled from the policy (`effective.source` `pin`), or of the policy (`rolePolicy`). The next-create UI also reads complexity cells, composes pins before choosing a route, and distinguishes single-target refusals from walked-list exhaustion. A Required forbid-only pin with one default-row candidate also uses refusal checks (C1250 V17 D1; V21); it does not promise a Blocked task. Unobserved floor, alias and availability facts stay unknown; availableNow includes quota. Card-origin or possible title-bound modal creates show unknown with no target badge (C1250 V22/V23). Identifier boundaries are exact for ASCII neighbours; a non-ASCII neighbour counts as a possible boundary because browser and server Unicode tables can differ (V22 Unicode drift and ASCII controls). Bare #N in goal prose does not bind. Settings assumes no card. The modal admission note discloses the server dependency (V24). For create-time routing see **The matrix governs an ordinary Worker dispatch; a pin is the exception** in [orchestration-loop.md](orchestration-loop.md#2-tiers). See the CARD-1250 parity tests and limits in [orchestration-loop.md](orchestration-loop.md). |
| Orchestrator instructions (CARD-0822) | GET | `GET /api/orchestrator-instructions` returns `text/markdown`, the same body as the generated file. `ETag` and `X-Antiphon-Instructions-Version` are the content version. `Enabled=false` is 404 `orchestrator_instructions_disabled`. |
| Refresh orchestrator instructions (CARD-0822) | POST | `POST /api/orchestrator-instructions/refresh` requires `X-Antiphon-Operator-Token` (403 `operator_token_required` otherwise) and returns `{ "version" }`. |
| Task retention archives (CARD-2896 S4) | GET / POST | Operator token only. `GET /api/operator/task-retention/archives?root=&limit=` lists the archives of removed task trees, newest first (ids, times, counts, sizes; no row content). `POST /api/operator/task-retention/restore` takes `{ rootTaskId, archiveId?, dryRun (default true), again, restoredBy }` and answers a status (`Restored`, `WouldRestore`, or the refusal), the rows per table and the dropped columns. `POST /api/operator/task-retention/archives/prune` takes `{ execute }` (default false: lists only; refused while the mode is Off). `scripts/antiphon task-retention list|restore|prune-archives`; operator page [task-retention.md](task-retention.md). |
| Keep-six (CARD-1320) | GET / PUT / POST / DELETE | `GET /api/orchestrators/keep-six` lists each standing orchestrator. A missing row is off, target 6, revision 0, and writes nothing. `PUT /api/orchestrators/{agentId}/keep-six` takes `{ expectedRevision, enabled, target, reason, provenance }` with provenance `Human`. `POST /api/orchestrators/{agentId}/keep-six/hold` takes `{ reason, until }` (until is in the future and at most 7 days ahead) and `DELETE /api/orchestrators/{agentId}/keep-six/hold` clears it. `POST /api/orchestrators/{agentId}/keep-six/ack` records the acknowledgement, cancels the outstanding pending reminder and starts its quiet interval. Hold and ack accept a Human write or this orchestrator's `X-Antiphon-Task-Token`; another agent's token is 403. The server reminds only and does not dispatch. `scripts/antiphon keep-six` (`scripts\antiphon.cmd keep-six` on Windows) reads the list, declares a hold (`--hold --agent <id> --reason <text> --until <time>`), clears a hold (`--clear-hold`), and acknowledges (`--ack`). |
| Claude caller wake | POST | `/api/orchestrators/{agentId}/caller-wake?conversationId=<uuid>&generation=<UTC launch time>` with the caller’s own `X-Antiphon-Task-Token` returns `reportTaskIds`, `unlistedReportCount`, `shortfall` and `idle`. `reportTaskIds` lists at most the 16 oldest unread reports settled within the last 7 days (CARD-2382); `unlistedReportCount` counts every other unread report for this caller, older ones included, and is non-zero only on a response that lists at least one id. Older reports stay owed and stay in the attention feed. Only a status read that carries this session's task credential records the receipt; an unauthenticated fetch does not clear a report. The SessionStart and Stop hooks use the Claude conversation UUID and accepted process start time. A mismatched binding gets 403. A busy or unobserved turn gets an empty response with `idle: false` and retains its next claim. Use the attention feed for passive inspection. |
| Drain a runner (CARD-0727) | POST | `/api/session-runners/{runnerId}/drain` takes `{ "reason", "redirectTo"?, "retireWhenIdle"? }` and `POST /api/session-runners/{runnerId}/drain/clear` takes `{ "reason" }`. Both require `X-Antiphon-Operator-Token` (403 `operator_token_required` otherwise). The token file is the same owner-only file as the seat routes; `scripts\antiphon.cmd runner-drain status\|drain\|clear` reads it and never prints it. `status` is `GET /api/session-runners/{runnerId}/status`. A response that is not HTTP 200, including 404, is not eligible. Drain is durable and mirrored into the directory. New work is 503 `phone_home_runner_draining` (or `phone_home_runner_retired` once `retiredAt` is set) while session calls on that runner keep using `Resolve`. An unknown, disabled, desktop, self, or draining/retired redirect is 409 `phone_home_redirect_invalid`. Status adds `acceptingNewWork` (false while draining or retired even when `dispatchEligible` is true), `draining`, `drainedAt`, `drainReason`, `redirectTo`, `retireWhenIdle`, `idleObservedAt`, `retiredAt`, `retireReason`, `sessions` (non-terminal bound rows), `queuedTasks` (queued tasks with no session), and `runnerSessions` (last List count of non-Exited sessions). The catalogue row adds `draining` and `acceptingNewWork`, and `unavailableReason` is `draining` when the runner is eligible and draining. For a runner that is not dispatch-eligible it is `retired`, then `draining`, then `stale` or `unavailable` (CARD-1663); an offline `/api/hosts/stats` row (the Hosts card) shows the same reason. A raised RunnerUnavailable alarm that closes because the runner is retired or draining tells its notified callers `[runner <id> retired]` or `[runner <id> draining]`, not `recovered`. A reachable draining runner is described as not accepting new work, and a reachable retired runner as retired and taking no new work, rather than not dispatch-eligible (CARD-1671). A draining runner is excluded only while its drain is at most `Alarms:RunnerDrainMaxMinutes` (30 default) old (CARD-1666): past that, or with no recorded `drainedAt`, an offline draining runner raises RunnerUnavailable again: the alarm loop wakes one second past the bound (CARD-1671), so its outage episode opens then and raises once `Alarms:RunnerGraceSeconds` has passed since it went down (at the bound when it went down more than the grace earlier), and the caller note says the drain overran. A retired runner stays excluded without a bound. After drain/clear, status shows `draining: false` and `drainReason` holds the clear reason. The retire route is not in this round. |
| Phone-home runner status (CARD-0490, CARD-0604, CARD-0679, CARD-0729) | GET | `/api/session-runners/{runnerId}/status` — `available`, `dispatchEligible`, `runnerStoreId`, `platform`, `buildVersion`. `available` alone is not enough to dispatch; wait for `dispatchEligible`. A configured runner that has not connected (production `server2-temp` between upgrades) is **200** with `available: false`, `dispatchEligible: false` and null `runnerStoreId`, `processBootId` and `buildVersion` — that is not another runner's identity. An id that is not in the map, including a typo of a configured id, is **404** with none of those fields, and every script treats that 404 as not eligible (CARD-0729). When not available, `disconnectReason` names why: the recorded end of the last connection (`event_overflow`/`message_too_large` as `phone_home_*` codes, `close_received`, `transport_abort` (the runner connection dropped), `request_aborted` (this host stopping; the runner receives close 1001 `server_stopping`), `superseded`, `receive_fault:<Type>`) or `lease_expired` / `socket_closed`, with `lastDisconnectAtUtc`. `pendingEvents` and `pendingEventBytes` are the live connection's unreleased event backlog; `reconnects` counts connections accepted since the desktop started; `lastCatchUpMs` is the last recovery List latency (null until recorded). Every ended line carries its reason and connection correlation. `WsError` and `SocketError` appear only when a WebSocket exception was captured; socket `none` means that exception has no inner socket error, while cancellation without a captured exception omits both keys (CARD-0996). The matching desktop log lines are the `PhoneHomeLiveConnection` Warning "... ended: <reason> ..." and the 50%/90% pending high-water Warning. |
| Create an agent bound to a runner (CARD-0604, CARD-0727) | POST | `/api/agents` with `runnerId` — only an id in `PhoneHomeRunner:Runners` is admitted (422 otherwise). Its sessions launch in that container. |
| Create a task that runs on a runner (CARD-0604, CARD-0628, CARD-0633) | POST | `/api/agent-tasks` with `runnerId` — Worktree + Grok or Claude Code, no pin/OnAgent/Shared/ReadOnly/SourceLanding (422 otherwise). The desktop worktree stays canonical; the runner gets a mirror. While that mirror is outstanding the task stays Queued and its `Held` detail is one of: `Held: remote workspace preparation is in flight`, `Held: remote workspace preparation for runner '…' failed N time(s) in a row; next attempt not before …`, or `Held: RunnerUnavailable: runner '…' is not dispatch-eligible`. A task whose mirror is recorded launches without the repository mutation lease (CARD-0672 D-1): a runner session never writes the desktop checkout, so its launch waits for no land. Only the first crossing (the desktop worktree cut) and repair, SourceLanding and Interim claims still take the lease. A re-arm whose desktop worktree is already cut, whose mirror is not recorded, and whose progress baseline is already captured also takes no lease (CARD-1076). The preparer push is `git push origin <branch>` with no `-u`, so the desktop task branch does not track origin. One push runs at a time per repository. The budget key is `Delegation:RemotePrepPushBudgetMinutes` (default 20, floor 1). The child-journal purpose `remote-prep-push` does not fence while that push is live; a dead, reused, or unknown record still names `scripts/antiphon recover-repository-children`. `GET /api/agent-tasks/pipeline` queue reasons include `repositoryLease`, `remotePrep`, `siblingInspection`, and `awaitingDispatch` (CARD-1431). `repositoryLease` is a stint whose dominant class is the repository lease, not the latest sentence. `remotePrep` is a stint whose dominant class is remote preparation. `siblingInspection` is a stint whose dominant class is same-card base inspection, and its heldBy is empty. `awaitingDispatch` covers a row with no earlier reason, including a prepared workspace. When the top totals are equal, the class whose latest interval ends latest wins (CARD-1835). `remotePrep` `heldBy` is `BehindTaskId`, the current push-gate holder while the task waits for its turn (CARD-1093). It is null when that task is pushing or mirroring. |
| Runner provider sign-in (CARD-0628, CARD-0647, CARD-2643) | GET | `/api/session-runners/{runnerId}/provider-auth/{provider}` — `provider` is `claude` or `grok`. A live probe on the runner returning `loggedIn`, `authMethod`, `subscriptionType`, `checkedAtUtc`, `error`. For Grok, `loggedIn=true` allows a launch attempt, including when an expired credential has its own `refresh_token` property. A missing file, an unreadable store (`unreadable`) or only expired credentials without a matching marker (`expired`) returns false. An unconfigured home returns null. The [runner probe](agent-credentials.md) never returns store contents. 409 `phone_home_unavailable` when the runner is not connected, 409 `phone_home_unsupported_operation` for a runner binary older than the probe. |
| Runner seats (CARD-0653) | GET / POST | `/api/session-runners/{runnerId}/slots` lists every session the runner still remembers: `status`, `ageSeconds`, `occupiesCapacity` (live or occupied only; Exited does not count), `orphan`, `custodyBackend`, `custodyExecutionId`. `declaredCapacity` is the runner's registered seat count and `occupied` is how many of the listed sessions count. `POST /api/session-runners/{runnerId}/slots/{sessionId}/release` and `POST /api/session-runners/{runnerId}/slots/release-orphans` take `{ "reason": "..." }` (required) and require the operator token in `X-Antiphon-Operator-Token` (403 `operator_token_required` otherwise, whatever the client address; the public vhost reaches Kestrel as loopback through Caddy and Vite). The token lives in an owner-only file the server creates at startup, `%LOCALAPPDATA%\Antiphon\operator-token` by default (`Operator:TokenPath`, alias `PhoneHomeRunner:OperatorTokenPath`); the `runner-slots` command reads it and never prints it. After the CARD-1744 move the Linux server file is `/state/operator-token` on the production state volume; the desktop file is the operator's copy of that value, placed without display. Each kills the process tree, deletes the runner manifest so a restart does not adopt it, stops a live desktop session row, and writes a `RunnerSlotForceReleased` incident. The desktop audit is saved as an intent before the runner call. A runner refusal marks the intent `failed:<detail>`; a lost answer or failed audit save leaves it `pending:`, and the `antiphon:runner-slot-reconcile` Hangfire job (at startup, then `PhoneHomeRunner:SlotReconcileCron`, default every 2 minutes) finishes it by auditing only, once the runner no longer lists the session. Two kinds of intent carry prior termination authority. Under CARD-0679 D-7, a `pending:kill-generation:<runnerId>:<ticks>` intent, recorded when a failed launch's kill could not reach the runner, is sent as a kill conditional on that generation once the runner resolves (the recovery pump enqueues the job on reconnect); a runner holding another generation marks it `failed:` and nothing is killed. CARD-2083 also retries withheld Linux custody release using the original sealed binding and the runner’s dead-host gate. An intent from an orphan sweep whose seat was claimed since is marked `failed:` instead. An orphan sweep re-reads the current session and open task and skips a seat whose identity changed. An orphan is a remembered session with no live desktop session, or a live one with no owner task (Queued, Dispatched, Working or Blocked), except a warm pooled delegate; a live Blocked child is not an orphan. Each slot carries `openTaskId` (the owner) and `park` (null, or the owner's current-attempt `parkId`, `state`, `reasonCode`, `releaseId`, `syncState`; display-only, never release authority) (CARD-1124). `scripts\antiphon.cmd runner-slots list|release|release-orphans`. An occupying `orphan=true` slot is a `SlotOrphan` attention row. |
| Operator shutdown (CARD-0716) | POST | `/api/operator/shutdown` requires `X-Antiphon-Operator-Token` (403 `operator_token_required` otherwise, whatever the client address). Body `{ "reason": "restart-apphost" }` is optional and at most 200 characters. 202 `{ "accepted": true, "pid", "drainSeconds", "startingLaunches" }`. The route drains in-flight launches for `Operator:ShutdownDrainSeconds` (default 10; 0 skips the wait), writes one Warning task event for each Starting session that has a Dispatched task, then stops the host. `GET /api/version` advertises `operator-shutdown-v1`. The `restart-apphost` command (`scripts/antiphon restart-apphost`) is the caller. |
| Operator dashboard (CARD-0658) | POST / GET | `/hangfire` needs the operator token, whatever the client address: the `X-Antiphon-Operator-Token` header, or the `antiphon-operator-dashboard` cookie. `POST /api/operator/dashboard-sessions` (header required; 403 `operator_token_required` otherwise) answers `{ "loginPath", "expiresAt" }`, a one-time link valid for two minutes. `GET /api/operator/dashboard-login?nonce=` redeems it once, sets the 12-hour `HttpOnly`, `SameSite=Strict`, `Path=/hangfire` cookie and answers 302 to `/hangfire`; an unknown, expired or redeemed nonce is 403 `operator_login_invalid` with no cookie. `scripts\antiphon.cmd hangfire-dashboard` does both and opens the browser without printing the token or the link. |
| Recover AlwaysOn Herdr seats (GitHub #188) | POST | `/api/operator/always-on/recover` requires `X-Antiphon-Operator-Token`. Body `{ "dryRun": false, "resetHerdrFailureHold": true }` is optional. 200 `{ at, dryRun, seats: [{ agentId, agentName, priorSessionId, outcome, detail }] }`: each AlwaysOn Herdr seat is left alone (`running`, `starting`, `suspended`, `held-continuity`, `no-prior-session`), held as NativeSessionMissing, or resumed with its prior session id (`resumed`, or `refused` with the 409 code; never a fresh start, never a kill). `scripts/antiphon recover-always-on` checks the restart lock and `/health` first. See [herdr-sessions.md](herdr-sessions.md#recovery-after-a-server-outage-github-188). |
| Start / stop an agent | POST | `/api/agents/{id}/start`, `/api/agents/{id}/stop` — named herdr pin (`herdrTabLabel`) 409s occupancy **before** enqueue; a later runner 409 is an async Failed row. |
| Runner named-tab preflight | POST | `:17204/herdr/placement/check` `{ sessionId, herdr }` — read-only; 200 `create`/`relaunch`/`adopt` or 409 with the launch codes. |
| Inspect one leftover Herdr pane | POST | `/api/herdr/pane-disposals/preview` `{ paneId, expectedSessionId?, expectedNativeSessionId? }`; one exact pane and at least one full UUID. Two-minute, single-consumer preview with sanitized ownership/process evidence; standing owner must be stopped. |
| Explicitly dispose a reviewed pane | POST | `/api/herdr/pane-disposals` `{ operationId, previewId, reason }`; 200 Closed/AlreadyAbsent, 409 refusal, 503 unavailable/Unknown. Best-effort fresh Antiphon checks precede unconditional `pane.close`; external changes after that check can race close. Read status after uncertainty; never replay destruction. |
| Read disposal receipt | GET | `/api/herdr/pane-disposals/{operationId}`; no session row required. Runner equivalents use `/herdr/pane-disposals`. `scripts\antiphon.cmd herdr-pane inspect\|dispose\|status` uses server routes; dispose is dry-run unless `--execute`. |
| Manually refresh an agent's policy (CARD-0334) | POST | `/api/agents/{id}/refresh-policy` (`{ force?: bool }`) — idle-gated like the sweep: kill+resume, or a `Notify`-lane message, without suspending supervision. `force` skips only the idle-minutes floor and the cooldown; a working session is always 409 `session_working`, and a Codex/unbound-transcript agent is 409 `not_resumable`. Returns `{ refreshed, notified, agent }`; a Notify-lane 200 is `refreshed: false, notified: true`. |
| Delete an agent | DELETE | `/api/agents/{id}` |
| Boards | GET | `/api/boards` (`?includeArchived=true`) |
| One board | GET | `/api/boards/{id}` (`?view=summary`, `?includeArchived=`) |
| A board's columns, name to id | GET | `/api/boards/{id}/columns` |
| Card-file policy and cleanup state | GET | `/api/boards/{id}/card-files/status` |
| Explicit card-file policy update | PUT | `/api/boards/{id}/card-files/settings` (both policy and expected-policy booleans) |
| Reconcile permitted card files and revoked exports | POST | `/api/boards/{id}/card-files/sync` (`?dryRun=true`; HTTP 200 may describe a refusal) |
| A board's cards | GET | `/api/cards?boardId={guid}&limit=&pageToken=&includeArchived=` — bounded, resumable summary pages; `scripts/antiphon card list --board <name> --json` exhausts them |
| Search cards | GET | `/api/cards/search?q={literal}&boardId=&status=&limit=&pageToken=&includeArchived=` — all-board search if unscoped; `scripts/antiphon card search '<phrase>' --board <name> --all` exhausts pages |
| One card | GET | `/api/cards/{id}` — `CARD-0296` resolves; prefer `scripts/antiphon card get` |
| Card relationships (CARD-0100) | GET / POST | `/api/cards/{id}/relationships` reads `{ blockedBy, blocks }`; POST adds a blocker with `{ concurrencyToken, kind: "BlockedBy", relatedCard, relatedBoardId?, reason?, createdBy? }` and returns 201 with the relationship and rotated `cardConcurrencyToken`. |
| Remove card relationship (CARD-0100) | POST | `/api/cards/{id}/relationships/{relationshipId}/remove` takes `{ concurrencyToken, reason?, removedBy? }` and returns the updated card. |
| Move a card | PATCH | `/api/cards/{id}` `{ boardColumnId, concurrencyToken, reason?, spawn?, movedBy? }`. A move into a terminal column returns `taskSettlement` (`canceled` and `leftOpen` short ids) when it settled or left a bound task; the property is omitted when there was nothing to settle (CARD-0738). `scripts/antiphon card move` / `close` print `tasks canceled` and `tasks still working` lines from it. |
| Queue a card diagnosis (CARD-0352) | POST | `/api/cards/{id}/diagnose` — 202 `{ queued: true }`; `scripts/antiphon card diagnose CARD-nnnn` (`--no-wait` skips the 120 s poll). 409 `diagnose_disabled` when the seat is off. Shipped `DiagnoseLabelMode` is **Shadow** (ledger only) until flipped to Apply. |
| Diagnoses ledger / stats | GET | `/api/diagnoses?cardId=` (newest first), `/api/diagnoses/stats?since=` |
| Distillations ledger / stats (CARD-0330) | GET | `/api/distillations?since=&outcome=&feedback=&limit=`, `/api/distillations/stats?since=` — `scripts/antiphon distiller --stats` / `--list [--flagged]` (`--since 7d`) |
| Distillation feedback (CARD-0330) | POST | `/api/agent-tasks/{id}/distillation/feedback` `{ verdict: Good\|Lost\|Noisy, note? }` — 409 if the task has no distillation. `scripts/antiphon delegate flag <id> --verdict Lost\|Noisy\|Good [--note]` |
| Home Tasks rail (cards + unbound delegations) | GET | `/api/home/tasks` |
| Watch delegate status (CARD-2275) | GET | `/api/agent-tasks/{id}/watch` accepts a full or 8-character task ID. Use authenticated viewer credentials or a valid `X-Antiphon-Task-Token` under the instance sign-in policy. A task or session token can only watch children of its parent task or session. `verdictAttempt` binds the available handoff and classification to `summary.attempt`. Watching leaves the parent's report digest and receipt untouched. Use `scripts/antiphon delegate status <id>` to read the report. |
| What needs a human (fleet-global) | GET | `/api/attention` — fleet-global across every board; there is no board filter. Optional `?minSeverity=` (CARD-1085) is omitted for the unfiltered feed. Info, Warning, Error, and Critical match case-insensitively and return only rows at or above that floor. Empty, whitespace, numeric, and unknown values are 400 problem+json (`bad_request`). `kindCounts` counts every kind before the floor. `LandOutcomeUnconfirmed` is the newest unconfirmed receipt per task, evidence prefixed `receipts=N` (an unconfirmed receipt stays until it confirms). `LandLegacyUnverified` is one row per task. A historical receipt (`Landed`, `AlreadyPresent`, `LandedWithResidue`, or `LandingCleanup`, no land request) is omitted when that newest event's notification is confirmed, when `ReplyTo` is None, or when the task is Succeeded or Canceled and that newest receipt event's `At` is at least 24h before the read (`At` is the event time, not `CompletedAt`). An unresolved `LandRefused` never ages out, at any task status. `ReplyTo` None omits it. The row's representative is the refusal when both groups are eligible, and it is the `LandRefused` event when the refusal is the only eligible group. When both groups are eligible, the other events are evidence lines: the receipts sentence, then up to three newest other events, then `N more` when more remain. The refusal is resolved when its own notification is confirmed, a later outcome receipt for that task is confirmed, or a later event records publication Landed or AlreadyPresent. `RecentCriticalIncident` stays one row per agent and kind; evidence shows up to three newest messages, then `N more` when more remain. `DispatchHeld` (CARD-0535) is a queued dispatcher hold past `Delegation:DispatchHeldWarningSeconds`; `ConditionKey` `dispatch-held:{id:N}`. Its `evidence` ends with the per-class wait ledger for the current queue stint, summed from the task's `Held` rows (CARD-0672 D-3): `leaseWait=Ns; prepWait=Ns; runnerWait=Ns; capWait=Ns; otherWait=Ns; class=<dominant>`, and `holdClass` is that dominant class (`lease`, `remoteprep`, `runner`, `cap`, `scope`, `agent`, `landing`, `routing`, `other`), so land-lease starvation reads apart from runner capacity. The dispatcher's `HeldAged` rows carry the same fields after `occupants=`. `CompactionContinuationStalled` (CARD-0079) is one open Check compaction episode; `ConditionKey` `compaction-continuation:{id:N}`. |
| Runner and journal alarms | GET | `/api/attention` — `RunnerUnavailable` is one raised outage per runner, keyed `runner-unavailable:{runnerId}` after `Alarms:RunnerGraceSeconds` (180 default). `RepositoryChildJournalStale` is one row per fenced Git common directory, keyed `journal-stale:{commonDirectoryKey}`, with each stale record and the manual recovery command in `evidence`. The loop inspects on startup, a fence signal, and every `Alarms:SweepMinutes` (15 default); `Alarms:JournalStaleMinutes` (5 default) sets the stale-record age. `Alarms:RunnerDrainMaxMinutes` (30 default, at most 10080 = 7 days; CARD-1666, CARD-1671) is how long a draining runner that is offline stays excluded from `RunnerUnavailable`; the loop also wakes when a drain passes it. A retired runner is excluded without a bound. `Alarms:Enabled` and `Alarms:JournalEnabled` gate the loop and journal inspection respectively (both default true). Both rows clear when the source state clears. |
| Blocked task attention (CARD-1081) | GET | `/api/attention` adds `BlockedAged` for each non-specialist task from its latest current Blocked or Conflicted event. `Delegation:BlockedWarningMinutes` defaults to 60 and `Delegation:BlockedErrorMinutes` to 360. Both must be positive and Error must exceed Warning. The same `blocked-aged:{taskId:N}:{eventId:N}` key promotes to Error even without a seat. Neither threshold releases a seat or sends a ping. A genuine `BlockedQuestion` stays Critical. |
| Blocked reports (CARD-1081) | GET | `/api/attention` shows `BlockedRunnerSync` (Info, Warning with confirmed occupancy) or `BlockedReportCompleted` (Info). Open the task to inspect the retained result. The origin SHA requires an observation on the owned ref. Unknown occupancy gives no release authority. `/api/agent-tasks/{id}` uses `blocked.kind` values `RunnerSync` and `ReportCompleted` with a summary in `question` and guidance in `context`. Continue returns 409 `not_a_question`. Request a fresh full report only when the recovery instructions call for it and the task can accept input. A completed report waiting on a lease alone needs no reply. |
| Seat occupancy (CARD-1079) | GET | `/api/attention` — three detection-only kinds, phone-home hosts only (the local host is samples, not seat rows). `SeatIdle` (57) is a seat that occupies capacity while its task is not Dispatched or Working, keyed `seat-idle:{runnerId}:{sessionId:N}`, Warning at `Attention:SeatIdleWarningMinutes` (30) and Error at `Attention:SeatIdleErrorMinutes` (180). Evidence `age=` is minutes (`age=30min`). `OccupancyDivergence` (58) is one row per host, keyed `occupancy-divergence:{hostId}`, for `inFlight` minus Dispatched/Working when at least one idle seat is behind that gap, on the same ages. `SlotOrphan` (59) is an immediate Warning for an occupying `orphan=true` slot, keyed `slot-orphan:{runnerId}:{sessionId:N}`. A live Blocked owner is not an orphan; it is a `SeatIdle` row from the warning age, and seat evidence carries `park=` (`none`, or the park state and reason). `Attention:SeatWatchEnabled` defaults true; false is the rollback (the sampler writes nothing and these three kinds are omitted). Nothing here stops, kills, releases or dispatches. |
| Runner seat release and park sync (CARD-1065) | GET | `/api/attention` — `SessionDisagreement` keyed `runner-seat-release:{releaseId}` while a release is open or its park sync is pending or held. Evidence carries the park id, sync state, source SHA and reason, and omits report and answer text. Task detail `parkSync` is set when that attempt's sync state is not `NotRequired`. `BlockedTaskParking:Enabled` defaults to false and `ReclaimExisting` defaults to false. `ReclaimIntervalSeconds` defaults to 120. ReclaimHeldBackoffSeconds defaults to 600. `TerminalRunnerSeatRelease:AutomaticEnabled` defaults to false. New publication and Blocked release require Enabled plus automatic release. Legacy discovery additionally requires ReclaimExisting. Disabling does not delete a publication receipt. Nothing here stops a Working session. |
| Settlement sync debt (CARD-1082) | GET | `/api/agent-tasks/{id}` exposes syncDebt (id, state, sourceSha, confirmedSha, reasonCode, attempts, nextAttemptAt, sourceReadyAt) for the current attempt's debt row. Pending is never Confirmed. progressEvidence.remoteSync.state Pending with no syncDebt is the progress-blocked case for a correlated report: the progress read, not the lease, blocked the task; repair what the handoff names, then reply. Lease contention alone never leaves Pending evidence of a correlated complete report without a debt row (CARD-1802). Bind-refusal recovery has no correlated report, so its lease-contention result stays Blocked on runner_sync_lease_busy with no debt row, and its handoff asks for the correlated completion report that settles it (CARD-1805). GET /api/attention adds SessionDisagreement keyed settlement-sync-debt: for Held debt and for Pending debt older than the threshold. The stale headline is desktop sync still pending (lease contention). Delegation:RunnerSyncDebtOnSettlement defaults to true. The debt-creating reasons are runner_sync_lease_busy and workspace_admission_busy (reasonCode names which). With sync debt enabled, a correlated complete report can settle with Pending debt on admission expiry only when the server sees a full tip on the task's own ref that differs from the baseline. The tip must descend from the baseline or await fetch because the repository lease is busy. A Succeeded or Failed settlement with that debt needs no Reply. For a `done` report, check whether admission was still busy. At expiry, a missing, unchanged or unreadable ref leaves an otherwise successful task Blocked on `workspace_admission_busy` without debt. If admission is still busy at expiry, a marked runner Review with an evidence block repairing an active unbound Delegate finding also stays Blocked without debt. Wait for workspace admission to clear, then Reply for a fresh full completion report. Binding that repair, including from stored evidence, requires a successful inspection of a clean mirror at the confirmed reviewed SHA. If desktop sync succeeds despite a refused inspection, the Review can settle with `next=decide` and the finding stays unbound. The succeeded caller line says synced later. RunnerSyncDebtAttentionMinutes defaults to 30. scripts/antiphon delegate status prints the Pending origin line and a Desktop sync debt line. The existing sweep can supersede a due debt as `settlement_sync_published_on_master` using a matching landing receipt or exact ancestry of the origin/master tracking ref, after ruling out desktop-only changes. An exhausted Held debt can also become Ready on its hourly recheck when the desktop HEAD is the recorded source. Both outcomes clear the attention warning. |
| Delegated work | GET | `/api/agent-tasks?projectId=` — always `{ scope, items, excluded }`. An omitted `projectId`/`boardId` is the whole fleet (`scope` null). `unscoped=exclude|include|only` (default exclude when a scope id is present). Unknown list keys are `400 unknown_query_parameter`. `/summary` takes the same scope. `/pipeline` without a query stays fleet-wide and adds `concurrencyScopes`, `runners` and `runnerDefaults` (CARD-0881). `?projectId=<guid>` and `?unscoped=true` are mutually exclusive; an unknown project is 404 and a bad or conflicting scope is 422. Host summaries stay fleet totals. | 
| Dispatch concurrency (CARD-0505) | GET/PUT | `/api/dispatch-concurrency` and `/api/projects/{projectId}/dispatch-concurrency`, plus `/revisions`. `scripts/antiphon dispatch-concurrency` get/history/set/clear. A PUT replaces one scope and requires `expectedRevision`, `overrides`, and a reason. Clear sends `{}`. A 409 is not retried. UI: Settings → Concurrency, `/settings?tab=concurrency` (`&project=<id>` for one project, `C506 V15 project-deeplink`; CARD-0506, [orchestration-loop.md](orchestration-loop.md#concurrency-settings-tab-card-0506)). |
| Effective dispatch settings (CARD-0881) | GET | `/api/agent-tasks/pipeline?projectId=<guid>` (or `?unscoped=true`) is the one read before dispatch. `concurrencyScopes[0]` is that scope's effective policy with sources (`default` = imported seed, `global`/`project` = runtime overrides) and `occupancy` (`open`, `parallel`, `queued`, `parallelRemaining`, `queuedRemaining` per scope and per role); `hosts[]` carries `effectiveLimit`, `configured`, `declared`, `source` (`budget`/`config`/`runner`), `inFlight` and `remaining` (max(0, effectiveLimit − inFlight), null when unknown); `runners` is the `GET /api/session-runners` body; `runnerDefaults` is the `GET /api/runner-defaults` body (null before the first import). `hosts`, `runners` and `runnerDefaults` are fleet facts on every read. A snapshot, not a reservation: a later create can still 409. |
| Closed-card sweep (CARD-0738) | POST | `/api/agent-tasks/closed-card-sweep` `{ apply?: bool }` — `apply` defaults to false. A preview lists open non-specialist tasks whose card is Done, Canceled, or archived and writes nothing. `apply: true` cancels only unstarted rows created before the close, prefixing the reason `Closed-card sweep: `; started rows and rows created after the close are left open and say why. |
| Settle aged land notes (CARD-0747) | POST | `/api/agent-tasks/land-notifications/expire` `{ apply?: bool, olderThanDays?: int }`: `apply` defaults to false and `olderThanDays` to 7, the minimum (422 below it). The dry run classifies open (`AwaitingReceipt`, `DestinationUnavailable`) notes created at least that long ago and writes nothing. The dry run needs no token. `apply: true` needs the `X-Antiphon-Operator-Token` header: anyone else, a task token included, is **403** `operator_token_required` and nothing is written (CARD-0747 D-1). While `Supervision:DeliveryVerification:LandNoteReceiptExpiryDays` is 0 an apply is **409** `land_note_expiry_disabled` and settles nothing. It settles each terminal one `LegacyUnverified` with `receipt_expired_aged`, canceling a never-typed row first. Terminal means the land request is no longer pending, or for a request-less note the task is Succeeded, Failed or Canceled. Left alone: younger notes, non-terminal ones, provider waits, a row typed once and still Pending, and a typed row whose receipt is stored (the ordinary reconcile confirms it). No row is deleted, and a rerun is idempotent. `outcomes` counts every scanned note; `eligibleByKind` and `eligibleByState` count the settled ones. The hosted reconcile applies the same rule at `Supervision:DeliveryVerification:LandNoteReceiptExpiryDays` (default 7; 0 disables). It also settles a Held snapshot `NotRequired` (`held_superseded_by_terminal_outcome`) before typing once its request is terminal. Aged queue rows (Debug 3b0adade): after the notes, the same cutoff cancels each never-typed Pending `Delegation` or `Check` row whose source task (or checked task) is Succeeded, Failed or Canceled and that no open land note, no provider-wait note and no capacity wait owns; `queueRows` reports `{ scanned, outcomes{WouldCancel\|Canceled\|TypedPending\|Busy\|Changed}, eligibleByKind{Delegation\|Check}, oldest, newest, failures }`. The hosted cleanup applies it at boot and then hourly. System rows and rows newer than the cutoff are never touched. |
| Issue / list / rotate / revoke a Delegation Capability (CARD-0398, CARD-2125) | POST / GET / POST rotate / POST revoke | `/api/delegation-capabilities`, `/api/delegation-capabilities/{id}`, `…/rotate`, `…/revoke`. The three POST routes require `X-Antiphon-Operator-Token` and return `403 operator_token_required` when an admitted caller lacks a matching credential. GET returns metadata. `scripts\antiphon.cmd capability` uses Windows DPAPI for issue and rotate. |
| A session's screen | GET | `/api/sessions/{id}/buffer` |
| A session's transcript | GET | `/api/sessions/{id}/transcript?since={sequence}`: every line after that one. `?last={n}` (1 to 5000): the newest lines, from the first prompt among them; `hasEarlier: true` says there are older ones, which `?before={first sequence}&last={n}` reads. A standing agent's whole transcript can be 100 MB, so start with `last` |
| A session's transcript as a trace (GitHub #147) | GET | `/api/sessions/{id}/transcript/trace?format=otlp` (or `jsonl`); add `&content=true` for the redacted text. Span model: [Transcript traces](features/012-review-engine/api.md#transcript-traces-github-147) |
| Type work into a session | POST | `/api/sessions/{id}/messages` |
| Schedules for an agent / card | GET | `/api/schedules?agentId=` / `?cardId=` (`scripts/antiphon schedule`) |
| Kill a session | POST | `/api/sessions/{id}/kill` |
| Worktree residue preview (CARD-0459) | POST | `/api/agent-tasks/worktree-residue/preview` `{ projectId?, boardId? }` — inventory only. `scripts\antiphon.cmd worktree-residue --action preview`. Never mutates. |
| Runner worktree retention preview (CARD-1677) | POST | `/api/agent-tasks/worktree-residue/runner-retention/{runnerId}/preview` — one DryRun tick for an allow-listed runner (`RunnerWorktreeRetention:Enabled` and `Runners` must name it; shipped on for `server2`); returns `[{ runnerId, sent, runId, examined, eligible, backedOff, stopped, absentSent, queued, minTerminalHours }]`. Never executes, even with the shipped `Execute=true`; with `TempSweep:Enabled=true` it also sends one DryRun temp sweep (Lane `RunnerTemp` rows, CARD-1677 S2). CARD-1804: it runs on the request, so a client timeout cancels it; its run then finishes with a Deferred `tick_cancelled` row (give curl a generous `--max-time`). Kill switch and dry run: docs/docker-stack.md "Runner worktree retention (CARD-1677)". |
| Runner worktree retention execute (CARD-1794) | POST | `/api/agent-tasks/worktree-residue/runner-retention/{runnerId}/execute` — the operator one-shot reclaim: requires `X-Antiphon-Operator-Token` (403 `operator_token_required` otherwise, a task token included), then one Execute tick for an allow-listed runner even while `Execute=false`; `Enabled` and `Runners` still gate it (409 `retention_disabled` / `runner_not_listed`). CARD-1796: 202 `{ runnerId, runId }` at once, the tick runs in the background; read `GET /api/agent-tasks/worktree-residue/runs/{runId}` until `finishedAt`. The temp sweep stays DryRun. One retention tick runs at a time: this route and preview answer 409 `tick_in_progress` while another (scheduled, preview or execute) runs, in this or (CARD-1804, database advisory lock) another server process. CARD-1804: the run exists when the 202 is answered; a failed, host-stop-cancelled or switched-off tick finishes it with a Deferred `tick_failed` / `tick_cancelled` / `tick_stopped_disabled` / `runner_not_listed` row. CARD-1812: the run save ignores the request abort token; a client already gone before the 202 finishes the run `tick_cancelled` and does not start the tick. A failed unlock drops that connection from the pool, and an Execute send re-checks the tick lock (`tick_lock_lost` when this session no longer holds it). A retain already in flight still relies on the runner's deletion guards and `already_absent`. |
| Desktop legacy release preview (CARD-0824 S4a) | POST | `/api/agent-tasks/worktree-residue/desktop-legacy-release/preview` — one dry-run tick of the automatic desktop `card-task-*` release (operator only; a child token is refused). Runs even while `WorktreeLegacyRelease:Enabled=false`, never files a release or runs mutating git; returns `{ runId, examined, eligible, filed, retired, backedOff, stopped }`, rows in that run (`would_release`, Held reasons, `over_cap`). With `PruneBuildOutput` on it also writes a separate dry build-output prune run (`would_prune`, CARD-2696); that run id is only in the server log. Kill switch and dry run: docs/orchestration-loop.md "Automatic desktop worktree release". |
| Worktree residue run | GET | `/api/agent-tasks/worktree-residue/runs/{runId}?page=0` — use the preview's `id` or the logged run ID. Increment `page` until you have read `totalRows` using `pageSize`. Daily pages omit unchanged cursor-backed `Held` verdicts (CARD-1446 D-5). The run's `candidates` and `held` still count them. Preview lists every row. Compare `path` values for `Inventory` / `Held` / `set_aside_present` across runs. Every scan records these root-wide sightings, even with no matching task. Paths over 1,000 characters appear as the exact leaf with a warning. A sighting never authorizes deletion. Desktop release byte totals and task details are in the [tick logs](orchestration-loop.md) only (CARD-2401). |
| Release a settled worktree | POST | `/api/agent-tasks/{id}/worktree-retirement` `{ expectedTaskRevision, sourceSha, reportDigest?, noFurtherWorkspaceUse: true, reason, handoffDispositions? }`. Records release; does not delete. Child task tokens cannot release siblings. |
| Revoke a release | DELETE | `/api/agent-tasks/{id}/worktree-retirement/{retirementId}` — refused after claim or deletion intent. |
| Land a succeeded Worktree task | POST | `/api/agent-tasks/{id}/land/v2` (CARD-0495; same body and handler as `/land`) — `{ expectedSourceSha: string, reviewEvidenceId?: guid, verify?: string }` — 202 `{ status: "queued" \| "requeued" }`. `GET /api/version` advertises `capabilities: ["land-v2"]` with the build SHA. `scripts/antiphon delegate land` requires that exact marker (case-sensitive) and a full 40/64-hex SHA, then POSTs only `/land/v2`; missing marker/SHA, 404 version, or timeout is exit 1 with zero POSTs. A 404/405 on `/land/v2` is a loud compatibility failure, never a retry to `/land`. Fresh work requires a full 40- or 64-hex `expectedSourceSha` (422 `expected_source_sha_required` if omitted; 422 `expected_source_sha_invalid` if abbreviated). Optional `reviewEvidenceId` must name a clean Review row whose subject/SHA/ref/repository match (409 otherwise). A pending request cannot change SHA, evidence or filter (409 `land_request_identity_conflict`). 409 `land_running` means a land is running in this server now. Read `Landed` / `AlreadyPresent` / `LandedWithResidue` / `LandRefused` and the structured `landing` / `landRequest` / `reviewEvidence` on the task. `GET /api/agent-tasks/{id}` exposes `landRequestedAt`, `landStartedAt`, `landAttempt`, approved original vs verified SHAs. Re-POST of identical pending fields preserves identity; omitted resume fields inherit stored approval. Schema 3 never moves the local target before publication; a schema-2 row (pre-2026-09-25) may have. Legacy `/land` remains for old clients on an upgraded server. |
| Land onto a known-broken target (CARD-1995) | POST | `/api/agent-tasks/{id}/land/v2` with `ignoreKnownBrokenTarget: true` added to the land body; `scripts/antiphon delegate land <task> --expected-source-sha <sha> --ignore-known-broken-target`. A land is refused `target_build_broken` without a build when, within `Landing:KnownBrokenTargetMaxAgeMinutes` (default 30, measured from the failed land's last write), a land build of the same target SHA (`TargetBeforeSha`, the target tip before the land) failed with `CS` compiler errors in projects that land's own diff did not change, no later build of that SHA passed or reached tests, and this diff changes none of those projects, the projects they reference (transitively), or a build input (`*.props`, `*.targets`, `*.rsp`, `*.sln*`, `global.json`, `nuget.config`, `.editorconfig`, `*.globalconfig`). A failure the failing land's own diff could have caused, an `MSB` error, or a project that cannot be read records nothing. The refusal detail names the failing operation, task, projects and age, then both overrides, then the saved output; a refused land records nothing, so it never renews the record. The flag clears every recorded broken target when the request is accepted (`LandRequested` detail `ignoreKnownBrokenTarget (cleared N)`), so the land builds. `Landing:RefuseKnownBrokenTarget=false` (default true) or `Landing:ForceVerificationBuild` turns the refusal off for every land. |
| Recover a reviewed Code landing owner | POST | `/api/agent-tasks/{owner}/land/v2` — `{ expectedSourceSha: full-sha, reviewEvidenceId: guid, recoverReviewedSource: true }` for its own pushed branch, or `{ expectedSourceSha: full-sha, reviewEvidenceId: guid, adoptFromTaskId: guid }` for a same-card Code/Worktree source or the owner's settled land-origin Merge Worktree child on its own pushed ref. Both land aliases apply the [helper adoption rules](orchestration-loop.md#adopting-a-land-resolver). `scripts/antiphon delegate land <owner> --expected-source-sha <sha> --review-evidence-id <guid> --recover-reviewed-source` or `--from-task <task-id>` sends this body only to `/land/v2`. The source Review must be Clean Final/Full, current, exact SHA/ref/repository, and not superseded. Owner may be Succeeded, Blocked or Failed; Canceled and repair-source land targets refuse. A NeedsResolution request is superseded with a new row; a live Queued/Held/Running request and an unconfirmed publication are not bypassed. Status and receipt expose `recoveryMode`, `recoverySourceTaskId`, `recoverySourceFullRef`, reviewed SHA, original owner status, owner remote before/after and superseded request ID. Adoption is leased, pinned and uses source `--force-with-lease`; target publication retains its ordinary guard. |

| Record/override a stage finding (CARD-0272) | POST | `/api/agent-tasks/{id}/finding` (`RecordStageFindingRequest`: `stage` name, `found` bool, `detail?`). Writes a `Source=Orchestrator` `StageOutcome` row that supersedes the latest for that (task, stage); `scripts/antiphon delegate finding <id> --stage … --found "…"` / `--clean`. |
| Per-stage hit rate vs. cost (CARD-0272) | GET | `/api/stage-outcomes` (`since`, `until`, `stage`, `cardId`, `latestOnly` default true) — rows plus a per-stage summary (runs, found/clean/skipped/failed/unreported, hit %, USD spent, USD per finding, server seconds). `scripts/antiphon stage-value-report` prints it as a table. |
| Host build slots (CARD-0589) | GET | `:17204/build-slots` (desktop). On server2, use the [shared broker probe](docker-stack.md#shared-build-slot-broker-probe) at `ANTIPHON_BUILD_SLOTS_URL`. The runner loopback reports only its local broker state. The endpoint lists budget, occupancy, live memory vs floor, leases with `holderAlive`, FIFO waiters. `GET .../build-slots/metrics` (CARD-1489): read-only 3-hour grant/release/reap/refusal counts and wait/held statistics; on server2 poll `ANTIPHON_BUILD_SLOTS_URL` (the shared broker). `POST`/`DELETE :17204/build-slots[/{leaseId}]` are for `scripts/run-checkpoint.ps1` (its row verb), `scripts/build-slot.ps1` and the land verifier, never by hand; a `BUILD SLOT unleased` line in a report means the runner did not answer. Owner: [testing-and-build.md](testing-and-build.md) Build slots |
| Live runner sessions / rendered screen | GET | `:17204/sessions`, `:17204/sessions/{id}/snapshot` (CARD-0514: snapshot may include `acceptedStartedAt`; automatic RC uses `POST :17204/sessions/{id}/conditional-input` when `/capabilities` lists `conditionalMaintenanceInputV1`, never raw `/input`) |

### Abandon a Held desktop sync debt (CARD-2531)

After server activation, use this only when the desktop fast-forward can be given up.
**Preserve the source and any needed local work first.** Abandonment can remove the
last protection against later cleanup. Age and slot release alone leave a Held debt open.

1. In `GET /api/attention`, find the Held warning with condition key
   `settlement-sync-debt:<debtId>`. Copy its task ID and the exact `attempt` and
   `source` in its evidence. Earlier attempts remain visible here even when
   `GET /api/agent-tasks/{id}` shows another debt or none. Investigate a missing task
   or incomplete SHA separately.
2. Load the server's owner-only operator token file into the `X-Antiphon-Operator-Token`
   header in memory. Keep the credential out of the command line, reason and logs.
   Send `POST /api/agent-tasks/{id}/sync-debts/{debtId}/abandon` with
   `expectedAttempt`, `expectedSourceSha` and a short printable `reason` explaining
   where the work was preserved. See the [request contract](antiphon-api.md#held-sync-debt-abandonment-card-2531).
3. Save the returned `auditEventId`. If the response is lost or a retry reports a
   conflict, read the task timeline. Match the Warning's JSON detail by task, debt,
   settlement, attempt, source and `Abandoned` disposition. Check the remaining warning
   IDs before taking further action. A missed dashboard notification needs a fresh read.

Runner workspace phone-home (CARD-0779): operation `WorkspacePublish = 32` is sent only when
`GET /api/session-runners` advertises `workspacePublishV1`. Settlement asks the runner to push
its owned mirror branch with an ordinary fast-forward refspec, then re-observes origin before
syncing the desktop. `GET /api/agent-tasks/{id}` exposes `progressEvidence.remoteSync` with
`mirrorSha`, `mirrorRelation`, `mirrorDirty`, `mirrorPushed`, and `mirrorInspection`. Retirement's
`WorkspaceRemove` request includes `PublishedSha` on capable runners; the runner returns 409
`phone_home_unpublished_work` and retains the mirror when its tip is not in the published history.

```powershell
$api = if ($env:ANTIPHON_API) { $env:ANTIPHON_API } else { 'http://localhost:17202' }
$h = @{}
if ($env:ANTIPHON_TASK_TOKEN) { $h['X-Antiphon-Task-Token'] = $env:ANTIPHON_TASK_TOKEN }

# PITFALL (CARD-0546): put PARENTHESES around Invoke-RestMethod before piping, or assign it to a
# variable first. On PowerShell 7.6.6 the bare `Invoke-RestMethod ... | Select-Object` form emits
# a JSON array as ONE Object[], and Format-Table then prints a header plus one blank row for ANY
# array, empty or not -- a real list looks empty. `(Invoke-RestMethod ...) | ...` and
# `$r = Invoke-RestMethod ...; $r | ...` enumerate the rows; `@(Invoke-RestMethod ...) | ...` does
# NOT (it wraps the one Object[] it received and prints the same blank row). Verified live
# 2026-09-18 against 7 rows. Invoke-RestMethod has no -NoEnumerate switch.

# who is running what -- liveSession is null when the agent is not up
(Invoke-RestMethod "$api/api/agents" -Headers $h) |
    Select-Object name, status, @{n='session';e={$_.liveSession.id}}

# a board's complete card list (the command follows bounded pages; scripts\antiphon.cmd on Windows)
scripts/antiphon card list --board Antiphon --json
# duplicate check: search stored full fields, then inspect a candidate's full detail
scripts/antiphon card search '<distinctive phrase>' --board Antiphon --all
scripts/antiphon card get CARD-0846 --board Antiphon

# delegated work in flight (occupancy) -- always an envelope; read .items. Prefer ?projectId=
# on an Antiphon-board question. Status names are case-insensitive, a comma list unions,
# an unrecognised value is 422 validation_failed
(Invoke-RestMethod "$api/api/agent-tasks?projectId=$($project.id)&status=Dispatched,Working,Blocked" -Headers $h).items |
    Select-Object id, role, status, cardIdentifier, projectName, boardName
# the purpose-built occupancy read: in-flight / queued / blocked / ready rows per stage (CARD-0304);
# GET /api/agent-tasks/summary `byStatus` is the fleet-wide cross-check on the same column
Invoke-RestMethod "$api/api/agent-tasks/pipeline" -Headers $h
# CARD-0881: with ?projectId=<id> this is the one effective-settings read: limits with sources, remaining slots, hosts, runners, runnerDefaults

# One fleet-wide glance: `investigateBacklog.total/items` gives the first five ranked fresh
# Backlog candidates; `stages` retains formal in-flight, queued, blocked and ready work.
# Candidate links need both boardId and cardId because CARD-nnnn is board-scoped.
# The rank/position/due/created order is advisory; inspect a candidate's thread for
# cross-card landed coverage, WIP and scope before deciding to dispatch.
# CARD-0738: preview open tasks whose card is already closed. apply defaults to false.
Invoke-RestMethod -Method POST "$api/api/agent-tasks/closed-card-sweep" -ContentType application/json -Body '{"apply":false}'

# column name -> column id, without pulling the whole board
Invoke-RestMethod "$api/api/boards/$($board.id)/columns" -Headers $h

# what a session has actually said, newest tail
Invoke-RestMethod "$api/api/sessions/$sessionId/transcript?since=0" -Headers $h

# give a running session work (queued, not typed raw -- see below)
Invoke-RestMethod "$api/api/sessions/$sessionId/messages" -Method Post -Headers $h `
    -ContentType 'application/json' -Body '{"body":"status please","mode":"WhenIdle"}'

# start an agent fresh; the body is required even when it is empty
Invoke-RestMethod "$api/api/agents/$agentId/start" -Method Post -Headers $h `
    -ContentType 'application/json' -Body '{"fresh":true}'
```

## Caller handoff and Review correction routes (CARD-1303 R10)

These are server routes on 17202, with full GUIDs (no task short IDs). `{id}` names the
predecessor for handoffs and the Review task for corrections. Use the operator header
`X-Antiphon-Operator-Token`, or `X-Antiphon-Task-Token` with delegation permission and matching
project/repository-root plus applicable card/board scope. Handoff callers must also be the
predecessor's completion-recipient session. These routes have no anonymous UI fallback.

| Job | Method | Route / successful response |
|---|---|---|
| Record consumption, eligibility or a hold | POST | `/api/agent-tasks/{id}/handoff-actions` — 200 `PipelineHandoffActionDto` |
| Recover the action and its observation history | GET | `/api/agent-tasks/{id}/handoff-actions` — 200 array of `PipelineHandoffActionDto`, ordered by creation time then ID |
| Request or recover the one keyed child | POST | `/api/agent-tasks/{id}/handoff-actions/{actionId}/child` — 200 `AgentTaskCreatedDto`, including on replay |
| Attach exact execution to a retained typed Review | POST | `/api/agent-tasks/{id}/review-evidence/corrections` — 200 `ReviewEvidenceCorrectionResponse` |

The request authorities are `server/Application/Dtos/PipelineHandoffActionDtos.cs` and
`ReviewEvidenceCorrectionDtos.cs`; implementations are the correspondingly named endpoint files,
`PipelineHandoffActionService`, `AgentTaskService`, `ReviewEvidenceCorrectionService` and
`CheckpointReceiptValidator`. The [API reference](antiphon-api.md#caller-handoff-actions-and-review-evidence-corrections-card-1303-r10)
lists the complete action snapshot fields and correction prerequisites. These bodies reject
unknown JSON members (400); enum values are names. An authenticated delegate requesting a missing
handoff predecessor gets 403 `handoff_predecessor_denied`. An operator gets 404 for that predecessor. Service
validation is 422 with field-keyed `errors`, and conflicts are 409 Problem Details with a `code`.

For a handoff observation, send `attempt` (nonnegative int), `settlementEventId` (nonempty GUID),
`nextStage` (authorized `AgentTaskRole`), `expectedObservationSequence` (nonnegative long),
`reasonCode` and nonblank `detail` (<= 2000 characters). Optional nullable fields are
`nextObservationAt`, `workflowRunId`, `pipelineDefinitionRevisionId`, `currentStageId`,
`workflowUpdatedAt`, `receipt`. The predecessor must still be Succeeded at the exact attempt,
Completed settlement event and next stage. Copy the current card workflow fence; all other
workflow coordinates must be null if there is no active run. Reasons are `consumed`, `eligible`,
or `dependency`, `decision`, `capacity`, `overlap`, `priority`, `evidence`, `quota`, `placement`.
Those holds require a future `nextObservationAt`; supplied timestamps must be UTC.
Start at sequence 0, then read the latest observation sequence before a new write. Identical
last-observation replay uses the original expected sequence and actor.

Optional `receipt` is `{ notificationId, queueId, recipientSessionId, recipientGeneration,
receiptSequence, wireDigest }`, with the UTC session-start timestamp as generation. A supplied
receipt must prove confirmed completion delivery against the queue, generation, transcript
UserPrompt and wire/spill digest. Once bound, it cannot change or be omitted. The current API
allows receipt-less `consumed`/`eligible` observations: they record a caller decision, not
independent transcript delivery proof.

An action DTO is `{ action, observations, requestedWithinFiveMinutes,
unexplainedWaitRequiresInvestigation }`. `action` includes identity/workflow/receipt coordinates,
`childTaskId`, `requestDigest`, reason/next-observation state, actor and settlement/delivery/
consumption/eligibility/child clocks. Observations are ordered by `sequence` and have
`{ id, actionId, sequence, reasonCode, detail, actor, observedAt, nextObservationAt }`.
`requestedWithinFiveMinutes` is nullable until eligibility and child exist, then measures child
creation in the five-minute interval starting at eligibility. A hold followed by `eligible` opens
a new five-minute window. The investigation flag covers a missing child after `nextObservationAt`
has passed and a gap of more than 15 minutes after `eligible` without a child created within that
interval. The due time itself does not trigger the flag. A later `consumed` observation preserves a
historical gap. Reading creates no work.

For the child, send `{ task: CreateAgentTaskRequest, acceptSpend: true, trigger: "caller" }`.
The defaults are `acceptSpend: false` and `trigger: "caller"`. Use a fresh Worker matching
the action's card/project/next stage, with no specialist role, pinned agent or `followUpOnTask`.
The pilot refuses `ignoreConcurrencyLimit`, `ignoreSubscriptionQuota`, `ignoreModelDisabled`,
`ignoreRoutingPin` and `allowUnauthenticatedProvider`. Its 200 creation DTO exposes `id`,
`shortId`, `status`, `modelLevel`, `agentKind`, card/platform/runner fields and ordinary optional
creation metadata. Replaying the original request digest on that action recovers the same
child without spending again. A 409/422 before binding a child appends refusal history with
the code and a five-minute next-observation time. After a lost answer, GET the action first.

Handoff conflicts (**409**, full code names):

| Codes | Action |
|---|---|
| `handoff_predecessor_changed`, `handoff_settlement_changed`, `handoff_workflow_changed`, `handoff_scope_changed` | Re-read the predecessor and card/workflow coordinates before deciding again. |
| `handoff_observation_changed`, `handoff_already_requested`, `handoff_receipt_changed`, `handoff_foreign_receipt` | Reconcile sequence/history, child state or the receipt proof. |
| `handoff_request_changed`, `handoff_child_missing`, `handoff_child_mismatch` | Recover the original keyed request; investigate an invalid child binding. |
| `handoff_trigger_held`, `handoff_spend_held`, `handoff_override_held`, `handoff_transaction_owned` | Use the explicit spend-accepted caller pilot without overrides; admission must own its transaction. |
| `handoff_stage_held`, `handoff_decision_held`, `handoff_dependency_held`, `handoff_overlap_held`, `handoff_not_eligible`, `handoff_capacity_held` | Resolve the named stage/decision/dependency/overlap/eligibility/capacity hold. |

Ordinary create gates still apply, including 409 `concurrency_limit`, `subscription_quota_low`,
routing/model/provider refusals and 422 placement validation. `handoff_requires_fresh_task`
is **422**. New handoff children and ordinary `POST /api/agent-tasks` implementation roles
(`Code`, `Custom`, `Debug`, `Docs`, `Merge`, `Commit`, `Deploy`) also face **409
`card_implementation_closed`** on Done/Canceled/archived cards and **409 `card_admission_changed`**
when board, identifier, required platform, or either verification policy changes between the
pre-read and the lock, or when status leaves Backlog, In Progress, or Review for NeedsDecision.
A transition-sweep move among those open columns, or an active workflow run change, is re-read
under the card lock and admitted from that locked state. On an ordinary create both refusals
are decided before the capacity preview and before BaseTask git errors (`worktree_base_*`).
A closed card that is also at capacity returns `card_implementation_closed`. Re-read after a
fence refusal; a closed card needs an explicit disposition, not a blind retry.

For correction, send `{ predecessorEvidenceId, expectedReportDigest, subjectTaskId, sourceSha,
sourceRef, repositoryPath, selection, producerIdentity, bundleDigest, reason }`.
`selection` is `{ path, commitSha, section, digest, rows }`, naming a committed
repository-relative `docs/**/*.md` file, full Git commit ID, exact single-line section
(<= 200 characters), SHA-256 digest and 1–100 distinct `CP-n` row IDs. `sourceSha` is a full
Git object ID and `sourceRef` starts `refs/heads/`; report/bundle/selection digests are 64
lowercase hex characters. The report digest hashes the retained Review result's UTF-8 bytes;
`reason` is nonblank and <= 2000 characters. `producerIdentity` must match an operator-owned
`CheckpointReceipts:Producers` pin and `bundleDigest` its inventory; callers cannot choose a
receipt filesystem path.

Only an existing Succeeded Final/profile-v1 Review with its retained typed `Satisfied` behavior
assessment and exact commissioned selection can be corrected. The subject must be the same
Code/Worktree and repository/source coordinates. The server retains history/costs and appends
a linked Clean Final/Full successor only after receipt validation. The 200 response is
`{ disposition, correctionId, successorEvidenceId, missingRows }`: `corrected` or
`already-corrected` has both GUIDs and an empty array; `incomplete` has null IDs and the missing
row IDs. A bundle pin mismatch or incomplete execution/validator result can be `incomplete`
rather than a conflict. Supply the exact missing execution; incomplete never approves land.

Correction conflicts (**409**, full code names):

| Codes | Action |
|---|---|
| `review_evidence_correction_review_ineligible`, `review_evidence_correction_predecessor_ineligible`, `review_evidence_correction_behavior_requires_review` | Check Review/predecessor eligibility; behavior gaps require ordinary Review. |
| `review_evidence_correction_report_changed`, `review_evidence_correction_prepared_report_changed`, `review_evidence_correction_assessment_coordinates_mismatch`, `review_evidence_correction_subject_changed`, `review_evidence_correction_predecessor_superseded`, `review_evidence_correction_correction_changed` | Reconcile retained report, subject, predecessor or existing correction before retrying. |
| `review_evidence_correction_commissioned_selection_mismatch`, `review_evidence_correction_selection_invalid`, `review_evidence_correction_selection_not_committed`, `review_evidence_correction_selection_digest_mismatch`, `review_evidence_correction_selection_section_ambiguous`, `review_evidence_correction_selection_table_missing`, `review_evidence_correction_selection_row_unsupported`, `review_evidence_correction_selection_rows_missing` | Restore proof of the exact commissioned checkpoint table and row set. |
| `review_evidence_correction_producer_untrusted`, `review_evidence_correction_producer_repository_mismatch`, `review_evidence_correction_inventory_digest_mismatch`, `review_evidence_correction_producer_mismatch`, `review_evidence_correction_receipt_coordinates_mismatch`, `review_evidence_correction_duplicate_rows`, `review_evidence_correction_manifest_digest_mismatch`, `review_evidence_correction_receipt_invalid`, `review_evidence_correction_storage_unconfigured`, `review_evidence_correction_retained_evidence_unavailable` | Repair producer pins, provenance/integrity or access to retained evidence. |
| `review_evidence_correction_link_missing`, `review_evidence_correction_link_mismatch`, `review_evidence_correction_link_report_changed`, `review_evidence_correction_link_validation_mismatch`, `review_evidence_correction_link_validation_invalid` | Replay/land cannot prove the correction link or saved validation; inspect the audit chain. |

Invalid selection path/commit/section shape is **422 `verification_selection_invalid`**.
Preserve the bundle in `CheckpointReceipts:StorageRoot` and make it available to the validating
server: replay and land re-hash the retained files and refuse unavailable/changed evidence.
CARD-1303 R12: land returns **409 `review_evidence_correction_retained_evidence_unavailable`**
when the retained inventory or a referenced blob is missing, unreadable, or changed. Its detail
names the bundle digest and absolute inventory path. Restore the original bundle at that path
and ensure `CheckpointReceipts:StorageRoot` is mounted and readable by the validating server,
then retry land. If those exact bytes cannot be restored, commission a new Review of the exact
source and use its evidence. The saved corrected outcome alone cannot approve landing;
the refusal preserves the correction/history and creates no landing request or queue entry.

Handoff authorization failures return **403** `handoff_principal_denied`, `handoff_predecessor_denied`,
`handoff_project_denied`, `handoff_repository_denied`, `handoff_card_denied`,
`handoff_board_denied`, `handoff_recipient_denied`; corrections use
`review_correction_principal_denied`, `review_correction_project_denied`,
`review_correction_repository_denied`, `review_correction_card_denied`, `review_correction_board_denied`.

### Runner workspace slots (CARD-0824 S1)

`GET /api/session-runners` and the `runners` array in `GET /api/agent-tasks/pipeline` share the
optional `workspaceSlotPool` observation from each eligible phone-home runner. When `degraded`
is true, read `reason` in this order. The first two reasons block new leases even with spare seats.

- `quarantine_count` means `openQuarantines` exceeds `maxQuarantinedDirectories` (default 100).
  Each open directory counts, including different generations of one slot. The runner skips the
  volume read when over the limit or when no quarantines are open.
- `disk_floor` means at least one quarantine is open, the count is within the limit and
  `freeBytes` on the worktree volume is below `floorBytes`. The floor is the larger of 20 GiB
  and one tenth of total bytes rounded down. `shortfallBytes` is the difference. With 8 open
  out of 100, 89,638,514,688 B free and a 96,801,251,737 B floor, the pool is 7,162,737,049 B short.
- `origin_refresh` means the runner kept a proven stale Git lock or two consecutive
  origin refreshes failed (CARD-2912). Read `originFailure` for the diagnostic and
  any reported lock path. Check repository access or the named lock's holder.
  Pending releases retry automatically on the next sweep. Each new lease fetches
  its task branch independently. A failed fetch leaves the slots untouched.
  Only a successful full refresh clears the warning.

`quarantinedBytes` estimates the size of open directories from their recorded sizes. It can be
absent and does not predict how much a release would free. A negative entry or overflowing
sum makes the estimate unavailable. Each applicable heartbeat allows up to one second for a fresh
reading of the worktree directory's volume. With a heartbeat deadline, the runner reserves
the configured cadence and 500 ms for delivery, skipping the read if no time remains.
While a read is stuck, heartbeats continue
without the pool, even across reconnects. On Windows the observation follows directory
mounts. Lease admission retains its previous drive-root check, so consult the refusal log
if the two volumes differ. With healthy origin refreshes and the count within its limit,
at or above the floor the new readings remain, `degraded` is false and
`reason` and `shortfallBytes` disappear even if the count stays the same. A sample reserves
no space. The runner checks current conditions again for each new lease.

For each breach, `GET /api/attention` shows one `WorkspaceSlotPoolDegraded` Warning with key
`workspace-slot-pool-degraded:{runnerId}` and code `workspace_slot_pool_degraded`. A disk warning
includes the byte deficit. Recovery or loss of the sample clears the warning on the next read.
An omitted pool means **unknown**. This includes a failed volume read, unreadable initial ledger,
disabled slots, desktop, a new or stale connection, or a peer without pool reporting.

Registration advertises the server's receive limit in `maxMessageUtf8Bytes`. If the extra
fields exceed either peer's limit, the runner sends just the original pool counts and count
verdict alongside the other heartbeat data. A frame that still exceeds the limit fails.
With an older server that omits the limit the runner skips the volume read and sends counts
alone. Older runners may also send counts alone. The receiver drops invalid or incomplete
byte pairs. An older panel can show a generic warning. Check the
runner log for free and floor bytes if the readings are missing with open quarantines. Confirm
disk recovery from a fresh healthy reading or a fresh zero-open count. Capacity, dispatch
eligibility and cleanup policy are unchanged.

- Check `GET /api/session-runners/{runnerId}/status` for `workspaceSlotTransitions`.
  The latest live heartbeat lists Leasing, Releasing and Rehoming lasting at least 300 seconds.
  Each entry gives `slotId`, `generation`, `state`, `sinceUtc` and `ageSeconds`. An empty list
  clears the warning. An absent field means unknown. A runner reading an older ledger
  measures from first observation when the start time is missing.
- Attention shows **Workspace slot delayed** for each overdue slot. Check the runner and
  server logs for the same runner, slot, generation and task. A deferred release includes
  the reason and request age through holder backoff, or an unknown age for older peers.
  A matching release retry or the next slot mirror can resume an interrupted operation.
  A slow live writer keeps its lock. This warning grants no cleanup or record-release
  authority. Leave the directory and ledger intact.
- To release one terminal lease, read `GET /api/agent-tasks/{id}` for the full task ID,
  runner, attempt and `workspaceSlot`. The object is absent without a slot. A null
  `releasedAt` means the server still owes confirmation. A timestamp includes manual
  accounting. Check the runner advertises `workspaceSlotReleaseTerminalV1` and use the
  slot ID, generation and revision from that same detail response.

  ```sh
  scripts/antiphon workspace-slots release-terminal --runner <runnerId> --slot <slotId> --task-id <guid> --generation <n> --revision <guid> --reason "<why>" [--requester <who>]
  ```

  The command sends one operator-authenticated POST to
  `/api/session-runners/{runnerId}/workspace-slots/{slotId}/release-terminal`.
  It can retry a stuck release after three refusals. A live owner, unknown preparation,
  busy workspace, missing published branch, unpublished history or unsafe tree holds
  the lease. Resolve the reported cause before retrying. There is no force option.
  Exit 0 confirms `released`. Exit 1 covers a hold, an unknown outcome or
  `quarantined`, which confirms custody without promising capacity. Exit 2 indicates
  invalid arguments or an unavailable local operator token. If a reply is lost,
  retry the **same coordinates**, including revision. A conflicting revision requires
  inspecting the new owner. Never substitute the DB-only stamp for an unknown result.
  The CLI allows six minutes for the five-minute runner operation.
- `GET /api/session-runners/desktop/workspace-slots` (operator token; CARD-2140 S3b-2) reads the direct runner's slot
  ledger once: `{ storeId, slots: [{ slotId, state, generation, preparationId, taskId, branch, sha, path, leasedAt,
  releaseRequested, detail }], quarantines: [{ dirId, slotId, directoryGeneration, path, taskId, branch, head, reason,
  bytes, at }] }` (open quarantines only). `409 workspace_slot_runner_unavailable` when the desktop runner does not
  advertise `workspaceSlotV1` or its ledger names another store; any other runner is `409
  workspace_slot_ledger_desktop_only` (read a phone-home pool from `GET /api/session-runners`). On runner `desktop`
  the cold-reset and quarantine-release routes below build the direct request from this read (each slot's lease
  generation and preparation; the directory generation) and forward the presented operator token; the
  record-release route also asks the runner to free the lease. Front doors: `scripts/antiphon workspace-slots list
  --runner desktop`, `inspect --runner desktop --slot ws-NN`, `record --runner desktop --slot ws-NN --task-id <guid>
  --generation <n> --reason "<why>"`.
- `POST /api/session-runners/{runnerId}/workspace-slots/cold-reset` (operator token) with
  `{ "slots": ["ws-03"], "reason": "...", "requester": "..." }` sends the slot to the runner's
  `WorkspaceSlotColdReset` operation and returns the request id and the slot's outcome (`cold_reset`, `pending` for a
  leased slot, `duplicate`, `unknown`, `quarantined`). `slots` holds exactly one slot: `"all": true`, an empty list or a
  second entry, also of the same slot, answers 400 `workspace_slot_cold_reset_one_slot`, and the runner refuses the same.
  Front door: `scripts\antiphon.cmd workspace-slots cold-reset --runner <id> --slot <ws-NN> --reason "<why>"`, which exits
  1 for `unknown` and `quarantined`. For one task use `scripts/antiphon delegate create --cold-workspace`.
- `POST /api/session-runners/{runnerId}/workspace-slots/{slotId}/record-release` (operator token) with
  `{ "taskId": "...", "generation": 3, "reason": "...", "requester": "..." }` stamps the task's slot release after
  three combined `slot_unknown` or unproved `slot_generation_mismatch` answers recorded
  `workspace_slot_release_stuck` (review f4c293bc D-1). A matching settlement receipt
  on a generation refusal confirms the earlier release automatically and leaves the newer
  lease intact. Check the exact runner, preparation, task attempt and generation before intervening.
  A prior runner's warnings cannot authorize recording a release after a drain redirect.
  Use the successful `WorkspaceSlotLeased` task event to identify the preparation. A
  returning store can use an older preparation. Pre-upgrade warnings still apply when
  ownership is unambiguous, even with the runner offline. If Attention reports that
  the successful preparation is unknown, preserve the worktree and verify store ownership.
  Neither automatic release nor operator recording proceeds on ambiguous history. The route returns 409
  unless the task is bound to that runner, slot and generation, its release is not yet recorded, the task is not
  Dispatched, Working or Blocked (`workspace_slot_release_task_live`) and the stuck record exists for the task's
  current attempt and recipient. A record for another attempt or recipient yields
  `workspace_slot_release_attempt_mismatch` because a reset runner may have leased the same
  slot and generation again (CARD-1649 A-1). The stamp is one conditional update with the
  audit event (CARD-1656 A-1): a task that changes after the checks is refused `workspace_slot_release_task_live`
  when it went Dispatched, Working or Blocked, else `workspace_slot_release_changed` (also when the task was
  deleted meanwhile; CARD-1670). A failure writing the audit event rolls the stamp back. The optional `requester`
  (default `operator`, at most 64 UTF-16 code units, so a character outside the Basic Multilingual Plane counts as
  two (CARD-1670), none of them a control, format, line or paragraph separator
  character, and never the token in any letter case; CARD-1656 A-3, A-4) is recorded in the audit event (A-2).
  Nothing is sent to a named runner; a held drain rebind moves on the next tick. On runner `desktop` (a direct slot,
  CARD-2140 S3b-2, Review 90496e19 N-2) the route then asks the runner to free that lease (task, slot, generation) and
  answers `{ "runnerRelease": "<outcome>" }`. The runner's own owner check decides (Review ac67d67a A-1): `released`,
  `deferred` or `quarantined: ...` (its preservation check keeps unpushed work); `already_free` once it has freed that
  lease; `not_held` when the slot moved on to another generation or task (the runner refused it, nothing was freed);
  `unknown (<code>)` when the ask did not complete. A desktop record already stamped asks again instead of refusing,
  so rerun the same command until it answers `released`, `already_free` or `quarantined`. A runner that refuses the
  operator token the server accepted answers 502 `workspace_slot_runner_operator_mismatch` on the desktop cold-reset and
  quarantine-release routes (Review ac67d67a A-3): the runner's `Operator:TokenPath` names a different token file than
  the server's.
- `POST /api/session-runners/{runnerId}/workspace-slots/quarantine/{dirId}/release` (operator token; CARD-1960) with
  `{ "disposition": "Pushed", "reason": "...", "requester": "..." }` sends the runner's
  `WorkspaceSlotQuarantineRelease` for one open quarantined directory (`dirId` from the ledger's
  `quarantinedDirectories`) and returns its answer as 200: `{ "dirId", "outcome": "removed" | "refused" |
  "removal_failed", "detail" }`. `Pushed` proves the directory is the slot's own and rechecks unpushed history
  (after a fetch) and dirt, `AcceptLoss` retains the diff under `/work/retained/quarantine/<dirId>/`, and `Removed`
  is refused while the directory exists and its history is not proved published or its identity is broken
  (CARD-2689). Use `Pushed` for published residue. On Linux, automatic retry and `Pushed` can finish
  an interrupted removal. When the worktree is provably absent under the repository lock, including
  a missing or false `worktreeRemoved` receipt, saved registration proof plus a fresh fetch completes
  it (CARD-2908). When the folder is still there, a later sweep continues only with the same proofs
  as a new removal: published, clean, nobody holds the folder, the exact recorded path, and no link
  (CARD-2910). A missing proof keeps the folder and records why. A second sweep during the first
  records `removal_in_progress`. A change outside the admitted attempt is unsupported.
  A quarantine whose identity is broken is cleared by repairing the
  identity or by an operator-only `AcceptLoss`. A dirId that is not 12 lower-case hex digits, a disposition other
  than exactly those three, a reason outside 1 to 200 printable characters, a requester the record-release rule refuses, or the token in the reason or
  requester is `400 workspace_slot_quarantine_release_invalid` and nothing is sent; runner `desktop` is forwarded
  to the direct runner (above) and a directory that is not open there is `409` with nothing sent. The requester (default `operator`) is folded into the recorded reason
  as `<reason> (by <requester>)`. Front door: `scripts\antiphon.cmd workspace-slots release`.
- Runner phone-home operations (no HTTP route on the runner yet): `WorkspaceSlotRelease`
  (`{slotId, generation, taskId}`; `slot_generation_mismatch` and `slot_task_mismatch` refuse),
  `WorkspaceSlotColdReset` and `WorkspaceSlotQuarantineRelease`. The `GET /sessions/workspace-slots`
  inventory and watchdog keys are S4.

## PR review engine

These are server routes. Use the review run's GUID from `items[].id` when reading its findings.
See the [review engine API contract](features/012-review-engine/api.md) for mutations, exact DTOs
and the remaining routes.

| Method | Route | Returns |
|---|---|---|
| GET | `/api/review-runs` | `{ items, total, finished, finishedHidden, ... }` of run summaries. Optional query filters are `status` (one or a comma-separated list), `active=true` (leave finished runs out), `repo`, `stage` and `q`. |
| GET | `/api/review-runs/{id}/findings` | `{ items, total }` of findings with their response history. Optional query filter `status`. |
| GET | `/api/review-runs/{id}/context-reads` | Every lookup the reviewers made (reads with line ranges, greps with patterns, globs) per iteration and group, with repeats across groups (GitHub #274). |
| GET | `/api/review-context/map` | Supply `?repo=owner/name` to get the repository's context-miss map. It ranks files, folders and search patterns by distinct pull requests or unnumbered commit pairs weighted by age and lists the runs behind each (GitHub #274 and #305). |
| PUT | `/api/review-context/map/pins` | Pins or excludes a map item; a pinned file is always a context-plan history candidate, an excluded one never (GitHub #274). |
| DELETE | `/api/review-context/map/pins` | Removes the pin or exclusion for the map item identified by the `repo`, `kind` and `key` query parameters (GitHub #274). |
| GET | `/api/review-costs/{view}` | Set `view` to `authors`, `teams` or `repos` to group review rounds and cost by PR author, team or repository. For example, `/api/review-costs/teams?days=7&format=csv` exports the last week by team. Defaults to 30 days and JSON (GitHub #276). |
| GET | `/api/review-costs/runs/{runId}` | One pull request's rounds: trigger, cost, findings raised and fixed, time since the previous round (GitHub #276). |
| GET | `/api/review-runs/{id}/findings/dropped` | Candidates collate or the verifier dropped, and why, with the verifier probability (GitHub #79). |
| GET | `/api/review-runs/{id}/findings/export` | Posted, not posted (below the bar) and dropped findings as one JSON document. |
| GET | `/api/review-queue` | `{ items, total }` of open gates with their run and SLA. `scope` defaults to `All`. Use `Mine` for assignments to the viewer (or query `login`) and unassigned gates for the viewer's teams. Use `Teams` for the viewer's team gates, or all team-owned gates when the viewer has no configured teams. |

Use `GET /api/review-auth/status` to check the sign-in mode. With `Review:Auth:Mode=GitHub` or `Oidc`,
sign in at `/api/review-auth/login` in the browser and send the resulting
`antiphon.review.session` cookie with these reads. A request without a session returns 401
`sign_in_required`. When running the examples with an authenticated PowerShell web session,
pass that session as `-WebSession` on each protected request.

The API filters review data to the cookie's repository grants. Task detail is available when the
task has a reviewer binding to a visible run. Fleet task lists and session or terminal tools need
an instance-wide cookie. A delegated reviewer can read its exact pack through the pack route
using its launch task token. The pack route returns the same 404 for denied and missing packs.

To end a run explicitly, `POST /api/review-runs/{id}/close` with an optional `{ reason }`: it stays
`Closed` with its history (see the contract). From a shell, `scripts/antiphon review-run close <runId>
[--reason <text> | --reason-file <path>]` (`scripts\antiphon.cmd` on Windows) posts it once through
`ANTIPHON_API` and prints the closed run; with review sign-in on, the server answers 401
`sign_in_required` to it, because a task token is not a review session. GitHub writes need the repository identity captured at
intake; a run from before 2026-11-29 has none, so its writes are refused and recorded.

GitHub #167: the same CLI reads runs and evals as one JSON line each: `review-run list|get|findings|trace|transcript|artifacts|output`
and `review-eval list|get|diff|artifacts` (for example `scripts/antiphon review-run trace <runId> --execution <executionId>
--content` or `scripts/antiphon review-eval diff <evalId> --baseline <evalId>`). They send `ANTIPHON_TASK_TOKEN`,
`ANTIPHON_API_KEY` (a BYOA key) and `ANTIPHON_TOKEN` (as `Authorization: Bearer`) when set, as `review-run close` does.

```powershell
$api = if ($env:ANTIPHON_API) { $env:ANTIPHON_API } else { 'http://localhost:17202' }
$runs = Invoke-RestMethod "$api/api/review-runs?repo=acme%2Fwidgets&status=AtGate"
$runs.items
# Set $runId to the id of the run you want to inspect.
(Invoke-RestMethod "$api/api/review-runs/$runId/findings?status=Open").items
(Invoke-RestMethod "$api/api/review-queue?scope=Mine").items
```

## Inspect a review workflow

Read `GET /api/review-runs/{id}` for the run's `workflowRevisionId` and its repository. Read the graph
from `GET /api/review-workflows/revisions/{revisionId}`, or `GET /api/review-workflows/default` for an
unpinned run. Send a candidate graph directly as JSON to `POST /api/review-workflows/validate`.
A 200 response has a `valid` flag and diagnostics. Errors can identify a node or the zero-based edge
index in the submitted graph.

Read `GET /api/review-runs/{id}/workflow-policy` for current effective failure, gate and chain values
and their sources. Add `?revisionId=<id>` to inspect a specific revision for that repository. Both
validation and policy inspection are read-only. See the [review engine API contract](features/012-review-engine/api.md).

## Shapes that bite

- **PLURAL, OR 404.** `/api/boards`, `/api/agents`, `/api/cards`. There is no `/api/board`, and a
  404 from it says nothing about whether the board exists.

- **THERE IS NO `GET /api/sessions`.** The server exposes sessions only by id. To find one, read
  `liveSession` off `GET /api/agents`, or ask the runner: `GET http://localhost:17204/sessions`
  lists every session the runner still knows about, live and exited.

- **AN `Invoke-RestMethod` ARRAY PIPES AS ONE OBJECT (CARD-0546).** On PowerShell 7.6.6 the bare
  `Invoke-RestMethod ... | Select-Object ... | Format-Table` form emits the JSON array as a single
  `Object[]`, and the table prints a header plus one blank row for ANY array, empty or not. Every
  "`?status=Working` returned nothing" observation on CARD-0546 was this idiom; curl and the
  parenthesised form showed the rows on the same server. Put parentheses around the call before
  piping, or assign it to a variable first and then wrap the variable in `@()`. Inline
  `@(Invoke-RestMethod ...)` does NOT fix it: it wraps the single `Object[]` it received and prints
  the same blank row. Read occupancy from
  `GET /api/agent-tasks/pipeline` rather than a hand-filtered list. The status filter itself is
  correct and pinned (`AgentTaskListStatusFilterTests`, `AgentTaskListEndpointTests`).

- **CARD LISTS ARE BOUNDED PAGES.** `GET /api/cards` still requires `boardId`, `status` or
  `updatedSince`; `limit`, `pageToken` and `includeArchived` do not count as scope. The response
  is `{cards,truncated,nextPageToken}` in `updatedAt DESC, id ASC` order. Follow each token until
  `truncated=false` and the token is null. `GET /api/cards/search` requires a nonblank literal
  `q` and returns `{cards,total,truncated,nextPageToken}`; it searches identifier, alias, title,
  full description, decoded labels, full terminal reason and the linked tracker issue (key, URL,
  author). `183`, `#183`, `GH-183`, `issue 183`, `CARD-0183` or a pasted issue URL match the card or
  GitHub issue exactly and rank first, then title hits, then the rest (see docs/antiphon-api.md).
  Both endpoints default to live cards;
  `includeArchived=true` includes archived cards. `limit` is a page size capped at 500, never a
  total cap. A continuation with changed matching rows is 409 `card_page_changed`; restart from
  page one. `scripts/antiphon card list` and `search` buffer all pages or fail. A lack of matches in a capped
  list or text preview does not establish absence, and a failed enumeration cannot establish
  "no duplicate". Inspect a search hit with `scripts/antiphon card get` for full text.

- **SNAPSHOT IS RUNNER-ONLY.** `GET :17204/sessions/{id}/snapshot` renders the screen; the server
  has `buffer` and `transcript` and no snapshot at all. Grepping `SessionEndpoints.cs` for it finds
  nothing because it was never there.

- **AGENT, BOARD AND SESSION IDS ARE GUIDS, WITH A ROUTE CONSTRAINT.** Only cards resolve a
  friendly identifier. There is no `GET /api/agents/{name}` and no slug resolver. Use `GET /api/agents?includeArchived=true`, filter by
  `name` or `slug`, then use the guid. A non-guid segment does not 400 with a helpful message — it
  simply does not match the route.

- **`working` IS TRANSCRIPT-DERIVED, NEVER CHANNEL SILENCE.** `GET /api/agents` `working` is
  `IsWorkingAsync`. A channel-bound agent idle between Antiphon notes is waiting; read `working`
  and the transcript, never the chat's silence. Catalog `lastMessageAt` is inbound only;
  `lastReplyAt` is the last outbound reply.

- **`POST /api/agents/{id}/start` REQUIRES A JSON BODY.** `{}` is the minimum and inherits the
  agent's persisted settings; no body at all is a **400** from model binding before the request
  ever reaches the agent. `{"fresh":true}` forces a brand-new conversation — the default resumes
  the agent's previous session so the terminal picks up where it left off. `remoteControl` overrides
  the persisted flag for this launch only. A start can refuse **409** `subscription_quota_low` or
  `model_disabled`; both are refusals, not warnings on a launch that happened.

- **STANDING CONTINUITY HOLD IS A DECISION, NOT A FRESH (CARD-0466 / CARD-0561).** Start
  returns 409 `standing_continuity_held` while `supervision.continuityHeldAt` is set. Reasons:
  `NativeSessionMissing`, `TargetMissing`, `TargetIncompatible`, `OwnershipUnproven`,
  `RepeatedResumeFailure`, `AutomaticFreshRefused`. Read `supervision.continuityResumeFailures`
  (non-infrastructure supervised resume failures) and `continuityReason` / `continuityEvidence`.
  Acknowledge with exactly one of `retryContinuity:true`, `resumeSessionId`, or `fresh:true`.
  **CARD-2685 exception:** a manual `{}` or `{"fresh":true}` on a `NativeSessionMissing` hold of the
  current `persistentSessionId` opens a new conversation on the same agent. Never-attempted pending
  input moves in order; unconfirmed Sent and attempted Pending rows stay on the old session, untouched
  and no longer blocking. The response carries `startNotice`, the `StandingFreshSelected` incident
  carries the same text and one Warning `StandingNativeMissingNewConversation` alert follows commit.
  Queued card work still refuses `standing_resume_card_work_pending`; supervision never does this.
  `Supervision:ResumeFailureHoldAttempts` (default 5, 0 disables) trips `RepeatedResumeFailure`
  and does not itself start a fresh conversation. `Supervision:AutomaticFreshAfterResumeFailures`
  (default 3, 0 disables) may reserve one new conversation after that many admitted resume
  failures. Untouched ordinary input moves with the reservation. Attempted or producer-bound
  input stays put and holds `AutomaticFreshRefused` without spending the allowance. One Warning
  alert, `StandingAutomaticFreshStarted`, follows a committed reservation ("fresh launch queued;
  prior conversation retained"). One Error alert, `StandingAutomaticFreshRefused`, follows a
  refused or exhausted hold and is not repeated for that same `continuityHeldAt`.
  `FreshAfterResumeFailures` stays ignored.

- **HERDR RETRY HOLD REQUIRES AN EXPLICIT ACKNOWLEDGEMENT (CARD-0388).** A held dead-agent
  Start returns 409 `herdr_supervision_held` before other launch guards or named-placement
  preflight. Read `supervision.herdrConsecutiveFailures`, `herdrFailureHeldAt` and
  `lastHerdrFailureKind` on the agent; Attention remains until acknowledged, even after incident
  pruning or AlwaysOn off. After inspecting and repairing the cause, POST the same start route
  with `{"resetHerdrFailureHold":true}`; `fresh:true` is optional. The UI's **Retry and resume**
  sends this flag. Acknowledgement commits before normal validation, so a later model, rules,
  provider or placement refusal can leave the hold cleared without launching. A live Start is
  idempotent and preserves the hold even with the flag. Stop, attach and automatic callers do
  not clear it. The hold neither kills panes nor reroutes channel input; held inbound uses existing
  drop reporting without a chat notice. See [Herdr supervision and standing ownership](herdr-sessions.md#supervision-hold-and-explicit-recovery-card-0388)
  before repairing or handing over a channel-bound seat.

- **STOP IS THE NAMED-AGENT KILL, AND IT SUSPENDS SUPERVISION.** `POST /api/agents/{id}/stop` kills
  the live session and, on an `alwaysOn` agent, suspends its supervision until a manual start —
  deliberate, so restart supervision never fights a human. An always-on agent that "won't come back"
  was usually stopped.

- **ARCHIVE IS `POST`; `DELETE` MEANS DELETE.** `POST /api/boards/{id}/archive` (reason required) is
  the reversible hide; `DELETE /api/boards/{id}` really removes the board and detaches its agents.
  `DELETE /api/agents/{id}` is a **hard delete** with no archive and no always-on guard — it
  releases the agent's cards and drops its workflow runs, and there is nothing to unarchive
  afterwards. It stops a live (Starting/Running/Stopping) session first, as an operator request, and
  answers 409 `agent_delete_session_live` (row kept) when that session is still live afterwards,
  because the agent row is the session's only owner (CARD-0691). Grepping for `MapDelete` and stopping there is how an archive gets done as a delete.

## Card relationship commands (CARD-0100)

Use `scripts/antiphon card block CARD-0051 --blocked-by CARD-0049` and
`scripts/antiphon card unblock CARD-0051 --blocked-by CARD-0049`. Reason is optional;
`--reason-file <path>` reads UTF-8 text, and `--by <name>` supplies the actor.
`block --related-board <name|guid>` fences the blocker lookup. `--board` scopes the
blocked card. `--token` supplies an explicit compare-and-swap token; otherwise the
command fetches the card token. `unblock` matches `relatedIdentifier` (ignoring case) and refuses
zero or multiple matches. `--json` emits the API response.

The coverage below runs the command (`Antiphon.Nightly.CardCli`) in process against a stub transport (`CardRelationshipScriptTests`).

| Behaviour | Named test | What it asserts or does not cover |
|---|---|---|
| Add a blocker | `Block_reads_the_card_then_posts_the_relationship_body_with_the_fetched_token` | Request order, literal POST fields, fetched/explicit token, UTF-8 reason file, named related board and JSON response |
| Remove a blocker | `Unblock_resolves_the_row_by_relatedIdentifier_and_posts_remove` | Identifier rather than title selects the remove route; fetched token and absent optional fields |
| Display available relationships | `Get_and_history_print_blocked_by_blocks_and_relationship_rows` | With a successful relationship read: `blocked by  CARD-0049 (InProgress)`, `blocked by  CARD-0048 (resolved: Done)`, `blocks      CARD-0052`, history `-> CARD-0049`; `get --json` retains the card payload |
| Get with an absent relationship route | `Get_prints_the_card_when_relationships_returns_an_empty_404` | Empty-body 404 still prints the card and exactly `relationships: unavailable`, exits 0, and leaves stderr empty |
| Get with a failed relationship read | `Get_prints_the_card_and_warns_when_relationships_returns_500` | HTTP 500 still prints the card and exactly `relationships: unavailable`, exits 0, and warns on stderr |
| Block with an absent relationship route | `Block_fails_loudly_when_relationships_returns_404` | POST 404 remains a nonzero exit with the server's problem detail/code and no success output |
| Missing blocker | `Unblock_without_a_matching_blocker_exits_non_zero_and_names_the_current_blockers` | Nonzero exit, current blockers named and no POST |
| Multiple matching identifiers; remove reason/actor | Not covered by a command test | The command refuses multiple matches and sends optional `reason`/`removedBy` on removal |
| Cycle/duplicate refusal from the API | `CardRelationshipApiTests.Relationship_write_refusal_table`, `Duplicate_pair_is_409_card_relationship_exists` | API 409 codes `card_relationship_cycle` / `card_relationship_exists`; command propagation is not covered by these tests |
| Existing list/search | `CardListSearchScriptTests` | Paging, filtering, JSON shapes and request scope/header regression |

## Typed input goes through the queue

`GET /api/agent-tasks/{id:guid}/inputs/{eventId:guid}` returns the full LF-normalized
refinement or blocked-reply body as `text/plain; charset=utf-8` with `Cache-Control: no-store`.
It requires `X-Antiphon-Task-Token` for that exact task and recipient session. A missing,
stale or unrelated task credential is refused; an absent, mismatched, non-input or legacy
event is 404. The ordinary task/event DTO does not include this body. A runner pointer
uses its `ANTIPHON_API` base and `ANTIPHON_TASK_TOKEN` header at execution time; it never
embeds the token in the prompt or URL. Confirm runner API reachability during activation.

For a wedged head, inspect `GET /api/sessions/{id}/queue`: `deliveryAttempts` reaches the cap and
`parked: true` means automatic delivery skips that row (CARD-0501). Parking may fill the count up, so it is not how
often the message was typed. `parkedText` says why it is parked and whether "Send now" works at this moment (CARD-2837).
To clear a reviewed row, use `DELETE /api/sessions/{id}/queue/{messageId}`; the row id comes from
that queue response. Terminal-task briefs with an empty composer are canceled by the next flush.

`POST /api/sessions/{id}/messages` with `{"body":"...","mode":"Now"|"WhenIdle"}` (default
`WhenIdle`, which holds until the agent finishes its turn). That queue owns the delivery contract —
LF, bracketed paste, and a separate Enter — and the delivery verification that goes with it.

For a standing Grok agent, use `scripts/antiphon delegate refine --session <session-guid> "correction" --interrupt`
only when a person or the caller explicitly wants to stop the running turn. Omit `--interrupt` to wait for idle.
The API equivalent is `POST /api/sessions/{id}/messages` with
`{"body":"correction","mode":"WhenIdle","interruptCurrentTurn":true,"requestId":"<fresh-guid>"}`.
Reuse that request id for a retry. A fresh command queues a new message.

The session id and `interruptedPromptSequence` identify the turn whose work may be lost. Look up that
prompt in the session transcript. `interruptWritten` reports the key. A value of `written` means the key
was sent. With `not-confirmed:unknown` it may have been sent. In either case wait for a turn end before
asking for another interrupt. A refusal leaves the message queued. `refinementDelivered` stays `pending`
until the transcript confirms the message. A rules read that is due goes first.

To correct a working delegate, use `scripts/antiphon delegate refine <taskId> "correction" --now`
or POST `{"message":"correction","now":true}` to `/api/agent-tasks/{id}/refine`.
This promotes the same marked queue row. A complete Claude `QueuedUserPrompt` at a tool
boundary counts as a receipt. A queue enqueue event alone does not. A draft, dialog or
working Grok session can hold delivery. HTTP 409 can also mean the text was typed and
confirmation is still pending. Read `delegate status <taskId>` and the session queue.
Code `input_delivery_unknown` says that nobody knows whether the text was submitted (CARD-2797).
Do not send a second correction. For a parked Pending row, POST
`/api/sessions/{id}/messages/{messageId}/send-now` to reconcile and retry that row.
HTTP 503 with code `input_not_sent` says that the runner could not be reached and nothing was sent:
if the session queue shows the row, leave it there, otherwise send the correction again.
HTTP 413 with code `input_too_long` says that the text is above the limit of the connection to the runner
(16 MiB for the whole frame). Nothing was sent, and no later try can send it: remove the row and shorten the text.

For a phone-home session, Mode `Now` and
`POST /api/sessions/{id}/messages/{messageId}/send-now` return retryable HTTP 503 with code
`phone_home_unavailable` while the runner cannot dispatch (before first List, reconnecting,
closed socket or expired lease). This refusal means no body was sent: Now inserts nothing and
send-now preserves the queued row and all previous attempt evidence. A connection loss after
body transmission retains that evidence for queue recovery; do not replay uncertain input as a
new message. Stale inventory alone does not refuse an otherwise dispatchable connection.
`WhenIdle` input remains accepted during an outage. Accepted @mentions use the same durable
queue, one occurrence per turn; their activity event is acceptance, not a delivery receipt.
Pending membership is cached for five seconds; a known active session omitted by that cache is
still unknown until the runner supplies authoritative inventory.

`POST /api/sessions/{id}/input` (`{"input":"..."}`) is a raw keystroke bypass, and the runner's
`POST :17204/sessions/{id}/input` is a further bypass beneath that. Neither is for work bodies:
they skip the paste contract and nothing records whether the prompt landed. CARD-0514 automatic
`/remote-control` and idle Esc use `POST :17204/sessions/{id}/conditional-input` with
`expectedAcceptedStartedAt` and `expectedLastSequence` when the runner advertises
`conditionalMaintenanceInputV1`; a 404 or missing capability is Unsupported, never a retry to
`/input`. See [session-runtime-invariants.md](session-runtime-invariants.md) for why, and treat
transcript-confirmed `UserPrompt` evidence — not a screen redraw — as the delivery verdict.

## Killing

`GET /api/attention` includes four CARD-0691 conditions, computed without taking action:

- `PoolDelegateUnreleased` (44, Error): a live pool delegate with no open task, past twice
  `Delegation:PoolReleaseGraceSeconds`. Warm, standing, sourced and mid-turn owners are excluded.
- `SessionStopStuck` (45, Error) covers a session unchanged in Stopping for five minutes
  or any pending runner slot release intent older than five minutes, including when the session
  row is terminal or missing. Evidence distinguishes confirmed live, confirmed absent and unknown.
  It shows the oldest intent's close path and the operator list for the session.
- `SessionUnowned` (46, Warning): a live session older than ten minutes with no card,
  current agent pointer or open task. A historical `StandingAgentId` is evidence only,
  not current ownership. Remote sessions require confirmed live inventory; an unknown
  CARD-0679 remote session is never inferred to be a leak.
- `ZombieCensusReport` (47, Warning): one row per candidate class (PoolExpired, EndedButAlive,
  Unclaimed) in the last successful local OS census, with count, up to five pid/agent/session
  examples and generation time. Absent before the first successful run; a failed run retains
  the previous timestamp. PtyHost surplus remains the existing `PtyHostCensusDiverged` alert
  and `reap-orphaned-pty-hosts` command surface, not a new census classifier.

The three row-derived conditions include server2. The Windows OS census remains local-only.
`RunnerConsulted` refers to the local list; remote evidence uses CARD-0679's cached inventory.
All four conditions are read-only and offer inspection, never automatic cleanup.
Overlapping session leak conditions produce one row per session: `SessionStopStuck` takes
precedence over `PoolDelegateUnreleased`, then `SessionUnowned`; the other conditions' evidence
is attached to that row. Session-only inspection opens `/attention?session=<id>` and reads the
transcript. Census inspection opens `/attention?census=zombie-census:<class>` and shows the full
`censusCandidates` list from the same dated snapshot, including candidates beyond the five-example
preview and links to identified sessions. A resolved condition disappears on the next feed read.

`POST /api/agents/{id}/stop` is the front door for a named agent; `POST /api/sessions/{id}/kill`
kills one session and records `OperatorRequest` as the termination source. The session summary
now carries `terminationSource`; `Unknown` on a row closed after CARD-0316 ships is a bug to
file, not a state. The runner's
`POST :17204/sessions/{id}/kill` and `POST :17204/sessions/kill-all` bypass all of that
bookkeeping — last resort only, and `kill-all` is scorched earth across every session on the box.

A released process must end in one of three states — killed, pooled warm, or owned by a standing
agent (CARD-0221). A stalled session is a detection and decision state, never an automatic kill.

### Close a runner slot release intent (CARD-2078)

Find the oldest intent ID in the `SessionStopStuck` evidence, or page through
`GET /api/session-runners/slots/release-intents`. The list includes all open direct releases,
legacy orphan sweeps, generation-conditional deferred kills and withheld Linux custody releases
at any age. To narrow the list
use `runnerId` (exact, including retired runners) or `sessionId`. `limit` defaults to 100 and
accepts 1–200. Pass the returned `nextAfter` as `after` with the same filters until it is null.

After verifying the outcome,
send `POST /api/session-runners/slots/release-intents/{intentId}/close` with
`{ "requester": "your name or operator handle", "evidence": "what you verified" }`.
Both fields are required, and evidence can be up to 2,000 characters.
Closing a deferred kill records that the process is gone and ends the matching Stopping generation, even when the
runner is silent (CARD-2144, CARD-2787). Verify on that host first, including any launch still in progress.
`GET /api/session-runners/slots/release-intents/{intentId}` reads the same incident history.
All three routes require `X-Antiphon-Operator-Token`.

When verification cleanup receives `custody_host_still_present`, reconciliation
retries dead-host recovery for the original sealed generation at most once every two
minutes while its intent is open. Phone-home retries require a runner that advertises
`verificationDeadHostRecoveryV1`. The runner checks host and cgroup identity before each recovery. After five
minutes the intent contributes to `SessionStopStuck`. A drained cgroup settles the
retry intent. Snapshot removal still requires a valid custody receipt.

The residue `custody_session_busy` means that another command held the session and the runner
sealed nothing. Reconciliation does not repeat the seal. Repeat the cleanup, and stop the session if the
answer persists (CARD-2791).

Closing records the supplied requester, server time and evidence in the incident's terminal
`failureReason`. It sends no runner command. A kill already sent may finish, and a terminal intent
returns 409 `runner_slot_intent_settled` on close. The pending-intent condition clears on the
next attention read once its aged pending intents settle. An independent Stopping condition can persist.
Pending intents survive both retention sweeps. Terminal history follows the age and count limits,
so an intent created over 30 days ago becomes eligible for deletion on the next sweep after close.

#### Bulk close after verifying runner retirement

After the fixed producer is active, confirm the runner's exact identity and record the retirement
or teardown evidence that proves the listed obligations ended. A temporary outage supplies no
closure evidence. Preview all pages for that exact `runnerId` and save the approved intent IDs,
session IDs, and state markers as a manifest. For backlog specifically from the ghost sweep, select
the direct `pending:<runner>` rows whose message starts with `Failed task ` and contains
`mirror clean and equal to origin, idle since`. Review generation-conditional kills and other
rows against their own evidence before including them.

For each approved ID, POST to its close path using the operator handle and a reason identifying
the retirement record and what it proves. Save the closure responses alongside the manifest
before pruning can remove them. A 409 means reconciliation or another operator settled that
intent first. Check its history and record that outcome. Stop the batch on other errors and
restart from the reviewed manifest after resolving them. Re-list the runner afterward to account
for every remaining open row.

## Not here

Review/files, tracker sync, workflows, gates, channels, settings and delegation routes are in
[antiphon-api.md](antiphon-api.md), which also explains why there is no OpenAPI document.
Delegation is `scripts/antiphon delegate` ([orchestration-loop.md](orchestration-loop.md)); card writes
are `scripts/antiphon card`. There is deliberately **no `scripts/agents.ps1` wrapper** (CARD-0296): this
surface is almost all GET, and the one write that bites must go through the message queue rather
than a script that could quietly reimplement it. If turning an agent name into a guid keeps
hurting, that is a new card, not a helper smuggled in here.

## Card-file publication (CARD-0408)

[Card-file privacy](card-file-privacy.md) owns opt-in settings/status/sync, the
explicit private-notes boundary, private snapshots, revocation and cleanup.
Boards default off and Unknown repository visibility blocks publication. Private
notes do not appear in ordinary DTOs or generated markdown. Outcome and archive
reasons remain public fields on eligible cards. Cleanup pending is independent of
card/session state; disabling the feature freezes existing exports.

Inspect the agent/session and Stop active work before selecting history. Read
`GET /api/agents/{id}/sessions?take=25&before={session-guid}` for bounded metadata history;
`nextBefore` is the next cursor. GET never adopts ownership and Start revalidates it.
POST `/api/agents/{id}/start` with exactly one of `resumeSessionId`, `retryContinuity:true`,
or `fresh:true`. The first selects an owned Antiphon session GUID; retry uses the current
target after repair; Fresh explicitly creates a new ID and keeps the old row. Acceptance
means queued, not proven recovered. These options do not reset Herdr's independent hold.
`acceptUnverifiedRunner:true` beside any of them (CARD-2787) starts although the runner of the current conversation
cannot say whether its process still lives. It needs `X-Antiphon-Operator-Token` (403 `operator_token_required`). First
make sure on that host that the process is gone: you accept that both may work until that runner is back and Antiphon
stops the old one. It never overrides a process that a runner lists as alive. The refusal names the route that stops it:
`POST /api/sessions/{id}/kill`, or the slot release when the runner holds another generation than the session row.

Historical ownership is the immutable physical standing-agent ID, or unambiguous legacy
current-pointer, task execution or Crash/RestartScheduled/Recovered incident evidence.
ParentSessionId, cwd, name and knowledge of an ID never prove ownership. Missing or
contradictory evidence refuses `standing_resume_owner_unproven`; a different stamped
owner refuses `standing_resume_not_owned`. Deleting/recreating a name does not transfer
ownership. This cannot reconstruct native history overwritten by the former same-ID fallback.

Selecting older history refuses live/queued sessions, pending card work and open execution
assignments. Only never-attempted pending non-rules input moves, appended in source order
after the target queue. Any delivery baseline, timestamp, verdict or settlement evidence
refuses the switch (including manual Fresh) with `standing_resume_delivery_pending`.
Only the launch note of the source is excepted: the accepted switch cancels it (CARD-2800).
Resolve that input using existing queue controls. Transcript and task history stay separate.
CARD-2685 exception: a manual plain or Fresh Start whose locked hold is `NativeSessionMissing` on the
current pointer skips only this veto. Never-attempted rows move; unconfirmed Sent and attempted Pending
rows stay on the old session unchanged (not resent, not deleted) until ordinary queue retention.
Selection, automatic Fresh and Fresh on any other hold or none keep the veto.

CARD-1379: land queue positions reflect the complete reconciled ready snapshot,
ordered by original request time and ordinal request ID. During startup or a
failed reconciliation, no provisional waiting position is asserted. Held work
retains its original age and is eligible for one attempt per periodic sweep;
eligible later work can proceed.
Repository release and verification-window opening also wake the serial
dispatcher. It services at most eight ready candidates through normal claim
checks at a safe boundary, then returns to ordinary work. This is a wakeup and
acquisition opportunity, not a fixed dispatch-latency guarantee.

Land detail also includes `landRequest`: request/hold/progress clocks, holder, attempts,
reconciliation disagreement, source SHAs, `sourceRefusalReason`, terminal failure
(`terminalFailureCode`, `failureDiagnosticId`, `failureExceptionType`) and safe source-inspection
metadata (`sourceDiagnosticCommand`, `sourceDiagnosticExitCode`, `sourceDiagnosticCode`,
`sourceDiagnosticExceptionType`). Inspection metadata is a generated command/exit/code, never
captured stderr. POST land returns additive `requestId` and `notification`.
Repeated inactive pending requests preserve age and identity. `scripts/antiphon delegate status`
prints delegate, land, candidate/refusal/execution-failure/inspection, publication/cleanup,
`Landing reason:` from the operation, and receipt separately. A land hold's `Reason:` line
is `holdReasonCode; holder …; holdDetail` — including `git_index_lock_stale` /
`git_index_lock_held` with the lock path and `Remove-Item` in the detail.
`repository_lease_yielded_to_dispatch` (CARD-0672 D-2) means the land stood aside at admission,
before taking the repository mutation lease, because a queued dispatch (or a settlement sync) is
waiting for it; the detail names the waiters' short ids and purposes. It resolves within a land
sweep, sends no caller note, and is a `LandHeld` attention item or a `LandAged` row only once the
yield itself is older than `Delegation:LandWarningSeconds`. A land yields for at most
`Delegation:LandYieldToDispatchMaxSeconds` (default 90, 0 disables) and then proceeds with one
`Warning` "yield budget exhausted". Admission (or a terminal outcome) ends that budget, so a retry
of the same request yields again on a fresh one. Missing optional fields from an
older server print no false failure line. The Attention view
projects held and aged requests and unresolved receipts independently of task openness.

## Post-land verification (CARD-0478)

An implementation card may be Done after ordinary V/R, separate Review, confirmed publication,
a durable linked companion obligation and explicit deployment/acceptance conditions. Its close
reason names C/O/L, Review and pending Mutation; it does not claim PC-clean. The ordinary
same-board companion tracks SourceLanding Mutation independently. No new CardStatus is added,
no successful task automatically closes it, and findings never automatically reopen the original.
Use the explicit commissioning/resumption/triage recipe in [orchestration-loop.md](orchestration-loop.md).
Canceled/superseded verification records reason and successor, never Done/Clean. Decisions belong
on existing move/reopen revisions and attention, never an alert sink.

`POST /api/agent-tasks` accepts optional `repairSourceTaskId` (full GUID), exposed by
`scripts/antiphon delegate create --repair-source`. Only a fresh Worker/Code/Worktree task may carry it. The owner must
be an authorized Code/Worktree task in the same project and git common directory.
`GET /api/agent-tasks/{id}` exposes `repairSourceTaskId` and `progressEvidence`
(`assessment`, `reason`, `sources[].origin` / `ownerTaskId` / `commit`). Land on a repair task
returns 409 `repair_source_landing_owner_required`.
For a successful RepairSource with a Failed original owner, use an owner-bound Clean
Final/Full Review and explicit owner self recovery; the exact command and publication
checks are in [RepairSource succeeded; owner Failed](orchestration-loop.md#repairsource-failed-owner-recovery).

`POST /api/agent-tasks` also accepts optional `reviewSubjectTaskId` (full GUID, CARD-2526), exposed by
`scripts/antiphon delegate create --review-subject`. It declares the only landing owner a Review's evidence may bind to,
and the evidence binds only when the Review's own checkout base equals the reviewed SHA. 422 codes:
`review_subject_mode` (not a fresh Worker Review Worktree with `--start-ref` or `--base-task`, or combined with a
follow-up, agent pin, RepairSource, SourceLanding or Interim round), `review_subject_not_found` (no such task, or outside
the caller's roots) and `review_subject_invalid` (not a Code/Debug Worktree owner with branch and repository, a repair or
SourceLanding task, another project or card, or another git common directory). An unbound Clean Review's completion
note carries `review-evidence-warning=review_evidence_subject_unauthorized`, `_subject_not_declared` or
`_declared_base_mismatch`.
Dispatch refuses a `repairSourceTaskId` whose desktop owner ref is behind origin with
`repair_source_owner_remote_ahead`, or diverged with `repair_source_owner_diverged`. Its failure
reason gives both SHAs and directs a fresh `--worktree --start-ref <remote-sha>` task to the reviewed
`land <owner> --from-task <repair>` adoption route. An unreachable origin leaves the desktop base
in place and emits an `owner remote unobserved` warning.

`POST /api/agent-tasks` accepts optional `worktreeBaseRequestedRef` (CARD-0613), exposed by
`scripts/antiphon delegate create --start-ref`. It is the commit-ish the task's OWN fresh worktree branch is cut at:
a branch, a remote-tracking ref, a commit tag or a SHA that the server's repository can already
resolve locally, or a full 40/64-hex SHA only origin has (no remote URL is accepted) - prefer a
full SHA for a reproducible continuation. CARD-0666: a full SHA missing locally is fetched from
origin once, at create, before the row exists, under the repository mutation lease (purpose
`start-ref-fetch`) and one 30s network deadline shared by the lease wait, the fetch and an
`ls-remote` probe; dispatch never fetches. Each refusal has its own code: 422
`worktree_start_ref_not_full_sha` (a short SHA or name missing locally), `_not_commit`,
`_no_origin`, `_not_on_origin`; 503 `_fetch_failed` (origin unreachable or auth), `_fetch_timeout`,
and `_repository_busy` (another operation held the lease for the whole deadline; nothing was
fetched). It requires an explicitly requested Worktree and is refused 422
`worktree_start_ref_mode` alongside `Shared`/`ReadOnly`/an omitted workspace, an agent pin
(`agentId`/`agent`), `followUpOnTask`, `repairSourceTaskId` or `sourceLandingOperationId` - the
last two already carry authoritative structured bases. Blank, outer whitespace, a control
character, a leading `-` or more than 300 characters is 422 `worktree_start_ref_invalid`; the
value is never truncated or normalized. A selector that names no commit is refused at create; one
that no longer resolves at provisioning (`worktree_base_ref_unresolved`) refuses provisioning and
fails the task, never falling back to master. `GET /api/agent-tasks/{id}` exposes
`worktreeBaseRequestedRef` alongside the recorded `worktreeBaseRef`, `worktreeBaseSource`
(`Explicit`) and `worktreeBaseSha`; the requested value is the caller's ask and the recorded ones
are what provisioning actually used, so a reuse cannot relabel the first decision. StartRef never
sets `mergeTargetRef` and never takes over the named branch, which stays checked out wherever it
already is.

CARD-0442: a new card-bound Worktree selects a clean, quiescent same-card unlanded
commit when one eligible tip exists. `POST /api/agent-tasks` returns a `worktreeBase`
preview before dispatch. `worktreeBaseTask` (task GUID or unique short ID) selects a
specific same-card source; `freshWorktree: true` deliberately starts at the target.
They are exclusive and require a fresh Worktree. Divergent eligible tips produce 409
`worktree_base_ambiguous` with candidate identities; an invalid explicit source
produces 422 `worktree_base_source_invalid`. Dispatch resolves again and records the
actual `worktreeBaseTaskId`, `worktreeBaseBranch`, `worktreeBaseSha` and source in task
detail and the creation event. A pending sibling land continues to hold dispatch.

Same-card base inspection skips Git for non-Succeeded rows unless a row has a pending land
request or was explicitly selected with `--base-task`. It reads branch tips and target-contained
branches in batches, then checks checkout safety only for tips that can win. The default
inspection budget is 5 seconds. If dispatch cannot finish an Auto inspection, it blocks a
Review or a task whose create preview selected a source; the block names the previewed
source and explicit retry flags. A fresh Code task previewed at the target retains its
target fallback.

Review-evidence land 409 details name the evidence ID, recorded subject/ref/SHA, required
owner or adoption source/ref/SHA, and the fitting `--from-task` or `--recover-reviewed-source`
shape. The same detail appears in asynchronous refusal status. A Worktree task whose job is a
commit (Plan, Docs or Commit), or whose brief asked for one, succeeds with a caller-visible
`progress=none` warning when nothing was pushed. The line keeps
`progress=none; reason=<reason>; ref=<fullRef> still at <confirmedSha>`. A review, an
investigation or a check that was not asked to commit shows no such line. Code keeps its own
no-progress failure and does not add this warning.

`GET /api/agent-tasks/{id}`'s `progressEvidence.sources[]` adds `origin: "PrimaryAlternate"` and
`observedRef` (CARD-0613). That origin means post-dispatch work was proved in the task's own
registered checkout while it was off its expected ref, detached, or on a branch reset into a
divergent lineage; `observedRef` is the ref it was actually on, or null for a detached HEAD.
An alternate positive prevents a false `CompletedWithoutProgress` settlement and authorizes
nothing else - it never merges the branch back, and landing stays the explicit `land` path.

`POST /api/agent-tasks` answers 400 `…could not be converted… Path: $.role` only for a name the served build's enum lacks; on master every scripted role binds (`AgentTaskRoleBindingTests`), so that 400 means the served build predates the value: check `GET /api/version` against HEAD and restart (CARD-0493).

CARD-0544 (dormant: `InterimVerification:Enabled=false`, every card `FullOnly`): `POST /api/agent-tasks`
accepts optional `verificationRound` (`Final` | `Interim`), `verificationSubjectTaskId`,
`verificationBaselineOutcomeId` and `verificationSelection` (`artifactPath`, `artifactCommitSha`,
`section`); `scripts/antiphon delegate create --verification-round/--verification-subject/--verification-baseline-outcome/--verification-selection-file`.
New Code/Review tasks carry profile v1 (Final unless Interim is requested and admitted). Interim
admission refuses 409 with `verification_round_role`, `verification_round_invalid`,
`verification_interim_disallowed`, `verification_baseline_invalid`, `verification_selection_invalid`,
`verification_owner_landing` or `verification_backstop_unready`; a queued Interim that loses
eligibility is held, never relaunched differently. An admitted Interim latches the owner
(`requiresFinalVerificationReview`); land of a latched owner then needs a Clean Final/Full profile-v1
Review for the exact SHA (409 `final_verification_review_required` /
`review_verification_scope_ineligible`, also rechecked by a recovered landing). Interim scope never
approves a land. `GET /api/agent-tasks/{id}` exposes `verification` (version, round, subject,
baseline and reviewed SHA, selection, final-review pending, owner latch, hold reason, readiness time);
stage outcomes expose `verificationProfileVersion`, `commissionedRound` and `ordinaryScopeCompleted`.
Review evidence and stage-outcome reads also expose nullable `reviewedSourceClean`. A clean
Review finding may supply it explicitly with `scripts/antiphon delegate finding --reviewed-source-clean`; omission
stays null. Evidence-backed land refuses false/null with `review_evidence_source_not_clean`,
including unpublished resume. Check checkpoint `report.json` (or a `source.json` written before unit 20) with
`scripts/validate-checkpoint-receipt.ps1` before Review declares true.

For both `/land` and `/land/v2`, a supplied two-parent tip M with current remote master
first can fast-forward intact after normal verification. Review evidence must cover M.
Parent receipts cannot qualify it. For `adoptFromTaskId` naming a land helper, use a
fresh same-card Final/Full Review naming that Succeeded or Failed child and its exact
pushed ref. The helper must start at or carry the prior owner tip. If master advances
without M after direct preparation, `remote_changed_before_push` requires a fresh request.

`POST /api/agent-tasks` accepts optional `sourceLandingOperationId` (full GUID), exposed by
`scripts/antiphon delegate create --source-landing`. Only fresh Worker/Mutation/Worktree with a distinct same-board
companion, same authorized repository/project and structured confirmed publication is accepted.
`GET /api/agent-tasks/{id}` exposes sourceLandingOperationId, sourceLandingSha,
verificationCleanupResidue, verificationCleanupSealId, verificationExecutionRevision,
directory/registration/branch removal facts, and typed verificationExecutions
(executionId, session generation, custodyReason, receipt digest, runnerStoreId).
Same-O Queued/Dispatched/Working/Blocked admission is serialized;
conflict includes the existing task ID. Provider/capacity refusal retains the companion; no fallback.

`POST /api/agent-tasks/{id}/cleanup-verification` (no body), or
`scripts/antiphon delegate cleanup-verification <task-id>`, irreversibly seals terminal sourced task admission
and freezes all accepted generations. It imports exact runner-owned receipt bytes before guarded
removal, returns separate directory/registration/branch facts and residue, and never kills or lands.
Missing/unsupported/unknown custody, live owners, dirty source or unknown outputs retain the tree.
After `custody_session_busy` nothing was sealed on the runner and nothing repeats the seal by itself:
repeat the cleanup, and stop the session if the answer persists.
Repeat cleanup through this endpoint after resolving evidence; never force-remove or delete the
external verification/runner ledgers. A restored Failed/Canceled run can clean without changing
its verdict. See [testing-and-build.md](testing-and-build.md#verification-restoration-contract-card-0478).

## Expectation watchdog status (CARD-0650)

`GET /api/expectation-watchdog?boardId=<guid>&skip=0&take=20` requires `boardId`. It returns the
configured directive's enabled/expiry state, reference faults and digest, last successful scan
and error, lane counts, paged episodes, nudge attempt/receipt/answer sequences and timestamps,
operator debt/publish state and audit comment IDs. A task or capability token can read only its
authorized board/project. The response omits the operator conversation address, secrets and
transcript bodies. An absent or stale successful scan is not proof that the minute Hangfire job is
protecting the board. The route is read-only; ACKs come from the standing agent transcript.

## Routing exhaustion at task creation (CARD-1021)

An otherwise admissible walked-list request with no available approved candidate
follows normal runner selection, including kind/global defaults for Any.
`POST /api/agent-tasks` returns **201 Created**, `status=Blocked`, a durable task
ID, routing warning and frozen placement fields. Blocked creation launches no
session. Created/Blocked events and a source-linked parent note commit with the
task; a queued note is not a delivery receipt. Grouped RoutingExhausted/Error
attention exposes task/card/board evidence. Explicit card binding does not force
a column move or invent a dispatch timestamp.

Track the returned task instead of resubmitting the work or inventing a provider
fallback. The approved list can recover the same task on its frozen host and
platform. Explicit `refuseIfExhausted: true` (scripts/antiphon delegate `--refuse-if-exhausted`)
retains 409 `routing_exhausted` with no task inserted. Single-candidate holds, pin
conflicts and independent placement failures, including no eligible required-OS
host, retain their existing refusals. `runner_platform_unavailable` still means
placement failed; exhaustion alone no longer causes it when a suitable host exists.

Creating a task for a named standing agent (`agent` or `agentId`, and
`scripts/antiphon delegate create --agent`) returns `warning` only when that agent
is AlwaysOn and has no live session, so the dispatcher leaves the task queued.
A live session is the agent's persistent session while it is Starting or Running,
the same statuses the dispatcher and the standing wait use. For a continuity,
Herdr, or boot hold the warning names the agent, the hold kind and the time, and
tells the caller to wait, release the hold, or choose a pool agent (CARD-2774).
An AlwaysOn agent a person has suspended, with no live session, gets one line that
supervision is suspended and no hold time; a boot hold on that suspended agent does
not add the boot hold's time. A named agent that is not AlwaysOn, one that already
has a live session, and a hold that has ended add no such warning. The private hold
note is not included, and the command prints the warning.

### Phone-home event pressure (CARD-1523 / CARD-1524)

A supporting runner advertises `phoneHomeEventWindowV1`. Registration returns an
optional `eventWindow` (version 1, count limit, payload UTF-8 byte limit), bound to
the connection ticket. Status `eventMode` is `window-v1` or `legacy` for a live
remote connection. Both peers must support the capability: an old runner against
a new server and a new runner against an old server both keep legacy hard-limit
closure/reconnect behavior. Deploying only one side does not activate flow control.

The runner waits for cumulative observation credits before acquiring the socket
writer. Heartbeats and RPC replies do not use event credit. The server receive
loop never waits for observer capacity. Four fixed consumers preserve FIFO within
each session; `PhoneHomeRunner:EventConsumerConcurrency` accepts 1–16, default 4.
One is the serial diagnostic fallback, with event credits still enabled.

`pendingEvents` and `pendingEventBytes` include queued and actively observed items;
bytes now mean UTF-8 payload JSON bytes, excluding the frame envelope. End records
label monotonically increasing `ReceivedEvents` and `ReceivedPayloadBytes` as
received totals. Text and structured accounting values come from one snapshot.
`OverflowAt` records the immutable refusal state and incoming size separately
from the later pending-at-end observation. High-water warnings still use pending
values and occur once each at 50% and 90% per connection.

High-water/end diagnostics include fixed event-kind buckets, oldest pending age,
a bounded 16-session producer sample plus an other bucket, and active observer
phases. A still-running phase over one second can warn once per connection per
ten seconds. Runner heartbeats also carry current credit-wait and bounded
subscriber pressure; subscriber bytes include different overhead from window bytes.
These are diagnostic thresholds, not operation cancellation timeouts. Payload text
and transcript contents are excluded.

Finite stalls are protected while the additional events fit the runner subscriber
budget and each event fits the negotiated byte window. Sustained overload still
closes the bounded runner subscription, fails in-flight RPCs with existing typed
semantics, and reconnects through transcript catch-up before eligibility. Credits
are memory flow control, not prompt-delivery evidence. Durable UserPrompt UUIDs
remain the delivery authority; transient output beyond both budgets is not made
durable by this protocol. Activation requires the reviewed server restart and
runner rollout on the rc line, with loaded SHAs and `window-v1` verified directly.

### Claude dialog observation and guarded input (CARD-0680)

Runner snapshots optionally carry `dialog`: runtime epoch, accepted generation,
output sequence, input revision, Clear/Blocked/Unknown, the classified
`screenState`, `adopted`, `inputUncertain`, kind/cancel metadata and optional
submitted-input evidence. Missing metadata means unsupported/Unknown.
The server reads this on demand with a cancellable two-second deadline; it keeps
no cached Clear authority. Snapshot reads do not mutate queue state or send keys.
Those fields name a withhold. They do not authorize a write.

Automated conditional input requires `claudeDialogGuardV1` and sends the exact
snapshot generation/sequence/revision/epoch with `requireClaudeDialogClear=true`.
Refusals include `modal-blocked`, `observation-unknown`, `stale-observation`,
`generation-mismatch` and `unsupported`; none authorizes raw fallback. An unknown
transport acknowledgement is uncertain, not a zero-byte refusal. The interactive
session input endpoint remains intentional input and advances the same revision.
`SessionQueueDto.modalBlockedReason` names the withhold: an observed Claude dialog,
a missing snapshot, an accepted-generation mismatch, uncertain input, an adopted
session, an unreadable screen, or other unavailable evidence. Each pending row
repeats that text as `withholdReason`. A real dialog, a remote-control menu, and
a missing snapshot leave `deliveryAttempts` at 0 and do not write a withhold
record. The other withholds write `withholdCount`, `firstWithheldAt`,
`lastWithheldAt`, and `lastWithholdReason` and leave `deliveryAttempts`,
`lastDeliveryStartedAt`, and `lastDeliveryBaselineSequence` unset. The same
reason does not write again. A later durable withhold with a different reason
advances `withholdCount` and `lastWithheldAt` once and keeps `firstWithheldAt`.
Moving the note to another session clears that record. The record stays after
the withhold ends, so a note that remains pending for another reason can still
show the old withhold. Resolve dialogs interactively or through separately
qualified owner actions; do not force Enter, clear holds by age, or release a seat.

`GET /api/sessions/{id}/pending-notes?since={sequence}&limit={n}` returns pending
notes with sequence greater than `since`, oldest first, at most 100 rows (default
50). The page stops at 256 KiB of body bytes after the first note. `nextSince`
is the last sequence on the page, or `since` when the page is empty. The route
is a read: it does not flush, record a withhold, charge an attempt, or type. A
missing session is 404. Use it to fetch withheld notices without sending input.

A live session collects its OWN held notes with `scripts/antiphon delegate inbox
[--limit N]` (CARD-2719). It calls `POST /api/agent-tasks/caller-notes/collect`
with `{"limit":n}` (default 10, at most 50) and then `POST
/api/agent-tasks/caller-notes/ack` with the printed `{"ids":[...],"leaseUntil":...}`
(the page's own `leaseUntil`, at most 50 ids). Both take
the session from the caller's `X-Antiphon-Task-Token`; there is no session
parameter, and a capability token is 403. Collect returns the oldest never-typed
completion, check and system notes, counts the other pending notes in
`remaining`, and leases the page for two minutes through `HoldUntil`, which
the flush already skips. Human turns (operator, channel, mention, scheduled),
supervision input and runtime-owned rows, including deferred original work, are
never collected. Ack applies the same test and takes only rows still carrying
that page's lease stamp, marking them Sent (nothing is typed); a lease that ran
out while the caller read is still taken if nothing touched the row. Everything
else comes back as `notTaken` and stays with the queue. An unacknowledged
page is pending again after its lease. A collected completion report writes the
same parent-read receipt as `delegate status`. `delegate create` prints when
notes to the caller's session are withheld (`callerNotesWithheld` on the
create response) and names `delegate inbox`, `watch` and `status`.

#### Cancel a session's stale notes in one call (CARD-2878)

A session that got nothing for days types every waiting note after its restart.
`scripts/antiphon delegate prune-inbox` counts its own stale notes by kind and age, without
text. `--older-than-hours` sets the age (default 24). Repeat the same command with the
printed `--confirm` value and a `--reason` to cancel exactly the counted notes. For another
session add `--session <guid>`; that needs the operator token. The route is
`POST /api/sessions/{id}/messages/prune` with `{"olderThanHours":24,"include":[],"confirm":"...","reason":"..."}`.
The single `DELETE` keeps its own rules and asks for no token.

A note that arrives after the preview stays. When a counted note was typed, leased or
canceled meanwhile, or the age or kinds differ, nothing is canceled and the answer is 409
`queue_prune_changed` with a fresh `preview`. Repeating a confirmation that was carried out
answers `alreadyDone: true` with the recorded `canceledAt` and `count`. 409 `session_queue_busy`
means that the queue or the session's row was in use; nothing changed, try again. All rows go in
one statement.

Only notes of origin System, Check and Delegation go by default. `kinds` counts them, with notes
about a landing that is over as `Landing`.

`kept` counts what stays, by the first reason that holds:

| Reason | Meaning |
|---|---|
| `attempted` | typed, or perhaps typed; never touched |
| `claimed` | a brief or an answer to this session, a provider-input or capacity wait, or another row that a part of Antiphon owns; use the single `DELETE` |
| `held` | leased by `delegate inbox`, or waiting for a shorter report |
| `newer` | younger than the age, or later than the preview |
| `Ui`, `Channel`, `Mention`, `Scheduled` | people's messages and scheduled prompts; name the kind in `include` to cancel them |
| `OpenTask` | a note about a task that has not ended, such as a question or that it waits for its runner; name it in `include` |
| `OpenLanding` | a note about a landing whose request still waits (held, aged, conflict); name it in `include` |
| `FailedLanding` | a landing that was refused, or is published but left something to repair; name it in `include` |
| `Instructions` | the standing or orchestrator instructions changed. Antiphon tells a session once, so without a new start it would never hear of it; name it in `include` |
| `SupervisionNotice` | a notice about a failed task, a late report or a ceiling; name it in `include` |

What a cancellation does to what hangs on a note is the same as for the single `DELETE`:

- **Finished task:** its report stays with the task (`delegate status`). A failed task stops
  reminding, because a canceled note counts as seen.
- **Land and completion notification:** the next scan sets it to `Canceled`
  (`queue_canceled_unconfirmed`). It is not sent again and leaves the attention list.
  A note that the queue gave up itself, because its text was lost, stays there.
- **Supervision notice** (only when named): the notice ends with `queue_message_canceled` and is
  not sent again. A late report stays in the attention list (CARD-2871).
- **Check note:** it cannot close a compaction episode; a later check does.
- **Schedule** (only when named): the next fire queues a new prompt.

`GET /api/sessions/{id}/messages/canceled?since={sequence}&limit={n}` returns the canceled
messages with their text, paged like `pending-notes`, until data retention removes them. That
time (`QueuedMessageRetentionDays`, 30) counts from the cancellation.
`record` says who pruned them and why. `unread=true` returns only the notes about an ended task
whose result its caller has not read. At the command line this is `scripts/antiphon delegate
inbox --canceled [--unread] [--full] [--since N] [--session <guid>]`; it changes nothing.

#### One line instead of old notes at a restart (CARD-2878)

When a session starts again after its notes were withheld, the first flush does the same by
itself, with the same rules for what stays. Notes that were older than
`Delegation:FoldWithheldNotesAfterHours` (default 24, 0 = off, at most 8760) when the session
started are canceled, and one note takes their place:

    [older notes] 214 note(s) that waited since before this session was started again on ...
    were not typed, because they were older than 24 hours: 150 check(s), 60 task note(s),
    4 system note(s). 3 task(s) among them ended and nobody has read the result, ...

- It names up to 20 unread tasks, newest first, and the command that lists the rest. Their
  results stay owed: caller wakes and keep-six count tasks, not queue rows.
- It happens once for each start (generation), before the first note is typed. The audit record
  `queue-prune` of that start is written in the same transaction, so a server restart or a
  second flush makes no second line.
- Nothing is folded when nothing was withheld before the start. The evidence is a note with
  `FirstWithheldAt`, a note older than the conversation it waits in (a start into another
  conversation moves the notes and clears their marks), or the supervisor's alert that this
  session, or its agent in an earlier one, stopped receiving messages. An agent that was only
  stopped for days and starts fresh gets the line too. A runner that adopts the same process
  again is no new start.
- The line is typed like any other note and is itself never folded. Its commands name the
  session that holds the canceled notes, because the line can move to another conversation.
- When the fold fails, the old notes wait for the next flush and everything else is typed. If it
  keeps failing they stay `Pending`, and the attention list shows them as `PendingNotesAged`.
- `unread` follows the task's caller session: after a move, a result read in the new conversation
  can still be listed as unread.

### Provider input waits (CARD-1518)

`ProviderInputWait` attention is a current, generation-bound diagnosis with drawer,
agent and card navigation. Its caller note is a decision request, not an approval
or cancellation action. Inspect the named session before acting on a delayed note.
A Failed task refuses new Refine and may retain its runner seat indefinitely while
automatic parking/release is disabled. Preserve source and queue evidence first.
Use `scripts\antiphon.cmd runner-slots list --runner-id <observed-runner-id>` to inspect that
binding. An unavailable list is unknown; absence alone does not prove release.
If an authorized operator explicitly chooses release, the existing single-seat
`release --runner-id <observed-runner-id> --session-id <id> --reason <reason>` kills the
process tree and works even without a server session row. Recheck ownership and
retain the audit/result. A replacement task requires separate commissioning.

### Task ceiling holds from the CLI (CARD-1610 S4a)

The role ceiling and the 720-minute caller cap count time outside Blocked.
An accepted answer resumes the remaining budget. A Working hold continues to count.

A declared budget is a create-time field. `POST /api/agent-tasks` accepts
`ceilingMinutes` (1..720) with `ceilingReason` (1..1000 characters, no control
characters). A reason without minutes, or any value outside those bounds, is 422
before any side effect. The created response echoes `requestedCeilingMinutes`.
`scripts/antiphon delegate create --ceiling-minutes 600 --ceiling-reason "long review"` checks the same
rule locally (`ceiling_invalid:`, exit 2) and warns `ceiling_unconfirmed` when an
older server does not echo the value. Follow-ups and children never inherit a
ceiling. Retry keeps the requested value and re-resolves at the next dispatch.

`GET /api/agent-tasks/{id}` always carries `ceilingBudget` (requested, resolved,
source, next bound, cap 720). `ceilingHold` is present while a Working task is
held at its ceiling, and `failedSession` is present while a Failed task still has
a session. `scripts/antiphon delegate status <id>` prints `Ceiling:`, `Ceiling hold:`,
`Phase:`, then `Decide:` (or the final-hold guidance at 720 minutes), and
`Seat:` with the server's own summary. It never claims a seat is held unless the
server says so.

Answer a hold with a typed decision, never an ordinary reply:
`scripts/antiphon delegate reply <id> --ceiling-action Continue|Extend --episode-id <episode>
[--extend-minutes 1..720]`. The body is exactly `ceilingAction`, `episodeId` and
optional `extendMinutes`, with no `origin`, `message` or `round`. The decision
is recorded and the session continues; nothing is typed into it. A moved episode
is 409 `ceiling_episode_stale`: run `status` again. At the final 720-minute hold,
Continue and Extend refuse. An operator may add `--operator-extend --extend-minutes
1..240 --ceiling-reason "..."`. That reads the owner-only operator token file
(`ANTIPHON_OPERATOR_TOKEN_FILE`, else where the server creates it) for that
one request and fails closed with `operator_token_unavailable:` before any
request. Otherwise use `POST /api/agent-tasks/{id}/cancel`. A hold is never
killed or parked automatically.

## Build slots and host load history (CARD-2888)

From a session with the shared broker's `ANTIPHON_BUILD_SLOTS_URL`, run:

```sh
scripts/antiphon build-slot-history
scripts/antiphon build-slot-history --from 2026-12-30T06:00:00Z --to 2026-12-30T07:00:00Z --csv
```

The command issues one GET to `$ANTIPHON_BUILD_SLOTS_URL/history`. Omit both
timestamps for the last hour, or give a half-open UTC window of up to seven days.
The default table shows slot events and matching host metrics by UTC minute.
CSV includes full request and lease IDs, precise event timestamps and the join
minute. Minutes with a host sample and no slot event get their own row. Blank
fields indicate unavailable readings. The receipt time for an abandoned waiter
is when the broker detected silence. Its wait runs through its last poll.
Release and reap rows include elapsed hold time. The requested row starts when
the acquire enters the broker's queue. The first refusal adds one `busy` or
`memory_floor` row with the same request ID. Later polls and retries of held
leases add no rows. A rejected invalid acquire has a single `invalid` row.
The broker and wrapper log only the categories `build`, `test`, `checkpoint row`,
`index` and `other` for labels, including those sent by older clients. History
and exports use the same categories. The live listing keeps the caller's label.
An HTTP 400 ends the command with exit 2 before retry or child launch.
Use the request ID to follow a lifecycle. CSV goes to stdout and notices to stderr.

The shared broker uses its existing `BuildSlotsOnly` profile. The new image
samples one-minute load, CPU busy since the previous sample and available
memory in MiB once per minute. The first CPU value is blank. The host load
sample has no disk activity metric. No rollout setting or mount changes.

The broker holds up to seven days in memory, capped at 98,304
slot events and 10,081 host samples. Old records age out on the minute tick.
An event overflow evicts the oldest event and flags affected queries. The API's
`droppedEvents` and the CLI's stderr count those losses since broker startup.
The broker publishes each event in a fixed-size ring. Readers and minute expiry
share a lock that admission never takes. There
are zero disk writes for this history. Recreating the broker discards its history.
The CLI prints the broker start and earliest retained time. There is no backfill.

On the older shared broker a 405 with `Allow: DELETE` on a diagnostic suffix
means that image lacks the GET route. Use the [shared broker rollout window](docker-stack.md#shared-build-slot-broker-probe)
for broker activation. The joined read needs the updated CLI and broker only.
The standing runner collector and server history have their own activation and
retention. For the server route, `binding-unknown` indicates that no single
effective runner binding resolved at read time. The server returns it before
looking up samples. The binding and ingest procedure is in the
[host-load activation plan](superpowers/plans/2026-11-16-card-1893-activation-plan.md).

## Host load telemetry (CARD-1514 S1)

`scripts\antiphon.cmd host-load --json` reads the live global runner
preference and catalogue, then `GET /api/hosts/{runnerId}/load`. `--host-id` selects
an explicit catalogue entry; `--project <guid> --role Code` requests scoped advice.
The command issues GETs only. It reads `ANTIPHON_API` and forwards the task token
in its header. JSON stdout contains one value; errors leave stdout empty and
return nonzero. Human output labels the recommendation as **MORE tasks**.

The current response contains the original sample identity/time, age, last-hour
avg/min/max/p95 and coverage, authority identity/counts, provisional thresholds
(command 85%, dispatch 75%), and advisory additional capacity. Unknown/stale or
partial pressure yields zero advice with reasons. An omitted project/role is
`hostOnly` and names the missing constraints. This shadow projection does not
change task admission, the build-slot broker, runner eligibility or budgets.

History is `GET /api/hosts/{runnerId}/load/history?from=<ISO8601>&to=<ISO8601>&resolution=raw|hour&limit=720`.
Raw windows are at most seven days; hourly windows at most 90 days. The page cap
is 2,000 and `nextCursor` binds the host binding, interval and resolution. Keep
the original query when continuing a page. Raw source identities survive retries;
missing history/coverage is explicit. Hourly and long-task histograms retain exact
sum/count/min/max and declare approximate p95/error after raw expiry.

`GET /api/agent-tasks/{id}/load?attempt=<n>` uses the existing task-status read
scope and reports ambient host load at accepted session start, during and at end.
Overlapping windows do not claim exclusive task CPU. Historical events without
snapshots and reused sessions without a new accepted start remain incomplete.

Runner settings live under `SessionRunner:HostStats`: `HistoryEnabled`,
`HistoryPath` (a durable private state volume outside checkout/worktrees),
`RunnerId`, `PhysicalHostKey`, `BindingRevision`, `SourceEpoch`, `AuthorityId` and
`AuthorityEndpoint`. An absent history path uses local application data; an empty
path is invalid. Configure server `HostLoadHistory:Bindings` with the matching
runner, physical key, revision, source epoch, primary flag and half-open validity
interval. Only one collector is primary for a physical host/epoch. Raw retention
is seven days, hourly/terminal-task retention 90 days; open windows remain.

`HostLoadHistory:IoWaitAttentionHosts` is an opt-in list of physical host keys and
defaults to empty. The Attention feed raises one `HostIoWaitSustained` Warning per
host after at least 61 consecutive committed host observations strictly above
25% iowait over at least five minutes. The same binding must be the sole primary
for that physical host across epochs both at the sample timestamp and at
publication. An overlap at the sample timestamp excludes the observation even
if the competing binding expires before publication. Verify the binding and compare six
minutes of runner and server raw history for identity, gaps, ingest lag and
sample age before enabling a host.

An observation must arrive within 30 seconds of its sample time. Consecutive
observations can be at most 10 seconds apart. An open item clears after at least
13 consecutive observations at or below 15% over at least 60 seconds. Missing
or invalid telemetry interrupts qualification or recovery. An open item remains
visible, shows the last valid reading and time, and marks the current value
unknown when the next authoritative observation has unknown metric scope or an
invalid reading, or the last valid reading ages past 30 seconds.

A runner restart interrupts a streak and preserves any open item's identity.
A server restart resets the in-memory projection. Only fresh observations from
the new server process count toward a full window, so sustained pressure can
reappear under a new key. Activation requires a server restart.

On server2 (CARD-1893) the standing runner sets `HistoryPath` to `/state/host-load` on its
runner-state volume, `PhysicalHostKey` `server2`, `BindingRevision` `1`, a literal
`SourceEpoch` GUID and `AuthorityId` `server2-build-slots` in
`docker-compose.server2-runner.yml`; the server binding repeats the key, revision and epoch.
The server2 temp runner (`server2-temp`) sets `HistoryEnabled` to `"false"` and sets no `HistoryPath`,
so it opens no spool and gets no cursor row. Rollouts of a collector-bearing SHA follow the runner
hold in [docker-stack.md](docker-stack.md) (`scripts/c1893-runner-hold.sh`).

The actual shared broker exposes additive `GET /build-slots/host-load`, including
in `BuildSlotsOnly` mode. Configure its physical key/authority ID under the same
HostStats section. Missing identity remains unknown. A runner with inherited
`ANTIPHON_BUILD_SLOTS_URL` reads that URL plus `/host-load`; an explicit
`AuthorityEndpoint` is used verbatim. Failure never substitutes the local count.
The runner's separate `GET /host-stats/history` and phone-home operation 50 carry
at most 120 records/1 MiB. Receipt acknowledgement follows the committed server
cursor; bounded spool eviction leaves persistent gap evidence. Existing v1 live
host-stat routes and operation ordinals are retained.

Each sample may also carry `topConsumers`: at most eight processes ranked by CPU
delta over the sample window, across the host pid namespace. A row is `pid`,
`startTicks`, `name` (executable basename only), `role` (`compiler`, `build`,
`test`, `agent-cli`, `antiphon-runner`, `pty-host`, `docker`, or `other`),
`cpuCores` (null until a second sample can form a delta; one full core is 1.0),
and `rssBytes`. Command lines and environment are not stored. `schemaVersion`
stays 1. A stored sample that predates the field deserializes with an empty list.
The canonical ingest hash omits an absent or empty `topConsumers` array, so that
replay keeps the pre-upgrade identity. A different non-empty list still conflicts.
The scan is not on the sampler tick. It runs on `TopConsumerScanIntervalMs`
(default 5 seconds). The tick reads the latest cached rows. A scan that spends
about 10 ms of thread CPU stops and sets `topConsumersTruncated`. `topConsumersAgeSeconds`
is absent until a scan exists. `topConsumersStale` is true when that age is more
than twice the cadence. Age, truncated, and stale are omitted when they are the
default, so a pre-upgrade payload hash does not change.
Eight public-wire rows add 743 bytes to a sample (923 bytes with an empty
`topConsumers` array, 1666 bytes with eight rows). One hundred twenty such
samples are 199920 bytes, under the 1 MiB history-chunk cap, so the 120-record
cap binds first. The CapsPersist fixture still caps the spool at 8192 bytes;
one eight-row sample fits inside that fixture. Those caps are unchanged.
`GET /host-stats` repeats the same rows on `current.topConsumers`. The `processes`
list remains only `runner`, `session`, and `pty-host`.

## Switch the master CI check on (CARD-0271)

The check stays off until `MasterCiSweep:Repository` is set. While
`Hangfire:ServerEnabled` is true, server startup registers the recurring job
`antiphon:master-ci-sweep` (`MasterCiSweep:RecurringJobId`) on
`MasterCiSweep:Cron`. The default cron is `*/5 * * * *`. Startup is what adds
or removes the job, so a settings change applies on the next server start.

Fill in the `MasterCiSweep` section:

- `Repository` is `github.com/OWNER/REPO`. A non-empty value is the switch. A
  value that is not that shape still registers the job, and each read ends
  `InvalidTarget` without starting `gh`.
- `WorkflowId` is the numeric id of the CI workflow
  (`.github/workflows/ci.yml`). Zero or negative ends the read `InvalidTarget`
  without starting `gh`.
- `GhExecutable` is the `gh` binary the server runs. The default is `gh`.
- `TokenPath` is the GitHub sign-in for the account the server runs as. Each
  attempt reads that file and passes the contents only as the child process's
  `GH_TOKEN`, with `GH_HOST` set to `github.com`. The file is one trimmed line
  of printable characters, at most 4 KiB. A missing, empty, or unreadable file
  is signed out (`CredentialUnavailable`): `gh` does not start.
- `Cron` is a five-field cron. The default is every five minutes.

See that it works after the restart. `/hangfire` lists
`antiphon:master-ci-sweep`. Each attempt logs `Master CI read {Outcome}`.
While the latest finished CI push run on `master` failed, timed out, or failed
to start, `GET /api/attention` includes one Error item whose `kind` is
`MasterCiFailed`. The condition key is
`master-ci:<repository>:<workflowId>:master` and the title is
`Master CI red: run #<number>`. The headline names the attempt, the first
twelve characters of the commit, the conclusion, and the run page. A later
green run, or a green rerun of that same run, removes the row. The row is kept
in memory, so after a restart it is absent until the next successful read. A
failed or signed-out read logs one warning, `Master CI could not be read
({Outcome})`, and keeps the last row until a read succeeds.

Clear `MasterCiSweep:Repository` and restart the server to switch the check
off. Startup removes `antiphon:master-ci-sweep`. The sweep returns before any
GitHub read, and `GET /api/attention` has no `MasterCiFailed` row.
