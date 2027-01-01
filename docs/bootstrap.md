# Bootstrapping Antiphon

The self-contained server2 stack (CARD-0590) is documented in [docker-stack.md](docker-stack.md). It does not replace the Aspire dev stack below.

Server2's shared runner download caches, stopped-donor seed and drain-gated rollout are
in [docker-stack.md](docker-stack.md#shared-server2-runner-caches-card-0849). A container
recreated before the external caches are seeded loses the packages in its writable layer.
Orchestrator rollout authority and human-only steps are in [the operational autonomy policy](orchestration-loop.md#orchestrator-operational-autonomy-restart-rollout).
During that rollout, keep dispatching under [continuous dispatch](docker-stack.md#continuous-dispatch-during-rollout).
For an interrupted unmarked Seed, use the guarded Reset command in that section after
draining both runners and detaching all cache consumers.

For everyday operation, use the [canonical local restart runbook](apphost-runbook.md):
first start, AppHost or runner restart, verification, locks, exits and Job Object caveats.

The Hosts page at `/hosts` shows the desktop runner and configured phone-home runners. Check
`GET /api/hosts/stats` for `live`, `stale`, `offline`, or `unsupported` state; stale values are
last known samples, and absent values are not zero. See [testing-and-build.md](testing-and-build.md#host-stats-card-0718)
for the `HostStats` settings and [ops-http.md](ops-http.md) for the routes.

The CARD-0490 Linux Grok phone-home runner is an opt-in companion compose file
(`docker-compose.runner-grok.yml`), not a replacement for `docker-compose.dev.yml` and not an
AppHost service. It publishes no runner port. `PHONE_HOME_SERVER_ORIGIN` is required at launch
and must be an isolated Antiphon URL, never 17202–17205. Local Docker uses
`http://host.docker.internal:<port>`; a server2 container must use the desktop Tailscale
IPv4 (`http://100.79.51.37:<port>`, MagicDNS `desktop-ktlkpif`) because `host.docker.internal`
on server2 is server2. `scripts\antiphon.cmd verify-phone-home-grok --evidence-root <dir> --placement server2` writes that
origin into `.antiphon/card0490-live.json`. The image pins Grok 1.0.41 and Claude Code 2.1.354. The command starts an
isolated local SessionRunner for the standing-start liveness probe, copies `auth.json` from
the operator primary `GROK_HOME` into a throwaway directory and mounts that copy read-only;
it never live-mounts `~/.grok`. The first standing Grok start is `fresh: true`.

## Runner restart observation (CARD-0420)

`scripts\antiphon.cmd restart-session-runner` (the `restart-session-runner` command;
`scripts/antiphon restart-session-runner` from a POSIX shell) preserves detached
sessions. Startup includes the supervisor delay, an incremental build, executable
launch and the complete initial adoption sweep before HTTP. The default health
wait is **180 seconds**, beginning after restart actions. `--timeout-sec` accepts a
positive integer override. This is headroom based on two measured restarts, not a
latency percentile, guaranteed bound or startup speed improvement.

The first desktop runner restart after SHA stamp activation must use
`scripts\antiphon.cmd restart-session-runner --hard` to load the
supervisor's updated build command. After the restart, run
`scripts\antiphon.cmd check-daemon-build` and verify the runner's `build.commitSha` from
`/capabilities` equals the checkout HEAD. If the verified runner reports an
unstamped build after a soft restart or a continued wait, the command prints
the `--hard` hint as a warning. The health result and exit code still reflect
readiness.

The final `RUNNER RESTART RESULT:` line contains compact JSON. Outcomes are
`healthy` (exit 0, a completed HTTP 200 from the verified runner), `wait-expired`
(exit 2, readiness unconfirmed), `action-failed` (exit 1, a concrete validation,
stop or launch operation failed), and `wait-failed` (exit 1, observation threw after
the wait began). A wait failure still emits the final JSON, including the error;
unavailable clock fields are null. A retrying build failure stays in the same wait.
An expired wait stops observation only; supervision and adoption continue.
Continue observing with no state writes, stops, PID deletion or Scheduled Task calls:

```powershell
scripts\antiphon.cmd restart-session-runner --wait-only --timeout-sec 180
Get-Content logs\session-runner.log -Tail 30
```

`--wait-only` cannot be combined with `--hard` or `--kill-sessions`. A mere wait expiry
does not call for another ordinary or hard restart. Also inspect dated Serilog
files at `%TEMP%\antiphon-logs\session-runner-*.log` (or configured `Serilog:LogPath`).

Version 1 `ANTIPHON_STARTUP` JSON milestones record UTC time, attempt ID, producer
PID/start time, supervisor and wrapper identities, build duration/exit code and
runner resolution/adoption phases. A service PID file identifies the cmd wrapper;
it is distinct from the runner listener. Missing, stale or malformed milestones
mean an unknown phase. Phase age is an observation, not proof of progress. Logs
retain their existing bounded rotation. They contain no prompts, rules or
environment dumps. The first health time is this observer's first completed 200,
with up to two seconds between probes; it is not the endpoint's earliest possible
response time. Requests use the remaining monotonic budget, capped at five seconds.
A verified 200 that completes after the budget, including identity verification,
is labeled `http-200-late`; a genuinely unverified 200 is
`http-200-identity-unconfirmed`. Neither is in-budget success.

The service wrapper exits with the runner at this checkout's
`src\Antiphon.SessionRunner\bin\Debug\net9.0\Antiphon.SessionRunner.exe` path.
The soft path leaves the launcher's PID record intact even if its process
cannot be read. A hard restart checks supervision before stopping the listener
and verifies a new supervising CLI after health. See [runner-only restart and
registration recovery](apphost-runbook.md#restart-only-the-runner) for the
ownership checks, refusal and supervisor priority report.
Unlike the former port-blind kill, it leaves other port 17204 listeners alone,
including worktree and Release builds, even with `--hard`. Expiry output and the
JSON `portOwner` field identify the observed listener's PID and actual executable
path when available, including when health returned a non-200 status. Establish
that process's ownership before stopping it; retrying `--hard` cannot clear a
foreign executable simply because it owns the port.

For deployment, verify the commit is in the canonical checkout, then schedule one
supervisor refresh (`--hard`) to load these supervisor changes if the supervisor is old.
Reserve task re-registration for the recovery procedure above. Do not create
another supervisor or use `--kill-sessions`.
An old supervisor without milestones still supports health observation. Verify new
supervisor records and the runner's `/capabilities` build identity after rollout;
HTTP health alone does not prove the intended code loaded. Code-stage verification
uses isolated fixtures and does not restart the live fleet.

A brand-new Windows machine or a fresh clone. Aspire is the path. Every
automatable step already has a tracked script — this file sequences them.
Do not copy `appsettings.json.example` over the tracked
`server/appsettings.json`.

## What "done" means

- The Aspire stack answers `/health` on **17202** (API), the Vite client is
  on **17203**, and the session-runner is on **17204**. Postgres is the
  always-on `antiphon-postgres` container on **17280**. The Aspire dashboard
  is pinned at **http://localhost:17205**.
- `scripts\antiphon.cmd bootstrap-check` exits 0.
- You can create an agent in the UI (or `POST /api/agents` then
  `POST /api/agents/{id}/start`) and it reaches **Running**.

Cards, boards, and agents from some other deployment are **not** part of
done. A fresh database correctly contains only the seeder: admin user, BMAD
templates, empty-key LLM provider rows, model routing. Telegram / Redpanda /
channel bind is a separate stand-up — see
[telegram-bot-ops.md](telegram-bot-ops.md).

## Which scenario is this?

Pick one before touching the machine.

### (a) This operator, new machine

`~/.claude` is a git checkout of this operator's private `claude-home` repo
(not a public clone URL — a stranger cannot use it). On the new box: clone
that repo into `~/.claude`, run the `sync` skill, then the machine steps
below. Recurring build-junk cleanup is an operator-managed Windmill job
(`u/lndcobra/antiphon_build_junk_cleanup`, Mon 09:00 Europe/London), not a
Windows Scheduled Task — do not re-add a local task. The overnight
build+test job is the same shape (`u/lndcobra/antiphon_nightly_tests`,
00:30 Europe/London, `scripts/nightly-run.ps1`); do not add a local
Scheduled Task for that either. Check current registration and qualification in
[testing and build operations](testing-and-build.md#nightly); a job name alone is not evidence it runs.

### (b) New operator

A clone of this repo already has the project skills under
`.claude/skills/`: `antiphon-delegate`, `antiphon-run`, `antiphon-start`,
`telegram-e2e-smoke`, `claude-web`, and the vendored `bmad-*` set. That is
enough to start, stop, and delegate inside Antiphon.

A new operator does **not** get the operator-environment pieces that live
only in `claude-home` / the user profile. Named so the absence is visible:

- Global `~/.claude/CLAUDE.md` and its `@`-imports (`browser-harness`,
  `bitwarden`, `docker-desktop`).
- The rebase-only git policy (`git pull --rebase`; no merge commits).
- The memsearch plugin.
- Always using browser-harness for UI verification (user-level skill).
- Browser-test CDP against the logged-in desktop browser (user-level).
- `~/.claude/commands/rc-status.md` (remote-control LIVE/DROPPED/NO-RC).
- Grok / Claude MCP registrations (see [MCP](#mcp-optional) — none of them
  are required for "done").

### (c) Fresh deployment vs migration

- **Fresh:** seeder-only DB is correct. Create the first agent as step 9.
  Do not invent seed data.
- **Migration:** on the old box run `scripts\antiphon.cmd dev-backup` (defaults to
  `<repo>/backups/`). On the new box run
  `scripts\antiphon.cmd dev-restore --backup-file <path-to.zip>`. Also restore the Data
  Protection ring (`%LOCALAPPDATA%\Antiphon\DataProtection-Keys`) *with*
  that dump — see [ai-agent-tui-configuration.md](ai-agent-tui-configuration.md).
  Do not inline `pg_dump`. `scripts\antiphon.cmd dev-fresh` is the nuclear reset (volume +
  `C:\Antiphon\worktrees`), not a bootstrap step. (The repo-root `.\dev-*.ps1`,
  `.\restart.ps1`, `.\restart-server.ps1` and `.\stop-server.ps1` launchers are gone; run
  the commands; `.\dev-aspire.ps1` went too, in unit 44.)

## Card files and private-note custody

CARD-0408 leaves fresh databases empty of cards: markdown is never an import or
backup. Existing backup/restore preserves private notes and revisions; dumps now
contain those notes. Keep `backups/` ignored. For fresh projects, setup installs
safe deny-default ignore guidance; readonly readiness warns without repair.
See [card-file-privacy.md](card-file-privacy.md) for the managed block, manual board
exceptions and cleanup. CARD-0409 must finish Antiphon's existing export cleanup
before any live opt-in; this card does not change Antiphon's root `.gitignore`.

## Machine steps

Dependency order. Each step points at an existing script; do not reimplement
them here.

### 1. Prerequisites

| Need | Detail |
|---|---|
| Docker Desktop | Running, tray icon idle. Compose file is `docker-compose.dev.yml`, never the default `docker-compose.yml`. |
| .NET SDK | The version `global.json` pins (today **10.0.204**, `rollForward: latestMinor`). Projects target `net9.0` — that is not a contradiction. |
| Node.js | 20+. |
| pwsh 7 | Via the version-independent alias `%LOCALAPPDATA%\Microsoft\WindowsApps\pwsh.exe`. Never bake a version-pinned MSIX `pwsh.exe` path into a Scheduled Task (that path vanishes on the next PowerShell update). |
| `claude.exe` and/or `grok.exe` | On PATH and logged in as the Windows user. Wrapper-managed TUI auth is how agent sessions authenticate. Empty `Llm:Providers:*:ApiKey` does **not** block a TUI agent. |

### 2. Clone and Windows convention directories

Clone this repo. Then create the directories if they are missing (the
tracked configs assume them; they are outside the repo on purpose):

```
C:\Antiphon\worktrees
C:\logs\antiphon\session-runner
C:\logs\antiphon\check-interpreter
C:\logs\antiphon\diagnose
C:\logs\antiphon\output-distiller
```

`src/Antiphon.SessionRunner/appsettings.json` sets
`SessionLogPath = C:\logs\antiphon\session-runner`. Create the directory;
do not "fix" that path.

### 3. Secrets

See the [secrets table](#secrets) below. Preferred overlay for a new
machine: `dotnet user-secrets set` against id `antiphon-server`. Also
accepted: a gitignored `server/appsettings.Development.json`. **Never**
the tracked `server/appsettings.json`.

### 4. Postgres (and Redpanda)

```
docker compose -f docker-compose.dev.yml up -d
```

Brings up `antiphon-postgres` on **17280** and Redpanda on **19092**.
Postgres restart after a Compose change is `docker compose -f docker-compose.dev.yml up -d postgres`;
keep the `antiphon_pgdata` volume. The desktop Compose service preloads
`pg_stat_statements` (`track=top`, `max=5000`), and the server's EF migrations
create its extension in the `antiphon` database. Check both after the server starts:

```powershell
docker exec antiphon-postgres psql -U antiphon -d antiphon -c 'SHOW shared_preload_libraries;'
docker exec antiphon-postgres psql -U antiphon -d antiphon -c 'SELECT extname FROM pg_extension WHERE extname = ''pg_stat_statements'';'
```

The first result must include `pg_stat_statements`; the second must return one row.
The [query and reset commands](logs.md#desktop-postgres-query-statistics) are in the log inventory.

A fresh machine is on that local Redpanda and needs nothing — the AppHost
only forwards an intentional broker override when `AntiphonMessaging:BootstrapServers` is
set in the AppHost's own user-secrets (or gitignored
`Antiphon.AppHost/appsettings.Development.json`). Live gateways are provisioned
per machine; a local broker can carry real traffic. Only Postgres is
required for "done". Channel bridge stays `Enabled: false` in the tracked
file (AppHost forces it on). Telegram / Kafka is not part of `/health` —
[telegram-bot-ops.md](telegram-bot-ops.md).

### 5. First build

```
dotnet build
cd client
npm install
npm run build
```

An E2E run serves `client/dist` while it is current and otherwise builds a page of
its own ([testing-and-build.md](testing-and-build.md#preserved-gotcha-20)). It needs the
`npm install` above and never runs it for you.

### 6. Always-on Scheduled Tasks

```
scripts\antiphon.cmd install-autostart
```

Registers **Antiphon Session Runner** (port 17204), **Antiphon AppHost**
(server 17202, client 17203, dashboard 17205, control API 17207), the
**Antiphon AppHost Watchdog**, and the independent **Antiphon AppHost
Watchdog State Observer** (CARD-0245) under the hidden PowerShell host.
The AppHost logon and restart watchdog tasks use `scripts/autostart-apphost.ps1`
and `scripts/watchdog-apphost.ps1` to preserve the inherited PATH (CARD-2379).
The runner and state observer use their commands through `scripts\antiphon.cmd`.
Caveats:

- Re-running the installer Unregister+Registers, which **terminates a
  running session-runner**. Use `--apphost-only` to refresh AppHost-side
  tasks (logon AppHost + watchdog + watchdog-state observer) without
  touching a healthy runner. A task that was disabled is re-registered disabled.
- `--no-watchdog` skips the restarting watchdog only. The state observer
  stays registered so a disabled watchdog is still visible. Skip the
  observer with `--no-watchdog-state-observer`. `--no-apphost` skips all
  AppHost-side tasks including the observer.
- The installer prefers the version-independent
  `%LOCALAPPDATA%\Microsoft\WindowsApps\pwsh.exe` alias. Never hand-register
  a `WindowsApps\Microsoft.PowerShell_<version>_…\pwsh.exe` path.
- Leave the stack down on purpose with
  `scripts\antiphon.cmd set-apphost-maintenance` (writes
  `logs/apphost.down-on-purpose`, then disables the watchdog). `--clear`
  re-enables then removes the marker. Direct `Disable-ScheduledTask` still
  works and is what the observer detects as unintentional.

Already registered and you just want them up now:

```
Start-ScheduledTask -TaskName "Antiphon Session Runner"
Start-ScheduledTask -TaskName "Antiphon AppHost"
Start-ScheduledTask -TaskName "Antiphon AppHost Watchdog State Observer"
```

Real messaging gateways have an independent lifecycle. The card-recorded
[desktop Slack sidecar](slack-bot-ops.md#desktop-slack-sidecar) is separately managed
by `Antiphon MikeysBot Slack Gateway`; `install-autostart` does not install it.
A fresh clone is not evidence that this task or real chat is configured.

### 7. Start the Aspire stack

Follow the [canonical local restart runbook](apphost-runbook.md#first-start-and-apphost-restart).
For first start with no listener or launch in flight, use
`Start-ScheduledTask -TaskName 'Antiphon AppHost'`. For an existing stack, use
`scripts\antiphon.cmd restart-apphost` from an independent operator
shell; read the runbook's current-checkout Job Object limitation first.
Never launch a second bare `dev-aspire`.

Port 17203 serves the built bundle by default (CARD-0216). The watcher rebuilds
after a client change, but a watcher rebuild keeps the build SHA from its own
start (CARD-0379). When the result matters, run
`scripts\antiphon.cmd client-mode --rebuild` before checking the browser; use
`--mode dev` when HMR is required.

### 8. Self-check

```
scripts\antiphon.cmd bootstrap-check
```

Read-only. Exit code is the number of FAILs. This is the last automated
step; do not skip it. (It is slice 2 of CARD-0088; it runs
`verify-dev-stack --skip-browser` in its own process for the live half.
`--no-stack` checks Phase A only and probes `docker network create` instead.)
It is a command of the `antiphon-scripts` CLI since 2026-11-24, so it needs the
.NET SDK from step 1: without `dotnet` the launcher exits 9 before any check runs
(the retired `scripts/bootstrap-check.ps1` could still report a missing `dotnet`).

Full/default `verify-dev-stack` smoke is for the **Windows Aspire desktop**,
including its named `antiphon-postgres` container. On non-Windows hosts it refuses
with `desktop-platform-required` before importing the AppHost helpers or starting
jobs, Docker/network operations or HTTP requests; `-SkipBrowser` does not change
that placement. For a portable listener-only observation, use
`scripts/antiphon verify-dev-stack --probe-listening-ports`; it checks neither
HTTP health nor Postgres. Explicit `-SimpleMode` retains the compose-stack checks
and avoids the desktop Postgres-container check. A Linux runner does not need a
fake desktop database to satisfy this smoke.

### 9. Create the first agent

The seeder did not do this. In the UI at http://localhost:17203 create an
agent and start it, or:

```
POST /api/agents
POST /api/agents/{id}/start
```

"Done" is that agent reaching **Running**.

## Secrets

Never print a secret value. Config keys stay empty in the tracked file.

| Key / secret | Lives today | New machine |
|---|---|---|
| `Llm:Providers:anthropic:ApiKey` / `openai:ApiKey` | Database (Settings UI). Tracked config empty. `dotnet user-secrets list --id antiphon-server` empty. No matching Bitwarden item on 2026-08-19. | `dotnet user-secrets set "Llm:Providers:anthropic:ApiKey" … --id antiphon-server` (preferred) or Settings UI after first start. Seeder copies a non-empty config key into the DB. Also accepted: gitignored `server/appsettings.Development.json`. Never the tracked `server/appsettings.json`. Empty keys do not block a TUI agent. |
| `GitHub:PersonalAccessToken` | Tracked file empty, `Enabled: false`. | Optional. Same user-secrets id if wanted. |
| Agent TUI wrapper auth | `~/.claude` (Claude), `~/.grok/auth.json` (Grok). | Log the TUI in as the Windows user. |
| Agent TUI managed secrets + Data Protection ring | DB ciphertext + `%LOCALAPPDATA%\Antiphon\DataProtection-Keys`. | Fresh ring is expected; re-enter managed secrets. On a migration, back up the ring *with* the `dev-backup` output ([ai-agent-tui-configuration.md](ai-agent-tui-configuration.md)). |
| Telegram bot token | Bitwarden item **Telegram Bot Tokens (Antiphon / School Revision)** (type: Secure Note). Fields include `antiphon_assistant_bot`, `school_revision_bot`, `antiphon_test_bot`, `school_revision_test_bot`. Stand-up is [telegram-bot-ops.md](telegram-bot-ops.md). | Only if standing up channels. Env / user-secrets on the *gateway*, not the desktop `appsettings.json`. |
| `AntiphonMessaging:BootstrapServers` | Optional per-machine override in AppHost user-secrets (id `aspire-antiphon-apphost`) or its gitignored development overlay; forwarded only to the server. [Channel ops](telegram-bot-ops.md#per-bot-deployment-model) requires an explicitly confirmed broker. | Leave unset for the local path: `localhost:19092` from `server/appsettings.json`. Real gateways are provisioned separately; local does not establish test isolation. |

User-secrets against the server project:

```
dotnet user-secrets set "Llm:Providers:anthropic:ApiKey" "<paste>" --id antiphon-server
dotnet user-secrets set "Llm:Providers:openai:ApiKey" "<paste>" --id antiphon-server
```

## MCP (optional)

Not required for "done". `bootstrap-check` does not probe MCP.
This checkout's Claude project `mcpServers` is empty.

Observed on this operator's machine, 2026-08-19 — not a required set:

| Where | What is registered | Token / notes |
|---|---|---|
| Claude user (`~/.claude.json` `mcpServers`; `claude mcp list`) | `todoist` — `C:\src\ClaudeBot\scripts\todoist-mcp-launch.cmd`. `rider` — JetBrains stdio (currently fails to connect). | Todoist: `%USERPROFILE%\.todoist-token`, refreshed from Bitwarden item **Todoist** field `api_token` by `C:\src\ClaudeBot\scripts\todoist-token-refresh.ps1`. Rider: no token. |
| Grok CLI (`grok mcp list`) | None configured. | — |
| This Grok TUI session | `todoist`, `tasks`, `rider` (rider handshake failed). | Session-injected / inherited; `todoist` uses the same token file. Not product state. |

A new operator who wants Todoist MCP: install `@doist/todoist-mcp` globally,
put the token in `%USERPROFILE%\.todoist-token`, register the launcher. Skip
the whole subsection if you do not care.

## Simple-mode fallback

Not the default. Use this only when you are deliberately not running Aspire.

| | Aspire (default) | Simple mode |
|---|---|---|
| Start | `scripts\antiphon.cmd dev-aspire` / `scripts\antiphon.cmd restart-apphost` | `scripts\antiphon.cmd dev-start` |
| Restart | `scripts\antiphon.cmd restart-apphost` | `scripts\antiphon.cmd restart-dev-stack` |
| API | 17202 | 17281 |
| Client | 17203 | 17282 |
| Session-runner | 17204 | 17204 |
| Postgres | 17280 (`antiphon-postgres`) | 17280 (same container) |
| Health | `scripts\antiphon.cmd verify-dev-stack --skip-browser` | `scripts\antiphon.cmd verify-dev-stack --simple-mode` |

`scripts\antiphon.cmd dev-stop` stops server + client; Postgres stays up. Add
`--include-postgres` to stop the container too.

---

scripts\antiphon.cmd bootstrap-check


<!-- CARD-0254 preserved source begins -->

## CARD-0254 preserved operational detail

## Running Locally

### Prerequisites

- .NET SDK matching [`global.json`](global.json) (currently 10.0.204,
  `rollForward: latestMinor`). Projects target `net9.0`.
- Node.js 20+
- Docker Desktop (PostgreSQL is the always-on `antiphon-postgres` container on port 17280)
- pwsh 7 via `%LOCALAPPDATA%\Microsoft\WindowsApps\pwsh.exe`

### First-time setup

Follow [docs/bootstrap.md](docs/bootstrap.md). Canonical path is the Aspire
stack (API 17202, Vite 17203, session-runner 17204; Postgres already on 17280).
Do **not** copy `appsettings.json.example` over the tracked
`server/appsettings.json` — that file is already in git. Put LLM keys in
`dotnet user-secrets` against id `antiphon-server`, or in the Settings UI after
first start. The root `appsettings.json.example` is a shape reference only.

### Canonical local restart

Aspire is the default. If an AppHost may already be running:

```
scripts\antiphon.cmd restart-apphost
```

Never launch a second bare `dev-aspire` — it collides with the old process
and the new code never goes live. Smoke: `http://localhost:17202/health`,
client at `http://localhost:17203`, session-runner at `http://localhost:17204`,
dashboard pinned at `http://localhost:17205`.
`scripts\antiphon.cmd verify-dev-stack --skip-browser` is the health check.
After restart, check `/api/attention`: a phone-home runner still ineligible after
`Alarms:RunnerGraceSeconds` raises `RunnerUnavailable` and queues caller notes.
A retired runner never raises; an offline draining runner raises only once its drain is
older than `Alarms:RunnerDrainMaxMinutes` (30 by default, at most 7 days) or has a
missing or future start (both fail safe and alarm), and the alarm loop wakes once when a
drain passes that bound, never again for an expiry at or before its last pass.
Antiphon also inspects registered child journals at startup and every
`Alarms:SweepMinutes` (15 by default); a stale record raises
`RepositoryChildJournalStale` with the manual recovery command.
`Attention:SeatWatchEnabled` (true by default) is the CARD-1079 rollback.
False stops the occupancy sampler before its first tick and hides `SeatIdle`,
`OccupancyDivergence` and `SlotOrphan` from `/api/attention`. While it is true,
`SeatOccupancyHostedService` samples every `Attention:OccupancySampleIntervalSeconds`
(60) and keeps rows for `Attention:OccupancySampleRetentionDays` (14).
`Attention:SeatIdleWarningMinutes` (30) and `Attention:SeatIdleErrorMinutes` (180)
set the idle and divergence ages. `Attention:InventoryTimeoutMs` (3000) bounds
each runner inventory call. The sampler only records; it does not stop, kill or
release a session. Read the series at `GET /api/hosts/{hostId}/occupancy-samples`.

Simple-mode fallback (no Aspire): `scripts\antiphon.cmd dev-start` / `scripts\antiphon.cmd restart-dev-stack`, ports
17281 (API) / 17282 (Vite) / 17204 (session-runner, the always-on daemon). Postgres is still 17280.
`scripts\antiphon.cmd verify-dev-stack --simple-mode`.

### Client serving mode: built bundle by default (CARD-0216)

Under Aspire, port 17203 (both `localhost:17203` and the remote domains it fronts,
`antiphon.{desktop,laptop}.codeperf.net`) is `npm run serve` → `client/scripts/serve.mjs`, not a
raw `vite` dev server. The shim reads `logs/client.mode` (default **built** when the file is
missing) and runs one of two modes on that same port: **built** does a clean `vite build`, starts
`vite preview` on the result, and keeps a `vite build --watch` running (`emptyOutDir` off) so a
merge or a local edit shows up within one rebuild without ever wiping `dist/` out from under a
live page; **dev** runs plain `vite` — HMR, `/@vite/client`, source maps — exactly like `npm run
dev` did before this card. Switch or inspect it with `scripts\antiphon.cmd client-mode --mode
dev|built` or `--status` (also `--rebuild` to force a clean rebuild in built mode without a mode
switch); the choice persists across AppHost restarts. `ANTIPHON_CLIENT_WATCH=0` turns the watcher
off. Simple mode (`dev-start`, port 17282) is unaffected — it always runs `npm run dev`
directly and has no mode concept.

### Manual backend fallback (ASP.NET Core — port 17281)

```
cd server
dotnet run --urls "http://localhost:17281"
```

Migrations run automatically on startup. The server also seeds initial data.

### Creating EF Migrations

**Always stop the server before creating a migration** — the running Aspire process holds file locks.

1. Stop: `scripts\antiphon.cmd stop-server`
2. Create migration: `dotnet tool restore` (repo-pinned dotnet-ef, CARD-0677), then `dotnet ef migrations add <MigrationName> --project src/Antiphon.Server.Migrations --startup-project server --output-dir ../../server/Migrations`, then `scripts\antiphon.cmd slim-migration-designers` ([cuts the designer model copies](database-migrations.md#add-a-migration) that are no longer needed)
3. Restart & verify: `scripts\antiphon.cmd restart-server`
4. Check `C:\MavLog\Antiphon\antiphon-YYYYMMDD.log` — confirm migration applied with no `[ERR]`/`[FTL]` entries

### Logs: where they are, how long they last, how to turn a source back up

| File | Written by | Retention |
|---|---|---|
| `server/logs/antiphon-*.log` | server Serilog (`Serilog:LogPath`) | **5 days**, plus a 14 x 100 MB (1.4 GB) disk backstop |
| `%TEMP%\antiphon-logs\session-runner-*.log` | session-runner Serilog — **not** under `logs/` | 14 days / 14 x 50 MB |
| `logs/session-runner.log`, `logs/fake-gateway.log` | the `run-daemon` supervisor's stdout capture (`scripts/run-daemon.ps1` launches it) | rolled aside at daemon (re)launch above 20 MB; rolls pruned after 5 days / 10 files |
| `C:\logs\antiphon\session-runner\*.ansi.log` | per-session raw PTY output | `AuditCleanupService` |

**Retention is by TIME, and `retainedFileCountLimit` is only a disk backstop.** It counts FILES, not
days: before CARD-0043 the server wrote a measured 40.9 MB/hour (99.9% of it two sources at
Information), so a 100 MB file filled in 21 minutes under load and the "14" that read as a fortnight
was 5-45 HOURS. What actually delivers 5 days is the write rate staying under
1.4 GB / 5 days = **11.7 MB/hour**; measured after the change it is 0.03 MB/hour average,
0.9 MB/hour in the busiest window.

**`Logging:LogLevel` in `server/appsettings.json` does not filter the server's logs.** Under
`UseSerilog` the Serilog logger factory bypasses the Microsoft.Extensions.Logging filter rules
entirely — `Microsoft.AspNetCore` events were still being written at Information despite that section
saying Warning. **`Serilog:MinimumLevel`** is the one that decides.

**Turning a source back up for one debugging session** needs no rebuild — the levels are
configuration. Either edit `server/appsettings.json`:

```jsonc
"Serilog": { "MinimumLevel": { "Override": {
  "Microsoft.EntityFrameworkCore.Database.Command": "Information"   // full SQL per query, ~30 MB/hour
} } }
```

...or set it in the environment and restart the server (`scripts\antiphon.cmd restart-apphost`):

```powershell
$env:Serilog__MinimumLevel__Override__Microsoft.EntityFrameworkCore.Database.Command = 'Information'
```

Re-arming EF or `System.Net.Http.HttpClient` puts the rate back to ~40 MB/hour, which is ~34 hours of
history inside the 1.4 GB backstop. To keep 5 days at that rate, raise the budget too —
`Serilog:RetainedFileCountLimit` (and `Serilog:FileSizeLimitMb`, `Serilog:RetainedFileTimeLimitDays`)
are configuration as well; 5 days at 40.9 MB/hour needs ~4.8 GB.

`Antiphon` is pinned to Information explicitly, so delegation, session, orchestration and supervision
logging survives any future turn-down of `Default`. Do not remove that override.

### PostgreSQL connection safeguards (CARD-2118)

Server and messaging connections apply the shared PostgreSQL policy when opening a
physical session. For TCP-only host lists, Npgsql starts TCP keepalive after 30
seconds of inactivity and retransmits every 5 seconds. For mixed Unix-socket and
TCP host lists, TCP connections use the client OS keepalive timers. Npgsql 9 applies
TCP timer overrides to Unix sockets too, where those overrides fail. PostgreSQL
configures all TCP peers with a 30-second idle threshold, a 10-second interval and
three probes on Linux. Windows PostgreSQL reports `tcp_keepalives_count` as zero.
Unix-domain sockets still receive the session timeouts. Npgsql protocol pings are
disabled so they cannot keep a stalled transaction active.
[Npgsql 9 socket configuration](https://github.com/npgsql/npgsql/blob/v9.0.3/src/Npgsql/Internal/NpgsqlConnector.cs#L1036-L1058)
and [PostgreSQL 16 TCP keepalives](https://www.postgresql.org/docs/16/runtime-config-connection.html#RUNTIME-CONFIG-CONNECTION-SETTINGS).

Set `Postgres:IdleInTransactionTimeoutSeconds` (default **600**) and
`Postgres:LockTimeoutSeconds` (default **0**, disabled) in each service's configuration, or
use `Postgres__IdleInTransactionTimeoutSeconds` and `Postgres__LockTimeoutSeconds`
in its process environment. A data source can opt in with a positive
`PostgresConnectionSettings.LockTimeoutSeconds`. That limit can raise `55P03` before
the caller's command budget expires, even when the other transaction would soon
release its lock. At the default of zero, the caller's command timeout bounds a
statement's wait. The shared policy replaces an explicit `Command Timeout=0`
with **120 seconds** when the session lock timeout is disabled and logs the
fallback once per service startup. Startup seeding also clamps an unbounded
command timeout and separately cancels the pipeline seed lock wait at the
shorter of the effective command timeout and `Postgres:SeedLockTimeoutSeconds`
(default **120**, range **1–120** seconds, also settable as
`Postgres__SeedLockTimeoutSeconds`). An expired seed lock wait fails startup.
Workspace admission has its own advisory lock budget
(2 seconds by default, up to 10 seconds).

Server and messaging startup migrations, messaging EF design-time migrations and
Hangfire schema installation explicitly use `lock_timeout=0` and a 120-second
command budget. Startup migrations derive their connection policy from the database
selected by the resolved context and use a dedicated scope and connection. The
messaging EF factory reapplies keepalive and session settings
to the connection selected by `database update --connection`. Hangfire reports
lock and command expiry during installation as schema failures. The
`PostgreSQL source` startup records list the policy for every configured source
without connection credentials. Recycle the server (including Hangfire) and
messaging service after deployment or configuration changes to renew their pools.
[PostgreSQL 16 session timeouts](https://www.postgresql.org/docs/16/runtime-config-client.html#RUNTIME-CONFIG-CLIENT-STATEMENT).

After ten idle minutes inside a transaction, PostgreSQL terminates the connection
with `25P03`, rolls back its uncommitted writes and releases its locks. Three
background paths can hit that limit while awaiting work outside their transaction.

- Dispatch can hold a task row across worktree creation. A
  `Git:WorktreeAddTimeoutSeconds` value above 600 allows Git to finish after the
  claim has rolled back. The dispatch can fail, and the checkout can remain for
  recovery. The follow-up is to fence Git provisioning outside the row claim and
  verify interrupted checkout recovery alongside CARD-2130's claim isolation.
- Session reconciliation can hold several session rows while refreshing runner
  inventory and session state. An expiry aborts the pass before its updates
  commit. The next scheduled pass reopens the database. The follow-up is to
  bound runner reads outside the transaction and revalidate the session generation
  under lock before updating it.
- KeepSix holds its reminder transaction while acquiring the session queue and
  potentially delivering inline. On expiry the tick fails and its reminder
  pointer update rolls back. A message committed in the separate queue transaction
  can survive. The next tick can repair the pointer if the message is still
  pending. The follow-up is to bound queue acquisition and verify recovery when
  the queue has already delivered the reminder.

Once the operator has verified the startup records and session settings on the
new deployment, remove the temporary database-wide override with
`ALTER DATABASE antiphon RESET idle_in_transaction_session_timeout;`.
The reset takes effect for new sessions. To restore the incident safety net
before rolling back to an older application, use
`ALTER DATABASE antiphon SET idle_in_transaction_session_timeout='10min';`.

### Hangfire jobs

In-process Hangfire dashboard: `http://localhost:17202/hangfire` (operator token; open it with
`scripts\antiphon.cmd hangfire-dashboard`). Recurring jobs
register at process start when `Hangfire:ServerEnabled` is true. Hangfire:Storage defaults to
InMemory. PostgreSql storage keeps those registrations across a process restart and refuses a
second worker against that database. "Trigger now" on the dashboard is
the one-shot rollout pass.

| Id | Cron (Europe/London) | Default | What it does |
|---|---|---|---|
| `antiphon:zombie-census` | `30 9 * * *` | report-only | Local Windows OS-process census (CARD-0298/0691). The latest successful result feeds `ZombieCensusReport` on attention; absent until a successful run, retained with its original timestamp after failure, reset at server restart. Remote `PoolDelegateUnreleased` and session rows come from DB plus confirmed inventory. No execute switch. Zombie census is a supported omission off Windows. Set ZombieCensus:Enabled to false. |
| `antiphon:worktree-residue` | `0 10 * * *` | `WorktreeResidue:Execute = false` | CARD-0459: inventories settled-task and confirmed-publication residue, persists a run, and (only when Execute is true) retires released clean trees or queues cleanup-only landing retries. Preview: `POST /api/agent-tasks/worktree-residue/preview`. Release: `POST /api/agent-tasks/{id}/worktree-retirement`. Operator command: `scripts\antiphon.cmd worktree-residue`. Shortening TTL or calling `PruneStaleAsync` does not grant authority. CARD-0664: every run (daily and preview, even with Execute false) and server startup first release orphaned workspace-use `Launch` rows (owner ended or missing, older than `WorktreeResidue:LaunchGraceMinutes`, default 15, minimum 1); startup logs `Workspace reservations reconciled: released N orphaned Launch rows`. |
| `antiphon:repository-git-maintenance` | `0 23 * * *` | on (`RepositoryGitMaintenance:Enabled`) | CARD-2711: for each main repository listed in `RepositoryGitMaintenance:Repositories` (`;`-separated; default Antiphon's own checkout `C:\src\Antiphon` on Windows and nothing elsewhere; another project's repository is maintained only when added there on purpose), writes `maintenance.auto=false` and `gc.auto=0` to its config, then runs `git maintenance run --task=` `pack-refs`, `commit-graph`, `loose-objects`, `incremental-repack`, one at a time at below-normal priority with `pack.threads=2` and a 30-minute limit each. Before every step it defers to the next night while a land is in its git, push or confirm phase or `C:\Antiphon\verification\native-run.lock` (release cut, nightly, Impact) exists, and stops for a repository whose `.git/objects/maintenance.lock` exists. A step stopped by its limit or by cancellation (a server shutdown) stops that repository and records, with their write times, the locks that step could have taken written since it started: `objects/maintenance.lock`, and `packed-refs.lock` and `refs/**` for pack-refs, `objects/info/**` for commit-graph, `objects/pack/multi-pack-index.lock` for incremental-repack; never `.git/worktrees/**` or `index.lock`, which another worktree's git holds. Never runs `git gc` and never deletes a lock. One log line per repository: `Repository git maintenance repo= outcome=ran|deferred|skipped|failed reason= looseObjects= packs= looseRefs= leftLocks=`. `RepositoryMaintenanceNeeded` on attention: for each lock a stopped step may have left, once it is a minute old and while the same file with that write time exists (check that no git process is running before deleting it), the `maintenance.lock` older than a day, or more than 20,000 loose objects, 300 packs or 5,000 loose refs after the last pass; absent until a pass, reset at server restart. The two config values stay after `Enabled` is set to false, so that repository then gets no automatic gc or maintenance; undo with `git config --local --unset gc.auto` and `git config --local --unset maintenance.auto` in it. pack-refs holds `packed-refs.lock`, so a land's ref update in that window can fail. Linux runner mirrors keep their own gc (CARD-1817). |
| `antiphon:expectation-watchdog` | `* * * * *` UTC | disabled | CARD-0650: observes configured boards, prompts the standing agent directly and publishes due operator pages. Requires both `Hangfire:ServerEnabled` and `ExpectationWatchdog:Enabled`; a dedicated one-worker `expectations` queue keeps it independent of the default worker. Startup triggers one catch-up sweep. PostgreSQL retains clocks and outbox state across process restarts. The Hangfire schedule survives a restart only when Hangfire:Storage is PostgreSql; the default in-memory schedule does not. Inspect `GET /api/expectation-watchdog?boardId=<guid>` for scan freshness before treating the protection as active. |
| `antiphon:keep-six` | `* * * * *` UTC | on with the server worker | CARD-1320: each minute, reminds an enabled standing orchestrator when its project is under the keep-six target. The per-agent toggle is the switch; the job does nothing when every row is off. The server reminds only and does not dispatch. There is no second enabled flag and no startup trigger. |

### Start the frontend (React/Vite — port 17282)

```
cd client
npm run dev
```

The Vite dev server proxies `/api` and `/hubs` to `http://localhost:17281`, so the backend must be running first.

Open **http://localhost:17282** in your browser.

## Dev Port Map (Aspire AppHost mode — `dev-aspire`)

| Port    | Service                   |
|---------|---------------------------|
| 17200   | AppHost resource service  |
| 17280   | PostgreSQL (always-on external container `antiphon-postgres`) |
| 17202   | .NET server (API)         |
| 17203   | Vite client (built bundle by default; `client-mode --mode dev` for HMR) |
| 17204   | Session runner            |
| 17205   | Aspire dashboard UI       |
| 17206   | OTLP telemetry endpoint   |
| 17207   | Control API               |
| 17208   | Fake messaging gateway (dev/test Kafka tool — real gateway is NOT run locally) |
| 17209   | Storybook (component workshop, AppHost-managed npm app) |

Dashboard is pinned to **http://localhost:17205** via `applicationUrl` in `Antiphon.AppHost/Properties/launchSettings.json`. `dev-aspire` discovers it and saves to `logs/apphost-dashboard-url.txt`; it stops looking 90 s after launch, build included, so `restart-apphost` also asks 17205 directly when the file is missing (CARD-1806).

## Always-on backend (auto-start)

So agents can run without launching the AppHost, four pieces auto-start at login (set up once via `scripts\antiphon.cmd install-autostart`; remove with `--uninstall`):

- **PostgreSQL** — standalone container `antiphon-postgres` (`docker-compose.dev.yml`, `restart: unless-stopped`) on host port **17280**. Returns on boot via that restart policy + Docker Desktop "AutoStart". It is **no longer Aspire-managed**: the AppHost references it with `AddConnectionString("DefaultConnection")` (value in `Antiphon.AppHost/appsettings.json` = the same `localhost:17280` string the server uses).
- **Session-runner** — native daemon (port **17204**) started by the per-user Scheduled Task **"Antiphon Session Runner"**, which runs the `autostart-session-runner` command (`scripts\antiphon.cmd autostart-session-runner --supervisor-pid $PID` under the hidden PowerShell host; the command runs the `run-daemon` supervisor in process and records the task's process, the host, as the supervisor; a task registered before unit 61 starts the launcher `scripts/autostart-session-runner.ps1`, which records itself). It writes the same `logs/session-runner.*` pid/state files the AppHost uses, so `dev-aspire` **adopts** the already-running instance instead of spawning a duplicate (see `DaemonProcessService.InitialiseAsync` — "port already listening — adopting"). **It runs the built `Antiphon.SessionRunner.exe` directly, NOT `dotnet run`** (the supervisor rebuilds the project first, then launches the exe): `dotnet run` wraps the app in a kill-on-close Job Object that would capture the detached pty-hosts and kill them on restart, defeating session survival. See the pty-host-split spec.

- **AppHost** (server 17202, client 17203, dashboard 17205, control API 17207) — per-user Scheduled Task **"Antiphon AppHost"**, firing **1 minute after logon**, which runs `scripts\antiphon.cmd autostart-apphost` → `dev-aspire --no-browser` (in its own process). It **waits for Docker Desktop** (up to 5 min — at logon Docker is still starting and `dev-aspire` hard-errors if it isn't ready), waits for `antiphon-postgres` to be healthy, and **no-ops if port 17202 is already listening** so it never clobbers a manual `dev-aspire`. Logs to `logs/autostart-apphost.log`; exits 0 once `/health` returns 200. Opt out with `install-autostart --no-apphost`.
- **AppHost watchdog** — per-user Scheduled Task **"Antiphon AppHost Watchdog"**, every **2 minutes**. The `watchdog-apphost` command probes `http://localhost:17202/health`, `http://localhost:17203/` and `https://antiphon.desktop.codeperf.net/api/version` over HTTP (requiring a JSON version SHA) (not TCP listen: Aspire's `dcpctrl` owns both published ports), confirms three locally **down** rounds ~15 s apart, then runs `restart-apphost` in process so the session-runner on 17204 is never touched. An ingress-only failure is logged without restarting AppHost. A probe of `client=200` plus `/health` HttpClient timeout is **not** a down round (loaded or coming-up, not a corpse; CARD-0310). Cooldown **15 min** (the same number as `LockMaxAgeMinutes`) / flap cap 3 restarts per 60 min; cooldown is **not** a substitute for the lock — it only tracks watchdog-stamped restarts, so a manual `restart-apphost` is invisible to it. Log `logs/watchdog-apphost.log` (includes restart-apphost's last ~40 lines and named exit: `0=healthy`, `1=timeout/build`, `3=refused`, `4=DCP timeout`, `5=server build unverified` — `exited N` alone is no longer the record). Health/outage observation precedes recovery guards. Recovery normally skips while **either** lock **stamp** is younger than 15 min, even if the holding PID has exited; the early restart-lock exception requires the [two-fire dead-launch proof](apphost-runbook.md#dead-launch-recovery-and-outage-evidence-card-1527) (CARD-1527). It re-checks both **immediately before** restarting (the check at the top of a fire is up to ~60 s of probing old), and does not stamp a restart when `restart-apphost` exits 3 — a refusal killed nothing and must not spend flap budget (CARD-0075). Delayed 15 minutes after logon so it does not kill the logon launch. Each fire runs the registering checkout's current CLI through `scripts/watchdog-apphost.ps1`. The CLI rebuilds when its sources change. The runbook also documents the independent Event Log/marker sinks and optional `ANTIPHON_WATCHDOG_ALERT_WEBHOOK` (HTTPS only, five-second bound, no redirects; URL and response body never logged). Opt out of registration with `install-autostart --no-watchdog`.
- **Watchdog-state observer** (CARD-0245) — per-user Scheduled Task **"Antiphon AppHost Watchdog State Observer"**, every **2 minutes**, independent of the watchdog. The `apphost-watchdog-state-observer` command samples whether that watchdog task is Disabled / Missing / unreadable and writes `logs/apphost-watchdog-state.json`. Detection only: it never restarts, re-enables, or writes the database. `--no-watchdog` does not remove it; skip with `--no-watchdog-state-observer`. Skip only with `--no-apphost`. Leave the stack down on purpose with `scripts\antiphon.cmd set-apphost-maintenance` (creates `logs/apphost.down-on-purpose` **before** disabling the watchdog; `--clear` re-enables then removes the marker). Direct `Disable-ScheduledTask` / Task Scheduler / `schtasks.exe` edits still work and are exactly what the observer detects.

On the production desktop, the November 18 handoff reports AppHost switched to
server2 Postgres. Confirm the writer, the retained `antiphon_pgdata` volume, the
stopped desktop container and the persistent user-level
`ANTIPHON_SKIP_DEV_POSTGRES=1` under the [P-2 gate](superpowers/plans/2026-11-08-card-1744-cutover-plan.md#2-preconditions).
With that setting, both AppHost startup scripts skip bringing up or waiting for
the desktop database. The startup defaults above apply to local development.

The serving rc `bd34a7ff6da9` includes S4 (`e1b42f895`). The runner logon task
uses direct mode on 17204 by default and switches to supervised `desktop-win`
when the approved phase-2 file is present. The same file makes AppHost launch
refuse with exit 3. Phase 1 uses its own clone and loopback port 17214, with the
direct runner and build-slot broker still on 17204. After the control-plane
cutover, keep the native runner and the watchdog-state observer, leave AppHost
installed for rollback, and keep the maintenance marker present with AppHost
logon and watchdog disabled. See [desktop-win on the desktop](docker-stack.md#desktop-win-on-the-desktop-card-1744)
and [AppHost maintenance](apphost-runbook.md#maintenance-is-the-end-state-after-topology-b-card-1744).

Start either without re-login: `Start-ScheduledTask -TaskName "Antiphon Session Runner"` / `-TaskName "Antiphon AppHost"` / `-TaskName "Antiphon AppHost Watchdog"` / `-TaskName "Antiphon AppHost Watchdog State Observer"`.

> ⚠️ **`install-autostart` re-registers tasks by delete + register, which TERMINATES a running instance.** Re-running it plainly while the session-runner is up kills its live supervisor (the daemon is left unsupervised until next logon). Use **`--apphost-only`** to add/refresh the AppHost-side tasks (logon AppHost + watchdog) without touching a healthy session-runner. A task that was disabled (the maintenance end state) is re-registered disabled.
>
> ⚠️ **Never bake a version-pinned MSIX `pwsh.exe` path into a Scheduled Task.** pwsh 7 is MSIX-installed here, so `Get-Command pwsh.exe` resolves to `C:\Program Files\WindowsApps\Microsoft.PowerShell_<version>_x64__…\pwsh.exe` when the installer itself runs under it — that path vanishes on the next PowerShell update and the task silently stops firing. `install-autostart` filters those out and prefers the version-independent app-exec alias `%LOCALAPPDATA%\Microsoft\WindowsApps\pwsh.exe`.

> **PowerShell 7 (pwsh 7.6+) is installed** (winget MSIX — runs via the per-user WindowsApps app-exec alias `%LOCALAPPDATA%\Microsoft\WindowsApps\pwsh.exe`, not `Program Files`). The Scheduled Task and AppHost daemon supervisors use it. Keep **Windows PowerShell 5.1** (`powershell.exe`) in mind as the fallback: it reads no-BOM `.ps1` files as CP1252, so a non-ASCII char (em-dash `—`, arrows, box-drawing) can inject a smart-quote and break parsing. **Keep daemon/auto-start scripts ASCII-only** so they work under either host.

### Preserved Gotcha #1

- **`localhost:17203` and the remote domain serve the built bundle; a client change appears after
  the watcher's rebuild (seconds), not instantly** (CARD-0216) — `scripts/antiphon client-mode --status` shows
  `lastBuildAt`, and `--mode dev` gives HMR. A delegate that fires a browser check against 17203
  inside the rebuild window after pushing a client change is testing the OLD code. A watcher
  rebuild also keeps the build SHA from the watcher's start, so the "UI build" SHA and
  `X-Antiphon-Client-Sha` stay old (CARD-0379). When the check matters, run
  `scripts/antiphon client-mode --rebuild` (a fresh build with the current SHA) before trusting
  what the page shows, or switch to `--mode dev` for the check. ### Preserved Gotcha #5

- **Dev compose file**: Always use `docker compose -f docker-compose.dev.yml up -d` — the default `docker-compose.yml` is not the dev stack. ### Preserved Gotcha #6

- **Startup order**: Postgres must be healthy before the .NET server starts. Postgres is now an always-on external container (auto-started at login), so it is already up by the time you run `dev-aspire`. The AppHost references it via `AddConnectionString` (no `WaitFor` — connection-string resources don't support it); `dev-aspire` also `docker compose up -d`'s it as a safety net. ### Preserved Gotcha #7

- **npm install first**: `client/node_modules` may not exist — run `npm install` before `npm run dev` or `npm run storybook`. ### Preserved Gotcha #8

- **Storybook v9+**: `@storybook/addon-essentials` does not exist for Storybook v9+. It was folded into core. Remove it from `package.json` if present — do not try to install it. ### Preserved Gotcha #9

- **Orphaned Aspire DCP conflict**: Check for a stale `dcpctrl.exe` from a different Aspire project holding port 17202: `Get-NetTCPConnection -LocalPort 17202 -State Listen`. Kill the owning PID if foreign. Restarting the AppHost respawns DCP. ### Preserved Gotcha #10

- **Starting the AppHost**: Use `Start-ScheduledTask -TaskName 'Antiphon AppHost'` when no listener or launch is present. See the [canonical local restart runbook](apphost-runbook.md#first-start-and-apphost-restart) for task registration and the restart's task handoff (CARD-0427). Do not start AppHost from an agent's kill-on-close Job Object. ### Preserved Gotcha #11

- **RESTARTING the AppHost**: `dev-aspire` does NOT stop a running AppHost — re-running it launches a second one that collides with the old (old server keeps its ports, code changes never go live). Use `scripts\antiphon.cmd restart-apphost` instead: it kills the old tree, frees the ports, relaunches, and waits for health, preserving the session-runner. Restarts and the deploy (`scripts\antiphon.cmd deploy-local`) normally originate from the main checkout: linked worktrees refuse by default (CARD-0273 — a delegate running these from its own task worktree once silently stole the canonical stack's root); `--allow-worktree` deliberately controls the shared stack and is only for an explicit test (restart accepts it only with `--stop-only`, and `deploy-local` refuses it from a linked worktree and refuses `--no-build`, CARD-0427). **A non-zero exit does not mean it stopped launching**: it starts the `Antiphon AppHost` scheduled task (CARD-0427; a missing, disabled, unreadable or running task is refused with exit 3 before anything is stopped) and waits for health while the launch shows progress: `TimeoutSec` (150 s) is a no-progress window that log or task log growth, the dashboard URL file, the server port opening or closing, or a non-200 `/health` answer restarts, up to the `MaxWaitSec` hard cap (600 s; CARD-1680). The child's own budget (8 s network preflight + `dotnet restore`/`npm install` + 90 s dashboard wait + 45 s Postgres wait) can still outlast a no-progress exit. The task ending non-zero (while no fresh AppHost is alive), or this launch's AppHost exiting with nothing on 17202, exits 1 at once; a pid file left from before the launch never counts as this launch's AppHost, and `apphost.log` is rotated to `apphost.log.1`..`.10`, not emptied (a failed move empties it in place instead). **Exit 3 means REFUSED — another restart or launch is in flight and nothing was killed** (CARD-0075): it takes `logs/apphost.restart.lock` for the whole run and also honours `dev-aspire`'s `logs/apphost.launch.lock`. A lock **stamp** younger than 15 min is normally still in-flight even if the holding PID has exited (CARD-0310); only the [guarded dead-launch proof](apphost-runbook.md#dead-launch-recovery-and-outage-evidence-card-1527) permits early restart-lock reclamation. A no-progress or hard-cap timeout (exit 1, child may still be launching) **leaves** `apphost.restart.lock`; the task ending non-zero or a vanished AppHost before backend health was confirmed removes only this restart's stamp and still exits 1. DCP timeout (exit 4) and unverified server build (exit 5) retain it. Exit 0 and a detected build failure still remove it. The deletion hints describe a manual override, not proof that retry is safe; see [lock inspection guidance](apphost-runbook.md#apphost-locks-and-exits). A successful `dev-aspire` still deletes `apphost.launch.lock` as soon as the dashboard is ready — that lock is not held for 15 min after a healthy start. Do not re-run on a plain failure without checking those two files first. ### Preserved Gotcha #12

- **A podman error in `apphost.log` means the DCP dependency check TIMED OUT — not that a container runtime is missing** (CARD-0075; same genre as the MSB3552 resx and HNS "Created" entries below — the message names the wrong thing). `dcp info` probes podman **first on every single invocation, healthy ones included** (measured 2026-08-20: podman at +0 ms, docker at +382 ms, result at +648 ms, `"runtime":"docker","installed":true,"running":true`), and Aspire splices that captured stderr into the exception text — `dependency check returned an error: {0}` where `{0}` is `"The operation has timed out. <dcp stderr>"`, one concatenated string. A timeout truncates that stderr **after** the runtime that answered instantly and **before** the one whose stall consumed the whole deadline, so the message accuses podman precisely because podman is *not* what failed. Podman is not installed here, is not needed, and this AppHost has **zero container resources** (`AddConnectionString` + `AddProject` + 2× `AddNpmApp`) — yet `EnsureDcpContainerRuntimeAsync` still sits on the critical path of every launch. Log-level filtering cannot help (`Aspire.Hosting.Dcp: Warning` is already set; this is exception content, not a log record), and *any* future dependency-check timeout prints the identical podman text regardless of cause. The real cause is almost always **two restarts racing** — a caller whose `restart-apphost` "failed" re-runs it and the re-run's `taskkill` lands on a DCP that is still coming up (a 44-run census found same-session re-runs at +145 s and +191 s, both inside the previous run's own launch window). `restart-apphost` now detects this shape itself and prints what `docker` actually said instead of leaving the podman text standing, exiting **4**. Check `docker ps`, then `logs/apphost.restart.lock`, `logs/apphost.launch.lock` and `logs/watchdog-apphost.log`, before changing any configuration. Do **not** raise `DcpPublisher:DependencyCheckTimeout` (it masks the collision) and do not chase `--container-runtime`/`DCP_CONTAINER_RUNTIME` (measured: unsupported in Aspire 9.3.0). ### Preserved Gotcha #14

- **Stale daemon supervisors**: Each AppHost restart now kills the existing supervisor (read from `logs/<name>.supervisor.pid`) before launching a new one. If supervisors accumulate from manual kills or crashes, use: `Get-WmiObject Win32_Process -Filter "Name='pwsh.exe'" | Where-Object { $_.CommandLine -like '*run-daemon*' } | ForEach-Object { Stop-Process -Id $_.ProcessId -Force }` (supervisors run under pwsh 7; use `powershell.exe` in the filter if you ever fall back to 5.1). Each supervisor is that `run-daemon.ps1` launcher plus its `dotnet ... run-daemon` child; the child ends supervision once its launcher is gone and the service has exited, and `taskkill /T /F /PID <launcher pid>` ends the whole tree at once. **Be precise** — filter by the specific project path or check `logs/*.supervisor.pid` first, or you risk killing the current session's supervisors. Note the session-runner supervisor is normally owned by the **"Antiphon Session Runner"** Scheduled Task, not the AppHost. ### Preserved Gotcha #15

- **appsettings.json paths on Windows**: Any file paths in `appsettings.json` (e.g. worktree directories) must use Windows-style backslashes. Linux-style forward slashes in path config break on Windows even though .NET sometimes tolerates them. ### Preserved Gotcha #16

- **Postgres credentials/volume**: The always-on `antiphon-postgres` container uses db/user/password `antiphon` / `antiphon` / `antiphon_dev` (fixed in `docker-compose.dev.yml`), data in the `antiphon_pgdata` Docker volume. Don't delete the volume without recreating it. (The old Aspire-managed `pg-password` parameter and `antiphon-pgdata` volume are gone.) ### Preserved Gotcha #17

- **Postgres stuck in "Created" state**: Windows HNS (Host Network Service) can enter a bad state where `docker network create` hangs indefinitely. Symptom: `docker ps -a --filter name=antiphon-postgres` shows "Created" forever. Fix: restart Docker Desktop, then `docker compose -f docker-compose.dev.yml up -d`. Detection: `$j = Start-Job { docker network create test-net 2>&1 }; $j | Wait-Job -Timeout 5; if ($j.State -eq 'Running') { "HNS broken" }`. `dev-aspire` still pre-tests this and warns.

- **A `git push origin <sha>:master` from a worktree does NOT move the main checkout's local `master` branch — the very next `restart-apphost` silently rebuilds and serves the OLD code, reporting "healthy"** (CARD-0358, 2026-09-04). `restart-apphost` builds from whatever `C:\src\Antiphon`'s working tree currently has on disk; it does not fetch or pull. Pushing a commit straight to `origin/master` from elsewhere (a worktree, a different clone) advances GitHub's ref but leaves the main checkout's own `master` pointer untouched — pushing to a remote ref never updates your local branch, regardless of which directory the push ran from. A health check after the restart proves the process came up, not that it is running the code you think it is: a stale-but-internally-consistent build passes `/health` exactly like a fresh one. This is also the actual cause behind most instances of `land` refusing with `"origin/master moved ahead of local master"` — that refusal is usually correct (the main checkout genuinely is behind), and re-running `land` blindly, or working around it with another out-of-band push, compounds the staleness instead of fixing it. **The fix**: after ANY push to `origin/master` that did not go through the normal `land` pipeline (which lands into the main checkout itself), run `git pull --rebase` in `C:\src\Antiphon` *before* restarting — check `git rev-parse HEAD` vs `git rev-parse origin/master` in the main checkout specifically, not a worktree, since worktrees share objects but not branch pointers. After a restart whose code matters, don't just trust "healthy" — `restart-apphost` now requires `GET /api/version` to equal source-root HEAD (exit 5 and a retained restart lock on mismatch; CARD-0495) and `scripts/antiphon delegate land` refuses unless that body advertises exact `land-v2`. Spot-check the required feature as well when the checkout has tracked edits. More generally: any assumption about what state the running system is in (checkout HEAD, whether a restart picked up a change, whether a service is authenticated) should be checked directly and immediately, not inferred from a downstream signal like a passing health check or an absence of errors. The API-level signature of this skew is a 400 `The JSON value could not be converted to …CreateAgentTaskRequest. Path: $.<field>` for a value the script's `ValidateSet` accepts; `scripts/antiphon delegate` now prints a `diagnosis:` line relating the served SHA to HEAD (CARD-0493, 2026-09-12).
<!-- CARD-0254 preserved source ends -->

- **A hard-killed git child orphans `.git/index.lock`** (CARD-0543). `GitWorkspaceService` now
  sets `GIT_OPTIONAL_LOCKS=0` so a timed-out `git status` no longer creates that lock. It does
  not delete a lock after a timeout kill (a foreign lock can appear in the pre-lock window).
  Reads keep working
  against a leftover lock; mutations (`merge --ff-only`, `add`, `reset --hard`) fail with
  "File exists". Land surfaces `git_index_lock_stale` / `git_index_lock_held` instead of
  `target_advance_failed`. Do not delete a lock while a `git` process older than it is
  running; `Remove-Item` the path from the hold/refusal detail once the census is clear.
  Simulate only in a scratch repo (`git rev-parse --path-format=absolute --git-path index.lock`,
  then `File.WriteAllBytes` + `File.SetLastWriteTimeUtc`); never touch `C:\src\Antiphon\.git`.

### Dead launch watchdog refinement (CARD-1527)

Fresh-lock protection has one conservative exception: the same restart stamp,
a positively dead holder, no owned launch/process/listener, and refused health on
two separate fires allow revalidated shared restart admission. Unknown evidence
and slow detached launches retain the existing 15-minute fallback. Before backend
health is confirmed, a nonzero launcher exit or this launch's AppHost exiting with
nothing on 17202 ends the wait at once, clears only the restart's own stamp and
names captured stdout/stderr, including failures before apphost.log exists.

The watchdog records outage duration even when recovery is suppressed. At three
minutes it writes a best-effort Windows Application Event Log Warning (source
Antiphon-Watchdog), maintains logs/apphost-down.alert, and optionally posts to the
HTTPS URL in ANTIPHON_WATCHDOG_ALERT_WEBHOOK (redirects refused). Recovery writes Information, removes the
marker and sends the optional recovery webhook. Each sink is independent; no URL
means no webhook. See the [dead-launch runbook](apphost-runbook.md#dead-launch-recovery-and-outage-evidence-card-1527)
for retry/deduplication and marker details. Native Windows qualification and
observer registration remain separate operational work.

## Live startup timing (CARD-1564)

Server, runner and AppHost emit `LIVE_TIMING` completions with fixed phase/operation,
monotonic elapsed milliseconds, outcome and run identity. `failed-or-canceled`
means a scope left without completion, including a handled startup failure.
`GET /api/diagnostics/startup` returns the server's latest 64 startup records and
build SHA; the runner exposes `/diagnostics/startup`. These are observations,
not health/readiness authority. `/api/version` remains the build identity endpoint.

`Antiphon.Live` is the instance-owned ActivitySource. Set
`Observability__ExportEnabled=true` on the server to include it in its OpenTelemetry
tracing. The console span exporter is off by default since GitHub #203; set
`Observability__ConsoleExporter__Enabled=true` to print spans to stdout. The server's meters are
scraped at `GET /metrics` (Prometheus text; `Observability__Metrics__Prometheus__Enabled=false`
turns it off). Other hosts emit structured logs and support an
explicit ActivitySource listener; no new exporter is enabled automatically.
Configuration and host-build records precede the configured provider and remain
available in bootstrap stdout. Phase spans nest: their totals are not startup wall time.

Phases shared with test timing are `fixture-setup` (config, connect, seed, setup,
adoption), `db-create`, `db-migrate`, `host-startup`, `process-wait`, `filesystem`
and `network-loopback` (local health wait). Remote HTTP uses `network`; database
commands use `db-query`. Fixed operation names distinguish each boundary.

`LIVE_SLOW_CALL` warns above 1000ms at the EF command, IHttpClientFactory send,
GitService process (including output drain), and directory browse/create boundaries.
The recorder accepts no SQL, argv, URL, paths, request/response bodies, credentials
or exception text. External calls have no retained history. Calls outside these
shared boundaries remain uninstrumented, not zero cost. Existing operation deadlines
and failure handling still own cancellation; timing never retries or changes them.

The Windows launch/restart scripts use the same fixed fields for Docker readiness,
network/container setup, restore, dependency installation, build and health wait.
Their records have per-process run IDs; join each process separately, never sum
parent/child or nested times into wall time. The timing helpers preserve command
exit codes, values and exceptions. Native Windows CARD-1526 verification is required
for launcher changes; PowerShell on Linux cannot discharge it.
