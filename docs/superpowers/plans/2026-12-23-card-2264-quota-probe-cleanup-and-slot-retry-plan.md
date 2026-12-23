# CARD-2264 — Keep quota children owned and recover an interrupted quota read

**Keep sampling off.** Leave `SubscriptionUsageMonitoring:StandingCodexEnabled` and
`PhoneHome:CodexQuota:Enabled` false. Fix both failures before enabling any binding.
The change belongs to the runner's Codex probe. It needs an affected-runner rollout
after landing. No server restart, migration, configuration change or activation in this task.

Antiphon CARD-2264, revision 3. The [investigation](../../investigations/2026-12-23-card-2264-quota-probe-leaves-a-live-child-after-failed-disposal-and-loses-a-slot-on-an-rpc-error.md)
at `4e4c8913da9d751a48860953f529e9e3971bb02e` adds only evidence to master
`93e2e745aed1ba5e036fe4f31998ed21f9182329`. Below, **probe** means
[`src/Antiphon.SessionRunner.Codex/CodexSubscriptionUsageProbe.cs`](../../../src/Antiphon.SessionRunner.Codex/CodexSubscriptionUsageProbe.cs)
and **replay** means [`tests/Antiphon.SessionRunner.Tests/CodexSubscriptionUsageProbeTests.cs`](../../../tests/Antiphon.SessionRunner.Tests/CodexSubscriptionUsageProbeTests.cs).
The probe, replay, dispatcher, standing sweep and store were unchanged through
`origin/master` at `57052eadbd9ff55a99efa608947a87915aea3ea4`.

## Ground truth

| Card premise | What the code and replay show |
|---|---|
| The probe lives in the main runner project. | The file moved. `CodexRunnerComposition.cs:24–31` registers a singleton in `Antiphon.SessionRunner.Codex`. `ICodexRunnerBackend.QuotaProbe` supplies `ICodexQuotaProbe`. `src/Antiphon.SessionRunner/PhoneHomeCommandDispatcher.cs:919–931` validates the request and registration store around the call. Keep these boundaries. |
| Retaining a home limits a binding to one child. | Probe lines 74–95, 115–140, 158–170 and 376–385 reserve the physical directory. Generation is part of its path. A failed stop retains the handle but releases the read permit. `src/Antiphon.SessionRunner.Contracts/PhoneHomeContracts.cs:847–852` allows four concurrent reads and 24 enrollments. A repeated home added zero starts. Rotating A left 23 children with B still reading 73%, then 24 with B refused before start. |
| Disposal gives every survivor another chance. | Lines 175–233 cancel and join the five-second reaper before the last sweep. A failed sweep restores the child, but `_reaper ??=` keeps the completed task. All 24 survived disposal. Another 5.5 s and a second disposal gave zero attempts. Only the fixture killed them. |
| A first late update already triggers one retry. | Lines 269–317, 326–335 and 559–645 do so on a usable result. After matching 2 and 3, the first `account/updated` during 4 sets the flag. A matching error throws before 5. Unchanged success took 1.220 s and yielded 73%. User and workspace changes at 5 were rejected in 1.005 and 1.004 s. Error alone took 1.127 s. Update plus error took 1.047 s and also returned `Unavailable`. |
| The next monitor tick can recover that reading. | `server/Application/Services/SubscriptionUsageMonitorService.StandingQuota.cs:14–41,83–117` stores one outcome for the starting UTC half-hour. `server/Infrastructure/Data/SubscriptionQuotaObservationStore.cs:13–32` selects the latest slot for that binding and generation regardless of outcome. The synthetic 10:00 failure suppressed 10:01 and 10:29. The next call was 10:30. |
| The green class covers these cases. | All 34 passed. Rotation and opt-out let the second kill succeed. Persistent failure covers one home with a fixture rescue after disposal. The late-update tests send a result for 4. `Replay.RotateBinding` also assumes a single binding. |

## Decisions

### D-1. Reserve the binding and the physical home together

Keep one dictionary keyed by the existing ordinal physical identity. Store the stable
`BindingId` and nullable retained `Child` in each value. Under the existing lock, before
`_start`, refuse if **either** identity is held or the 24-entry limit is reached.
Scan at most 24 values for the binding. A composite key would admit a changed home.
A second index would need synchronized updates on every exit path.

A null child still means a request or sweep owns the entry. Claim a retained child under
the lock by clearing only the child field. Keep both identities reserved while stopping
outside the lock. On failure restore that same child with its original exit and pipe tasks.
Remove the entry on a launch that produced no child or after confirmed exit and bounded
drain. Preserve the request-time sweep, four permits, parallel stop attempts and two-second
join per child. A failed stop returns `Unavailable` with no windows. The permit returns
even while custody remains. A different binding and home can run while A is held.
Increasing the cap or evicting a live handle would defer or conceal the leak.

### D-2. Hand survivors to one live cleanup loop before disposal returns

Keep the present stop-admission, cancel, drain all four permits, join the ordinary reaper,
then immediate final sweep order. This lets an in-flight request hand off its last child
and preserves prompt cleanup on opt-out. Suppress starting the ordinary reaper from
`ReleaseHome` once disposal starts. The final sweep then has exclusive access.

If the table is empty, finish. Otherwise explicitly **replace** the completed task in
`_reaper` with the same periodic cleanup routine in drain-only mode. Arm its timer before
returning, independent of the canceled and soon-disposed `_stopping` source. Reuse
`_time`, `CleanupInterval`, `SweepRetainedAsync` and `StopAsync`. On the next five-second
tick retry each survivor once. Continue on subsequent ticks while any survive, then exit
and dispose the timer. This owner needs only the retained handles and cleanup state.
It must never reopen admission, consult a new generation, spawn a child or depend on a
later read, settings change or second disposal. Repeated disposal stays idempotent.

There is at most one running loop and one stop owner per child. The ordinary reaper
has joined before its replacement starts. Keep the existing expected termination
failure handling and sanitized warning. No tight retry, indefinite wait in disposal,
per-child worker, global service, PID lookup or fixed retry count that abandons survivors.

### D-3. Recover inside the original runner request

Keep the existing linked read deadline, started **before** the retained sweep. Production
gets 25 s for the entire read. Keep the one-second startup window, frame and line limits,
caller cancellation and separate stop budget. The monitor's 35 s outer budget stays put.

1. In `AppServerReader`, share the current frame loop. Classify notifications and require
   the expected numeric ID first. Only the first limits read (4) may report an interrupted
   reply, and only when the existing first-late-update flag is set **at that reply**.
   Require an error object with integral code and string message, no result or method.
   The synthetic code `-32000` is an example. Do not match message text, expose the
   error payload or catch general `InvalidDataException` as a retry signal.
2. Represent that outcome explicitly in the limits path, for example with absent
   `JsonElement?` limits. Keep ordinary `ReplyAsync` strict for initialization and account
   reads. A wrong ID, malformed or mixed frame, EOF, login, second update, error alone
   or error on 8 cannot earn a retry. Keep the pending-line handling through quiescence.
3. Continue through `ReadConfirmedLimitsAsync` to account read 5 even for the interrupted
   case. Require `Matches` (ChatGPT account, same user **and** workspace). A mismatch
   yields `AccountUnverified`. Reuse the single `confirmed && reader.TryRetryStartupUpdate()`
   branch. Only that branch may clear the transient change. An absent reading with a
   revoked retry must fail closed. Preserve the rejection of a conflicting explicit
   `accountId` on a successful interrupted result.
4. Discard the first exchange. Recheck both IDs at 7 before quota 8 and again at 9.
   All account reads keep `refreshToken: false`. Use the same child, reader, request
   and tokens. Keep the final identity-change check through drain, successful exit,
   exact workspace `accountId`, boolean `ordinaryUsageAllowed` (false is valid),
   Codex bucket and window validation. Only a real confirmed result can reach
   `ReadLimits`. Retain the settings, generation and runner-store checks on return.
   A failed retry gets its usual failure status and no windows. No third limits read.

This lets one successful phone-home round trip fill the current slot. A monitor retry
would broaden the policy for all unavailable samples and contend with the unique slot.
Restarting the child or resetting the deadline would multiply both work and exposure to
another startup update. The provider can change the active account during an exchange
and the options monitor can publish a new binding. Those are the supported reasons
for the existing identity checks. Run home admission once per launch attempt.

## Slices

Commit and push each slice on the assigned branch. S1 is the red checkpoint group.
S2 and S3 form one green group so the same project builds only once at the final SHA.

1. **S1 — failing witnesses.** Change only the replay. Preserve B when rotating A by
   selecting and replacing the binding by ID. Add the V-1, V-2 and V-3 methods below
   using the existing start, kill, clock and dispatcher seams. Run CP-1 against the
   unchanged product. Require all five intended assertion failures and preserve the TRX.
   Compilation, setup, cancellation, an expired watchdog or zero discovery cannot count.
2. **S2 — custody.** In the probe change `ReadBindingAsync`, `ReleaseHome`,
   `SweepRetainedAsync`, `ReapPeriodicallyAsync` and `DisposeAsync` per D-1 and D-2.
   Preserve the normal opt-out path and the immediate successful final stop. Keep the
   replay's independent handles and emergency cleanup even on a failed assertion.
3. **S3 — correlated error.** In the same probe change `AppServerReader`,
   `ReadConfirmedLimitsAsync` and `ReadChildAsync` per D-3. Complete R-1 through R-3
   in the replay. Run CP-2 with both fixes. Keep public types, wiring, protocol version,
   server code, schema and switches unchanged. Run `scripts/antiphon evidence-diff --base <pre-S1-sha>`
   on the actual Code range.

## Existing tests affected

The prospective [CARD-1782 selector](../../testing-and-build.md#impacted-classes-card-1782)
on the two files returned `CodexSubscriptionUsageProbeTests` from the derived index
and `TestFixtureCleanupGuardTests` from [`test-fixture-cleanup`](../../../tests/impacted-classes.json)
for `tests/**/*.cs`. The latter is a Merge repository invariant. Code selects the one
changed direct class, including its `.Home.cs` partial. Preserve same-home overlap,
next-request recovery, opt-out, independent-home warnings, all startup timing variants,
timeouts and the registration, generation and physical-home refusals. No migration,
public DTO/route, operation label, remote script function or statement budget changes.
Reconcile the actual diff with `scripts/antiphon impacted-classes --range <base>..<tip> --json`.

`tests/Antiphon.Server.Quotas.Tests/Application/SubscriptionUsageMonitorTests.cs`
already exercises one outcome per slot, offline recovery and rotated enrollments.
Leave it unchanged. The decisive downstream evidence here is the verified result
delivered by the real dispatcher for the original request. No new server fixture or
claim of PostgreSQL, deployed account or live fleet verification.

## Performance budget

Follow [performance standards](../../testing-and-build.md#performance-standards) and
[R1–R11](../../test-performance-standards.md). One portable Codex runner Integration
batch per SHA. `Antiphon.SessionRunner.Tests` references `Antiphon.SessionRunner`,
`Antiphon.CustodyTestChild` and `Antiphon.FakeLlmApi`. The runner references
`Antiphon.SessionRunner.Codex`, which uses runner abstractions, contracts, Agents.Pty,
PtyHost.Protocol and GitInProcess. No new dependency or slow project. Leave wider
runner consumers and transitive test projects to qualification. Record the actual graph,
selection and membership with the run.

**Measurement basis.** Investigate task `163cf89b` on the master SHA above, Linux x64,
.NET 9.0.23, load unknown, measured the 34-case class once at 84.81 s and a separate
synthetic replay at 21 s including two 5.5 s waits. The five wire exchanges took
1.004–1.220 s. Neither sample establishes a new-method or class p95.
[Same-project checkpoint measurements](2026-12-23-card-2269-evidence-and-scratch-retention-plan.md#performance-budget)
cover 58 clean green 1–16-result rows on Debian 12, 24 cores, December 14–22,
load 4.22–47.97, analyzers off. Nearest-rank p95 build 175.2 s, driver 22.6 s,
paired 186.8 s, admission 285 s. Median pair 63.9 s. Pair p95 was run
`20261219-031208-911f` CP-4 at `79cd2a31988b676d4f27883e6081f48aa9bec238`.
These precede the latest warm-build change. Use them as proxies only.

| Row | Expected Linux phases in seconds, excluding admission | Provisional execution bound |
|---|---|---|
| CP-1 | About 90 total. Allow 65 build, 5 launch/discovery, 2 prepare, 15 body and 3 teardown. | Twice the small-row pair p95 rounded up gives 7 min. |
| CP-2 | About 180 total. Allow 65 build, 5 launch/discovery, 3 prepare, 102 body and 5 teardown. The 115 s driver allowance covers the old class plus 14 additional starts and in-memory cases. | Twice (175.2 s build p95 + 115 s driver allowance) rounded up gives a provisional 10 min. |

- Expected ordinary execution about 4.5 min across the two commits. Use the conservative
  7 + 10 = **17 min** checkpoint cost floor for scheduling. Windows has no comparable
  sample. Allow an additional 0.6 s per start as a sensitivity estimate, about 4 s
  and 27 s respectively. Budget 7 + 11 = **18 min** there. Separate admission from
  execution. Add 10 min per invocation for admission (about twice 285 s). The importer's
  45 min slot wait is bounded by the shorter total wall cap below. Any selection, row, batch or run expected or observed
  over 30 min requires Debug with run, SHA, load, filter and phase evidence before retry.
- Share build, discovery and test host once per row. Keep the assembly-local
  `ParallelLimiter<ProcessSpawnLimit>` of one. Each real replay owns isolated synthetic
  settings, dummy files, a clock and independent handles. Child lifetime, EOF, kill and
  wire order require a fresh synthetic stdio peer. No real Codex, AppHost, web host,
  container, readiness service, HTTP, database, migrations, snapshot, clone or seed.
- Setup and teardown start zero processes. V-1 uses three direct `pwsh` starts on green,
  stopping at the second on red. V-2 uses one. Each V-3, R-2 and R-3 case uses one.
  R-1 uses zero. No child launcher or shell grandchildren. CP-1 expects six starts on
  red. CP-2 expects 30 existing + 14 new = 44. Count driver, build (including Linux's
  nested PtyHost build) and test host separately. No per-generation process farm.
- Target V-1 within 6 s, V-2 within 2 s, wire cases within 2–3 s each and in-memory
  cases under 100 ms. Preserve the existing 5/8 s replay budgets and 20 s class safety
  cap. The cap accommodates the existing two five-second timeout cycles plus successful
  reads and joins in the rotation test. No new broad timeout. Use fake cleanup ticks
  and explicit protocol signals. Test cancellation at a known request, never by racing
  elapsed wall time. Keep process waits and drain bounded by the existing tokens and
  two-second joins. Track sparse per-case and Windows estimates under CARD-2264 and
  CARD-1404. TestDesign should refine them using available receipts. Collect the first
  five comparable routine green observations per lane, including Code, then set bounds
  near twice measured p95. Record gaps without timing-only reruns.
- Retain original CHECKPOINT lines, report, TRX and timing journals under ignored
  `.antiphon/checkpoints/<run-id>/`. Join by source SHA, run, group, method/argument,
  category, OS, host and load. Use [`TestTrace.Span`](../../testing-and-build.md#test-traces-opentelemetry-style-spans)
  around replay file setup, spawn, stdio, cancellation, exit/drain and cleanup. Set
  `ANTIPHON_TEST_TRACE_DIR` to a fresh ignored trace directory per attempt.
  Separate broker wait, build, discovery,
  per-test wall, nested spans and teardown. Record unavailable phases as unknown and
  unattributed time as remainder. No provider payloads, credentials or real home paths.

## Known issues and rollout

- A permanently unkillable process can hold its own binding while the runner lives.
  The global cap still bounds distinct held bindings. The in-process loop cannot
  guarantee recovery after OS or runner process death. A genuinely failed second
  exchange can still record an unavailable slot. Neither case justifies unbounded
  admission or a new scheduler.
- Outside replacement of owned files after admission is [unsupported](../../project-context.md#threat-model-operator-decision-2026-11-29).
  Preserve the accepted gap before the child opens its file. Per-write path checks,
  extra hashes and additional process launches for that race are unnecessary.
- The investigation used synthetic stdio and an in-memory clock/store. Live incidence
  and switch values are unknown. Roll out only the reviewed runner build. Verify its
  build identity and separately qualify the deployed 0.169.1 protocol and dedicated
  account/workspace under [standing quota guidance](../../agent-kinds.md#6-codex-openai-codex-cli)
  before any later opt-in. Leave both switches off throughout repair and rollout.
  Roll back the runner with sampling disabled if needed.

## TestDesign handoff

TestDesign is separate. Append the verification design, guard mapping and cost refinement,
keeping one importable checkpoint table. Use these behavioral witnesses and result counts.

- **V-1 · `C2264_Rotation_preserves_capacity` (1).** Configure A and B. Have A return
  an initialization error then remain alive on stdin. Fail its kill with `Win32Exception`.
  Confirm one live A and no relaunch on the same home. Rotate A through generations
  2–24 with real distinct fixture directories. Assert no further start and `Unavailable`
  **at each generation**, so the old code fails at A2. B must start and return 73%
  while A1 remains alive. Let the next cleanup succeed. Require A1's confirmed exit
  before the latest A starts and reads successfully. Count launches by binding.
- **V-2 · `C2264_Disposal_keeps_ownership` (1).** Fail initial stop and the immediate
  disposal sweep. Disable collection. Observe a live handle after disposal, repeat
  disposal and prove new reads are refused directly on the probe. With no more calls,
  advance the fake clock five seconds. A recording `FakeTimeProvider` can count timer
  callbacks during `Advance` so the old zero-tick failure is an assertion. Require
  an actual kill attempt on that handle. Fail it once more, allow the next tick to
  terminate, and await independent exit. Prove one owner, no more retries after drain
  and no fixture rescue. Use signals for async completion. Retain bounded emergency
  cleanup in `finally`. In `Replay.DisposeAsync`, after any emergency kill and join,
  drive the fake timer to release rescued handles, including the existing persistent
  failure case. Assertions about probe cleanup must precede this fallback.
- **V-3 · `C2264_Interrupted_quota_read` (3).** After receiving 4 send the first
  `account/updated`, then the matching synthetic error. Keep the peer responsive.
  Assert the actual request sequence `1, initialized, 2, 3, 4, 5, 7, 8, 9`, one
  dispatcher request and child, matching echoed request, `Observed` and valid 300/73
  and 10080/45 windows. Change just user or just workspace at 5 in separate cases.
  Both must end at 5 with `AccountUnverified` and null windows. Today all three stop
  at 4 with `Unavailable`. Record method/ID receipts before validating each scripted
  request. Assert exit before fixture cleanup.
- **R-1 · `C2264_Error_frames` (7).** Feed the actual reader from memory for wrong
  ID, result plus error, malformed error, second update, login, startup already seen
  before identity establishment and an account-read error at 5. No retry signal.
  Make only the nested reader and required entry point internal to the existing friend
  test assembly if needed. No duplicate parser or new transport abstraction.
- **R-2 · `C2264_Retry_guards` (6).** Replay error alone (stop at 4), another RPC
  error at 8 (stop there), changed workspace at 7, changed user at 9, foreign limits
  owner at 8 and missing proof at 8. Require `Unavailable` for the first two and
  `AccountUnverified` for the last four, null windows and no further quota exchange. Keep the existing
  update-plus-success control that discards the 90%-used first result.
- **R-3 · `C2264_Retry_cancellation` (1).** Signal receipt of 8 and hold its reply.
  Cancel the original caller, require cancellation and independent child exit.
  Retain the existing timeout case. Inspect that the sole `CancelAfter(_budget)` still
  precedes the sweep and the same deadline flows through both exchanges, drain and exit.
  A cancellation witness alone cannot prove a 25-second internal deadline.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | EstimatedMinutesWindows |
|---|---|---|---|---|---|---|---:|---:|---:|
| CP-1 | S1 | `tests/Antiphon.SessionRunner.Tests -> bin-c2264-red/` | portable-probe-red | `/*/Antiphon.SessionRunner.Tests/CodexSubscriptionUsageProbeTests/(C2264_Rotation_preserves_capacity*)\|(C2264_Disposal_keeps_ownership*)\|(C2264_Interrupted_quota_read*)` | V-1 V-2 V-3 | 5 expected assertion failures, 0 skips | 5 | 7 | 7 |
| CP-2 | S3 | `tests/Antiphon.SessionRunner.Tests -> bin-c2264-green/` | portable-probe-green | `/*/Antiphon.SessionRunner.Tests/CodexSubscriptionUsageProbeTests/*` | V-1 V-2 V-3 R-1 R-2 R-3 | 34 existing and 19 new pass, 0 failures or skips | 53 | 10 | 11 |

Both rows use the default portable lane. `GET /api/runner-defaults` (revision 2) and
`GET /api/session-runners` showed eligible Linux and Windows runners. Leave placement
unpinned. The two partial files define one class and no existing method matches any
of the three prefixes. Check the fresh TRX for exactly those methods and argument
counts on red and the whole class on green. Preserve both receipts. No mutation cycles
in Code or Review.

Run once per committed group from the assigned worktree. Set `row` to `CP-1` then
`CP-2`, and `limit` and `wall` to `7m` and `17m`, then `10m` and `20m`
(Windows CP-2 uses `11m` and `21m`). Explicit bounds replace the importer defaults.

```sh
plan=docs/superpowers/plans/2026-12-23-card-2264-quota-probe-cleanup-and-slot-retry-plan.md
scripts/antiphon checkpoints run --plan "$plan" --rows "${row:?}" \
  --expected-source-sha "$(git rev-parse HEAD)" --row-timeout "${limit:?}" \
  --total-timeout "$limit" --hard-wall-timeout "${wall:?}" \
  --total-timeout-override-reason "CARD-2264 one selected row at twice measured project proxy with replay allowance"
```

The runner takes its own build slot and uses native outputs. Continue `checkpoints wait`
on the same run if exit 75. Slot refusal 4 means unrun. Keep execution expiry distinct.
