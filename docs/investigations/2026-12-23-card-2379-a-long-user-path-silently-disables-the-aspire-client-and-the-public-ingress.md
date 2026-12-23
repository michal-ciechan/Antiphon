# CARD-2379 — A long user PATH silently disables the Aspire client and the public ingress

**Confirmed. Keep CARD-2379 open for public ingress alerting only.** Windows
starts the client directly and restart checks port 17203. The desktop detects
public failures, but its watchdog only logs a warning when local health is good.
I found no independent public probe from server2 in the Antiphon stack.

| Card requirement | Finding on 2026-12-23 |
| --- | --- |
| 1. Long PATH | Fixed by the card's native Node alternative. Both installed task actions use PowerShell. |
| 2. Public checks and alerts from both hosts | Partial. Desktop verification fails on a bad public API response. The watchdog's outage alerts depend on local API health. The server2 runner checks itself. |
| 3. Qualification PATH | Compatible. The interactive PATH rule in `reference_windows_qualification_launch_path` still applies. The short PATH used for incident recovery would conflict with that rule. |

Source references use fetched master `31a1e9b7ed6fcdf54f79b8d739645c6d5009e69a`.
Unqualified script C# filenames are under `scripts/lib/Antiphon.Nightly/`.
Desktop logs are under `C:\src\Antiphon\logs\`. Times are UTC.

## Why the old restart succeeded with no client

On rc24 `2657344218a2402456c7b37f0eb5fea6742b76a1`,
`Antiphon.AppHost/Program.cs:92-96` ran npm through the Windows shell.
`AppHostRestart.cs:433-455,481-485` accepted dashboard, backend health and SHA.
On December 8, `watchdog-apphost.log:134273-134274` records success at 21:48:34.
Stored Debug report `8cb6891d` records 183 client errors saying “no endpoints
configured”, Caddy 502, healthy 17202 and server2-temp attempt 473 at 21:48:56.
Lines 134474-134477 show the same false success at 23:22:35 followed by
`health=200 client=FAIL` at 23:24:28.

The Windows reports are retrievable with `scripts\antiphon.cmd delegate status <id>`.
In `aa1e3e1a`, the watchdog principal inherited 17,862 characters. The shell
lost npm lookup while native Node and .NET resolved. With the same 18,144-character
fixture PATH the npm launch failed and direct Node served HTTP 200. Report
`77777fc2` records the December 9 client stderr, `'npm' is not recognized`,
and npm resolving with 178 characters. The failed client left Caddy without
a working upstream on 17203 even while the API answered on 17202.

## Windows evidence

- `Antiphon.AppHost/Program.cs:93-95,124-126` calls the client factory and logs
  the PATH length. In the same directory, `DesktopClientResource.cs:11-15`
  and `ClientNodeExecutable.cs:5-18` resolve an absolute `node.exe` from PATH
  or fail explicitly. Node runs `scripts/serve.mjs`, which uses its own
  executable for Vite (`client/scripts/serve.mjs:121,166-170`).
- At 22:33, `Get-ScheduledTask` returned both AppHost tasks Ready. Both use
  `pwsh.exe` under the canonical checkout, with `scripts/autostart-apphost.ps1`
  and `scripts/watchdog-apphost.ps1` respectively. Watchdog repetition was
  `PT2M`, last result 0. See `AutostartInstall.cs:395-396,414-415,475-478,501-504`
  and `scripts/lib/antiphon-cli.ps1:79-82,209`. The manual PowerShell entry
  uses that helper too (`scripts/restart-apphost.ps1:33-45`).
- `Get-NetTCPConnection` and `Win32_Process` showed dcpctrl PID 17448 on
  17202/17203 parenting node PID 53296 (`serve.mjs`), with Node children
  30612 (preview) and 8004 (build). `apphost.log:180` reports inherited PATH
  length 2,145. User and machine PATH measured 1,013 and 1,101 respectively.
  The live process proves activation. The long-PATH evidence comes from tests.
- `AppHostRestart.cs:483-514,542-554` requires current backend health, verified
  identity and client HTTP 200. Client failure returns 1 and retains the lock.
  The separate logon command still reports backend readiness alone
  (`AppHostAutostart.cs:141-169`). Neither exit certifies public reachability.
- Dependency installation still resolves npm before using the shell
  (`DevAspire.cs:258-273`, `ClientTools.cs:99-109`, `NightlyTestsPlan.cs:716-746`).
  A manual `scripts/antiphon.cmd:21-24` still relies on dotnet lookup in cmd.
  Qualification inherits the process environment with explicit overrides
  (`QualificationHost.cs:485-504`). No PATH or scheduled task was changed.

**Stored Windows verification.** `C:\Antiphon\releases\task-23091e6c\own-last-run.json:3,17,21,57`
identifies Windows SHA `48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff` and an
unsuccessful overall run. The 11 relevant results below all passed. Comparing
that SHA with master showed no changes in the cited client factory, shim,
launcher actions, restart, watchdog, ingress verifier or four test files.
The TRX paths are relative to
`C:\Antiphon\releases\candidates\rc-2026-12-22-48fcd5ec169a\logs\2026-12-22-0916-23091e6c\`.

| TRX rows | What passed |
| --- | --- |
| `antiphon-scripts-all.trx:6111` | Native Aspire client with ≥16,000 PATH characters, HTTP response, three Node exits and two released ports in 11.84 s. Real shim, fixture Vite. See `tests/Antiphon.Tests.Scripts/Scripts/DesktopAppHostProcessLifetimeTests.cs:25-85,146-165`. |
| `antiphon-ordinary-all-group-131.trx:284` | Generated logon and watchdog actions with PATH >8,191 and a CLI echo fixture. See `tests/Antiphon.Tests/Scripts/Nightly/AntiphonCliLauncherTests.cs:1454-1518`. |
| `antiphon-scripts-all.trx:158,236,242` | Success, client 502 and lost backend while waiting. See `tests/Antiphon.Tests.Scripts/Scripts/AppHostRestartTests.cs:36-89`. |
| `antiphon-scripts-all.trx:1760,1766,1772,1778,1784,1790` | Absolute Node resolution, valid public version, HTML 200 and 502 for both desktop probes. See `tests/Antiphon.Tests.Scripts/Scripts/DesktopAppHostIngressTests.cs:13-75`. |

## What the public checks measure

On December 23 I used GET without following redirects from Windows at
22:33:29 and via SSH from server2 at 22:34:08. The public origin was
`https://antiphon.desktop.codeperf.net`. Digests are SHA-256 prefixes.

| Request | Windows | server2 host | server2 runner container |
| --- | --- | --- | --- |
| Public `/health` | 200 HTML, 1,847 bytes | 200 HTML, 1,847 bytes | 200 HTML, 1,847 bytes |
| Public `/api/version` | 200 JSON, 176 bytes | 200 JSON, 176 bytes | 200 JSON, 176 bytes |

Public `/health` and `/` matched on both hosts (`97a06c589e71`), also matching
17203 on Windows. Only direct 17202 `/health` returned plain `Healthy`.
Vite proxies `/api`, `/hubs` and selected Markdown, leaving `/health` to the
client (`client/vite.config.ts:34-60,94-95`). The public API response on both
hosts matched the local API (`860b0b22094c`) and named the canonical checkout
`ba296189a7474b67865caabbe439722dfc591226`. Its client registration, Vite
configuration, restart, watchdog and verification sources match master.

The desktop intentionally uses `/api/version`. It requires HTTP 200 and a
JSON version containing a full hex SHA (`AppHostCommon.cs:42-43,733,769-794`).
This exercises the proxy without proving WebSocket registration.
`DevStackVerify.cs:66-82,160-165,196-205` includes it in Windows Aspire mode,
even with `--skip-browser`, and returns 1 on failure. Linux refuses that mode.
Simple mode and the listener check omit the probe.

## Why an ingress failure can stay silent

1. `AppHostWatchdog.cs:471-480,491-505` passes only the 17202 health result
   to outage tracking. A healthy API clears the timer even when the client or
   public request fails. Only a down API can queue a new three-minute outage
   for the marker, Event Log and optional webhook (lines 151-179,189-200,236-251).
   When only ingress is down the watchdog writes WARN and returns 0 without
   restarting (lines 382-386,574-579).
2. The retained `watchdog-apphost.log:141274-149905` contains 177 ingress-only
   warnings from December 13–20, comprising 162 timeouts, 14 refusals and one
   DNS failure. On December 20 lines 149604-149620 show nine consecutive
   refusals from 04:42:25 to 04:58:25 with `health=200 client=200`. In the same
   minutes the server2 runner logged 83 registration failures, attempts 35–117
   (`/state/runner-logs/session-runner-20261220.log:10482-11271`). The overlap
   does not establish the cause of the December 20 failures.
   `watchdog-apphost.log:152404` records all three checks OK on December 23
   at 22:04:24.
3. The running `antiphon-runner-session-runner-1` uses the public origin.
   Its Docker HTTP health target is `127.0.0.1:8080/health`, matching
   `docker-compose.server2-runner.yml:54,169`. Registration and WebSocket
   connection failures trigger logging and retry
   (`src/Antiphon.SessionRunner/PhoneHomeConnectionService.cs:129-148,167-181,194-203`).
   Neither is a periodic public GET with an alert. At 22:37 the
   `GET /api/session-runners` row for server2 showed available, dispatch
   eligible and accepting new work.

There is also a delivery limitation. The only retained outage journal entries
(`apphost-outage-events.jsonl:1-2`) cover the December 23 local outage and
recovery at 15:32:37 and 15:34:23. Both record `MarkerUpdated=true`,
`EventLogWritten=false` and `WebhookConfigured=false`. These rows establish
local marker updates only. They do not explain why Event Log writes failed.

## Limits

- Only the desktop verifier and watchdog call `AppHostProbes.PublicIngress` in
  production. I found no corresponding server2 job among the active system
  timers, runner health check, matching user cron entries or two enabled
  Antiphon schedules visible to this task. CARD-2381 mentions a five-minute
  fleet checker. Its location, current execution host and alert delivery remain
  unverified. An external schedule and a failed-probe notification record
  could establish separate coverage.
- No restarts, failure injection, solution builds or new tests. I read existing
  Windows receipts and observed the live stack. Full `verify-dev-stack` creates
  a Docker network and posts a SignalR negotiation (`DevStackVerify.cs:102-107,159`).
  The watchdog writes state even in probe-only mode (`AppHostWatchdog.cs:491-496`).
  Neither command was run.

## Not done, noted

Limit follow-up to alerting on failed public API checks from the desktop and server2, preserving the existing local restart criteria.
