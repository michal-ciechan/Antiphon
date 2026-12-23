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

## Verification design

### Inspection

Read at `fbdfdc30d6390e4ef1a4491b4d0a75ab1235b3dc`. The six proposed methods have no bodies yet. Keep the S1 witnesses unchanged through S3.

| Bodies read | Boundary exercised |
|---|---|
| Both partials of `CodexSubscriptionUsageProbeTests`, including `Replay` construction, `AddBinding`, `RotateBinding`, `Start`, dispatch, teardown and the entire stdio script | V-1 to V-3 and R-2 to R-3. Rotation currently drops B. The peer currently exits on unexpected retries. Record the actual request before checking it. The independent handles survive probe disposal. |
| Probe constructor, `ReadAsync`, `ReadBindingAsync`, `CreateStartInfo`, home helpers, `ReleaseHome`, sweep, periodic loop, disposal and `StopAsync` | V-1, V-2, R-3 and existing overlap, opt-out, timeout and home cases. A failed kill can leave a real child alive after a permit returns. |
| `ReadChildAsync`, `ReadConfirmedLimitsAsync`, `AppServerReader` including pending reads and drain, `QualifiedChild`, `Matches`, `ReadLimits`, window and request contracts | V-3 and R-1 to R-3. Distinguish an interrupted limits reply, a rejected frame and a verified result. |
| `CodexRunnerComposition.AddCodexRunner`, `PhoneHomeCommandDispatcher.DispatchAsync` and `ReadCodexQuotaAsync`, `ListLogger`, `PhoneHomeHeartbeatDeadlineTests.RecordingClock` | V-1 to V-3 and R-2 to R-3. Use the singleton's real read path and serialized dispatcher response. Use the clock pattern only for cleanup. |
| `SweepStandingAsync`, `CollectAsync`, monitor `ReadAsync`, `LatestSlotsAsync`, `TryRecordAsync` and standing monitor tests with `StandingFixture` | V-3 explains why recovery must finish in this request. Unchanged server scheduling and persistence stay outside these checkpoints. |

### Delivery inventory

| Producer → recipient | Identity, persistence and recovery | Receipt |
|---|---|---|
| Failed request stop → retained sweep → final sweep → drain-only timer | Track binding, original generation/home and the same process object with its exit and pipe tasks. The locked table is in memory only. A busy entry stays reserved. A failed stop hands it back. Disposal transfers any survivors to the live timer. | V-1 proves B progresses while A remains live, then A can restart **after** independent exit. V-2 observes each attempted stop on A, independent exit, timer disposal and no later activity. A timer callback alone is insufficient. |
| Original phone-home request → probe → stdio peer → dispatcher caller | Join outer frame ID and operation plus the entire echoed request (request ID, store, binding, generation). Within that child join method and numeric ID. One interrupted exchange can recover before return. The unchanged server records at most one outcome by binding, generation and starting UTC slot. | V-3 and R-2 require the caller's deserialized status and both windows plus the peer's actual sequence. R-3 requires cancellation and independent exit. No credit for a sent frame or receipt file alone. |

No queue, durable enqueue, session input or restart replay changes. Busy, eligible and failed-stop paths use the actual probe table and timer. There is no queue fault, UserPrompt or crash recovery contract here. Runner death ends in-memory ownership. Substitutes are a synthetic 0.169.1 peer, local registration file, injected kill errors, fake cleanup time and R-1's memory stream. Only the fixture opts in.

### Proves it works now

Use the existing Integration class in both rows. Write only synthetic method/ID and parameter-validity receipts in the private fixture, before script validation. Record actual starts by binding and generation at launch. Keep the peer responsive to unexpected extra requests so a later rejection cannot hide them. For V-3 and R-2, read complete records after exit, with neutral line endings. Have the synthetic peer record refresh intent and continue answering without performing any refresh. Every completed dispatch must echo both identities above. Every failure result must have two null windows.

- **V-1** · `CodexSubscriptionUsageProbeTests.C2264_Rotation_preserves_capacity`. Keep B when replacing A by ID. Use the handoff's initialization error and block on stdin so termination failure is real. Require one live A1, a second failed kill on another A1 request and **one cumulative A start** before checking each Unavailable refusal through A24. CP-1 fails at A2 with two starts. Keep kills failing through B's one verified 73% read and assert A1 is still live. Enable termination and dispatch A24 again. Require independent observation of A1 exit at the next A start, exactly two total A starts, one B start and a verified A24 result. Keep a fresh request ID per call.
- **V-2** · `CodexSubscriptionUsageProbeTests.C2264_Disposal_keeps_ownership`. Use the same initialization failure as V-1. Fail kills 1–3, recording the handle and maximum simultaneous stops. After the first attempt require Unavailable, one warning with the failure type and no synthetic exception message. Disable the fixture and dispose. Require two attempts and a live child. Repeat disposal and call the disposed probe directly. Require no new attempt, no new child and Unavailable. Then make no calls. Wrap the fake clock's timer from construction to count callbacks and signal disposal per timer. For the replacement, use one completion source set by whichever callback occurs first, kill 4 or timer disposal. Advance five seconds once. **Assert one callback before awaiting anything**. CP-1 gets zero. Require attempt 3 on A and a live child. Advance five more seconds. Assert attempt 4 wins before awaiting independent exit and retirement of the timer. Advance again. Expect no added ticks or attempts, peak one stop, one start, zero rescues.
- **V-3** · `CodexSubscriptionUsageProbeTests.C2264_Interrupted_quota_read` · arguments `same`, `user5`, `workspace5`. Establish the matching ChatGPT identity at 2 and 3. Only on receipt of 4 send the first update and a well-formed matching error. For each case assert the **sequence first**. CP-1 stops at 4 with Unavailable in all three. Green reaches 5 in all three. Change only the named field at 5, restore the original pair on any unexpected later read. Each mismatch must finish at 5 with AccountUnverified. For same require exactly `1, initialized, 2, 3, 4, 5, 7, 8, 9`, Observed, valid Codex windows (300 minutes, 73%, reset epoch 1796304600) and (10080 minutes, 45%, null reset). Use boolean false as valid proof. Require one dispatch, one exited child, no refresh on any account read and no raw synthetic error marker in the response or logs.

Keep independent bounded rescue in `finally`, including on CP-1. After probe disposal, kill and join any surviving fixture children, advance fake cleanup for rescued handles and let the new owner finish before deleting the private tree. Account for the existing persistent-failure test. Wait only for an armed timer, never for a missing or already retired owner. Assert product cleanup before rescue. Use completion signals and the test token for async waits. A watchdog, script failure, missed signal or cleanup exception earns no expected red.

### Guards the regression

- **R-1** · `CodexSubscriptionUsageProbeTests.C2264_Error_frames` · seven in-process argument rows. Drive the production reader through its friend assembly, using fresh LF-terminated streams and real notifications. Unless varied, set identity established, send one late update then a matching error at 4 with integral code and string message. Prove this control yields the interrupted outcome without consuming the retry. Also use a different code and message from V-3. Require `InvalidDataException` for each rejected frame and `EndOfStreamException` for EOF. Do not call the retry mutator to diagnose a thrown reply. Its pending flag alone is not the outcome.

| R-1 argument | Change from that control and decisive assertion |
|---|---|
| wrong-id | Use numeric 40, then string "4" on a fresh reader. Both must be rejected. |
| mixed | Reject an error reply with a result or method. On two fresh readers send an ID-less `account/updated` with just one forbidden field (`error`, then `result`), each followed by the matching error at 4. Require rejection in both streams. |
| malformed | Isolate nonintegral code, non-string message and non-object error. Reject each. Also check EOF after the update raises end-of-stream. |
| second | Send two late updates before the error. Reject it. In a separate stream accept the interruption, send a second update during 5, then a valid 5. Require retry refused and identity still changed. |
| login | Send login completion between the late update and the error. Reject the reply. |
| early | Consume an update before a valid 3 while identity is unset. Establish identity, then send the late update and error. Reject it. |
| account5 | Accept the interrupted 4, then call strict account reply parsing on a matching error at 5. Require rejection there. |

- **R-2** · `CodexSubscriptionUsageProbeTests.C2264_Retry_guards` · six dispatcher cases. Change only the named input from V-3 same. Assert the exact prefix ending at the indicated ID, then status, no windows, one exited child and no third exchange. Keep later responses valid if a broken guard advances. For a terminal error record an unexpected next request before validation. Preserve the existing successful first-result replay with 90% used at 4 and 27% used at 8.

| R-2 argument | Last request | Caller result |
|---|---|---|
| alone · omit the update | 4 | Unavailable |
| error8 · matching error again | 8 | Unavailable |
| workspace7 · change workspace on 7 only | 7 | AccountUnverified |
| user9 · change user on 9 only | 9 | AccountUnverified |
| owner8 · different explicit workspace on limits | 9 | AccountUnverified |
| proof8 · omit ordinaryUsageAllowed | 9 | AccountUnverified |

- **R-3** · `CodexSubscriptionUsageProbeTests.C2264_Retry_cancellation`. Signal the complete valid 8 receipt while its reply is held. Require the dispatch still pending and the child live. Cancel only the linked caller source. Require propagated cancellation, no returned result, no 9, one child exited before rescue. Use the independent test token for the join. Keep the existing timeout argument proving TimedOut after reaching 4.

**Source checks for Code and Review.** Trace the public constructor's **25 seconds** to the single linked deadline before the initial sweep, through both exchanges, pending line, drain and exit. No renewed token budget at 7 or 8. The injected 5/8 s tests cannot establish this constant or its placement. Check the separate two-second stop budget, one-second quiescence and frame bounds. Inspect the single locked admission by either identity including active claims, 24-entry ceiling, four permits, no-child release, retained task identity, join before timer replacement and absence of an ordinary restart during disposal. Check strict initialization and account parsing, rejection of a conflicting successful first owner, no publication of absent limits after revocation, and the final settings, generation and registration comparisons. Preserve the 35 s server budget. Report these inspections separately from TRX.

### Guard inventory

One control per safety decision in D-1 through D-3, including the unchanged checks relied on at the retry boundary. The invariant is the behavior in the middle column. Source inspection above covers the implementation details and boundary values that the small fixtures cannot isolate.

| Guard | Plan and invariant | Control |
|---|---|---|
| G-1 | D-1 · An active reservation excludes overlapping use of its physical home. | PC-1 |
| G-2 | D-1 · A held binding excludes every new generation even after a failed sweep. | PC-2 |
| G-3 | D-1 · The bounded table still admits an unrelated binding with space. | PC-3 |
| G-4 | D-1 · A retained child leaves admission available for the next request-time sweep. | PC-4 |
| G-5 | D-1 · Unconfirmed exit takes precedence over the read outcome. | PC-5 |
| G-6 | D-1 · Successful cleanup releases both reservations before reuse. | PC-6 |
| G-7 | D-2 · Disposal gives survivors an immediate stop after joining the ordinary loop. | PC-7 |
| G-8 | D-2 · Disposal is terminal and idempotent. Later calls cannot take custody. | PC-8 |
| G-9 | D-2 · One live timer owns survivors before disposal returns. | PC-9 |
| G-10 | D-2 · Drain retries the same handle once per tick until empty, then retires. | PC-10 |
| G-11 | D-3 · Only a usable interruption of 4 can advance to confirmation without a result. | PC-11 |
| G-12 | D-3 · The numeric reply ID must match the pending read. | PC-12 |
| G-13 | D-3 · A reply cannot mix error with result or method. | PC-13 |
| G-14 | D-3 · The error must be a complete object with integral code and string message. | PC-14 |
| G-15 | D-3 · A second late update cannot authorize recovery. | PC-15 |
| G-16 | D-3 · Login revokes recovery. | PC-16 |
| G-17 | D-3 · An earlier startup update exhausts the one allowed update. | PC-17 |
| G-18 | D-3 · Account replies remain strict even while a retry is pending. | PC-18 |
| G-19 | D-3 · An error without the preceding update cannot advance. | PC-19 |
| G-20 | D-3 · An error at 8 is terminal. There is no third limits read. | PC-20 |
| G-21 | D-3 · The ChatGPT user at 5 must still match. | PC-21 |
| G-22 | D-3 · The workspace at 5 must still match independently. | PC-22 |
| G-23 | D-3 · Revocation during confirmation cannot be cleared as a transient change. | PC-23 |
| G-24 | D-3 · On an interrupted success an explicit first owner must agree. | PC-24 |
| G-25 | D-3 · The retry discards the first sample and publishes only the fresh one. | PC-25 |
| G-26 | D-3 · Re-establish both IDs at 7 before reading limits again. | PC-26 |
| G-27 | D-3 · Confirm both IDs at 9 before returning a result. | PC-27 |
| G-28 | D-3 · The final limits owner must be the exact workspace. | PC-28 |
| G-29 | D-3 · Final backend proof must be a boolean, including false. | PC-29 |
| G-30 | D-3 · An identity change during final drain invalidates the sample. | PC-30 |
| G-31 | D-3 · Publication requires successful child exit. | PC-31 |
| G-32 | D-3 · Only valid Codex windows can be observed. | PC-32 |
| G-33 | D-3 · Caller cancellation propagates through the same request and stops the peer. | PC-33 |
| G-34 | D-3 · The single bounded read distinguishes internal expiry from cancellation. | PC-34 |
| G-35 | D-3 · A stale binding generation invalidates a completed sample. | PC-35 |
| G-36 | D-3 · The request must belong to the registered runner store. | PC-36 |
| G-37 | D-3 · Retry account reads must never request a token refresh. | PC-37 |
| G-38 | D-3 · The verified reading belongs to the original quota request. | PC-38 |
| G-39 | D-2 · A failed stop warns without disclosing the exception message. | PC-39 |
| G-40 | D-3 · An ID-less notification carrying an error or result cannot authorize interruption. | PC-40 |

### Positive controls

**40 guards, 40 mapped, 0 missing, 0 duplicate PC maps.** PC-1 through PC-39 each have variant A. PC-40 has independent variants A and B. All 41 variants are `higher-tier-required` (`binding-missing`), **binding required after Code**. The production edit is confined to the probe except PC-36 in the dispatcher. No witness edits. Each row names the only acceptable failures. The exact method is in the detecting filter. For parameterized methods append only the method suffix `*` at execution and check **every** argument against the bound roster. Do not select just the expected failures.

| PC | Compiling defect and reachability | Detecting filter | Only acceptable red |
|---|---|---|---|
| PC-1 | In locked admission treat active entries as replaceable in both checks and use index assignment. Leaving Add would mask the launch with a duplicate-key exception. First child is still busy. | `/*/*/CodexSubscriptionUsageProbeTests/Overlapping_requests_for_one_home_start_only_one_child` | ChildCount 1 → 2 on overlap. |
| PC-2 | Drop the binding scan alone. A1 remains live. A2 has a distinct physical key with room under the cap. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Rotation_preserves_capacity` | A starts at A2 1 → 2. |
| PC-3 | Lower only the custody refusal threshold to one entry. Keep enrollment validation at 24 so A1 starts and all A refusals stand. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Rotation_preserves_capacity` | B status Observed → Unavailable. |
| PC-4 | Treat a nonempty table as a busy gate and return Unavailable before permit acquisition. A1 is retained. The second A1 never sweeps. Leave permit release intact so disposal can drain. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Rotation_preserves_capacity` | Kill attempts after same-home refusal 2 → 1. |
| PC-5 | Remove the final retained-child status override. Here the read times out before kill throws, unlike V-1's already unavailable error. | `/*/*/CodexSubscriptionUsageProbeTests/Next_probe_reaps_child_retained_after_failed_termination` | First status Unavailable → TimedOut. |
| PC-6 | Bind both PC-6 hunks below as one mutation. A1 exits but its binding still blocks A24. Disposal retires the stale claim after the status assertion. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Rotation_preserves_capacity` | Final A24 status Observed → Unavailable. |
| PC-7 | Skip only the immediate disposal sweep. The ordinary clock has not advanced and the survivor still exists. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Disposal_keeps_ownership` | Attempts after first disposal 2 → 1. |
| PC-8 | Run one more retained sweep in the repeated-disposal branch. Attempt 3 still fails, so the survivor cannot mask the extra stop. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Disposal_keeps_ownership` | Attempts after second disposal 2 → 3. |
| PC-9 | Use null-coalescing assignment for the drain replacement. The completed ordinary task occupies the field. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Disposal_keeps_ownership` | First five-second callback delta 1 → 0. |
| PC-10 | End drain mode after its first sweep even if that stop failed. Kill 3 throws. Timer disposal wins over kill 4. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Disposal_keeps_ownership` | Fourth attempt versus retirement ends in retirement with 3 attempts, expected attempt 4. |
| PC-11 | Send the matching error on 4 down the original strict exception path. Each case has matching 2 and 3 and the late update. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Interrupted_quota_read` | same, user5, workspace5 all end at 4 instead of 9, 5, 5. |
| PC-12 | Remove received-ID equality in the shared correlation check. Numeric 40 still passes the type test with the update pending. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Error_frames` | wrong-id at 40 returns interrupted instead of throwing. |
| PC-13 | Allow a result alongside the well-formed error in the interruption predicate. The ID and pending flag match. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Error_frames` | mixed at result plus error returns interrupted instead of throwing. |
| PC-14 | Accept any numeric code without checking integrality. Use 1.5 with a valid string message. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Error_frames` | malformed at fractional code returns interrupted instead of throwing. |
| PC-15 | Let a second established update retain an already true retry flag. The first update sets it. The earlier-startup case never sets it. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Error_frames` | second at the pre-error pair returns interrupted instead of throwing. |
| PC-16 | Keep the pending flag on login completion. The previous late update set it and no intervening reply consumed it. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Error_frames` | login returns interrupted instead of throwing. |
| PC-17 | Drop only the prior-startup condition when arming on update. The first update at 3 left identity unchanged. Two late updates still fail the identity-change condition. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Error_frames` | early returns interrupted instead of throwing. |
| PC-18 | In strict account parsing return an empty object for a correlated error at 5. Use the actual accepted 4 first so the test reaches 5. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Error_frames` | account5 returns an object instead of throwing. |
| PC-19 | Omit the late-update condition for a well-formed error on 4 only. Even a subsequent refusal at 5 cannot conceal that request. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Retry_guards` | alone ends at 4 → includes 5. |
| PC-20 | Classify a matching error at 8 as interrupted even with the flag spent. Keep the post-read confirmation path so the peer records 9. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Retry_guards` | error8 ends at 8 → includes 9. |
| PC-21 | Remove only the user comparison from Matches. Only user5 crosses that value. Later replies match again. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Interrupted_quota_read` | user5 ends at 5 → 9. |
| PC-22 | Remove only the routing workspace comparison from Matches. Only workspace5 crosses that value. Later replies match again. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Interrupted_quota_read` | workspace5 ends at 5 → 9. |
| PC-23 | Let TryRetryStartupUpdate consume any changed identity when its pending flag is false. The valid 5 after the second notification exercises that decision. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Error_frames` | second during 5 returns true instead of false. |
| PC-24 | Invert the first explicit owner comparison inside the confirmed retry branch. Only the unchanged pair reaches it with a present matching owner. | `/*/*/CodexSubscriptionUsageProbeTests/Startup_update_during_limits_requires_a_fresh_exchange_for_the_same_owner` | startup-during-limits-unchanged status Observed → AccountUnverified. |
| PC-25 | Reuse the first successful limits object after completing the retry. Keep the fresh confirmation and the two matching owners. | `/*/*/CodexSubscriptionUsageProbeTests/Startup_update_during_limits_requires_a_fresh_exchange_for_the_same_owner` | startup-during-limits-unchanged primary remaining 73 → 10. |
| PC-26 | Consume 7 but ignore its account match. No identity notification intervenes and 9 matches again. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Retry_guards` | workspace7 ends at 7 → 9. |
| PC-27 | Force confirmation true only after consuming the real 9. There is no notification, and owner and proof are valid. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Retry_guards` | user9 status AccountUnverified → Observed. |
| PC-28 | Drop only the final workspace equality. The interrupted 4 has no owner and 7 and 9 agree. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Retry_guards` | owner8 status AccountUnverified → Observed. |
| PC-29 | Permit missing proof at publication. The explicit owner and both windows are otherwise valid. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Retry_guards` | proof8 status AccountUnverified → Observed. |
| PC-30 | Drop only the post-drain identity-change rejection. The notification follows the matching 5 and is first consumed in drain. | `/*/*/CodexSubscriptionUsageProbeTests/Pinned_stdio_replay_requires_the_same_verified_owner_and_reaps_the_child` | auth-update and startup-then-auth-update statuses AccountUnverified → Observed. |
| PC-31 | Reject zero exit for a confirmed result. Only the matching retry has both confirmation and a result. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Interrupted_quota_read` | same status Observed → Unavailable. |
| PC-32 | Return the constructed result from ReadLimits without the final validity check. Equal durations pass individual parsing. | `/*/*/CodexSubscriptionUsageProbeTests/Pinned_stdio_replay_requires_the_same_verified_owner_and_reaps_the_child` | invalid-window status InvalidReading → Observed. |
| PC-33 | In outer ReadAsync also catch caller cancellation and map it to TimedOut. The caller alone cancels on receipt of 8. A lost inner token alone could be masked by the final caller check. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Retry_cancellation` | Expected cancellation → returned TimedOut. |
| PC-34 | Report internal deadline cancellation inside ReadBindingAsync as Unavailable. The timeout peer has accepted 4 and kill succeeds, so retention cannot override it. | `/*/*/CodexSubscriptionUsageProbeTests/Pinned_stdio_replay_requires_the_same_verified_owner_and_reaps_the_child` | timeout status TimedOut → Unavailable. |
| PC-35 | Skip the final comparison of the current binding. The launch callback rotates only the generation after admission. | `/*/*/CodexSubscriptionUsageProbeTests/Pinned_stdio_replay_requires_the_same_verified_owner_and_reaps_the_child` | rotated-generation status BindingSuperseded → Observed. |
| PC-36 | In dispatcher ReadCodexQuotaAsync omit only the initial store equality, keeping the successful store read and final comparison. The final check compares the local store to its previous value, so it passes. | `/*/*/CodexSubscriptionUsageProbeTests/Dispatcher_refuses_a_foreign_runner_store_before_starting_a_child` | First status BindingSuperseded → Observed. |
| PC-37 | Request refresh on read 7. Only same reaches 7. The peer records the flag and still returns matching accounts. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Interrupted_quota_read` | same refreshToken at 7 false → true. |
| PC-38 | Construct the Observed result with an empty inner request ID. Frame correlation and the local store are unchanged. Only same produces a sample. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Interrupted_quota_read` | same echoed RequestId original → empty GUID. |
| PC-39 | Append the exception message to the StopAsync warning while keeping its type. The injected Win32Exception contains a unique synthetic marker. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Disposal_keeps_ownership` | First warning contains marker false → true. |
| PC-40 | In `TryNotification` remove only the `error` property check (A) or only the `result` check (B). Keep the ID and method checks. Each affected frame becomes the first late update on its own reader, so the following matching error at 4 qualifies for interruption. | `/*/*/CodexSubscriptionUsageProbeTests/C2264_Error_frames` | Only `mixed` fails. At the ID-less notification with `error` (A) or `result` (B), `ReplyOrInterruptionAsync(4)` returns null instead of throwing `InvalidDataException`. |

**PC-6 binding (variant A, two dependent hunks in the probe).** Apply and restore both together.

1. In `SweepRetainedAsync`, replace `ReleaseHome(entry.Key, await StopAsync(child) ? null : child);` with `if (!await StopAsync(child)) ReleaseHome(entry.Key, child);`. Failed stops still return A1 to the table. The successful stop leaves its claimed entry with `Retained = null`. B used the normal request release path. The binding check now refuses the final A24 read before launch.
2. In `DisposeAsync`, immediately after the final `await SweepRetainedAsync();` and before the drain timer decision, insert the following cleanup. Admission has closed, all permits have drained and the ordinary reaper has joined. No active owner can still hold a claim.

   ```csharp
   foreach (var (home, entry) in _homes.ToArray())
       if (entry.Retained is null)
           _homes.Remove(home);
   ```

The table is now empty in V-1, so disposal leaves the joined timer retired. Keep `latest.Status` as the first A24 result assertion and preserve the fixture's two-second retirement wait. A teardown exception invalidates the red.

Code runs V/R. Review judges the diff, receipts and pending controls before land. Post-land **SourceLanding Mutation runs all 41 variants** and audits for missing controls. Bind to confirmed O and landed L under the [mechanical contract](../../mechanical-pc-contract.md). Record reviewed C, original Code task, exact single-site payloads or explicit dependent hunks, hashes, schedules, full selectors, assertions and expected companions. Verify actual process identity and barriers before binding. Never treat a timer callback as a kill or a PID alone as a handle.

Use the [method-scoped checkpoint driver](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451) with the CP-2 project, separately per variant. Baseline green, break and rebuild, assertion red, restore exact bytes and rebuild green. Exits 0/1/0. For each phase Min and executed equal the method roster in Cost, zero skips. All pass on both greens. Red has one failure except PC-11 (three) and PC-30 (two), with all other selected cases passing. A build, setup, watchdog, stale binary or off-roster failure invalidates the proof. Preserve separate fresh TRX, loaded build identities, traces and restoration records under the assigned external evidence root. Use only local inherited execution. No snapshot commits or pushes.

### Out of scope

- No 24-process stress run. V-1 reaches the historical rotation boundary with one survivor. PC-3 checks capacity for B below the cap. The exact upper limit and independent physical-key comparison remain source checks. The overlapping fixture holds both identities. PC-24 exercises the matching side of the first-owner comparison. The conflicting interrupted-success arm is inspected, distinct from R-2's final foreign owner.
- No outside-writer races. Rechecking an owned path, spawning another process or hashing it again after admission would add complexity under CARD-2590. Supported changes in provider identity or configured enrollment remain relevant.
- No live account, network, database, fleet or activation evidence. **Activation requires only an affected-runner rollout** after land. Leave both `SubscriptionUsageMonitoring:StandingCodexEnabled` and `PhoneHome:CodexQuota:Enabled` **OFF**, including during rollout. No server restart or opt-in.

### Existing tests affected

The [CARD-1782 assessment above](#existing-tests-affected) stands. The only changed test class is `CodexSubscriptionUsageProbeTests`, including shared teardown for the old cases. Preserve the four home-partial results and the 30 in the main file. `TestFixtureCleanupGuardTests` remains a Merge invariant. `SubscriptionUsageMonitorTests` and `ProcessSpawnLimitTests` are unchanged. No migration, public DTO or route, operation label, remote script function or statement budget changes.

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

CP-1 must return test exit 1 with 5 executed, 0 passed, 5 failed at the named assertions, 0 skipped. CP-2 must exit 0 with 53 executed and passed, 0 failed, 0 skipped. Compare arguments as well as totals. Min is a floor. Retain separate `.antiphon/checkpoints/<run-id>/rows/<id>/run.trx` and unedited CHECKPOINT lines for the two clean, verified SHAs. No extra red run at S3. The five original witnesses run again within CP-2.

### Cost

**Code floor 17 min Linux, 18 min Windows. Mutation floor 912 min Linux, 924 min Windows. Combined 929 or 942 min**, excluding slot waits, implementation and binding. These are summed allowances across separate invocations. Never schedule the battery as one batch.

#### Timing basis and row budgets

The estimates use retained runner `report.json` timings from December 14–22 on 24-core Debian 12. Use unique run/row pairs with clean head, analyzers off, verified build and row, both slots granted, green results and no skips or reruns. Nearest-rank p95 below. All mappings to **new** cases are provisional. This checkout has no series of quota-method TRXs or Windows measurements.

| Proxy | Sample and p95 | Use |
|---|---|---|
| [Investigation](../../investigations/2026-12-23-card-2264-quota-probe-leaves-a-live-child-after-failed-disposal-and-loses-a-slot-on-an-rpc-error.md) | One run, five distinct exchanges, 1.004, 1.005, 1.047, 1.127 and 1.220 s. Rank 5 is the maximum, 1.220 s. | Closest wire shape including startup quiescence. Cross-scenario proxy only. |
| Child release under load, `C2626ReleaseAcksExitedHostTests` | Five green rows, load 14.18–34.66. p95 of class seconds divided by results 2.653 s (7.959 s / 3), `20261220-055743-6d3b` CP-1 at `21e8b9682e157810a1d312277895a5d7b3c2ca6d`. | Heavier PTY host plus shell. Use as a sensitivity check for process custody. Two parent runs finished nonzero, including this one. Only the green rows supply timings. |
| JSON probe, `GrokAuthProbeTests` | Six green rows, load 8.86–15.98. Same class-average statistic 0.279 s rounded up (3.063 s / 11), `20261220-143716-10a0` CP-1 at `10fc6f9ba1ca025af281881e7b17fb6e068392ac`. | Includes file work omitted from R-1. Both class averages are proxies, never individual case percentiles. |
| One successful runner row per run, 1–16 cases | Ten runs, load 4.22–41.98, median pair 52.3 s, p95 119.8 s including driver 26.52 s, `20261220-154439-7c25` CP-2 at `909c9a33a354e87ee113998586f3f9527b3831bb`. | Retain the broader [58-build sample](#performance-budget) for scheduling. Its 186.8 s paired p95 also covers more contention. |

| Cases | Setup / product / teardown starts per case | Provisional Linux target and Windows sensitivity |
|---|---|---|
| V-1 | 0 / 2 red or 3 green / 0 | Allow 6 s green for one failed child, two full exchanges and 23 rotations (2.653 + 2 × 1.220 plus metadata). Windows adds 1.2 s red or 1.8 s green. |
| V-2 | 0 / 1 / 0 | About 2 s, no quiescence on initialization error and no wall-time ticks. Allow for the 2.653 s release proxy under load. Windows adds 0.6 s. |
| V-3 × 3, R-2 × 6, R-3 × 1 | 0 / 1 / 0 | 1.220 s wire proxy, 2–3 s target under load including process exit. Windows adds 0.6 s each. |
| R-1 × 7 | 0 / 0 / 0 | Target under 0.1 s per in-memory case. Reserve 0.279 s each for costing on either OS. |

- CP-1 has six starts. Six wire equivalents cost 7.32 s inside 15 s for bodies. Keep 90 s typical with build and setup. Twice 186.8 s rounds up to **7 min** on either OS even with 3.6 s extra on Windows.
- CP-2 has 44 starts, 30 existing plus 14 new. Budget 84.81 s existing + 6 + 2.653 + 10 × 1.220 + 7 × 0.279 = **107.62 s** with about 7.4 s left for driver overhead within 115 s. Keep 180 s typical with build. Twice (175.2 + 115) rounds up to **10 min**, or **11 min** adding 26.4 s before doubling on Windows. Typical combined Code wall excluding admission is 4.5 min Linux or 5 min Windows.
- Derived total `max(30, 2 × sum + 10)` is 44 min Linux or 46 min Windows for the full table. Each invocation selects just one SHA and one row. The command above supplies the required `totalTimeoutOverrideReason` via CLI and enforces the measured-proxy caps with 10 min separate admission headroom (2 × 285 s rounded up). Keep the inherited class watchdog for the two-timeout rotation case. Use the first five comparable routine green samples per OS under CARD-2264/CARD-1404 to replace provisional budgets. No timing-only reruns.

#### Mutation scheduling

Method suffixes below follow `/*/*/CodexSubscriptionUsageProbeTests/`. Charge one baseline, mutant and restored build plus driver at 7 min each and one minute per control for edit, backup, restoration and evidence checks. For the 12-case method budget 29 s driver (one 5 s timeout, eleven 1.220 s exchanges and about 10 s overhead). Twice (175.2 + 29) s rounds up to 7 min, or 8 min with 7.2 s Windows sensitivity. Forced builds have no separate p95. Keep admission separate per phase.

| Method selector | Min per phase | PC numbers | Cycles | Minutes Linux / Windows if different |
|---|---:|---|---:|---:|
| `C2264_Rotation_preserves_capacity` | 1 | 2, 3, 4, 6 | 4 | 88 |
| `C2264_Disposal_keeps_ownership` | 1 | 7, 8, 9, 10, 39 | 5 | 110 |
| `C2264_Interrupted_quota_read*` | 3 | 11, 21, 22, 31, 37, 38 | 6 | 132 |
| `C2264_Error_frames*` | 7 | 12, 13, 14, 15, 16, 17, 18, 23, 40A, 40B | 10 | 220 |
| `C2264_Retry_guards*` | 6 | 19, 20, 26, 27, 28, 29 | 6 | 132 |
| `C2264_Retry_cancellation` | 1 | 33 | 1 | 22 |
| `Overlapping_requests_for_one_home_start_only_one_child` | 1 | 1 | 1 | 22 |
| `Next_probe_reaps_child_retained_after_failed_termination` | 1 | 5 | 1 | 22 |
| `Startup_update_during_limits_requires_a_fresh_exchange_for_the_same_owner*` | 3 | 24, 25 | 2 | 44 |
| `Pinned_stdio_replay_requires_the_same_verified_owner_and_reaps_the_child*` | 12 | 30, 32, 34, 35 | 4 | 88 / 100 |
| `Dispatcher_refuses_a_foreign_runner_store_before_starting_a_child` | 1 | 36 | 1 | 22 |

41 cycles, 123 method runs, 573 expected executions including companions. Allow 10 min shared for missing-control discovery and reporting. Linux floor 41 × 22 + 10. Windows adds 4 × 3 min. A rough projection at the 63.9 s median pair is **182 min** including 51 min overhead. No parallel savings credited since the recipes share source or the build tree. Debug any individual selection, batch or run expected or observed over 30 min with SHA, host/load, run, filter and phase evidence before repetition.

#### R10 and R11

1. Starts are above. All new children are direct synthetic `pwsh` peers. No git, dotnet, bash, launcher grandchildren or teardown scripts per case. Count checkpoint tooling, build, Linux nested PtyHost build and test host separately per row.
2. Share build, discovery and host per SHA. No app, database, broker, seed, migration or container setup. Use isolated settings, registration and disposable homes. A live peer cannot be shared across exit and cancellation assertions.
3. Write final state directly, including the two-byte dummy auth file. No history replay.
4. Two bindings with 24 A directories and one B directory reach the old boundary. Other process cases need just one home. R-1 needs only short frames.
5. Fake time drives cleanup alone. Observe protocol receipts, kill callbacks, timer disposal and independent exit. Keep real startup and linked read deadlines, no elapsed-time pass criterion. Bound external waits and record the spans in Performance budget. No timeout increase for slow hosts.
6. Use the planned internal reader access for R-1. The other cases exercise live stdio, kill, drain or dispatcher cancellation with the existing fake peer. No real Codex contract, new command-text assertions or new transport seam.
7. Reuse the original handle, exit observation, reader, pending line and deadline. A new identity reply or options publication can change the answer. Repeated path admission within one launch adds complexity.
8. One scan of at most 24 entries per admission. Rotation attempts keep one survivor, so the fixture grows linearly. Growing both population and requests would multiply work, bounded here by the enrollment cap. No nested process farm.
9. Cases have private state. Reader inputs are independent but stay in the same class for this tiny batch. Within V-1 and V-2 preserve the ordered history.
10. The existing assembly-local width-one limiter covers real child custody across both partials. No new class, limiter or process lane.
11. Two native builds at distinct SHAs, at most one cold tree and no cross-SHA receipt reuse. Combining S2 and S3 saves one build and launch, roughly one minute at the 63.9 s small-row median. No Unit shards.
12. The three red prefixes and single green class cover the touched fixture and dispatcher caller. Keep the dependency and trace inventory in Performance budget. No missing seam beyond the planned reader visibility. Record unavailable timings as unknown and retain the measured remainder separately.
