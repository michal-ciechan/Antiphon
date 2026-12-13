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

- `tests/Antiphon.Tests.Scripts/Scripts/RetireRunnerVolumesTests.cs`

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

## Verification design

V-1. Server-absent session is listed and, on apply, killed through the existing forced retire.
V-2. A session under 24 hours refuses unless the preview carried `allowYounger`.
V-3. Postgres volume names are absent from the temp target list and refused if injected. Dry-run removes nothing.
V-4. A foreign, stale, or reused operation id refuses.
V-5. `drain-temp --expendable-leftovers` force-retires an all-old census and does not force-retire a young session.
V-6. Accept-listed-loss covers audit exits 3 and 4 only.
V-7. The attention kind is appended, distinct, and drawn. The 0..28 prefix is unchanged.
V-8. The pinned stale sentence is unchanged and the new grant sentence is present.

R-1. The two existing forced-retire integration methods pass against the preview-then-apply body.
R-2. `impacted-classes --path` on the slice files selects the three rows in the table above. Code runs the direct rows in the checkpoints. Review runs the two deferred rows.

Restart impact: none in this task. The server and the runner pick up the route when they next run this commit. A master land is not activation.

## Performance budget

Selection: the checkpoint rows below, plus Review's two deferred impacted rows. No full `Antiphon.Tests` assembly, no Unit lane, no nightly golden class in Code.

No container start, readiness wait, migration, snapshot, restore, or clone. S1 unit tests use the existing in-memory `IRunnerRetireStore` and a new inventory fake, constructed inside the test. The two integration methods reuse `RollingWorld`. Restart and drain tests use the existing loopback stub. S2 uses the existing fake docker in `RetireRunnerVolumesTests`. Build time and build-slot wait are recorded separately from the test body. Teardown is the fixture dispose those classes already have.

There is no measured p95 for these rows on this base. The estimates below are provisional: the new bodies are in-process fakes, and the two rolling methods are the only ones that boot the existing integration world. TestDesign measures one run of each row and replaces the estimate with the observed p95. Do not add a per-test timeout attribute. About twice a measured p95 is the cap if a timeout is later required. A row, selection, or run over 30 minutes is a Debug card with the TRX. The checkpoint importer's 15-minute floor and 3x multiplier stay as they are.

Recording: each row's TRX, the `CHECKPOINT` line, and the slot-wait line. Each row is its own run. The placeholders below are per-row ceilings, each under 30 minutes. They are not one combined selection. TestDesign replaces each ceiling with the measured duration.

| Row | Placeholder | Why |
|---|---|---|
| CP-1 | 2 min | In-memory store, no database process |
| CP-2 | 8 min | Two methods, existing rolling world |
| CP-3 | 4 min | In-process deploy driver, whole class |
| CP-4 | 4 min | Fake docker, whole small class |
| CP-5 | 3 min | Loopback stub |
| CP-6 | 3 min | Script parse and HTTP stub |
| CP-7 | 2 min | File reads |
| CP-8 | 2 min | Enum reflection |
| CP-9 | 2 min | One enum method |
| CP-10 | 3 min | One Vitest file |

### Checkpoints

Proposed closed set. TestDesign freezes `Min` from a measured run and does not add a row. Filters are class-wide only where the class is the direct witness. The rolling class is method-filtered so the rest of `PhoneHomeRollingRunnerTests` stays out. Pipes in a filter are escaped for the table.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | tests/Antiphon.Tests | reset-unit | `/*/*/RunnerRetireServiceUnitTests/*` | V-1, V-2, V-4 | 0 failed | 7 | 2 | false |
| CP-2 | S1 | tests/Antiphon.Tests | reset-route | `/*/*/PhoneHomeRollingRunnerTests/(Forced_retire_requires_the_operator_token_and_the_runner_id_confirmation*)\|(Forced_retire_fails_bound_sessions_writes_an_incident_and_sends_a_forced_retire*)/*` | R-1 | 0 failed | 2 | 8 | true |
| CP-3 | S3 | tests/Antiphon.Tests.Scripts | drain-flag | `/*/*/Server2RollingDriverTests/*` | V-5 | 0 failed | 20 | 4 | false |
| CP-4 | S2 | tests/Antiphon.Tests.Scripts | volumes | `/*/*/RetireRunnerVolumesTests/*` | V-3, V-6 | 0 failed | 7 | 4 | false |
| CP-5 | S1 | tests/Antiphon.Tests | desktop-kill | `/*/*/RunnerRestartOsTests/*` | V-2 | 0 failed | 10 | 3 | true |
| CP-6 | S1 | tests/Antiphon.Tests.Scripts | drain-cli | `/*/*/RunnerDrainScriptTests/*` | V-1, V-4 | 0 failed | 5 | 3 | true |
| CP-7 | S3 | tests/Antiphon.Tests.Invariants | policy-pin | `/*/*/StandingPipelinePolicyDocumentationTests/(operational_autonomy_owner_pins_authority_checks_and_human_only_steps*)\|(operational_autonomy_short_copies_pin_the_runner_restart_boundary*)/*` | V-8 | 0 failed | 2 | 2 | false |
| CP-8 | S1 | tests/Antiphon.Server.Core.Tests | kind-wire | `/*/*/AttentionKindWireTests/*` | V-7 | 0 failed | 5 | 2 | false |
| CP-9 | S1 | tests/Antiphon.Tests | kind-prefix | `/*/*/UnmarkedWaitingContractTests/unmarked_waiting_attention_kind_is_appended_after_report_unsettled` | V-7 | 0 failed | 1 | 2 | false |
| CP-10 | S1 | client (test-client) | kind-visual | `attentionVisuals.test` | V-7 | 0 failed | 26 | 3 | true |

CP-1 min 7 is the 3 tests in the class today plus 4 new ones. CP-3 min 20 is 19 plus 1. CP-4 min 7 is 5 plus 2. CP-5 min 10 is 9 plus 1. CP-6 min 5 is 3 plus 2. CP-8 min 5 and CP-10 min 26 are the current counts. Those classes do not need a new method. The every-kind loops cover the appended kind.

CP-2, CP-5, and CP-6 are `Integration`. The others are `Unit`, except CP-10, which is Vitest. CP-10 is the one non-TUnit row: `scripts/antiphon test-client` for that file, under a build slot. The checkpoint tool's `row` verb does not run it. It is listed so the run is not unlisted.

Native project output. Checkpoint isolation uses the tool's own output directory. Do not pass `OutputPath` on a direct build. One lease per build.

Suffix check: `RunnerRetireServiceUnitTests`, `Server2RollingDriverTests`, `RetireRunnerVolumesTests`, `RunnerRestartOsTests`, `RunnerDrainScriptTests`, `AttentionKindWireTests`, and `UnmarkedWaitingContractTests` are unique class names. The two `Forced_retire_…` method names are not prefixes of each other. `operational_autonomy_owner_…` and `operational_autonomy_short_…` are not prefixes of each other.

## Mutation recipes

Method-scoped. One red, then restore, then the same test green. A zero-test or a build failure is not red.

| PC | Mutant | Filter | Expected red |
|---|---|---|---|
| PC-1 | Treat age under 24 hours as old | `/*/*/RunnerRetireServiceUnitTests/Apply_refuses_a_session_younger_than_one_day_without_allow_younger` | The young session is killed |
| PC-2 | Drop `server=absent` ids from the kill set | `/*/*/RunnerRetireServiceUnitTests/Apply_kills_an_old_server_absent_session_and_records_the_audit` | The unknown session is still running |
| PC-3 | Accept any operation id | `/*/*/RunnerRetireServiceUnitTests/Apply_refuses_a_foreign_or_stale_operation_id` | A foreign id applies |
| PC-4 | Call `ForceAsync` from the preview path | `/*/*/RunnerRetireServiceUnitTests/Preview_names_a_server_absent_session_and_kills_nothing` | The preview kills |
| PC-5 | Remove the postgres names from `c1609_refuse_protected_targets` | `/*/*/RetireRunnerVolumesTests/Protected_targets_refuse_postgres_volumes` | An injected `antiphon-server2-postgres_pgdata` is not refused |
| PC-6 | Let accept-listed-loss continue on an audit exit other than 3 or 4 | `/*/*/RetireRunnerVolumesTests/Accept_listed_loss_still_refuses_an_unknown_audit` | `RecycleGitAuditUnknown` reaches Ready |
| PC-7 | Skip the force-retire when `--expendable-leftovers` is set | `/*/*/Server2RollingDriverTests/Expendable_drain_force_retires_old_leftovers_then_the_existing_wait` | The phase still throws `TempContainerExitTimeout` |

New test names in that table are the names S1–S3 add. Code may add words. It keeps the trailing stem so the filter still matches one method, and it checks the roster for a suffix collision before the run.
