# CARD-2436: forced runner reset for expendable leftovers

Task: Plan `734dfb47`. Branch: `feat/card-task-734dfb47`. Base: `c9089224cf46eb96d91ed902000a761e8b54ff66`.
The card is the acceptance source. No earlier CARD-2436 plan is on this branch.

Operator request, 2026-12-13: when every session on a runner is a leftover the operator is willing to lose, bring that runner down and start it again, including throwing away the runner volumes after the containers are down.

This plan reuses the force-retire that already kills every live session, including one the server has no row for, and the temp volume recycle that already deletes a closed set under a preview token. It does not add a second killer or a second volume deleter.

Lane: checkpoints are `Any`. They do not pass `--runner` or `--platform`. `GET /api/runner-defaults` and `GET /api/session-runners` were read on 2026-12-13: a global default is set, and more than one runner is registered. The new verbs take the runner id the operator types. They do not default to that global id.

This plan does not add a session that waits for input. The parking checklist does not apply.

## Decisions

### D-1. The kill stays `ForceAsync` → `RetireAsync(force: true)` → `KillAllAsync`

`POST /api/session-runners/{runnerId}/retire` already requires the operator token, a matching `confirmRunnerId`, and a draining runner. `RunnerRetireService.ForceAsync` marks bound server sessions Failed, writes one `RunnerForceRetired` incident, and sends a forced retire. The runner's `RetireAsync` kills every non-exited session when `Force` is true, then `StopAfterReplyAsync` stops the process 250 ms after the reply. A session the server returns 404 for is still in the runner inventory, so `KillAllAsync` already stops it.

Rejected: a new runner route beside `POST /sessions/kill-all`. The runner cannot see tasks, blocked questions, or `AlwaysOn`. Rejected: routing a desktop `restart-session-runner --kill-sessions` through `ForceAsync`. That stamps `RetiredAt` and takes the runner out of scheduling. The desktop command only needs the processes killed.

### D-2. One census, two admissions, one age floor

The census owner is `RunnerRetireService`. For a phone-home runner it reads `GetInventoryAsync` (`SessionId`, `StartedAt`, `Status`, `AgentStatus`) and joins non-terminal `AgentSession` rows, their tasks, and `Agent.AlwaysOn`. A listed non-exited id with no such session row is `server=absent`. Age is `now - StartedAt` from the runner. That is the only clock a 404 session has. The floor is 24 hours, a constant on the service. There is no `--min-age` flag.

Stale admission, used by `restart-session-runner --kill-sessions` and by an apply without the expendable grant:

- every non-exited session is at least 24 hours old
- a known session's task is not `Working` and not `Blocked`
- `Agent.AlwaysOn` is false
- an absent session is idle unless `AgentStatus` is `blocked`
- an absent session has no task workspace, so there is nothing unpublished to check here
- a bound task with `landRequestedAt` or `landStartedAt` set refuses the preview

Expendable admission, used by `deploy-server2 --expendable-leftovers` and by an operator apply of that preview:

- every non-exited session is at least 24 hours old, including `Blocked`, taskless, and `server=absent`
- a queued unbound task refuses the preview; the preview names its id. This plan does not cancel queued work
- a bound in-flight land refuses the preview
- `Agent.AlwaysOn` refuses the orchestrator flag. An operator apply may include it, because the operator token, the typed runner id, and the preview are the human grant the autonomy text already requires

`--allow-younger` is the second flag. It is stored in the preview and is the only way under the floor. An apply cannot set it if the preview did not. The orchestrator text forbids the flag. The command accepts it for an operator.

Rejected: a caller-supplied floor. It becomes a way to set the floor to zero. Rejected: running the host Git audit inside the session kill. Killing a process does not delete the worktree. Publication stays on the existing volume audit.

### D-3. Preview and apply are the existing retire route

`RunnerRetireOperatorRequest` gains `dryRun`, `operationId`, and `allowYounger`. A one-shot body with no operation id is refused `runner_reset_preview_required`. That closes the bypass around the gate. `runner-drain retire` becomes preview, then `--apply`.

Preview (`dryRun: true`) returns the census and an operation id. It does not call `RetireAsync`, does not set `RetiredAt`, and does not write a volume journal. The id is `c2436` plus 32 hex, distinct from `c1008`, and expires 900 seconds after the preview, the same Ready lifetime retire-temp already uses. A volume apply token matches `enabled-c1008…`, so the two tokens cannot be swapped.

The ticket lives in a process singleton `RunnerResetPreviewStore` (operation id, runner id, census digest, `allowYounger`, expiry, reason, requester). Apply recomputes the census and refuses when the digest differs, the id is unknown, foreign, or expired. A server restart drops the ticket and apply refuses. No migration.

Apply then calls the existing `ForceAsync`. In that same save, each open task (`Queued` is not in this set) bound to an admitted session is set `Failed` with the retire reason, so a later `RecycleBoundTasks` census does not still see the leftover `Blocked` task. Queued tasks are not failed. Code uses an existing task-failure method if one already owns that transition and the seat release. It does not add a second cancel pipeline. If no such method exists, the same unit of work that already fails the session rows writes the task status.

The durable audit is the existing `RunnerForceRetired` incident. Its message names the requester, the reason, each session id, its age, `server=known` or `server=absent`, and any volume names and unpublished tips the preview listed. The requester uses the same printable, non-credential rule as workspace-slot release. The operator token is never stored.

`RunnerForceRetired` is `Warning`. The recent-incident attention projection keeps `Severity >= Error`, so that incident does not appear there. Append `AttentionKind.OperatorRunnerReset = 67` (next integer after `HostIoWaitSustained = 66`; if master has appended past 66, use the next free integer and pin it). Project one attention row per such incident in the last 24 hours. Do not renumber. Do not add the kind to `LIVENESS_KINDS` or `CENSUS_CLOSED`. Warning severity already lands in the review home bucket through `groupOf`.

Deletion test for the store: the retire endpoint is the only caller. The CLI calls the HTTP route. Removing the store would leave either an ungated `ForceAsync` or a permanent refuse. The 900-second one-time ticket is the contract that keeps the seam.

### D-4. Volume destruction stays `c1008_recycle`

Temp's destroy set is already the four names in `scripts/c1008-retirement.sh`: `antiphon-runner-temp_runner-state`, `antiphon-runner-temp_dind-data`, `antiphon-runner-temp_runner-tmp`, `antiphon-runner-temp_work`. The host project (`antiphon-runner`) is not in that set. Deleting its `work`, `runner-tmp`, and `dind-data` volumes remains `deploy-server2 --recycle-volumes` plus `ANTIPHON_VOLUME_RETIREMENT_APPLY=enabled-<c1008 id>`. A session reset of the host project kills sessions only.

`c1609_refuse_protected_targets` in `scripts/c590-remote.sh` already refuses `${HOST_PROJECT}_runner-state`, the three cache volumes, and `antiphon_pgdata` with `RecycleProtectedVolume` before any delete. Extend that same case with the other names in `PostgresSnapshot.ProductionVolumes`: `antiphon-server2-postgres_pgdata` and `pgdata`. Secrets are files under the host secrets directory, not volumes. The target builder never emits them. The test asserts the temp target list and a hostile target list.

`--dry-run` stays the existing preview: `would delete:` and `C1609_RETIREMENT state=Ready`, and it removes nothing.

`--accept-listed-loss` is the operator opt-in for a volume whose audit already found unpublished or dirty work. In `c1609_prepare_exchange` (`scripts/c1008-retirement.sh`), audit exit 3 (`RecycleUnpublishedWork`) and exit 4 (`RecycleWorktreeDirty`) reach Ready only when `ANTIPHON_VOLUME_RETIREMENT_ACCEPT_LOSS=enabled-<that c1008 id>` is set and the finding is written on the Ready record. Apply still requires the existing apply token. It re-runs the audit. A finding that was not on that Ready record refuses and asks for a fresh preview. Any other audit exit, including `RecycleGitAuditUnknown` and `reason=registry-missing`, still refuses. Without the variable, exits 3 and 4 refuse exactly as they do today.

The orchestrator may not pass `--accept-listed-loss`. Unpublished work still stops an automatic retire-temp.

Rejected: `docker volume rm` from a new command, and `down -v`. Both can see Postgres and the standing project. Rejected: waiving `RecycleGitAuditUnknown`. An unclassified tree is not a listed leftover.

### D-5. Rollout mode is a flag on `drain-temp`, not a new phase

`deploy-server2 --rolling --phase drain-temp --expendable-leftovers` posts the drain it already posts, then the session preview. When every session is expendable-admitted, it applies that preview's token and then continues the existing `WaitTempContainerRetirement`. The runner process exit and the exited-container removal stay the code that is there now. A session under 24 hours, a queued task, or an in-flight land skips the apply. The phase then waits as it does today and still throws `TempContainerExitTimeout` at the deadline. The flag does not imply `--allow-younger` or `--accept-listed-loss`.

`retire-temp` is unchanged unless the operator also passes `--accept-listed-loss` on that phase's preview and apply.

### D-6. Desktop `--kill-sessions` classifies, then uses the existing kill-all

`RunnerRestartOs.KillSessions` today posts `POST /sessions/kill-all` and then stops every `Antiphon.PtyHost`, with no age check.

New order: `GET /sessions` on the local runner, then the server preview for that runner id. The runner list is who is alive. The server join is the stale admission in D-2. On a stale admission, post the existing kill-all and stop the pty hosts. Do not call `ForceAsync`.

A session under 24 hours refuses the command: no kill-all, no pty stop, exit non-zero. `--allow-younger` records the exception on the preview and then allows the kill-all. If the server cannot be read, the command refuses. `--allow-younger` in that outage is the only bypass: it applies the local age gate only, posts kill-all, and prints one line that idle, blocked, unpublished, and `AlwaysOn` were not checked.

### D-7. `runner-drain retire` no longer defaults a runner id

`status`, `drain`, and `clear` keep their current default. `retire` requires `--runner-id` equal to `--confirm`. A missing `--runner-id` is a usage error. Preview prints the census and the operation id and kills nothing. `--apply <operation-id>` sends the apply. `--allow-younger` is preview-only.

### D-8. Docs keep the stale sentence and add the leftover grant

The pinned `--kill-sessions` sentence in `docs/orchestration-loop.md`, `AGENTS.md`, and the orchestrator skill stays byte-for-byte. It is still the rule for that flag. The owner section gains a following sentence: an orchestrator may pass `--expendable-leftovers` on `drain-temp` when every remaining session on that runner is at least one day old, and it may not pass `--allow-younger` or `--accept-listed-loss`. `docs/docker-stack.md` gate 8 names the flag and the timeout that remains when a session is younger. Gate 9 names `--accept-listed-loss` as operator-only, with `RecycleGitAuditUnknown` unchanged.

`StandingPipelinePolicyDocumentationTests.operational_autonomy_owner_pins_authority_checks_and_human_only_steps` gains an assertion on the new sentence. The short-copy test stays on the unchanged sentence.

## Ground truth

| The card assumes | The code does |
|---|---|
| Per-session stops need a server-known session | `POST /sessions/{id}/kill` and `POST /sessions/kill-all` are runner routes. `ForceAsync` fails only server rows, then `KillAllAsync` kills every live runner session. A 404 session dies only on that bulk kill. |
| `--kill-sessions` kills every live session, and the 24-hour idle policy is not enforced | `RunnerRestart` posts kill-all whenever the flag is set. The comment on the option says the policy is not refused there. |
| `drain-temp` stops at `TempContainerExitTimeout` while leftovers remain | `DrainTemp` sets `retireWhenIdle` and `WaitTempContainerRetirement` throws that refusal at `WaitIdleMinutes`. Idle retire (`TryRetireIdleAsync`) returns while any inventory row is not `Exited`. It never calls `ForceAsync`. |
| `retire-temp` stops on unpublished, dirty, or unknown Git | `c1609_prepare_exchange` maps audit exit 3, 4, and anything else to `RecycleUnpublishedWork`, `RecycleWorktreeDirty`, and `RecycleGitAuditUnknown`. Apply without `enabled-<c1008 id>` refuses `apply-gate-off` before a delete. |
| Postgres, secrets, and the standing runner must stay out of the destroy set | Temp targets are the four temp names. `c1609_refuse_protected_targets` refuses host `runner-state`, three caches, and `antiphon_pgdata`. `antiphon-server2-postgres_pgdata` and `pgdata` are not in that case. Secrets are not volumes. Host `work`, `runner-tmp`, and `dind-data` are deleted only with `--recycle-volumes`. |
| An audit row should be visible | `ForceAsync` writes `RunnerForceRetired` at Warning. Attention's recent-incident rows start at Error, so the incident is stored and not shown. |
| A Blocked leftover blocks the volume census even after its session dies | Open statuses include `Blocked`. A bound open task refuses `RecycleBoundTasks`. `ForceAsync` does not fail the task. |

## Existing tests affected

Public route body and the one-shot retire callers:

- `PhoneHomeRollingRunnerTests.Forced_retire_requires_the_operator_token_and_the_runner_id_confirmation`
- `PhoneHomeRollingRunnerTests.Forced_retire_fails_bound_sessions_writes_an_incident_and_sends_a_forced_retire`

Both post the current one-shot body. S1 makes that body `runner_reset_preview_required`. The helper previews, then applies. The incident assertion stays.

`RunnerRestartOsTests.Kill_sessions_posts_kill_all_then_stops_every_pty_host_and_says_when_the_endpoint_failed` posts kill-all with no list. S1 expects a `GET /sessions` first and a refuse when a session is young.

`RunnerDrainScriptTests` pins the retire body. S1 changes that body to preview and apply, and drops the retire verb's default runner id.

`StandingPipelinePolicyDocumentationTests` pins the stale sentence. S3 adds a sentence and an assertion. The existing sentence stays.

CARD-1782, from `tests/impacted-classes.json` at this base:

| id | Why it matches | Code checkpoints |
|---|---|---|
| `attention-action-contract` | `AttentionDtos.cs` | `UnmarkedWaitingContractTests` method below. The 0..28 prefix allows an append. |
| `contracts` | DTOs, `*Endpoints*.cs`, `client/src/api/**` | Not a Code row. `ContractSnapshotTests` is OptIn, boots SharedApp and Postgres, and no fixture under `client/src/test/fixtures/contract/` names this route or an attention kind. Review runs the impacted row. |
| `nightly-live-lane` | `scripts/lib/Antiphon.Nightly/**` | Not a Code row. `LiveLaneRunnerTests` and `NightlyCoreGoldenTests` are the broad glob. No golden file pins `runner-drain retire`. Review runs the impacted row. |
| `input-delivery-uncertainty` | `AttentionService.cs` is one of several globs | Not a Code row. The new projection is covered by the retire unit tests and `AttentionKindWireTests`. Review runs `AttentionServiceTests` with the rest of that row. |

No migration, no operation-label table, no remote-script statement-budget change beyond the two shell predicates in S2. `RunnerRetireRequest` on the phone-home frame stays `(Force, Reason)`.

## Slices

### S1. Age-filtered kill and server-absent sessions

Files:

- `server/Application/Services/RunnerRetireService.cs`
- `server/Application/Services/RunnerResetPreviewStore.cs` (new)
- `server/Api/Endpoints/SessionRunnerEndpoints.cs`
- `server/Application/Dtos/AttentionDtos.cs`
- `server/Application/Services/AttentionService.cs`
- `client/src/api/attention.ts`
- `client/src/features/attention/attentionVisuals.ts`
- `scripts/lib/Antiphon.Nightly/RunnerDrain.cs`
- `scripts/lib/Antiphon.Nightly/RunnerRestart.cs`
- `scripts/lib/Antiphon.Nightly/RunnerRestartOs.cs`

Tests:

- `tests/Antiphon.Tests/Application/RunnerRetireServiceUnitTests.cs` (extend the in-memory store; `GetInventoryAsync` currently throws)
- `tests/Antiphon.Tests/Application/PhoneHomeRollingRunnerRetireTests.cs`
- `tests/Antiphon.Tests/Scripts/RunnerRestartOsTests.cs`
- `tests/Antiphon.Tests.Scripts/Scripts/RunnerDrainScriptTests.cs`
- `tests/Antiphon.Server.Core.Tests/Application/AttentionKindWireTests.cs`
- `tests/Antiphon.Tests/Application/DelegationUnitTests.cs` (`UnmarkedWaitingContractTests` only)

Witnesses:

- Preview of a runner-listed session with no server row names `server=absent`, its age, and kills nothing.
- Apply of that preview calls the existing forced retire. The unknown session is in the killed set. The incident and an `OperatorRunnerReset` row name it.
- A session younger than 24 hours refuses the apply. The same preview with `allowYounger` applies.
- A foreign id, a stale id, and a changed census refuse. A second apply of a consumed id refuses.
- `restart-session-runner --kill-sessions` does not post kill-all when any listed session is under 24 hours.
- `runner-drain retire` without `--apply` prints the id and does not post the apply body.

### S2. Volume wipe, preview, and token

Files:

- `scripts/c590-remote.sh` (`c1609_refuse_protected_targets` only)
- `scripts/c1008-retirement.sh` (`c1609_prepare_exchange` exits 3 and 4 only)

Tests:

- `tests/Antiphon.Tests/Scripts/VolumeRetirementApplyGateTests.cs`

`RetireRunnerVolumesTests` fakes ssh and does not run `c1609_refuse_protected_targets`. The behavior witness is `VolumeRetirementApplyGateTests` on `C1008HostFixture`. `Close_packet` reads the script text and stays green while the packet still contains the functions.

Witnesses:

- The temp target list equals the four names above. A target list containing `antiphon_pgdata`, `antiphon-server2-postgres_pgdata`, or `pgdata` returns `RecycleProtectedVolume` and removes nothing. A secrets path is not a target.
- Dry-run prints `would delete:` and does not remove a volume.
- With accept-listed-loss, a preview whose audit exits 3 or 4 reaches Ready, names the finding, and removes nothing. Apply with both tokens deletes only after the re-audit matches that finding. An unknown audit exit still refuses. Without the variable, exits 3 and 4 still refuse.

### S3. `drain-temp` mode and the docs

Files:

- `scripts/lib/Antiphon.Nightly/Server2RollingDeploy.cs` (options and `DrainTemp` only)
- `docs/docker-stack.md` (gates 8 and 9)
- `docs/orchestration-loop.md` (autonomy section, new sentence after the pinned stale sentence)
- `tests/Antiphon.Tests.Invariants/StandingPipelinePolicyDocumentationTests.cs`

Tests:

- `tests/Antiphon.Tests.Scripts/Scripts/Server2RollingDriverTests.cs`

Witnesses:

- `--expendable-leftovers` with every session at least 24 hours old previews, applies, and then runs the existing container wait. The host order gains the retire preview and apply before the existing temp-container cleanup.
- The same phase with one session under 24 hours does not apply and still ends `TempContainerExitTimeout`.
- The phase parser rejects the flag as implying `--allow-younger`. The flag is its own switch.
- The new autonomy sentence is present, and the old stale sentence is unchanged.

S3 amendment (Code `ff76ff58`, 2026-12-14). S2's Review left one gap no slice owned: `C590Bridge` forwarded only `ANTIPHON_VOLUME_RETIREMENT_APPLY`, so D-4's accept token reached the host only when set there. S3 owns it as its own commit. `deploy-server2 --phase retire-temp --accept-listed-loss` (retire-temp only) adds `acceptListedLoss: true` to that operation's temp recycle context, `AssertRecycleContext` and `AssertC1008BridgeContext` admit the key only on the temp context and only as `true`, and the bridge exports `ANTIPHON_VOLUME_RETIREMENT_ACCEPT_LOSS='enabled-<that operation id>'` in that one `retire-temp-runner` remote command. A desktop variable of that name is never forwarded. Extra files: `scripts/lib/Antiphon.Nightly/C590Bridge.cs`, and `scripts/lib/Antiphon.Nightly/C727Fakes.cs` (the fake answers the temp retire route from a `tempLeftovers` age list). Witness: `Server2RollingDriverTests.Accept_listed_loss_is_forwarded_only_for_that_temp_operation`, inside CP-3's class filter, so CP-3 executes 44 (Min 43 unchanged). No PC is added: the plumbing is not one of the 23 guards, and Mutation may add one under its missing-control discovery.

## Performance budget

Selection is the checkpoint rows in ### Checkpoints, plus Review's two deferred impacted rows. No full `Antiphon.Tests` assembly, no Unit lane, and no nightly golden class in Code.

New tests start no container. CP-2 reuses `RollingWorld`, which starts the existing testcontainer and an isolated schema. That is the only database start in the closed set. S1 unit tests use the in-memory store and an inventory fake constructed inside the test. Restart and drain tests use the existing loopback stub and recording HTTP. S2 uses `C1008HostFixture`: bash with `docker` rebound to `scripts/fixtures/c1008-fake-docker.sh`. Build time and slot wait are recorded separately from the test body. Teardown is the fixture dispose those classes already have.

Row walls, ceilings, and the measured sample are in ### Cost. No per-test timeout attribute. A row, selection, or run over 30 minutes is a Debug card with the TRX.

## Verification design

Code runs the closed table below, one `--after` invocation per slice, from the assigned worktree, with `--expected-source-sha` set to that slice's commit. The table is the green set. Code commits the new tests so they fail on the current production line, then the fix, then the same rows green. The two existing `Forced_retire_*` methods, plus `Forced_retire_of_a_runner_that_is_not_draining_is_refused`, go red when the one-shot body is refused and green after `PostRetireAsync` previews and then applies. A passing row with zero executed tests is a stub. Exit 0 on a red witness is not red.

Restart impact: none in this task. The server and the runner pick up the route when they next run this commit. A master land is not activation.

### Inspection

| Bodies read | Boundary |
|---|---|
| `RunnerRetireService.ForceAsync`; `SessionRunnerEndpoints` retire; `PhoneHomeCommandDispatcher.RetireAsync`; `SessionRunnerRuntime.KillAllAsync` | One-shot body becomes `runner_reset_preview_required`. Preview does not call `RetireAsync` or stamp `RetiredAt`. Apply recomputes the census and calls the existing `ForceAsync`. `KillAllAsync` stops every non-exited runner session, including `server=absent`. V-1, V-2, V-4, R-1. |
| `RunnerRestartOs.KillSessions` and `RunnerRestartOsTests` | Local `GET /sessions`, then the server preview. Young session: no kill-all and no pty stop. Unreadable server: refuse, unless `--allow-younger` applies the local age gate only and prints that idle, blocked, unpublished, and `AlwaysOn` were not checked. Desktop does not call `ForceAsync`. V-2. |
| `RunnerDrain` retire parse and post | `retire` requires `--runner-id` equal to `--confirm`. Preview prints the operation id and posts no apply body. V-1, V-4. |
| `c1609_refuse_protected_targets`, `c1609_prepare_exchange`, `VolumeRetirementApplyGateTests.Preview` | Temp targets stay the four temp names. Injected `antiphon_pgdata`, `antiphon-server2-postgres_pgdata`, and `pgdata` return `RecycleProtectedVolume` and remove nothing. Dry-run prints `would delete:` and `C1609_RETIREMENT state=Ready` and leaves `Removed` empty. Exits 3 and 4 reach Ready only with `ANTIPHON_VOLUME_RETIREMENT_ACCEPT_LOSS=enabled-<that c1008 id>` and the finding on the Ready record. Apply re-audits. Any other audit exit still refuses. V-3, V-6. |
| `Server2RollingDeploy.DrainTemp`, `Server2RollingDriverTests` | `--expendable-leftovers` on `drain-temp` previews, applies when every session is expendable-admitted, then runs the existing wait. A session under 24 hours skips the apply and still throws `TempContainerExitTimeout`. The flag does not imply `--allow-younger`. V-5. |
| `AttentionKind` (`HostIoWaitSustained = 66`), `AttentionKindWireTests`, `UnmarkedWaitingContractTests`, `attentionVisuals.test.ts` | Append `OperatorRunnerReset = 67`. Do not renumber. Do not add it to `LIVENESS_KINDS` or `CENSUS_CLOSED`. V-7. |
| `StandingPipelinePolicyDocumentationTests` owner and short-copy methods; `docs/orchestration-loop.md` autonomy section; `docs/docker-stack.md` gates 8 and 9 | The pinned stale sentence stays byte-for-byte. The owner section gains the expendable-leftovers sentence. Gate 8 names the flag and the timeout that remains when a session is younger. Gate 9 names `--accept-listed-loss` as operator-only. V-8. |

`RetireRunnerVolumesTests` fakes ssh and does not execute `c1609_refuse_protected_targets`. It is not a V/R witness. `RollingWorld` is the only database start in the closed set. The volume fixture rebinds `docker` to `scripts/fixtures/c1008-fake-docker.sh`.

### Delivery inventory

The preview ticket is a process singleton, not a queue. A server restart drops it. No migration and no new session-input path. A request insert, a queue insert, or a `Sent` ack is not receipt. Busy, already-eligible, and crash-enqueue cases do not apply to these in-process seams.

| Delivery | Producer and destination | Receipt |
|---|---|---|
| Session kill | Apply calls existing `ForceAsync`, then `RetireAsync(force: true)`, then `KillAllAsync`. | The killed set contains the `server=absent` id. One `RunnerForceRetired` incident names that id. One `OperatorRunnerReset` attention row in the last 24 hours names it. V-1. |
| Preview | `dryRun: true` writes the in-memory ticket and returns the census and operation id. | No `RetireAsync`, no `RetiredAt`, no volume journal, no kill. V-1, V-4. |
| Volume delete | Existing c1008 apply after both tokens and a re-audit that matches the Ready finding. | Dry-run and preview: `Removed` empty and no `volume rm` in the fake trace. V-3, V-6. |
| Desktop kill-all | `POST /sessions/kill-all` only after a stale admission. | Young or unreadable census: the recording stub has no kill-all and no pty stop. V-2. |

If `RetireAsync` throws `ServiceUnavailableException`, `ForceAsync` already catches it and still stamps. An absent session is not killed when the runner is unreachable. That is the current behavior. The substitutes are the in-memory store and a new inventory fake, `C1008HostFixture`, the loopback stub, and the recording HTTP client.

### Proves it works now

- V-1: A runner-listed session with no server row is named `server=absent` on the preview, and the preview kills nothing. Apply puts that id in the killed set and writes the incident and the `OperatorRunnerReset` row. `Preview_names_a_server_absent_session_and_kills_nothing`, `Apply_kills_an_old_server_absent_session_and_records_the_audit`. CP-1.
- V-2: A session younger than 24 hours refuses apply unless the preview stored `allowYounger`. Apply cannot add the flag. Desktop `--kill-sessions` does not post kill-all for a young session. `Apply_refuses_a_session_younger_than_one_day_without_allow_younger`, `Kill_sessions_refuses_a_session_younger_than_one_day`. CP-1, CP-5.
- V-3: The temp target list is the four temp names. Injected `antiphon-server2-postgres_pgdata`, `pgdata`, or `antiphon_pgdata` returns `RecycleProtectedVolume` and removes nothing. A secrets path is not a target. Dry-run removes nothing. `Protected_targets_refuse_postgres_volumes`, `Scripted_apply_refuses_until_the_operation_token_matches`, `Valid_token_refuses_protected_names_and_keeps_host_state`. CP-4.
- V-4: A foreign, expired, consumed, or missing operation id is refused, and a census digest mismatch is refused. `runner-drain retire` without `--apply` prints the id and posts no apply body. A missing `--runner-id` is a usage error. `Apply_refuses_a_foreign_or_stale_operation_id`, `Retire_without_apply_prints_the_id_and_posts_no_apply_body`, `Retire_without_runner_id_is_a_usage_error`. CP-1, CP-6.
- V-5: `drain-temp --expendable-leftovers` with every session at least 24 hours old previews, applies, and then runs the existing wait. One session under 24 hours does not apply and still throws `TempContainerExitTimeout`. The flag does not imply `--allow-younger`. `Expendable_drain_force_retires_old_leftovers_then_the_existing_wait`, `Expendable_drain_does_not_apply_a_young_session`, `Expendable_leftovers_does_not_imply_allow_younger`. CP-3.
- V-6: With the accept variable, audit exits 3 and 4 reach Ready, name the finding, and remove nothing. Without it, they refuse. Any other audit exit refuses. An apply whose re-audit does not match the Ready finding refuses. `Accept_listed_loss_still_refuses_an_unknown_audit`. CP-4.
- V-7: `OperatorRunnerReset` is 67, distinct, and drawn. The 0..28 prefix is unchanged. `AttentionKindWireTests`, `unmarked_waiting_attention_kind_is_appended_after_report_unsettled`, `attentionVisuals.test.ts`. CP-8, CP-9, CP-10.
- V-8: The new autonomy sentence is present and the pinned stale sentence is unchanged. `operational_autonomy_owner_pins_authority_checks_and_human_only_steps`, `operational_autonomy_short_copies_pin_the_runner_restart_boundary`. CP-7.

### Guards the regression

| ID | Decisive assertion |
|---|---|
| R-1 | The three `Forced_retire_*` methods pass against preview-then-apply. The not-draining method still ends Conflict, with an empty retire list and no `SessionRunnerStates` row. CP-2. |
| R-2 | `impacted-classes --path` on the slice files selects `attention-action-contract`, `contracts`, `nightly-live-lane`, and `input-delivery-uncertainty`. Code runs the direct rows in this table. Review runs `ContractSnapshotTests` and `AttentionServiceTests` with the deferred rows. |

### Guard inventory

| Guard | Plan boundary | PC |
|---|---|---|
| G-1 | D-2. Age under 24 hours refuses apply unless the preview stored `allowYounger`. | PC-1 |
| G-2 | D-2. Apply cannot set `allowYounger` when the preview omitted it. | PC-11 |
| G-3 | D-1, D-2. An old idle `server=absent` session is in the kill set. | PC-2 |
| G-4 | D-3. An unknown, foreign, expired, or consumed operation id refuses. | PC-3 |
| G-5 | D-3. A census digest mismatch refuses. | PC-10 |
| G-6 | D-3. Preview does not call `RetireAsync` and does not stamp `RetiredAt`. | PC-4 |
| G-7 | D-2. Working, Blocked, or an absent session whose `AgentStatus` is blocked refuses stale admission. | PC-12 |
| G-8 | D-2. `landRequestedAt` or `landStartedAt` refuses the preview. | PC-13 |
| G-9 | D-2. A queued unbound task refuses the preview and stays queued. | PC-14 |
| G-10 | D-2. `AlwaysOn` refuses the orchestrator expendable flag. An operator preview may include it. | PC-15 |
| G-11 | D-4. Postgres names are not temp targets and are refused if injected. | PC-5 |
| G-12 | D-4. Dry-run removes nothing. | PC-8 |
| G-13 | D-4. Accept-listed-loss does not admit an audit exit other than 3 or 4. | PC-6 |
| G-14 | D-4. Exits 3 and 4 still refuse without the accept variable. | PC-16 |
| G-15 | D-4. An apply re-audit that does not match the Ready finding refuses. | PC-17 |
| G-16 | D-5. `drain-temp --expendable-leftovers` force-retires an all-old census, then the existing wait. | PC-7 |
| G-17 | D-5. The same phase does not apply when a session is under 24 hours. | PC-18 |
| G-18 | D-5. The flag does not imply `--allow-younger`. | PC-19 |
| G-19 | D-6. Desktop kill-sessions does not post kill-all when a session is under 24 hours. | PC-9 |
| G-20 | D-6. Desktop kill-sessions refuses when the server census cannot be read, unless `--allow-younger` applies the local age gate and prints the unchecked line. | PC-20 |
| G-21 | D-7. `runner-drain retire` without `--apply` does not post the apply body. | PC-21 |
| G-22 | D-7. `runner-drain retire` without `--runner-id` is a usage error and does not default to `server2`. | PC-22 |
| G-23 | D-8. The new autonomy sentence is present and both pinned stale sentences stay byte-for-byte. | PC-23 |

23 guards, 23 PCs, none unmapped, no guard mapped twice. The attention-kind append has no PC. `AttentionKindWireTests`, the 0..28 prefix, and the every-kind loops in `attentionVisuals.test.ts` already fail a duplicate value, a renumber, or a missing client visual. `homeTasksModel.test.ts` already pins `LIVENESS_KINDS.size` at 11. That pin is an existing regression, not a new row and not a safety-critical kill or delete guard.

### Positive controls

Code runs V/R only. Review judges this design before land. SourceLanding Mutation runs every variant after land, one variant at a time, method-scoped:

`--treenode-filter "/*/*/ClassName/ExactTestMethod"`

Each cycle is baseline, one compiling defect, the named red, restore, fresh green. Zero tests, a compile error, or an extra failed method is not red. All 33 variants are `higher-tier-required` with reason `binding-missing`. Binding required after Code, against the landed SHA, per `docs/mechanical-pc-contract.md`. Line numbers in this plan are navigation only. Variants on one method use assertion order so each mutant fails its own line. Code may add words to a new test name. It keeps the trailing stem and checks the roster for a suffix collision.

| PC | Variant | Case | Compiling defect | Reachability | Oracle |
|---|---|---|---|---|---|
| PC-1 | treat-young-as-old | V-2 | Treat age under 24 hours as old. | One session started under 24 hours ago, preview without `allowYounger`. | `Apply_refuses_a_session_younger_than_one_day_without_allow_younger`: the young session is killed. |
| PC-2 | drop-absent | V-1 | Drop `server=absent` ids from the kill set. | One old idle runner session with no server row. | `Apply_kills_an_old_server_absent_session_and_records_the_audit`: the unknown session is still running. |
| PC-3 | foreign | V-4 | Accept an operation id that is not in the store. | Apply with a foreign id. | `Apply_refuses_a_foreign_or_stale_operation_id`: the foreign id applies. |
| PC-3 | expired | V-4 | Ignore ticket expiry. | Apply after 900 seconds. | Same method, next assertion: the expired id applies. |
| PC-3 | consumed | V-4 | Leave a consumed ticket usable. | Second apply of the same id. | Same method, next assertion: the consumed id applies. |
| PC-3 | missing | V-4 | Treat a missing id as the one-shot body. | Apply with no operation id. | Same method, next assertion: the missing id applies. |
| PC-4 | preview-calls-force | V-1 | Call `ForceAsync` from the preview path. | Preview of an old `server=absent` session. | `Preview_names_a_server_absent_session_and_kills_nothing`: the preview kills. |
| PC-5 | drop-refuse | V-3 | Remove `antiphon-server2-postgres_pgdata` and `pgdata` from `c1609_refuse_protected_targets`. | Inject `antiphon-server2-postgres_pgdata`. | `Protected_targets_refuse_postgres_volumes`: the injected name is not refused. |
| PC-5 | emit-postgres | V-3 | Add `antiphon_pgdata` to the temp target list. | Read the temp target list. The refuse-case deletion does not catch the builder. | Same method, next assertion: the temp list contains a postgres name. |
| PC-6 | admit-unknown | V-6 | Let an audit exit other than 3 or 4 reach Ready when the accept variable is set. | Audit exit other than 3 or 4, accept variable set. | `Accept_listed_loss_still_refuses_an_unknown_audit`: `RecycleGitAuditUnknown` reaches Ready. |
| PC-7 | skip-force | V-5 | Skip the force-retire when `--expendable-leftovers` is set. | Every session is at least 24 hours old. | `Expendable_drain_force_retires_old_leftovers_then_the_existing_wait`: the phase still throws `TempContainerExitTimeout`. |
| PC-8 | dry-run-deletes | V-3 | Call the delete from the dry-run path. | `Preview()` on the existing fixture. | `Scripted_apply_refuses_until_the_operation_token_matches`: preview `Removed` is not empty, or the trace contains `volume rm`. |
| PC-9 | skip-age | V-2 | Skip the desktop age check and post kill-all. | One listed session under 24 hours. | `Kill_sessions_refuses_a_session_younger_than_one_day`: kill-all was posted or a pty host was stopped. |
| PC-10 | ignore-digest | V-4 | Apply when the recomputed census digest differs. | Change the census after the preview. | `Apply_refuses_a_foreign_or_stale_operation_id`, digest assertion after the id assertions: the changed census still applies. |
| PC-11 | apply-adds-flag | V-2 | Let apply set `allowYounger` when the preview omitted it. | Young session, preview without the flag, apply body sets it. | `Apply_refuses_a_session_younger_than_one_day_without_allow_younger`, assertion after the plain refusal: the apply kills. |
| PC-12 | admit-busy | V-2 | Admit a Working, Blocked, or absent-blocked session. | One old Working session, and one absent session whose `AgentStatus` is blocked. | `Apply_refuses_a_working_or_blocked_session`: the preview or the apply proceeds. An old Blocked session on the expendable admission stays admitted. |
| PC-13 | ignore-land | V-4 | Ignore `landRequestedAt` and `landStartedAt`. | One bound task with either stamp set. | `Apply_refuses_an_in_flight_land`: the preview is issued. |
| PC-14 | admit-queued | V-4 | Issue the preview while a queued unbound task exists. | One queued unbound task. | `Preview_refuses_a_queued_unbound_task_and_leaves_it_queued`: the preview is issued. |
| PC-14 | cancel-queued | V-4 | Fail or cancel the queued task. | Same queued task. | Same method, next assertion: the task is no longer queued. |
| PC-15 | orchestrator-admits | V-5 | Admit `AlwaysOn` on the orchestrator expendable preview. | One old `AlwaysOn` session, orchestrator flag. | `Expendable_preview_refuses_always_on_unless_the_operator_ticket_allows_it`: the orchestrator preview is issued. |
| PC-15 | operator-refuses | V-5 | Refuse `AlwaysOn` on the operator ticket. | Same session, operator preview. | Same method, next assertion: the operator preview is refused. |
| PC-16 | ready-without-accept | V-6 | Let exits 3 and 4 reach Ready without the accept variable. | Audit exit 3, variable unset. | `Accept_listed_loss_still_refuses_an_unknown_audit`, assertion before the unknown-exit case: exit 3 or 4 reaches Ready and the variable is unset. |
| PC-17 | skip-reaudit | V-6 | Skip the apply re-audit. | Ready finding is unpublished work; the re-audit result differs. | Same method, later assertion: the apply deletes. |
| PC-18 | apply-young | V-5 | Treat a session under 24 hours as expendable-admitted inside `DrainTemp`. | One session under 24 hours. | `Expendable_drain_does_not_apply_a_young_session`: the apply body was posted, or `TempContainerExitTimeout` was not thrown. |
| PC-19 | imply-allow-younger | V-5 | Store `allowYounger` when only `--expendable-leftovers` was passed. | The phase parser, flag alone. | `Expendable_leftovers_does_not_imply_allow_younger`: the preview ticket has `allowYounger` true. |
| PC-20 | unread-kills | V-2 | Post kill-all when the server census cannot be read. | Server unread, no `--allow-younger`. | `Kill_sessions_refuses_when_the_server_census_cannot_be_read`: kill-all was posted. |
| PC-20 | outage-skips-age | V-2 | On the `--allow-younger` outage path, skip the local age gate. | Server unread, `--allow-younger`, one local session under 24 hours. | Same method, next assertion: kill-all was posted. |
| PC-20 | omit-disclosure | V-2 | Omit the line that idle, blocked, unpublished, and `AlwaysOn` were not checked. | Server unread, `--allow-younger`, every local session at least 24 hours old. | Same method, next assertion: that line is absent. |
| PC-21 | preview-posts-apply | V-4 | Post the apply body from `retire` without `--apply`. | `retire` with `--runner-id` and `--confirm` and no `--apply`. | `Retire_without_apply_prints_the_id_and_posts_no_apply_body`: the recording client received an apply body. |
| PC-22 | default-server2 | V-4 | Default `retire` to runner id `server2` when `--runner-id` is missing. | `retire` with no `--runner-id`. | `Retire_without_runner_id_is_a_usage_error`: the command exits 0 or posts to `server2`. |
| PC-23 | drop-grant | V-8 | Delete the new expendable-leftovers sentence from the autonomy owner. | Read `docs/orchestration-loop.md`. | `operational_autonomy_owner_pins_authority_checks_and_human_only_steps`: the new assertion does not find the sentence. |
| PC-23 | edit-stale-sentence | V-8 | Change the pinned `--kill-sessions` sentence in that owner section. | Same read. | Same method, the existing sentence assertion: the pinned sentence is absent. |
| PC-23 | edit-short-copy | V-8 | Change the short `--kill-sessions` sentence in `AGENTS.md` or the orchestrator skill. | Read those two files. | `operational_autonomy_short_copies_pin_the_runner_restart_boundary`: the short sentence is absent. |

Filters: PC-1 and PC-11 use `RunnerRetireServiceUnitTests/Apply_refuses_a_session_younger_than_one_day_without_allow_younger`. PC-3 and PC-10 use `Apply_refuses_a_foreign_or_stale_operation_id`. PC-5 uses `VolumeRetirementApplyGateTests/Protected_targets_refuse_postgres_volumes`. PC-6, PC-16, and PC-17 use `Accept_listed_loss_still_refuses_an_unknown_audit`. PC-8 uses `Scripted_apply_refuses_until_the_operation_token_matches`. PC-9 and PC-20 use `RunnerRestartOsTests/Kill_sessions_refuses_a_session_younger_than_one_day` and `Kill_sessions_refuses_when_the_server_census_cannot_be_read`. PC-23's third variant uses the short-copy method. The other filters are the method stems in the oracle column, on the class named in the checkpoint that covers that PC.

### Out of scope

A second killer, a second volume deleter, `docker volume rm` from a new command, `down -v`, a caller-supplied age floor, waiving `RecycleGitAuditUnknown` or `reason=registry-missing`, and routing desktop `--kill-sessions` through `ForceAsync`. `retire-temp` is unchanged unless the operator also passes `--accept-listed-loss`. No migration. `RunnerRetireRequest` on the phone-home frame stays `(Force, Reason)`. The LIVENESS size pin and `ContractSnapshotTests` stay out of this table.

### Existing tests affected

The classes in the CARD-1782 table in this plan stay as written. Code rows are the checkpoint filters. Review runs the deferred `contracts` and `input-delivery-uncertainty` rows, including `AttentionServiceTests`. `homeTasksModel.test.ts` pins `LIVENESS_KINDS.size` at 11. Code runs that file only if a slice edit makes it red, and reports that unlisted run. `RetireRunnerVolumesTests.Close_packet` reads the scripts. If it goes red, Code reports it unlisted.

### Checkpoints

One isolated build and one exact filter per row. CP-2, CP-5, and CP-9 reuse CP-1 because they are the same project and the same After group. CP-4 is a second `Antiphon.Tests` build because its After group is S2. CP-3 and CP-6 are separate `Antiphon.Tests.Scripts` builds because their After groups differ. Command Min is `n/a`. Pipes in a filter are escaped. `Min` is the TUnit executed count, including `[Arguments]` rows. Failed tests count as executed.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2436-tests/` | reset-unit | `/*/*/RunnerRetireServiceUnitTests/*` | V-1, V-2, V-4 | 0 failed | 11 | 14 | false |
| CP-2 | S1 | CP-1 | reset-route | `/*/*/PhoneHomeRollingRunnerTests/(Forced_retire_requires_the_operator_token_and_the_runner_id_confirmation*)\|(Forced_retire_fails_bound_sessions_writes_an_incident_and_sends_a_forced_retire*)\|(Forced_retire_of_a_runner_that_is_not_draining_is_refused*)` | R-1 | 0 failed | 3 | 2 | true |
| CP-3 | S3 | `tests/Antiphon.Tests.Scripts -> bin-c2436-drain-flag/` | drain-flag | `/*/*/Server2RollingDriverTests/*` | V-5 | 0 failed | 43 | 2 | false |
| CP-4 | S2 | `tests/Antiphon.Tests -> bin-c2436-volumes/` | volumes | `/*/*/VolumeRetirementApplyGateTests/(Protected_targets_refuse_postgres_volumes*)\|(Accept_listed_loss_still_refuses_an_unknown_audit*)\|(Scripted_apply_refuses_until_the_operation_token_matches*)\|(State_volume_named_in_the_plan_is_refused_before_delete*)\|(Valid_token_refuses_protected_names_and_keeps_host_state*)` | V-3, V-6 | 0 failed | 5 | 15 | false |
| CP-5 | S1 | CP-1 | desktop-kill | `/*/*/RunnerRestartOsTests/*` | V-2 | 0 failed | 22 linux / 23 windows | 1 | true |
| CP-6 | S1 | `tests/Antiphon.Tests.Scripts -> bin-c2436-drain-cli/` | drain-cli | `/*/*/RunnerDrainScriptTests/*` | V-1, V-4 | 0 failed | 8 | 2 | true |
| CP-7 | S3 | `tests/Antiphon.Tests.Invariants -> bin-c2436-policy/` | policy-pin | `/*/*/StandingPipelinePolicyDocumentationTests/(operational_autonomy_owner_pins_authority_checks_and_human_only_steps*)\|(operational_autonomy_short_copies_pin_the_runner_restart_boundary*)` | V-8 | 0 failed | 2 | 1 | false |
| CP-8 | S1 | `tests/Antiphon.Server.Core.Tests -> bin-c2436-kind-wire/` | kind-wire | `/*/*/AttentionKindWireTests/*` | V-7 | 0 failed | 5 | 1 | false |
| CP-9 | S1 | CP-1 | kind-prefix | `/*/*/UnmarkedWaitingContractTests/unmarked_waiting_attention_kind_is_appended_after_report_unsettled` | V-7 | 0 failed | 1 | 1 | false |
| CP-10 | S1 | n/a | kind-visual | `scripts/antiphon test-client src/features/attention/attentionVisuals.test.ts` | V-7 | 32 passed, 0 failed | n/a | 3 | true |

CP-1 min 11 is 3 tests in the class today plus 8 new methods. CP-2 min 3 is the three `PostRetireAsync` callers. The rolling-upgrade method stays out. CP-3 min 43 is 40 executed results today (8 methods plus 32 `[Arguments]` rows) plus 3 new methods. CP-4 min 5 is 3 existing methods plus 2 new ones. The class has 13 tests; the filter is these five. They are `NativeLinuxOnly` for CARD-1050. A Windows skip is not this row's pass. Code runs them on server2 Linux. CP-5 is `22 linux / 23 windows`. The Linux run executed 20 and skipped 1 (`Hung_http_response_is_canceled_at_wait_deadline(False)`, Windows-only), plus 2 new methods. Windows executes the skipped row, 21 plus 2. CP-6 min 8 is 6 executed results today (two methods plus four `[Arguments]` rows) plus 2 new methods. CP-7 min 2, CP-8 min 5, and CP-9 min 1 are the current methods. CP-10's expect is the measured vitest count. The file has 26 `it` calls and one `it.each` of 6, so the count is 32 unless the run says otherwise. Adding `OperatorRunnerReset` to `ATTENTION_VISUALS` does not add an `it`.

Code runs, per slice:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-13-card-2436-forced-runner-reset-plan.md --after S1 --expected-source-sha <slice sha>`

and the same for S2 and S3. The tool takes the build slot. A direct build stays on native `bin/` and `obj/` and does not pass `OutputPath`.

Suffix check: `RunnerRetireServiceUnitTests`, `Server2RollingDriverTests`, `VolumeRetirementApplyGateTests`, `RunnerRestartOsTests`, `RunnerDrainScriptTests`, `AttentionKindWireTests`, and `UnmarkedWaitingContractTests` are unique class names. The three `Forced_retire_…` stems are not prefixes of each other. The two policy methods are not prefixes of each other. The five volume stems are not prefixes of each other.

### Cost

Ordinary Code floor is the sum of `EstimatedMinutes`: 42 minutes. That is three slice invocations, not one combined run. S1 derives `max(30, 2×24+10)` = 58 minutes. S2 derives 40. S3 derives 30. A whole-table invocation would derive 94 minutes. Code does not run the whole table at once. Row ceiling is `max(15, 3×EstimatedMinutes)`. Slot wait stays outside `EstimatedMinutes`.

Measured on this worktree on 2026-12-13. Slot wait was 0s on every run. Load was under 16 at each start. The native `Antiphon.Tests` build took 30.24s (wall 92s) and reported 0 errors. That build is incremental. The census cold p90 is 784s, and a fresh `bin-c2436-*` directory is that cold build. CP-1's 3 tests passed in 6.8s (wall 10s). CP-2's 3 tests passed in 42.7s (wall 46s) on a warm testcontainer. CP-4's three existing methods passed in 76.2s (wall 81s). CP-5 executed 20, skipped 1, failed 0, total 21, in 7.3s (wall 11s). CP-9's one test passed in 5.5s (wall 8s). The native `Antiphon.Tests.Scripts` build took 20.06s (wall 21s) after that graph was already compiled. CP-3 executed 40, failed 0, in 2.1s (wall 5s). CP-6 executed 6, failed 0, in 0.9s (wall 4s). The `Antiphon.Server.Core.Tests` build took 9.32s (wall 10s). CP-8 executed 5 in 0.5s (wall 3s). CP-7 executed 2 in 1.0s (wall 3s) against the invariants assembly already built with `Antiphon.Tests`. CP-10 ran 32 tests, 0 failed, command wall 68s, of which the vitest body was 2.36s. The command also typechecks and lints.

`EstimatedMinutes` is the smallest positive integer at least twice that sample, except the two `Antiphon.Tests` building rows. Twice the cold p90 is 26.2 minutes, and 3×26 exceeds the 45-minute advisory, so CP-1 is 14 and CP-4 is 15. Fourteen minutes covers the 784s p90 plus the 7s unit body. Fifteen minutes covers the p90 plus the measured 76s volume body. Five methods on that fixture are about 127s of body. The derived ceiling `max(15, 3×15)` is 45 minutes and covers that scale. CP-2 is 2. CP-5, CP-7, CP-8, and CP-9 are 1. CP-3 and CP-6 are 2, one minute past twice the 20s native Scripts compile, because each row's `bin-c2436-*` directory is a fresh output. CP-10 is 3, twice the 68s command. Later mutation phases use 2 minutes on `Antiphon.Tests` and 1 minute on the other two projects. The 30s native rebuild was warm. The first PC receipt replaces those later-phase figures.

`docs/investigations/2026-11-30-dev-loop-speed.md` measured `Antiphon.Tests` checkpoint builds at median 507 seconds and p90 784 seconds (n=105), flat from load 15 through 45+. Below load 15 the same note records about 44 seconds, and those builds were incremental. Slot-wait median on that census was 45 seconds and p90 421 seconds. That wait stays outside `EstimatedMinutes`. The importer defaults are not the R5 formula. CARD-1404 owns that gap.

Mutation floor, after land, is 33 variants and 66 phases (one red and one green each). Antiphon.Tests has 25 variants (50 phases): the first phase uses the CP-1 cold budget and the later 49 phases use 2 minutes, between the census incremental p10 of 57 seconds and the cold median, not a p95. The first PC receipt replaces them. Tests.Scripts has 5 variants (10 phases): the first uses the CP-3 budget of 2 minutes and the later 9 use 1 minute. Invariants has 3 variants (6 phases): the first uses the CP-7 budget of 1 minute and the later 5 use 1 minute. PC floor 129 minutes. Code plus Mutation is 171 minutes before slot wait. One lease per build. A row, selection, or run over 30 minutes is a Debug card with the TRX. No per-test `[Timeout]`.

R10. New `RunnerRetireServiceUnitTests` methods start zero child processes. They use the in-memory store and an inventory fake constructed inside the test. `GetInventoryAsync` on today's unit store throws `NotSupportedException`. New volume methods use `C1008HostFixture`: one bash per scripted method, `docker` rebound to the fake script, zero host-docker starts. New `DrainTemp` methods use in-process `RunC727` and start zero extra processes. The class-wide CP-3 still includes T-20, which starts bash once to probe jq. Desktop and drain CLI tests use the existing loopback stub and recording HTTP. No shared Postgres, migration, or snapshot on the new tests. CP-2's three methods are the only database starts: `RollingWorld` clones an isolated schema on the existing testcontainer. No seam or budget gap to return to Plan.
