# Log sources and retrieval

This is the authoritative operator inventory for logs and transcript evidence. Run the command from a checkout with `scripts/antiphon logs --source <name> --tail 100` (Windows: `scripts\antiphon.cmd logs ...`). It is read-only. For HTTP sources it reads `ANTIPHON_API`, the task token when supplied, and the operator-token file for Hangfire; it does not print those credentials or read provider credential stores. Logs and transcripts can contain user/task content, so keep output local and do not paste it into public issues.

`C:\src\Antiphon` below is the canonical desktop checkout. A linked worktree is not the owner of the local stack. A missing file is evidence: report it with its source name, do not create an empty substitute.

## Desktop and AppHost

| Source | Path and retrieval | Rotation / retention | Last desktop verification (2026-09-27) |
|---|---|---|---|
| `desktop-server` | Server Serilog files: `C:\src\Antiphon\server\logs\antiphon-*.log`; `scripts/antiphon logs --source desktop-server`. The configured relative `Serilog:LogPath=logs` resolves from the server content root. The command resolves Git's primary worktree, never its caller's linked worktree, then selects the newest matching file. `Microsoft.AspNetCore.Routing.EndpointMiddleware` and `Microsoft.AspNetCore.Http.Result` ship at Warning, and routine `SessionRuntimeActionCoordinator` phase and worker lines ship at Debug; re-arm with `Serilog:MinimumLevel:Override` for those two keys set back to Information, or `Antiphon.Server.Application.Services.SessionRuntimeActionCoordinator=Debug`, then restart the server. | Daily; 100 MB per file; time retention 5 days; 14-file disk backstop. | Retrieved from the newest server-content-root log. AppHost supervision does not by itself prove the server is accepting requests. |
| `apphost` | `C:\src\Antiphon\logs\apphost.log`; `scripts/antiphon logs --source apphost`. This is the parent Aspire/AppHost stdout/stderr, not the server Serilog file. The dashboard is `http://localhost:17205`; launch/restart ownership is recorded by `C:\src\Antiphon\logs\apphost.launch.lock` and `apphost.restart.lock`. | No application rotation policy; the restart/supervisor owns it. Never remove a lock to force a restart; use the runbook. | Retrieved; shows the AppHost listening on 17205. |
| `session-runner` | Supervised runner stdout/stderr: `C:\src\Antiphon\logs\session-runner.log`; the runner's own Serilog default is `%TEMP%\antiphon-logs\session-runner-*.log`. `scripts/antiphon logs --source session-runner` reads both when present. | Runner Serilog rolls daily, 50 MB/file, retains 14 files and 14 days. The supervisor file has no coded rotation. | Retrieved from both the supervisor and Serilog files. |
| `pty-host` | `C:\logs\antiphon\session-runner\pty-hosts\logs\*.log`; `scripts/antiphon logs --source pty-host`. Related runner state is under `C:\logs\antiphon\session-runner` (manifests, transcript sidecars and Herdr sidecars). | Runner cleanup removes pty-host logs and non-live transcript sidecars after 14 days. Optional raw PTY audits are `%TEMP%\antiphon-pty-audits`, disabled unless `ANTIPHON_PTY_AUDIT=1`, capped at 20 MB/session, two days and 50 directories by default. | Retrieved a pty-host start line from the checking session. |
| `fake-gateway` | Supervisor output: `C:\src\Antiphon\logs\fake-gateway.log`; delivery ledger: `C:\src\Antiphon\logs\fake-gateway\outbound.jsonl` unless `FakeGateway:DeliveryLog` overrides it. `scripts/antiphon logs --source fake-gateway` reads stdout/stderr. | No application rotation policy for either file. The JSONL is a local-dev/test assertion ledger, never production evidence. | Retrieved; entries include inbound-unconsumed monitor failures. |

Grok's first retry of a live prompt is one Information line in the runner Serilog file named above, and on server2 in `/state/runner-logs/session-runner-YYYYMMDD.log` (`scripts/antiphon logs --source session-runner` or `server2-runner`). Grep `GrokRetryObserved` and the session id. The line is `GrokRetryObserved session <sessionId> kind connection` or `kind provider`, plus `attempt <n>` only when that retry row carried a positive attempt. `kind connection` is a transport-vocabulary reason that missed the `API error (status ...)` grammar; a status-bearing reason, including capacity, is `kind provider`. The line has no prompt text, provider ids, or URLs, and it is not a transcript row. Bytes already in the file when the tailer first sees it stay silent.

The desktop server was initially unavailable during this verification and later recovered enough to serve Hangfire. Do not restart it from a worktree; use [the AppHost runbook](apphost-runbook.md) from the canonical checkout.

For a `landing_concurrency_conflict`, select the exact task, request and diagnostic ID in
`desktop-server` during the incident window. The terminal land event and outcome notification
carry the same bounded diagnostic. `entity`, `row`, `originalToken` and `attemptedToken` identify
the failed EF entry; `observedToken` and `observedDatabaseWriter` describe the fresh database
observation. A writer label is trusted only when its stored writer token matches the observed
concurrency token. It names the last observed committed writer, which may be later than the
writer that first caused the conflict. `unknown` and `unavailable` are deliberate outcomes;
do not infer a writer from elapsed time or a nearby Merge event. Keep paths, exception text,
SQL parameters and credentials out of shared incident notes.

## Request and query costs (CARD-2939)

For the last hour on the desktop, run `scripts/antiphon request-costs`. For a day, use
`scripts/antiphon request-costs --last day`. Both read the primary checkout's
`server/logs/antiphon-*.log`. Use `--logs` with a server log directory, one file or
`-` for a pipe from a log reader. Use one copy of each interval. To compare two releases,
pass an end time for each report, such as `--until 2027-01-01T13:00:00Z`.
The output shows how many windows ended in the interval, excluding the start. Zero windows
returns exit 1. Missing logs, incomplete retention or an abrupt exit can leave gaps.

Use `scripts/antiphon request-costs --sort max-bytes` to find the 15 routes with the
largest single responses. The `bytes` column sums response bodies across the interval.
`maxBytes` shows the largest body per route, or `n/a` if an older window lacks this
measurement. The default `--sort total-ms` ranks by total time. Queries always use total time.

Every 15 minutes, find `Request costs` for the top 15 method and route pairs and top 15
queries by total time. Each `Request cost data v1` companion line contains the full
aggregate distributions for the command. Graceful shutdown also writes a final nonempty
partial interval. The command merges counts and histograms before ranking. The p95 is
a nearest-rank bucket upper bound, capped at the observed maximum, with millisecond
resolution through 100 ms and two significant digits thereafter. Means and maxima use
unbucketed times. Each request **over** two seconds also produces a `Slow request` line.
The database number sums completed EF commands during the request, including failed and
cancelled attempts. Concurrent commands can sum to more than the request duration.

On the existing `/metrics` scrape, use these series.

| Series | Interpretation |
| --- | --- |
| `http_server_request_duration_seconds` | ASP.NET histogram including count and sum by method, template and status class |
| `antiphon_response_bytes_total` | Body bytes written after compression, excluding headers, with the same labels |
| `antiphon_query_duration_seconds` and `antiphon_query_rows_total` | EF command histogram by query name and affected rows when the command reports them |
| `antiphon_background_duration_seconds` | Histogram by scheduled job or worker pass, excluding the wait between ticks |
| `antiphon_signalr_messages_total` and `antiphon_signalr_bytes_total` | Outbound JSON invocation frames and their encoded sizes by event, before fan-out |

Unknown requests use `unmatched`. EF commands keep known tags. Otherwise the query name
combines statement kind, first recognizable table and a short hash of the parameterized
shape, for example `select AgentTasks #0123456789`. The server caches names by command text
and exports up to 2,048 distinct names per host. Additional names share `other`.
Neither SQL nor bound values appear in these labels or cost logs.
EF measures through command completion, excluding subsequent reader enumeration. Per-query
bytes are unavailable and shown as zero. Npgsql provides aggregate command duration and byte
meters with all connection labels removed. New SignalR events share `other` until added to
the event list. Set `Observability__RequestCosts__Enabled=false` and restart the server to
disable this collection and its log lines. The existing Prometheus switch controls scraping.

## Desktop Postgres query statistics

`docker-compose.dev.yml` preloads `pg_stat_statements` in the optional local
development container `antiphon-postgres`. The server migration creates the
extension in the `antiphon` database. With that local container running, list
the top 20 normalized queries by cumulative execution time:

```powershell
docker exec antiphon-postgres psql -U antiphon -d antiphon -c 'SELECT query, calls, round(total_exec_time::numeric, 2) AS total_exec_ms, round(mean_exec_time::numeric, 2) AS mean_exec_ms FROM pg_stat_statements ORDER BY total_exec_time DESC LIMIT 20;'
```

The times are milliseconds. To start a fresh measurement window, reset the
counters for this Postgres instance (all databases and users); do this only
when you intend to discard the existing measurements:

```powershell
docker exec antiphon-postgres psql -U antiphon -d antiphon -c 'SELECT pg_stat_statements_reset();'
```

To read the production rate without resetting, run
`scripts\antiphon.cmd pg-qps --seconds 60` from the desktop checkout (`scripts/antiphon pg-qps` on sh).
It uses the `antiphon-server2` SSH Docker context after matching the running
container's published endpoint to the AppHost `ConnectionStrings:DefaultConnection`
user secret. Pass `--container <name>` for a local test container or
`--connection-env <VAR>` for a direct `psql` connection using the Npgsql or
libpq connection string in the named environment variable. `--json` writes one
object. Exit 3 means the database could not be reached, 4 a partial window (a reset or deallocation). The server samples the same statistics once a minute and serves them
at `GET /api/diagnostics/db-rate`.

The sampler needs `pg_stat_statements` in the server's database: `shared_preload_libraries =
pg_stat_statements` in the Postgres configuration (a restart), then
`CREATE EXTENSION pg_stat_statements;`. The desktop compose file and the migrations do both. On a
managed or container Postgres without it, the server logs one warning at startup (`pg_stat_statements
is not installed; database rate sampling is off`), stops sampling and checks again every hour
(`DbRateSampler:UnavailableRecheckMinutes`). While it is off, `db-rate` answers `available: false`
with `unavailableReason: extension-missing` instead of a gap a minute (GitHub #83).

## Agent-task detail pollers (CARD-1972)

`GET /api/diagnostics/agent-task-polls` counts `GET /api/agent-tasks/{id}` in the current process, by caller label. The counter is memory only: it does not query Postgres, and it does not keep the raw `X-Antiphon-Caller` header, tokens, task ids, or SQL. A header is kept only when it is one of the registered labels. `kind:*`, `session`, and bare `capability` have their own slots, so other labels cannot push them out. Read it twice to see which label is polling. The registered labels and the caps are in [ops-http.md](ops-http.md).

Code that already calls that route, and the interval written next to it:

- `scripts/antiphon delegate` sends `X-Antiphon-Caller: delegate.ps1` (the label of the script it replaced) on its server calls. `status` reads one task. It also sends `X-Antiphon-Task-Token` when the environment has one.
- The `status-snapshot` command (`scripts/antiphon status-snapshot`) sends `status-snapshot.ps1` and GETs one task per in-flight, queued, or blocked id. The checkpoint-task command (`scripts/antiphon checkpoint-task`) sends `checkpoint-task.ps1`, the label of the script it replaced, and GETs the named task. The card command (`scripts/antiphon card`) sends `card.ps1`, the label of the script it replaced.
- The client drawer (`useAgentTask`) fetches the detail when it opens and when a mutation invalidates it. It has no `refetchInterval` and does not send `X-Antiphon-Caller`. The board list, summary, and pipeline refetch every 15 seconds. Those are other routes, and this counter does not include them.

The commands attach a label (`Antiphon.Nightly.AntiphonCaller`) only when the trimmed, lowercased value is registered. Any other value is refused and is not copied into the header or the error. Intervals are unchanged. `board-watch` is registered and has no script.

The Compose `antiphon` role is the database superuser and can reset the
statistics. The extension can exist in databases without the library
preloaded, including the separate E2E and test Postgres containers; querying
the view there requires preload. The [server2 self-contained stack](docker-stack.md)
also owns a separate Postgres service and is unchanged by the desktop Compose
setting.

## Hangfire jobs and failures

Hangfire is in-process. Hangfire:Storage defaults to InMemory (`Hangfire.InMemory`). The dashboard at `http://localhost:17202/hangfire` needs the operator token; open it with `scripts\antiphon.cmd hangfire-dashboard` (or check it with `scripts/antiphon logs --source hangfire`, which sends the token) and inspect **Failed** and **Recurring Jobs**. Job/history expiration for that default store is eight days (`Hangfire:HistoryRetentionDays`); a server restart loses it immediately. PostgreSql is opt-in (`Hangfire:Storage`, schema `Hangfire:SchemaName`): recurring jobs survive a process restart, an unreachable database refuses startup, and a second worker against that database is refused. There is no durable Hangfire file log or supported API export. Correlate a job failure with `desktop-server` while it exists.

The 2026-09-27 desktop follow-up retrieved the dashboard (HTTP 200). Proposed durability fix: use durable Hangfire storage or export failure summaries if history must survive server restarts.

## Agent transcripts

Failed Grok startup waits store one bounded last-observed frame under
`%TEMP%\antiphon-grok-startup\grok-startup-*.txt` by default, or
`Agents:GrokStartupCaptureDirectory` when configured. The store retains 10
completed captures by default (`Agents:GrokStartupCaptureKeep`, clamped to
1–100); it caps screen and raw tail at 8,192 UTF-16 units each before escaping
controls, and suppresses both entirely after a sign-in screen is seen. The
server log records the session, outcome, last screen reason, elapsed time,
sequence and capture path, without screen text or credential paths. Retrieve
only the named local file for diagnosis; it is not a transcript receipt and is
not automatically uploaded.

The server-normalized transcript is the delivery evidence. Obtain a live session id from `GET /api/agents`, then retrieve `GET /api/sessions/{id}/transcript?since=0`; `scripts/antiphon logs --source transcripts` does this for live agent sessions using the task token when supplied. Use `GET http://localhost:17204/sessions/{id}/transcript` only for runner-local diagnosis, not as the authoritative historic record.

CARD-2896 keeps `Retention:TaskRetentionDays` at **0** by default, so no task history is removed until an operator turns it on. `Retention:TaskRetentionMode` decides what a positive window does: `Off` (default) nothing; `DryRun` counts the trees past the window and the reasons that keep them and writes nothing; `Mark` records a mark for each free tree, which must stay unchanged for `Retention:TaskRetentionGraceDays` (30) before it may go. `Delete` marks the same way and then archives and deletes the trees whose marks are due; `task-retention restore` puts one back (CARD-2896 S4). The mode applies live from a database override and is read again before every mark write and every delete transaction, so `Off` stops a running pass. Each sweep logs one `Task retention <mode>:` line with the counts, estimated bytes and the five most common reasons (`reason=trees/trees kept by it alone`); in `Delete` it also logs a `Task retention delete:` line and a `Task retention archives` line. They carry numbers, ids, reason names and error types only. Other retention passes keep their own windows. How to switch it on step by step, stop it, and bring a removed tree back from its archive (`task-retention restore`): [task-retention.md](task-retention.md).

Database retention is 7 days for normalized transcript rows (`Retention:TranscriptRetentionDays`). Runner sidecars in `C:\logs\antiphon\session-runner\transcripts\<sessionId>.json` are restart/adoption state, not the complete provider transcript, and non-live files are pruned after 14 days. Native provider stores are diagnostic-only and can contain unrelated conversation content: Claude is `${CLAUDE_CONFIG_DIR:-%USERPROFILE%\\.claude}\\projects\\<encoded-cwd>\\*.jsonl`; Codex is `${CODEX_HOME:-%USERPROFILE%\\.codex}\\sessions\\yyyy\\MM\\dd\\rollout-*.jsonl`; Grok is `${GROK_HOME:-%USERPROFILE%\\.grok}\\sessions\\<url-encoded-cwd>\\<session-id>\\updates.jsonl`. Read only the known session's file and never open `auth.json` or credential files.

On 2026-09-27, `scripts/logs.ps1 -Source transcripts -Tail 1` completed from the server2 runner and the server returned 19 live sessions. A separate metadata-only request confirmed `sessionId`, `entries`, and `lastSequence` on one transcript (4,420 entries). The helper throws if there are no live sessions; that means there is no live transcript to sample, not that the endpoint failed. Use a known session id with the server endpoint above for historical retrieval.

## server2 runner and deployment evidence

The runner container is `antiphon-runner-session-runner-1`. From a host with trusted SSH access to server2, retrieve its stdout/stderr plus its persisted runner and nested-Docker logs with `scripts/antiphon logs --source server2-runner` (equivalent: `ssh mc@server2 "docker logs --tail 100 antiphon-runner-session-runner-1; docker exec antiphon-runner-session-runner-1 sh -lc 'tail -n 100 /state/runner-logs/session-runner-*.log /state/logs/dockerd.log'"`). The runner Serilog files are `/state/runner-logs/session-runner-YYYYMMDD.log`; nested Docker is `/state/logs/dockerd.log`. Session sidecars and runner-local transcripts are under `/state/session-runner`.

The server2 compose file sets `SessionRunner__PtyHostDir=/tmp/antiphon-pty-hosts`, so pty-host logs are **not** under `/state/pty-hosts`. From server2, retrieve the newest host log with `docker exec antiphon-runner-session-runner-1 sh -lc 'tail -n 100 "$(ls -t /tmp/antiphon-pty-hosts/logs/*.log | head -n 1)"'`; for a known session use its `<sessionId:N>.log` in that directory. From inside the runner container, use `tail -n 100 /state/runner-logs/session-runner-*.log /state/logs/dockerd.log` and `tail -n 100 "$(ls -t /tmp/antiphon-pty-hosts/logs/*.log | head -n 1)"`. The pty-host directory is container temporary storage and does not survive container replacement; the runner Serilog and Docker files are on the state volume. Do not inspect `/run/secrets`, `/run/antiphon`, or provider state/auth files. Docker's configured logging driver/rotation is host policy and has not been established by this repository.

The 2026-09-24 host check reached the named container over SSH; its tail contained a phone-home reconnect after HTTP 502. That reconnect issue is now fixed by CARD-0655. On 2026-09-27, direct tails inside the runner succeeded for the runner Serilog file, `dockerd.log`, and a pty-host log. SSH from inside the container failed host-key verification, but the desktop follow-up ran `server2-runner` successfully over SSH and retrieved runner and `dockerd.log` tails. Do not bypass host-key verification to make a log check pass.

Phone-home disconnects (CARD-0679 D-1/D-4, CARD-0716 D-4/D-6) leave one line on each side. On the desktop (`server` log), grep `Phone-home connection` for the accept line's `connection` id and `peer`, and the Warning `... epoch <n> ended: <reason> after <s>s; ...` with the same `connection` id, the pending, in-flight and waiter counts, and, for `transport_abort`, `transport` as `wsError/socketError`. Kestrel event 34 names that connection id. The 50%/90% pending high-water Warning still precedes an overflow. On the runner, grep `Phone-home connection ended:` for `epoch=`, `loop=`, `fault=`, `overflow=`, the pending/in-flight counts, `lifetimeMs=`, `close=` (`EndpointUnavailable:server_stopping` for a planned stop, `none` otherwise) and, when the handshake faulted, `wsError=` and `socketError=`. A registration that fails before the socket is up is `Phone-home registration failed: reason=` with `attempt=` and `backoffMs=` (`http_<status>`, `connect_<SocketError>`, `registration_timeout`, `connect_timeout`, `ws_<code>`, `overflow`, or `other:<Type>`). The Vite `/api` proxy appends the same shape to `logs/client-proxy.log` (truncated past 1 MB) and to the client console: `[proxy] ws client|target socket closed hadError=` names which side closed first. The next time a runner handshake faults while the desktop stays up, read in this order: the desktop accept line whose `connection` id equals Kestrel event 34, the runner's `socketError=` or `wsError=`, the first `[proxy] ws ... socket closed` line (`target` is Kestrel, `client` is the proxy's caller), a `[serve] mode changed` line if a client mode swap killed the preview, then Caddy's access log for `GET /api/session-runners/<id>/connect`.

At the 2026-09-24 host check there was **no retrievable durable server2 deployment-evidence source**: neither a deployment manifest nor `run.log` existed under `/home/mc/antiphon-server2` (only `secrets/` existed, which is deliberately excluded). `scripts/antiphon logs --source server2-deploy` inventories that root without touching `secrets/` and deliberately fails even if it lists files; it is a gap check, not a tail command. The 2026-09-27 container check could not inspect the host root because SSH host-key verification failed. The desktop follow-up reached the host inventory over SSH and confirmed the same durable-evidence gap. Proposed fix: have the server2 deploy owner write a non-secret manifest and `run.log` (deployment SHA, image digests, compose/config digest, timestamps, health/version probes, and rollback identity) to `/home/mc/antiphon-server2/evidence/`, with an explicit retention policy, then add its exact tail command here.

## Production server container (CARD-1744)

After the control plane is the Linux server, the server container is `antiphon-server2-server-server-1`. Its stdout and stderr are `docker logs antiphon-server2-server-server-1`. Its Serilog files are under `/state/logs` in that container (`Serilog__LogPath`), on the volume `antiphon-server2-server_server-state`. The sidecar container `antiphon-server2-server-server-session-runner-1` has its own `/state/logs` on `antiphon-server2-server_runner-state`. Do not read one volume as the other's. Neither path is a desktop file, and `scripts/antiphon logs --source desktop-server` does not read them. Do not inspect `/state/keyring`, `/state/keyring-cert`, or `/state/operator-token`.

## desktop-win runner (CARD-1744)

`desktop-win` is the Windows phone-home runner on the desktop. The switch and rollback are the [G1-G3 runbook amendment](superpowers/plans/2026-11-18-card-1744-runbook-g1-g3-amendment.md). `scripts/antiphon logs --source session-runner` reads `C:\src\Antiphon\logs\session-runner.log` and `%TEMP%\antiphon-logs\session-runner-*.log`. It does not read `C:\Antiphon\runner\state\logs`. Live tails below are UNOBSERVED. Do not open `C:\Antiphon\runner\secrets\phone-home`.

| Phase | Supervisor stdout | Serilog file |
|---|---|---|
| Phase 1, autostart from `C:\Antiphon\runner\app` | `C:\Antiphon\runner\app\logs\session-runner.log`. `autostart-session-runner.ps1` (the launcher of the `autostart-session-runner` command) puts `session-runner.log` under its own repo root, and the `run-daemon` supervisor it runs in process appends the service stdout there. | `C:\Antiphon\runner\state\logs\session-runner-.log` once the phone-home environment sets `Serilog__LogPath` to `C:/Antiphon/runner/state/logs` (`start-windows-phone-home-runner.ps1`, `Program.cs`). |
| Phase 1, fallback starter | The terminal that ran `scripts\antiphon.cmd start-windows-phone-home-runner`. That command runs the executable in the foreground and writes no supervisor log. | Same `C:\Antiphon\runner\state\logs\session-runner-.log`. |
| Phase 2, logon task on 17204 | `C:\src\Antiphon\logs\session-runner.log` when the task was registered from that checkout. | `C:\Antiphon\runner\state\logs\session-runner-.log` after the phase 2 environment is set. Until then the supervised direct runner stays on the `%TEMP%\antiphon-logs` row above. |

On master `a789c87770d31a77687f75a619c5af646d1ce91f`, `autostart-session-runner.ps1` does not set `Serilog__LogPath`. The phase 1 autostart row and the phase 2 Serilog row apply once S4 is on the tip the task launches.

## Windmill runs

Windmill is the evidence source for scheduled nightly and tracker jobs, not a desktop log file. Open the job in Windmill and use its run-log view; the configured nightly script is `u/lndcobra/antiphon_nightly_tests` and writes durable local run evidence below `C:\Antiphon\nightly\logs\<yyyy-MM-dd-HHmm>-<runId>\` (`build.log`, suite logs and `summary.json`). `scripts/nightly-run.ps1` owns the layout and no local Scheduled Task is supported. This task did not use a Windmill credential or query an unauthenticated endpoint, so live Windmill retrieval remains an access-dependent gap rather than a claimed check.

## Verification checklist

Run each helper source from the machine that owns it after a stack change: the desktop sources need the canonical Windows host and `server2-runner`/`server2-deploy` need a host with trusted SSH access. `desktop-server`, `hangfire`, and `transcripts` must succeed before claiming a desktop incident is fully evidenced; `server2-deploy` is expected to fail until its named gap is fixed. The source-specific commands above are the canonical commands to put in incident notes.

The 2026-09-27 check ran all nine helper sources from **inside the Linux server2 runner**. `transcripts` succeeded. The five desktop-file sources (`desktop-server`, `apphost`, `session-runner`, `pty-host`, `fake-gateway`) could not resolve Windows files there; `hangfire` had no desktop operator-token path; and both SSH sources failed host-key verification. The same-day desktop follow-up ran every source from a host with the required files, token, and trusted SSH access.

The 2026-09-27 desktop follow-up ran every desktop-owned source from the canonical desktop host (`C:\src\Antiphon`) using `scripts/logs.ps1` exactly as documented: `desktop-server`, `apphost`, `session-runner` (both the supervisor file and the `%TEMP%\antiphon-logs` Serilog file), `pty-host`, `fake-gateway`, `hangfire` (HTTP 200), and `transcripts` all returned content with no stale path or command found; `pty-host` even surfaced this checking session's own pty-host start line. From that same host, `ssh mc@server2` succeeded (no host-key issue there), so `server2-runner` and `server2-deploy` were also rechecked directly: `server2-runner` returned runner/dockerd log tails, and `server2-deploy` reached the inventory step and then hit the documented "no durable deployment-evidence location" gap as expected, not an SSH failure. The 2026-09-27 host-key failures were specific to SSH-ing out from inside the server2 runner container, not the desktop host.

Land-owner recovery confirmed this verification inventory at clean commit `2b963bb7774f00930862120f2728aa22ea66666a` on 2026-09-27 21:46 UTC.
