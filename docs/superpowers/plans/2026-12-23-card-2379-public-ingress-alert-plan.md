# CARD-2379 — Alert when the public address stops working

**Scope.** The only open part of CARD-2379: a sustained failure of Antiphon's public API raises
one Telegram alert and one recovery message, with no repeats in between. It still fires when the
failed component is the server, the AppHost or the whole desktop. The long-PATH client fix has
already landed and is out of scope. Investigation:
[2026-12-23 report](../../investigations/2026-12-23-card-2379-a-long-user-path-silently-disables-the-aspire-client-and-the-public-ingress.md).

**Shape.** Add one non-day outage kind, `public-ingress-down`, to the existing independent
**nightly watchdog** (`src/Antiphon.NightlyWatchdog`, owner [docs/nightly-watchdog.md](../../nightly-watchdog.md)).
On every tick it already persists outages in SQLite and sends failure and recovery messages
directly through the Telegram Bot API from a host outside the Windows failure domain. The new
kind reuses its consecutive-tick tracker (`OutageEvaluator.Track`), ledger, notification body
and transport unchanged. One new HTTP GET per tick is the only new behaviour. It stays off until
the operator sets the URL.

Source references are to `01f388d0d9a8a5278cda14529a59c159b8213577`.

## The five-minute fleet checker (checked first)

The brief asked whether the "5-minute fleet checker" named in CARD-2381 already alerts on this.
It does not count as coverage, so the card cannot be closed by documenting it:

- No tracked component matches it. There is nothing in `scripts/`, `scripts/windmill/*.json`
  (nightly, readiness, postgres-snapshot and release-candidates schedules only), `src/`, `server/`,
  the orchestrator skill, or the live orchestrator instructions (`GET /api/orchestrator-instructions`,
  read 2026-12-23: no fleet, ingress or public-origin probe). The investigation found no server2
  timer or cron entry and no Antiphon schedule for it.
- The two cards contradict each other. CARD-2379 says "the fleet check only watched the server".
  CARD-2381 says it "only caught it through its ingress probe". Either way, its findings reached
  an operator or orchestrator session, not a durable alert sink. It stops when that session ends
  and has no recovery or dedupe contract.
- It is therefore an ad-hoc session loop and not part of the stack. This plan does not depend on
  it and does not remove it.

## Ground truth

| Card or brief assumes | Code and live state on 2026-12-23 |
|---|---|
| A public check from the desktop is "included in verify-dev-stack and the watchdog" (CARD-2379 req. 2) | Already true for detection. `DevStackVerify.cs:163-164` and `AppHostWatchdog.cs:476` call `AppHostProbes.PublicIngress` (`AppHostCommon.cs:787`) on `PublicVersionUrl` (`AppHostCommon.cs:43`). A pass requires HTTP 200 and JSON `version` set to a full hex SHA. |
| The desktop watchdog alerts on it | No. With local health good, an ingress-only failure logs `WARN public ingress unavailable…` and returns 0 (`AppHostWatchdog.cs:382-386`). The log holds 177 such warnings from 2026-12-13 to 2026-12-20 and no alerts. |
| The desktop's outage sinks reach a person | No. The sinks are the marker file, Event Log and the optional `ANTIPHON_WATCHDOG_ALERT_WEBHOOK` (`AppHostWatchdog.cs:10,248,251`). The only journal rows record `EventLogWritten=false` and `WebhookConfigured=false`. |
| The existing alert path can report a server failure | The server's alert pipeline (`AlertService` → `ChannelAlertRouter` → `AlertDigestFlusher` → messaging outbound → gateway; `ChannelAlertRouter.cs:16,77-98`) runs inside the server. It cannot report the server's own death or a desktop power loss. |
| server2 probes the public address | No periodic probe with an alert. The runner's phone-home logs and retries (`PhoneHomeConnectionService.cs:129-203`). Its Docker health check targets `127.0.0.1:8080/health`. |
| `/health` on the public origin measures the API | No. Vite serves `/health` from the client as HTML 200, and only `/api`, `/hubs` and selected Markdown are proxied (`client/vite.config.ts:34-60`). `/api/version` with the SHA rule is the API-through-ingress probe. |
| An independent, server-free alerter exists | Yes, the nightly watchdog: a 10-minute tick, `ConsecutiveTicksToOpen=2`, `ConsecutiveCleanTicksToClose=2` (`WatchdogOptions.cs:46,51-52`). Non-day kinds open once per kind and close after clean ticks (`OutageEvaluator.cs:74-97`). It sends via the Bot API directly and never consumes `channels.*` (docs/nightly-watchdog.md §What it does). Today it probes only Windmill. |
| Open watchdog outages are private to the watchdog | No. The Windows readiness evaluator turns any open outage into `watchdog-outage-open` (`NightlyHealth.cs:577`). See Known issues K-2. |
| Day-scoped `deadline-missed` suppression would swallow or be swallowed by a new kind | No. Suppression only considers `DueDayKinds` (`OutageEvaluator.cs:50-53,221-228`). A non-day kind is independent. |
| Watchdog deployment is live | **Unverified from here.** Its host is named only in an untracked profile. `http://<server2>:17290/snapshot.json` did not answer from this runner container. That port may be bound to another private address or host. Activation step A-0 checks this. |

## Decisions

### D-1. Alert from the nightly watchdog, not the server or the desktop watchdog (default; operator to confirm)

The probe and the alert must both survive the failure they report. The nightly watchdog meets
that requirement already: it runs on a host that is not the Windows execution host, holds its own
ledger and talks to Telegram itself. A server, AppHost, Caddy or whole-desktop failure all show up
the same way, as a failing public `/api/version`, and none of them touch the watchdog's send path.

The alert goes to the watchdog's existing `ANTIPHON_WATCHDOG_DESTINATION_CHAT_ID` through its own
bot. The plan does not change that or any channel setting. That destination is separate from the
server's channel catalog, where one Telegram direct channel receives alerts at Error or above.
**Operator to confirm** that this is the recipient they want. If it is not, the only change is the
operator's env value. No code changes.

Rejected:
- **Desktop watchdog plus the server alert pipeline.** It needs a new alert-intake route, which is
  product API, and it is silent exactly when the server is the failure.
- **Desktop watchdog's own sinks.** None reach a person today (Ground truth row 3). Making them
  reach one means configuring a webhook, which is a channel change the brief forbids.
- **A new server2 timer or service.** It would duplicate the watchdog's ledger, dedupe, recovery
  and transport. It also violates "reuse the existing watchdog and alert paths".
- **Desktop and server2 probes both alerting.** A self-probe of the desktop's own public name can
  fail for hairpin or local DNS reasons while the world can reach it. Most of the 177 warnings were
  timeouts. One external vantage point is the better signal, and the desktop keeps its WARN log line.

### D-2. Probe `GET <PublicVersionUrl>` and pass only on 200 with a full-hex `version`

This is the same rule as `AppHostProbes.PublicIngress` (40- or 64-character hex), re-implemented
in about 15 lines inside the watchdog project. `src/Antiphon.NightlyWatchdog` must not reference
`scripts/lib`, and a shared library for one regex is not worth a new project. The probe uses no
Authorization header. A 3xx, 4xx or 5xx status, an HTML 200, a short version, a timeout, a refusal
or a DNS failure is a failure. The detail string is the status code, or `FAIL <exception type>`,
with `invalid API version` appended for a 200 that fails the rule. It never contains the URL query
or a token.

### D-3. Sustained means the existing two consecutive failing ticks; recovery needs two clean ticks

Reuse `ConsecutiveTicksToOpen` (2) and `ConsecutiveCleanTicksToClose` (2) at the 10-minute tick.
That means two failed probes ten minutes apart before the alert: the alert arrives 10–20 minutes
into an outage, and the recovery 10–20 minutes after the address is back. A single failed probe
never alerts, and one clean tick resets the failure counter. Rejected: a separate threshold option
or a faster tick. Both add configuration surface for a gain the brief does not ask for. The
December 8 outage (39 min) would have alerted. The December 20 run of refusals (16 min) alerts
only if it spans two ticks.

### D-4. Off until configured

Add a new option, `PublicVersionUrl` (env `ANTIPHON_WATCHDOG_PUBLIC_VERSION_URL`). Empty or absent
means no probe object is built, `ProbeSet.Ingress` is null, `Track` returns early, and no counter,
outage or message ever exists for the kind. A redeploy without the env line therefore changes
nothing. The URL is not validated at start-up: a wrong URL produces a `FAILURE public-ingress-down`
message within 20 minutes, which reports the misconfiguration itself. Add the value to
`ConfigHash()` so the snapshot shows the change. Nothing pins the hash value (searched
`configHash` across `scripts/`, `server/`, `src/` and `tests/`).

### D-5. Seams: one interface, one class, the shared HttpClient

- `Boundaries.cs`: `IPublicIngressProbe { Task<IngressObservation> ProbeAsync(CancellationToken ct); }`.
- `Model.cs`: `record IngressObservation(bool Ok, string Detail)`.
- New `PublicIngressHttpProbe.cs`: `PublicIngressHttpProbe(HttpClient http, string url)`. It catches
  everything except cancellation of the caller's token and returns `Ok=false`.
- `Program.cs` builds it from the existing shared `http` client (15 s timeout) only when the URL is
  set. Redirects follow the .NET default. The body rule is the health test, so redirect policy is
  not a guard.
- `WatchdogLoop`: optional trailing constructor parameter `IPublicIngressProbe? ingress = null`.
  `TickAsync` sets `probes = probes with { Ingress = await _ingress.ProbeAsync(ct) }` when it is
  non-null. This happens outside `ProbeAsync`, so a Windmill failure never skips it. Existing
  positional callers (`Program.cs:74`, `NightlyVerificationContractTests.C545.cs:519,527`) compile
  unchanged.
- `OutageEvaluator`: `ProbeSet` gains a trailing optional `IngressObservation? Ingress = null`. Add
  the constant `PublicIngressDown = "public-ingress-down"`. Call
  `Track(PublicIngressDown, p.Ingress is null ? null : !p.Ingress.Ok, options.ConsecutiveTicksToOpen, "public API " + p.Ingress?.Detail)`
  **before** the `if (!p.Reachable) return` at line 101, and record `probe["publicIngress"] = p.Ingress?.Detail`.
- The notification body, receipt importer, ledger schema and snapshot schema stay unchanged. The
  message reads `Antiphon nightly watchdog: FAILURE public-ingress-down`, then the
  `job none: public API 502 for 2 consecutive tick(s)` line, and later `RECOVERED public-ingress-down`.
  The "due/workspace/schedule" line is generic boilerplate and stays as it is, to keep the body
  hash contract.

### D-6. Activation is operator custody

Deploying the watchdog and editing its env file are the operator's, per the custody rules in
docs/nightly-watchdog.md and [docs/release-gates.md](../../release-gates.md). Code and Review do
not run `deploy-nightly-watchdog` against the live host. See Activation.

## Slices

| Slice | Files | Content |
|---|---|---|
| S1 (red) | `src/Antiphon.NightlyWatchdog/Boundaries.cs`, `Model.cs`, `OutageEvaluator.cs` (only the `ProbeSet.Ingress` member and the constant), `WatchdogLoop.cs` (only the constructor parameter, stored and unused), new `PublicIngressHttpProbe.cs` (stub `ProbeAsync` returning `new(true, "stub")`), `tests/Antiphon.Tests/TestHelpers/C545World.cs` (optional `FakePublicIngress? ingress = null` on `CreateAsync`, passed to the loop in `Build()`, plus `FakePublicIngress { Ok, Detail }`), `tests/Antiphon.Tests.Scripts/Scripts/NightlyWatchdogCoreTests.cs` (four `C2379_*` methods) | Compiles. CP-1 is red at the named assertions. Commit before running. |
| S2 (green) | `OutageEvaluator.cs` (the Track call and probe record), `WatchdogLoop.cs` (the probe call in `TickAsync`), `PublicIngressHttpProbe.cs` (D-2 rule), `WatchdogOptions.cs` (property, env read, `ConfigHash`), `Program.cs` (conditional construction) | D-2 to D-5. CP-2 green. |
| S3 (docs) | `docs/nightly-watchdog.md` (the kind in §What it does step 2, the env key, a §Public ingress paragraph with the activation steps and K-1/K-2), `scripts/nightly-watchdog/env.example` (the key, empty), `docs/apphost-runbook.md` (one line: the desktop ingress WARN is log-only by design, and the independent alert is the nightly watchdog's `public-ingress-down`) | No test row. |

## Existing tests affected

`scripts/antiphon impacted-classes --path <S1-S3 paths> --json` selects kinds
`test-fixture-cleanup` and `test-lane-category`, plus classes `NightlyWatchdogCoreTests` (direct,
CP rows), `NightlyVerificationContractTests` (shares `C545World` and constructs `WatchdogLoop`
positionally; it compiles unchanged because both new parameters are optional and default to null),
`ReviewGateAskIdentityTests`, `TestFixtureCleanupGuardTests` and `TestLaneCategoryGuardTests`.
Windows filters: none. Under the 2026-11-30 rule only the direct class runs in Code and Review; the
rest belong to rc qualification. No migration, public DTO or route, operation label, remote script
function or statement budget is touched.

## Activation

**This change is not active when it lands.** A master or rc land changes no host. The watchdog is
a separately deployed binary.

- A-0 (operator). Confirm the watchdog is live. The desktop's `C:\Antiphon\nightly\last-monitor.json`
  has no `watchdog-unreachable` or `watchdog-stale` reason, and its `snapshotUrl` answers with a
  heartbeat under 20 minutes old. If it is not deployed, its first deployment (secrets and Telegram
  login) is a pre-existing operator task this plan does not change.
- A-1 (operator). Add `ANTIPHON_WATCHDOG_PUBLIC_VERSION_URL=https://<public origin>/api/version`
  to `<remoteRoot>/env` on the watchdog host.
- A-2 (operator). Redeploy from a commit that contains S2:
  `scripts/antiphon deploy-nightly-watchdog --deploy` (profile per docs/nightly-watchdog.md §Deploy profile).
  The unit restart picks up the env value.
- A-3 (operator). Check activation. The snapshot `configHash` changed, the ledger's latest probe
  record carries `publicIngress: "200"`, and no `public-ingress-down` outage is open.
- Acceptance. The next real public outage of 20 minutes or more yields exactly one
  `FAILURE public-ingress-down` and, after recovery, one `RECOVERED public-ingress-down` in the
  watchdog's destination chat. This plan deliberately induces no outage: no restarts, and no
  messages to anyone.
- **Card closure.** Close CARD-2379 after A-3 evidence. If A-0 shows no live watchdog, leave the
  card open as blocked on that deployment.

## Known issues

- **K-1. Same-host loss.** If the server later moves to the watchdog's host (CARD-1744 window), losing
  that whole host takes out both, and only the Windows readiness evaluator's 20-minute heartbeat
  check notices. Its production notification sink is null. This is the watchdog's existing
  accepted residual (docs/nightly-watchdog.md §Host requirements), not new.
- **K-2. Readiness coupling.** While `public-ingress-down` is open, the readiness evaluator reports
  `watchdog-outage-open` (`NightlyHealth.cs:577`). Interim-verification deferral and the
  release-gate monitor credit therefore fail closed for the outage's duration. Accepted: with the
  public API down, runners cannot phone home, so the stack is not healthy. No filter is added.
- **K-3. Removing the URL while an outage is open.** `Track` skips a null observation, so an open
  `public-ingress-down` outage stays open and no recovery is sent. Accepted. Removing the URL is a
  deliberate operator action, and the outage can be closed by restoring the URL for two clean ticks.
- **K-4. Watchdog host egress loss.** If the watchdog host loses outbound HTTPS, the probe fails and
  so does the send. The ledger keeps the intent and retries per `RetryPolicy`. This is no worse
  than today's Windmill kinds.
- **K-5. Latency.** The alert arrives 10–20 minutes into an outage (D-3). Shorter blips stay in the
  desktop WARN log only.

## Performance budget

- **Selection.** One class, `tests/Antiphon.Tests.Scripts` `NightlyWatchdogCoreTests`: 14 existing
  methods plus 4 new `C2379_*`. It is in-process: real SQLite ledger in a temp dir, fake clock,
  fake Windmill, Telegram and ingress. The HTTP probe test uses the existing `RecordingHttpHandler`
  plus one loopback closed-port connect.
- **Measured** at `01f388d0d9`, Linux server2 runner, load average 30–36 on 24 cores, n=2 through
  the build slot:
  - `dotnet build tests/Antiphon.Tests.Scripts` took 104 s (slot wait 0 s).
  - The class ran in 18.9 s and 25.4 s wall (TUnit 16.0 s and 18.7 s), 14/14 passed.
  - The heaviest method is `C545_OutageKinds` at 14.5–16.9 s. The rest are under 8 s.
- **New tests.** Each builds one `C545World` (0.3–1.0 s measured for comparable methods) and
  ticks 6–8 times on a fake clock. Expect 1–3 s each and under 10 s for all four, so the class
  stays around 30 s.
- **Phases.** No containers, migrations, host start, snapshot or clone. Setup is a temp SQLite file
  per world, created per test for isolation as the existing class does. Nothing is shared across
  tests, and nothing needs to be. Teardown is `C545World.DisposeAsync`, which deletes the temp dirs.
- **Process starts per test: 0**, in setup, product code and teardown, on Linux and Windows alike.
- **Deadlines.** Watchdog ticks use `FakeTimeProvider` (`C545World.AdvanceAndTickAsync`). The HTTP
  timeout row uses `ScriptedResponse(Cancel: true)`, which cancels at once and does not wait out
  15 s. The closed-port row fails at connect (under 50 ms).
- **Timeouts.** No new test timeouts. Product `HttpTimeoutSeconds` (15) is reused. Row and total
  budgets are in Checkpoints.
- **Artifacts.** A TRX per row under the checkpoint run directory. No external calls.

## Verification design

### Inspection

The evaluator's `Track` closure (`OutageEvaluator.cs:74-97`) and early return (`:100-102`), the
`WatchdogLoop.TickAsync` decision loop (`:80-135`) and `FailureContent`/`RecoveryContent`,
`C545World.CreateAsync`/`Build`, `FakeTransport.Sends`, and the
`C545_OutageKinds`/`C545_WindmillHttpApiRequestShape` patterns.

### Delivery inventory

The only new async delivery is the outage notification. The producer is the evaluator's `Opened`
or `Closed` decision. Persistence is `Ledger.OpenOutageWithIntent` or `CloseOutageWithRecovery`
in SQLite, before any network call (existing C545 D-3 invariant, `C545_IntentBeforeNetwork`). The
destination is `INotificationTransport` (production `TelegramBotTransport`). Recovery after a
crash is the existing pending-notification retry. The receipt is the existing reader import keyed
by nid. In tests the substitutes are `FakeTransport` (Deliver mode) and `FakeRecipientChat`, so
recipient evidence is the message appended to the fake chat with the nid marker. Real Bot API
request shape stays covered by `C545_TelegramTransportRequestShape`, which is unchanged.

### Proves it works now

- V-1: Two consecutive failing ticks open exactly one `public-ingress-down` outage and deliver
  exactly one failure message whose text contains `FAILURE public-ingress-down` and the detail.
  Layer: in-process loop. `C2379_IngressOutageOpensOnceAndRecoversOnce`.
- V-2: Two clean ticks after that close it with exactly one `RECOVERED public-ingress-down`
  message. Steady failing ticks in between send nothing new. Same test.
- V-3: With Windmill unreachable (the server or desktop is down too), the ingress kind still opens
  alongside `windmill-unreachable`. `C2379_IngressTrackedWhileWindmillUnreachable`.
- V-4: The HTTP probe passes only on 200 with a full-hex `version`. HTML 200, short version, 502,
  301, timeout and refused connection all fail. The request is a GET to the configured URL with no
  Authorization header. `C2379_PublicIngressHttpProbeClassifies`.

### Guards the regression

- R-1: Without a probe configured, nothing is tracked. After three ticks there is no
  `public-ingress-down` outage, no `fail:public-ingress-down` counter above 0, and no message.
  `FromEnvironment` without the key leaves `PublicVersionUrl` null.
  `C2379_UnconfiguredIngressNeverTracked`. Green at S1 and at S2.
- R-2: Existing 14 `C545_*` methods stay green, covering body hash, snapshot shape and intent
  before network.

### Guard inventory

| G | Guard (plan ref) | PC |
|---|---|---|
| G-1 | No alert on one blip: open only at `ConsecutiveTicksToOpen` consecutive failures, and a clean tick resets the count (D-3) | PC-1 |
| G-2 | No repeats while open: `existing is null` before opening (D-3, shared `Track`) | PC-2 |
| G-3 | Exactly one recovery after `ConsecutiveCleanTicksToClose` clean ticks (D-3) | PC-3 |
| G-4 | Ingress is evaluated before the Windmill early return, so it works when the server or desktop is down (D-1, D-5) | PC-4 |
| G-5 | Health requires 200 and a full-hex `version` body; HTML 200 is a failure (D-2) | PC-5 |
| G-6 | A transport exception (timeout, refused, DNS) is a failure, never a pass (D-2, D-5) | PC-6 |
| G-7 | Unconfigured means not probed and not tracked (D-4) | PC-7 |

Guards 7, mapped 7, missing 0, duplicate PC maps 0.

### Positive controls

Post-land Mutation runs each control method-scoped: break, expect red, restore, expect green.

- PC-1: In `OutageEvaluator`, pass `1` instead of `options.ConsecutiveTicksToOpen` to the ingress
  `Track` call. Expect `C2379_IngressOutageOpensOnceAndRecoversOnce` red at the blip assertion
  (`fail, ok, fail` gives no Opened) or the first-failing-tick assertion.
- PC-2: In `Track`, drop `existing is null &&` from the open condition. Expect the same test red
  at the steady-tick assertion (no transition, failure message count still 1).
- PC-3: In `Track`, skip adding the `Closed` decision. Expect the same test red at the recovery
  assertion (one Closed, one `RECOVERED public-ingress-down` message).
- PC-4: Move the ingress `Track` call below `if (!p.Reachable) return`. Expect
  `C2379_IngressTrackedWhileWindmillUnreachable` red at the `public-ingress-down` Opened assertion.
- PC-5: In `PublicIngressHttpProbe`, return `Ok = status == 200` without the body rule. Expect
  `C2379_PublicIngressHttpProbeClassifies` red at the `200 html` row.
- PC-6: In `PublicIngressHttpProbe`, make the catch return `Ok = true`. Expect the same test red at
  the `timeout` row.
- PC-7: In `WatchdogLoop.TickAsync`, set `Ingress = new(false, "unconfigured")` when the probe is
  null. Expect `C2379_UnconfiguredIngressNeverTracked` red at the no-outage assertion.

### Out of scope

- Desktop watchdog alerting (D-1, rejected).
- Changes to the server alert pipeline or channel settings (forbidden by the brief).
- A live outage injection (no restarts, no messages).
- `NightlyVerificationContractTests` qualification rows (rc).

### Checkpoints

This is a closed list for Code, on the **Any** lane (in-process, Linux or Windows; default
placement, no `--runner`). Run one isolated build and one exact filter per row, using the
worktree's native `bin/` and `obj/`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests.Scripts -> bin-c2379-red/` | any-watchdog-red | `/*/*/NightlyWatchdogCoreTests/*` | V-1, V-2, V-3, V-4, R-1, R-2 | 18 executed; exactly 3 failed (`C2379_IngressOutageOpensOnceAndRecoversOnce`, `C2379_IngressTrackedWhileWindmillUnreachable`, `C2379_PublicIngressHttpProbeClassifies`) at their V assertions; 15 passed; 0 skipped | 18 | 5 |
| CP-2 | S2 | `tests/Antiphon.Tests.Scripts -> bin-c2379-green/` | any-watchdog-green | `/*/*/NightlyWatchdogCoreTests/*` | V-1, V-2, V-3, V-4, R-1, R-2 | 18 passed; 0 failed or skipped | 18 | 5 |

Import with
`scripts/antiphon checkpoints import --plan docs/superpowers/plans/2026-12-23-card-2379-public-ingress-alert-plan.md --out .antiphon/checkpoints/c2379.yaml`.
Run CP-1 once after S1 and CP-2 once after S2, each with the pushed HEAD:

```sh
scripts/antiphon checkpoints run .antiphon/checkpoints/c2379.yaml \
  --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)" --total-timeout 30m
```

Continue exit 75 with `scripts/antiphon checkpoints wait <run-id>`. Exit 4 means the row did not
run. Require the exact names and counts in the fresh TRX. A build error or zero executed tests is
not red. S3 is docs-only and adds no row. Code and Review run
`scripts/antiphon evidence-diff --base 01f388d0d9a8a5278cda14529a59c159b8213577 --head <tip>`,
then `git fetch origin master` and `git merge-tree --write-tree origin/master HEAD`. The tree must
be clean.

### Cost

- **Ordinary V/R floor (Code)** = CP-1 + CP-2 = 10 EstimatedMinutes. Each row is a measured
  ~2.2 min (104 s build plus about 30 s class), doubled. Total timeout is
  max(30, 2×10+10) = 30 minutes, so no override reason is needed.
- **Review** runs at most CP-2 (5 min).
- **PC floor (Mutation)**: 7 method-scoped cycles. Each cycle rebuilds `Antiphon.NightlyWatchdog`
  plus the test project incrementally (about 60–100 s) and runs one method (2–20 s). The
  red-plus-green pair is about 3.5 min per PC, so about 25 min in total. PC-1 to PC-3 share one
  method; they touch the same file and closure, so they stay sequential.
- **Minutes saved.** About 0 against the alternatives. The point of the design is no new service,
  timer or route to qualify. R10 cheap seams: the fake transport, fake clock and in-process
  handler are already present, and no process starts.
- **R11.** New tests share no expensive setup beyond the per-test temp SQLite file, which
  isolation requires. There are no sleeps. Assertions are on outcomes (transitions, delivered
  message text, classification), not on call counts or command text.
