# Antiphon agent context

AGENTS.md is the universal index and mandatory safety core for this repository. Each linked living document owns its detailed behaviour; read the owner before changing that area. CLAUDE.md is the one-line Claude Code import pointer to this file. Its supported-import and portability contract is in [docs/agent-instruction-file-contract.md](docs/agent-instruction-file-contract.md).

## Read before changing

| Change area | Required owner |
|---|---|
| Backend/domain/client conventions, layers, naming, errors, configuration | [docs/project-context.md](docs/project-context.md) |
| Architecture ownership, dependency boundaries, and refactoring | [docs/architecture-principles.md](docs/architecture-principles.md) |
| Admitted HTTP and database read resilience | [docs/resilience.md](docs/resilience.md) |
| Telegram/channel formatting and gateway settings | [docs/telegram.md](docs/telegram.md) |
| Cards, delegates, landing, scopes, and tracker orchestration | [docs/orchestration-loop.md](docs/orchestration-loop.md) |
| Operator status, rc progress and ETA, and in-flight work | scripts/antiphon status and [antiphon-status-update](.claude/skills/antiphon-status-update/SKILL.md) |
| Card state versus session state and decision questions | [docs/agent-card-lifecycle.md](docs/agent-card-lifecycle.md) |
| Inspecting agents, boards, and live sessions over HTTP | [docs/ops-http.md](docs/ops-http.md); full route map [docs/antiphon-api.md](docs/antiphon-api.md) |
| Retrieving desktop, runner, Hangfire, remote, and transcript logs | [docs/logs.md](docs/logs.md) |
| Workflow tracker configuration | [docs/workflow-tracker-block.md](docs/workflow-tracker-block.md) |
| Agent kinds, provider settings, remote control, and Codex test isolation | [docs/agent-kinds.md](docs/agent-kinds.md), [docs/ai-agent-tui-configuration.md](docs/ai-agent-tui-configuration.md) |
| Agent CLI upgrades and new models: upgrade the CLI and run the tests first, then roll, then route | [docs/cli-upgrade.md](docs/cli-upgrade.md), [antiphon-cli-upgrade](.claude/skills/antiphon-cli-upgrade/SKILL.md) |
| Secrets, keys, and configuration custody | [docs/agent-credentials.md](docs/agent-credentials.md) |
| Herdr panes and delivery | [docs/herdr-sessions.md](docs/herdr-sessions.md) |
| Session, transcript, launch, reconciliation, and delivery invariants | [docs/session-runtime-invariants.md](docs/session-runtime-invariants.md) |
| Pty backend architecture and evidence | [docs/adr/0002-modern-conpty-backend.md](docs/adr/0002-modern-conpty-backend.md) |
| Bootstrap, AppHost, Docker, ports, logging, scheduled tasks, and recovery | [docs/bootstrap.md](docs/bootstrap.md) |
| Staged remote Docker rollout and server2 runner handoff | [docs/docker-stack.md](docs/docker-stack.md#staged-server2-rolling-rollout-card-0934) |
| Tests, builds, E2E diagnostics, and test-time process safety | [docs/testing-and-build.md](docs/testing-and-build.md) |
| Creating, applying, and testing EF Core migrations | [docs/database-migrations.md](docs/database-migrations.md) |
| Antiphon rc qualification: watchers, failure repair, integration and rerun obligations | [.claude/skills/antiphon-rc-qualification/SKILL.md](.claude/skills/antiphon-rc-qualification/SKILL.md) |
| Test performance, timeouts, setup sharing, observability | [docs/test-performance-standards.md](docs/test-performance-standards.md) |
| Nightly backstop, watchdog and qualification | [docs/nightly-watchdog.md](docs/nightly-watchdog.md), [docs/testing-and-build.md](docs/testing-and-build.md) (Nightly) |
| Long-lived `rc/YYYY-MM-DD` line, `vYYYY.MM.DD.N-rc.K` pre-release tags, final CalVer tags, RC coverage, Interim activation | [docs/release-gates.md](docs/release-gates.md) |
| Real browser, vault relay, per-site notes, and Outlook work | [docs/external-site-operations.md](docs/external-site-operations.md) |

## Essential front doors

- [Canonical local restart](docs/apphost-runbook.md): use scripts/antiphon restart-apphost to restart the AppHost; read the Job Object / current-checkout caveat first. The restart asks the server to stop gracefully first (CARD-0716). Never run a second dev-aspire; exit 3 is a refusal, so inspect the launch/restart locks before retrying.
- [Production server on the server2 host (CARD-1744)](docs/docker-stack.md#production-server-on-the-server2-host-card-1744): after that window, `scripts/antiphon restart-linux-server` is the production server restart and `scripts/antiphon restart-apphost` is the rollback path. Until the window, `scripts/antiphon restart-apphost` remains the desktop production restart. After the window, maintenance on the desktop is the end state: marker present, the AppHost logon task disabled, and the watchdog disabled by design.
- [Staged server2 rollout](docs/docker-stack.md#staged-server2-rolling-rollout-card-0934): deploy temp beside old, smoke and canary, drain old, upgrade and test it, then drain temp; use only named phases and their stop gates, including [volume recycling and disk reclaim](docs/docker-stack.md#volume-recycling-and-disk-reclaim-card-1008). Keep dispatching through the rollout: [continuous dispatch](docs/docker-stack.md#continuous-dispatch-during-rollout).
- [rc run-group repairs](docs/orchestration-loop.md#rc-qualification-run-group-repair-loop-card-1514): dispatch server2 Debug tasks per failing group while the detached Windows qualification continues; integrate repairs onto rc separately.
- Verify the standard local stack with scripts/antiphon verify-dev-stack --skip-browser. Aspire uses server 17202, built client 17203, runner 17204, and dashboard 17205. Port 17204 is the production runner; E2E owns an isolated random runner instead.
- Under Aspire, 17203 serves the built bundle. Wait for its watcher to rebuild (scripts/antiphon client-mode --status) before treating a browser observation as current; use scripts/antiphon client-mode --mode dev only when HMR is required.
- For a new local stack, follow [docs/bootstrap.md](docs/bootstrap.md). Use only docker compose -f docker-compose.dev.yml up -d; do not delete antiphon_pgdata unless the database is deliberately being recreated.
- Use scripts/antiphon card for board work (scripts\antiphon.cmd card on Windows); see [Working cards from a shell](#working-cards-from-a-shell). A move starts no agent unless --spawn is supplied.
- To list or inspect agents, boards and live sessions, read [docs/ops-http.md](docs/ops-http.md) instead of grepping MapGet. The server is 17202 /api/...; the runner is 17204 /sessions/... with no /api. There is no GET /api/sessions and no /api/board, and GET /api/cards needs one of boardId, status, or updatedSince.

### Working cards from a shell

Use `scripts/antiphon card search '<distinctive phrase>' --board <name> --all`
before filing a possible duplicate, then `scripts/antiphon card get <hit> --board <name>` to inspect full text.
`list` and `search` follow every page or fail; a capped list, preview, or failed enumeration cannot
establish absence. See [the HTTP guide](docs/ops-http.md) and the header of `scripts/lib/Antiphon.Nightly/CardCli.cs`.
Give long write text through `--description-file` or `--reason-file`; the command reads a fresh
concurrency token by default.

## Immediate safety triggers

- Apply the [threat model](docs/project-context.md#threat-model-operator-decision-2026-11-29) and treat read-side isolation findings between signed-in users as notes.

### Local stack

- **Orchestrator operational autonomy:** An orchestrator may pull the canonical checkout, restart/upgrade AppHost or session runners, and run the approved server2 rolling phases without human confirmation, including the `retire-temp` preview and token apply at every rollout end (stop only on `RecycleUnpublishedWork`/`RecycleWorktreeDirty`, or on `RecycleGitAuditUnknown reason=registry-missing`, which only the operator can fix), subject to the checks and human-only exclusions in [the owner policy](docs/orchestration-loop.md#orchestrator-operational-autonomy-restart-rollout); never use `-AllowWorktree`. For a desktop runner restart use `scripts/antiphon restart-session-runner` (`--hard` only for a planned supervisor refresh; `--kill-sessions` is human-only); check `logs/apphost.restart.lock` and `logs/apphost.launch.lock` first, and inspect AppHost exit 3 before retrying. During a server2 rolling rollout keep dispatching under [continuous dispatch](docs/docker-stack.md#continuous-dispatch-during-rollout).
- Before killing a process or changing a port, establish ownership. A stale foreign dcpctrl.exe on 17202, a racing AppHost restart, and HNS/Docker failure have different recoveries; use the bootstrap operations guide rather than guessing from a podman-looking error.
- Restart and deploy scripts refuse by default when run from a linked Git worktree instead of the main checkout (exit 3) — they control the shared local ports and would otherwise silently replace the canonical stack. Re-run from the main checkout; `-AllowWorktree` is an explicit, rarely-needed override.
- `scripts/antiphon restart-apphost` builds from whatever is on disk in the main checkout; it does not fetch or pull. Pushing straight to `origin/master` from a worktree (a `land` workaround) never advances the main checkout's own `master` — the next restart then silently serves stale code while reporting healthy (CARD-0358; see the bootstrap doc's last gotcha). After any out-of-band push, `git pull --rebase` in the main checkout before restarting. Exit 0 now requires dashboard + `/health` + `/api/version` SHA equal to source-root HEAD (or `--expected-server-sha`); a mismatch is exit 5 with the restart lock retained. After a restart that matters, confirm `GET /api/version` (SHA and `land-v2`) rather than trusting a passing health check. A land confirms publication, not activation — see the Post-land server activation check in [docs/orchestration-loop.md](docs/orchestration-loop.md). Antiphon product hosts (AppHost and server2) track the current `rc/YYYY-MM-DD` rc tip, never master. A master-only land is not a restart. More generally: check an assumption about running state directly and immediately — checkout HEAD, whether a restart picked up a change, whether a service is authenticated — never infer it from a downstream signal like "healthy" or "no errors logged."
- Keep filesystem paths in Windows configuration in backslash form. Do not hard-code the live messaging broker in AppHost code or send fake-gateway traffic to a live broker.
- Daemon and auto-start PowerShell scripts must stay ASCII-only for Windows PowerShell 5.1 fallback.

### Tests and builds

- Apply [test performance standards](docs/test-performance-standards.md): Debug any selection/batch/run over 30 minutes; share expensive setup once per run, record phases, and budget timeouts near 2x measured p95. Plans and Reviews carry its performance checks.
- Run TUnit with dotnet run --project tests/<ProjectName>, not dotnet test; run Antiphon.Tests and Antiphon.Agents.Pty.Tests sequentially. Use scripts/antiphon test-client for Vitest, and rebuild client/dist before E2E. Process-spawning tests, including SessionRunner pty-host and direct-process tests, carry an assembly-local ParallelLimiter<ProcessSpawnLimit> (one limiter per test project, not shared across assemblies).
- A Code stage runs the plan's `### Checkpoints` table as a closed list: one isolated build and one exact filter per row, reported per CP-n with counts; unlisted builds/test runs need a stated reason, and a new test that cannot go red is a stub. Owner: [docs/testing-and-build.md](docs/testing-and-build.md) (Checkpoint manifest, CARD-0585).
- CARD-0723 checkpoint runs go through the checkpoint tool (`dotnet run --project tools/Antiphon.Checkpoints -- run --plan <plan.md>`), one run per committed slice group, then `wait` until the exit is not 75. Owner: [docs/testing-and-build.md](docs/testing-and-build.md) (Checkpoint runner tool).
- Every build or test driver takes a host build slot from the session runner (CARD-0589): a checkpoint row does it itself (scripts/antiphon checkpoints row --name CP-n --project <dir> --output-path bin-x/ --filter '<filter>' --min-executed N ...; a plan's pwsh -NoProfile -File scripts/run-checkpoint.ps1 line is the same row through its launcher and still runs), anything else runs as scripts/antiphon build-slot --label <what> -- <command>, from bash, sh and PowerShell alike. In PowerShell scripts/antiphon is the generated scripts\antiphon.exe (unit 63), which hands `|`, empty arguments and quotes to the CLI unchanged; quote each `-x:y` token after `--` (PowerShell itself splits it into `-x:` and `y`). Until the first CLI call in a new or cleaned checkout has made the .exe, PowerShell runs scripts\antiphon.cmd, where cmd.exe breaks `|`: make that first call one without a `|`. The wait prints BUILD SLOT lines; exit 4 is a slot timeout to report, never a reason to run unleased. Owner: [docs/testing-and-build.md](docs/testing-and-build.md) (Build slots).
- Overnight build+test is Windmill `u/lndcobra/antiphon_nightly_tests` (scripts/nightly-run.ps1 against C:\Antiphon\nightly\checkout). Do not add a local Scheduled Task.
- Direct builds use the worktree's native default output, one build at a time (CARD-1629); do not hand-quote arbitrary alternate OutputPath values. Read the testing/build guide for the current custom-output, headed-test, test-clock, shared-Postgres, and slow-build procedures.
- A test host that boots real Program must never launch against the production runner. Use the established guard or an isolated runner.
- A Merge runs short tests only; the full and longer tests are the rc qualification's job. Owner: [Merge verification is short (2026-11-18)](docs/orchestration-loop.md#merge-verification-is-short-2026-11-18).

### Sessions and pty

- Treat transcript-confirmed UserPrompt evidence as the delivery verdict; screen redraws, sidecar guesses, and Herdr events are not proof. Pull a transcript before acting on its absence.
- A process release must leave it killed, pooled warm, or owned by a standing agent; the dispatcher's pool-release sweep enforces it for pool delegates, and no terminal writer may rely on being the only release. A stall is a detection/decision state, never an automatic kill.
- A session that waits for input keeps its seat while parking is off. BlockedTaskParking:Enabled defaults to false, so the park bound in [docs/session-runtime-invariants.md](docs/session-runtime-invariants.md) is dormant (CARD-1083). Parking never stops a Working session. Treat the park rule as conditional release, with no automatic deadline while parking is disabled.
- CARD-0079 is the only automatic stop of a Working session: an AlwaysOn Claude Check seat whose explicit `(auto)` CompactBoundary and synthetic continuation have been silent for `Delegation:CheckCompactionContinuationWaitMinutes` (default 10, zero disables). It uses the conditional runner stop and a strict same-conversation resume, then waits for a new useful Check and a whole caller receipt. It does not change the stall rule for any other turn.
- Preserve the session delivery contract: LF plus bracketed paste plus a separate Enter for multi-line input. Read the session and Pty owners before changing transcript, terminal, launch, compaction, reconciliation, or remote-control behaviour.

### Cards and tracker

- Orchestrators delegate the reading: a session that dispatches delegates sends one for how something works and takes its answer, reading directly only what it must quote exactly or judge personally — even when it looks one grep away, even to another frontier-tier agent. A delegate reads its own files and never sub-delegates. Owner: [docs/orchestration-loop.md](docs/orchestration-loop.md) §0.
- Pipeline stages (Investigate/Plan/TestDesign/Code/Mutation/Review) are `AgentTaskRole` values, not a separate concept; every stage report ends with the `--- next stage ---` block (`next:`/`handoff:`/`artifact:`), and the orchestrator dispatches the named next stage from the completion header's `next=`, never by re-reading the report body (CARD-0146).
- Keep-six is a server setting on each standing orchestrator, default off (`GET /api/orchestrators/keep-six`; section 9 of the orchestrator instructions when a row is enabled or held). A reminder names the shortfall. Dispatch up to that shortfall under the same pipeline rules, or declare a hold with `scripts/antiphon keep-six` (`scripts\antiphon.cmd keep-six` on Windows). The server does not dispatch.
- An orchestrator working a board reads the effective-settings route before dispatching: `GET /api/agent-tasks/pipeline?projectId=<id>` (or `?unscoped=true`; CARD-0881). Its `concurrencyScopes` entry carries the absolute and per-stage effective limits with their sources, open/queued counts and remaining slots; `hosts` carries each host's effective limit, source, in-flight count and `remaining`; `runners` carries seats and eligibility; `runnerDefaults` carries placement. Use its limits. Changing a host budget is an operator-only setting. Operator defaults where Antiphon sets none: each pipeline stage at up to four concurrent tasks and at most six tasks on server2 across all stages; Antiphon's enforced limits are the ceiling, so use the lower effective stage cap. Run stages in parallel, each task in its own `--worktree`, never more tasks in one stage than its cap. Prefer server2 (`--runner server2`); use the desktop or Windows machine only for work that absolutely requires it, scoped to that piece. Keep the Code stage at its depth cap (four unless Antiphon enforces less, counting in flight, queued and ready) by pulling the next Backlog card when below it. Land as soon as a stage is confirmed; file a card for every structural defect the moment it is found. On a 409 defer; pass `--ignore-concurrency-limit` only for `axis: absolute` with no same-stage occupant. A same-stage collision or a Code task touching the same source area as one already in flight defers. Owner: [docs/orchestration-loop.md](docs/orchestration-loop.md) §1 (CARD-0533). Live operating settings: read the file at ANTIPHON_ORCHESTRATOR_INSTRUCTIONS (or GET /api/orchestrator-instructions) at session start, after compaction and when a settings-changed note arrives; it outranks the numbers in AGENTS.md.
- Standing operating rules (operator, 2026-10-22): failures get a Debug task, the in-flight target stays on the landing host, an Interim Review cannot approve a land, minimal testing, master lands are not activation, reviewed rc ports; never Reply to a complete report Blocked only by runner sync, Reply only for a missing report and ask for the full report. Full text: [docs/orchestration-loop.md](docs/orchestration-loop.md#standing-operating-rules) (CARD-1469).
- Fast-track lane (operator, 2026-11-20): `[fast]` in a task title is a request; the classifier decides; a mislabelled `[fast]` is demoted to NORMAL and noted. Owner: [Fast-track lane](docs/orchestration-loop.md#fast-track-lane-operator-2026-11-20).
- A batch's own land-graph mismatch refreshes and never asks: [land-graph refresh](docs/orchestration-loop.md#land-graph-refresh). A bare `-Update` outside that land path stays forbidden.
- Review rounds: at most three per subject; round 1 full, rounds 2 and 3 only the diff from the previous reviewed SHA (round 3 blockers only); a blocker after round 3 goes to the operator. Owner: [docs/orchestration-loop.md](docs/orchestration-loop.md#review-rounds) (CARD-1635).
- Scope is a comma-separated list of area names and/or path globs. Unknown areas warn rather than reject; scope drift is recorded at settlement. Extend antiphon.areas.json only for a real collision and avoid leading filename wildcards.
- A decision belongs on the card move/reopen revision and attention feed, never a new column or an alert sink. CARD-nnnn is board-scoped; #N means only CARD-000N.
- A delegated-work listing needs an explicit `projectId`/`boardId`; an unscoped list is the whole fleet.
- Files under `docs/cards/` are generated from the board (CARD-0004); edit the card, not the file.
- External ChatGPT/Codex dispatch uses a named Delegation Capability (`scripts/antiphon delegate create --capability`); issue/rotate/revoke is `scripts\antiphon.cmd capability` (Windows: the token store is DPAPI). Do not edit `Delegation:AllowedRoots` for this. Owner: [docs/ops-http.md](docs/ops-http.md).
- Subscription-quota 409 is a launch refusal. Choose another allowed agent or explicitly use the documented override; never silently reroute. A 409 `provider_sign_in_required` is the same shape for a Grok pool whose `GROK_HOME` has no usable session: pick another kind, run `grok login`, or pass `allowUnauthenticatedProvider` (`scripts/antiphon delegate create --allow-unauthenticated-provider`); never silently reroute. Tracker writes are explicit, YAML-activated actions, not orchestration-tick side effects. A scheduled card action with `Release`/`Spawn` is a scheduled spend; it needs `acceptSpend` and is previewed first. Settlement commits a Shared task's own footprint through a gated primitive; `--no-commit` is the only opt-out an instruction can carry.

### External tools and secrets

- For real external sites, use the shared CDP browser lane and read the site note first. Prefer real clicks/keystrokes, clear blocking consent UI, and update the per-site note after learning a durable quirk.
- Never print, echo, log, or manually paste a secret. Use the approved vault relay/fill path. Do not expose mail credentials or a user's Codex home; Codex rollout deletion goes through its CLI.

### Housekeeping

- **Old finished-work files (operator, 2026-11-20):** deleting build outputs (`bin-*`, `obj`, `publish`), temp trees such as `/tmp` task mirrors and `c487-probe-*` test leftovers, and old logs and caches is OK without asking when the owner task has finished, the path is about 24 to 48 hours old, and no live holder has it open. Delete by exact literal path: `pwsh` `Remove-Item -LiteralPath` in a loop that re-verifies each path (expected parent, exact leaf pattern, directory not a link, `GetFullPath` equals the string, not held open). Never `rm` a variable or a glob, and never `rm -rf` a computed parent (the safety watchdog stops it). Run it through a Custom delegate on the host that owns the files, with explicit authority, a list regenerated fresh, and a report of counts and bytes freed. Never delete live worktrees or sessions, `.git` of a live repo, databases, Docker volumes, `/state`, secrets or credentials, anything younger than the threshold, or anything with no identified owner. Worked examples: [server2 /tmp growth](docs/investigations/2026-11-19-server2-tmp-growth.md), [server2 housekeeping census](docs/investigations/2026-11-19-server2-housekeeping-census.md).

<!-- AGENTS-CORE-END: CARD-0254 -->
