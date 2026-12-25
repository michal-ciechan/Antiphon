# CARD-2679 · Show a workspace disk refusal and its recovery on the next heartbeat

When a runner has open quarantines and falls below its worktree free-space floor, an operator should see the reason and byte shortfall in the runner catalogue and the pipeline. A fresh reading at the floor must clear the warning even if the same directories remain open. Lease policy stays unchanged.

Based on [the investigation](../../investigations/2026-12-23-card-2679-pool-heartbeat-reports-degraded-false-while-the-disk-floor-refuses-preparation.md) and Antiphon card `21c34476-564b-4d82-a9d7-f014f6821334` at `164cd14e1c28537f42a2392f56417badc7c16e94`. TestDesign follows this plan.

## Ground truth

Runner files below live under `src/Antiphon.SessionRunner/`. The incident values combine the fourth refusal with the catalogue and ledger observations during the stall. Use them together as a test fixture. No single captured frame contained all those values.

| Card premise or request | What the code does at the base | Consequence |
|---|---|---|
| The 10% floor blocked new leases at 8/100. | `RunnerWorkspaceSlotPool.cs:186–201,281–316,404` replays an exact lease first. New leases refuse above the count limit, then with any open directory if free bytes are below `max(20 GiB, total / 10)` using integer division. Both refusals use `workspace_slot_pool_degraded`. | At 89,638,514,688 B free and 96,801,251,737 B required, the missing 7,162,737,049 B blocked new leases even with spare seats. Equality passes each respective check. |
| The heartbeat showed a healthy pool during refusals. | `RunnerWorkspaceSlotLedger.cs:150–185,289–293` publishes counts at startup and after a successful replace. `PhoneHomeCommandDispatcher.cs:176–184` reads that cache. `PhoneHomeConnectionService.cs:501–510` sends host stats separately. The shared getter in `src/Antiphon.SessionRunner.Contracts/PhoneHomeContracts.cs:265–284` compares counts only. | A changed wire boolean alone is lost on deserialization. Space can change without a ledger write or a lease attempt. |
| The affected views include `/slots`. | `server/Application/Dtos/RunnerSlotDtos.cs` inventories sessions. Under `server/Infrastructure/Agents/SessionRunner/`, `PhoneHomeLiveConnection.cs:642–650` replaces the sample on each current frame. `PhoneHomeRunnerDirectory.cs:995–1006` exposes it for the current eligible connection. `server/Application/Services/SessionRunnerCatalogue.cs:143` and `AgentTaskPipelineStatusService.cs:243–245,271` already forward that same type. | Use `GET /api/session-runners` and `GET /api/agent-tasks/pipeline` → `runners[]`. Leave `/slots` and `/status` alone. |
| Operators need the quarantined byte total. | `RunnerWorkspaceSlotPool.cs:1655–1675` records a best-effort estimate per directory. `WorkspaceSlotSeams.cs:337–363` separates volume metadata from a bounded directory walk. | Sum recorded bytes for open generations only. Label them as estimates. Never use them to decide admission or promise how much a release frees. |
| A disk-only refusal needs a heartbeat witness. | `C2541QuarantineAutoReleaseTests.cs:320–400` exercises admission. `C2440WorkspacePoolVisibilityTests.cs:31–45,146–186` pins three keys and restores a separate pool's fake disk before sending. Its service tests use count-only frames. | Exercise a refusal and two consecutive real sends with the same probe. Keep host disk state out of the verdict, as the [Windows incident](../../investigations/2026-12-21-why-missed-heartbeat-disk-floor.md) requires. |

## Decisions

**D-1 · Keep the summary authoritative across serialization.** Preserve the two-argument `WorkspaceSlotPoolSummary` constructor. Add nullable init-only `long` inputs `quarantinedBytes`, `freeBytes`, `floorBytes`. Use read-only `reason` (string) and `shortfallBytes` (nullable `long`) alongside the existing read-only `degraded`. Omit null additions with `JsonIgnoreCondition.WhenWritingNull` on both transports. Derive the flag from the reason, and the shortfall only for `disk_floor`, as floor minus free. Do not trust three independently supplied verdicts. Keep the arithmetic in bytes through JSON and display, with no GiB rounding at the boundary.

| Current observation, in priority order | Values in `workspaceSlotPool` |
|---|---|
| Disabled, unreadable seed, missing or expired observation | Omit the whole pool. Unknown never confirms recovery. |
| Open count strictly above the configured maximum | `degraded=true`, `reason=quarantine_count`. No volume read or shortfall. This preserves admission's first refusal even if disk is also low. |
| Zero open, within the limit | `degraded=false`. No volume read, reason or shortfall. |
| Positive open count within the limit, free strictly below floor | `degraded=true`, `reason=disk_floor`, `freeBytes`, `floorBytes` and positive `shortfallBytes`. |
| Same count, free equal to or above floor | `degraded=false` with the new free and floor readings. Omit reason and shortfall. |

Every known sample keeps `openQuarantines` and `maxQuarantinedDirectories`. New runners also give the recorded open-byte sum, including zero. The incident fixture should produce this object in a heartbeat, catalogue row and pipeline row.

```json
{
  "openQuarantines": 8,
  "maxQuarantinedDirectories": 100,
  "quarantinedBytes": 226172184504,
  "freeBytes": 89638514688,
  "floorBytes": 96801251737,
  "degraded": true,
  "reason": "disk_floor",
  "shortfallBytes": 7162737049
}
```

**D-2 · Cache the ledger facts and sample the worktree volume when sending.** In `WorkspaceSlotLedgerState.PoolSummary` count and total `IsOpen` records in one pass, including distinct generations of the same slot. Keep the published value immutable. A byte total outside the representable range should omit the estimate without failing admission or a completed write. Preserve `ObservePool` and the post-move publication point. No ledger format change.

Extract the volume part of `RequirePoolAdmission` into one internal helper on `RunnerWorkspaceSlotPool`. Pass the count snapshot, existing `IWorkspaceSlotDiskProbe` and worktree root. Return immediately on count refusal or zero open. Otherwise call `Volume(root)` once and return a copy with free bytes and the existing `FreeFloorBytes(total)`. The shared summary owns the comparisons. Admission uses this helper on its **fresh** ledger state. Preserve its two log messages, refusal code, replay order, reservation lock and probe error behavior. Retain both existing admission sites because a prior lease attempt can open a quarantine before reservation. Leave the separate overflow budget and replacement paths intact. The dispatcher uses the same helper on **one** read of `LastCommittedSummary`, without updating the cache.

Use one dispatcher-owned disk probe for observation and the pool it constructs. Extract the existing slash-normalized `<allowed>/worktrees` calculation from `RunnerWorkspaceService.cs:80–89` for the dispatcher and service to share. An idle send must work before lazy pool creation. Avoid calling `Workspace()`, walking directories, reopening the ledger, taking the pool lock or starting Git. Without this small shared calculation and helper the dispatcher would duplicate the path and admission floor. Reuse the existing disk interface. A second provider or background sampler would add state and another refresh cycle. Host stats can be absent or measure another mount. Caching a refusal until the next admission misses idle recovery.

On a volume read error in the **heartbeat only**, omit the pool for that frame, keep sending capacity and the other fields, and try normally on the next heartbeat. A failed probe proves neither recovery nor a current shortage. Preserve cancellation. A known count breach still reports even if the volume is unreadable. No new polling, timeout loop or retries.

**D-3 · Explain the existing warning wherever its meaning changes.** The catalogue DTO and pipeline already carry the contract. The panel should name the runner, show open count and limit, and for a disk breach show “below disk floor”, free, floor, shortfall and recorded quarantine bytes (estimated), with units. Keep the blocked-leases warning visible even with no tasks. Read the server's reason and numbers directly. Keep existing count-only text for old samples and avoid rendering missing numbers as zero. A healthy refresh removes the disk warning and shortfall.

Use the existing Attention warning and key. For a disk breach include the cause and shortfall in its headline and preserve count, limit and evidence code. Correct the client hint that currently says every breach exceeds the count limit. No new alert kind or action. The cold-reset CLI already stops on a true flag (`scripts/lib/Antiphon.Nightly/WorkspaceSlots.cs:276–296`), so a fresh disk breach will also stop it. Keep that behavior and the existing unknown case. No changes to capacity, eligibility, routing, backoff, auto-release, operator authority or settings.

## Slices and red witnesses

Commit and push each red before its fix. One checkpoint per named source state. Preserve the failing assertions and source identities. A compile error, client gate failure, timeout, zero matches or fixture error cannot establish red.

1. **S1-red · Runner and server witnesses.** In `PhoneHomeCommandDispatcher.cs` allow an internal init-only `IWorkspaceSlotDiskProbe` defaulted to `PhysicalWorkspaceSlotDiskProbe` and pass it to the existing lazy pool constructor, alongside `SlotProcessesForTest`. This is neutral wiring for the test, with the heartbeat still count-only. In `tests/Antiphon.Tests/Application/C2440WorkspacePoolVisibilityTests.cs` reuse the scratch ledger, rejecting Git starter, `Fleet`, registration stub, fake clock, socket and receive barrier. Supply a controlled probe for **every** dispatcher, including `ProbeAsync`. Use raw JSON on red so no new DTO member is needed to compile.
   - **V-1** Add `Disk_floor_heartbeat_recovers_without_a_ledger_write`. Seed eight open records (include two generations of one slot) summing to the example, plus a closed row with nonzero bytes. Use total 968,012,517,376 B. Verify the dispatcher pool refuses a fresh lease with `PoolDegraded`. Send through `SendHeartbeatAsync` and the real live connection. Check the example on the socket and in the catalogue. Change only fake free bytes to exactly 96,801,251,737 and send again, without a write, reconnect or intervening lease. Assert the fresh healthy values and removal of both transient fields. Hold the ledger exclusively during sends. After the recovery send, release the file and verify the held-branch guard wins at equality without reaching Git. Base reports false on the first send.
   - **V-2** Add `Disk_probe_loss_preserves_the_heartbeat`. With one open record, before creating the lazy pool or attempting a lease, make a controlled `Volume` throw `IOException`. Expect capacity and no pool, then a successful next frame after restoring the probe. Use a 100 GiB volume and 20 GiB minus one byte free to require a one-byte shortfall, then equality. Verify the worktree path, one volume call per relevant send and no `Measure`. The base skips the probe and sends a healthy pool. Use a tiny test-local recording probe for path, failure and call evidence.
   - **V-3** Extend `Catalogue_and_pipeline_follow_the_live_epoch` with the disk sample and recovery in the same epoch. Send independent raw inputs through `Link.ReportAsync`. Verify derived fields survive the server read even with a contradictory supplied flag. Require identical values on both views and unchanged eligibility, capacity and seat counts. Base loses the disk verdict.
   - **V-4** Extend `Attention_tracks_each_current_breach` with a below-limit disk-only runner, one keyed warning with cause and byte deficit, then zero warnings at equality with the same count. Base gives no warning on the breach.
   - **R-1** Keep the two remaining methods, including `Registration_hides_the_previous_pool_before_reconnect`. In `Heartbeat_reports_committed_directories` use the dispatcher pool's injected disk for the existing two refusals and remove the separate admission pool. Keep the older count-only shape checks on red. Preserve failed writes/sends, queued writer ordering, replay, disabled/unreadable and empty sources.
2. **S1-green · Shared signal.** Implement D-1 and D-2 in `src/Antiphon.SessionRunner.Contracts/PhoneHomeContracts.cs`, `RunnerWorkspaceSlotLedger.cs`, `RunnerWorkspaceSlotPool.cs`, `RunnerWorkspaceService.cs` and `PhoneHomeCommandDispatcher.cs`. Change the disk headline in `server/Application/Services/AttentionService.Alarms.cs`. In the C2440 helper, replace the exact three-key pin with exact expected sets per shape. Verify that a count breach and zero open skip the probe. Check updated committed bytes after a successful write, legacy frames without volume inputs, and no paths or directory records. Keep the legacy capacity reader and deserialize a new frame with a local copy of the old count-only reader. Retain wrong epoch, expiry, reconnect and omitted-sample controls. No server remapping.
3. **S2-red · Operator witnesses.** **V-5** Add one case in `client/src/features/orchestrator/PipelineStagesPanel.test.tsx`. Use a fixture variable with extra wire members so existing types compile. Render the disk sample in an empty pipeline, then update the same runner through the query cache or a settled refetch. Check cause, units, all four byte values, count and clearing with the same count. Base shows only counts and a generic warning. **V-6** Extend `C2440 draws a workspace pool warning` in `client/src/features/attention/attentionVisuals.test.ts` to require a disk explanation alongside quarantines. Base claims only a count breach. **R-2** Keep old count-only, healthy, missing and mixed-runner examples.
4. **S2-green · Client and operations.** Extend the optional `workspaceSlotPool` shape in `client/src/api/sessionRunners.ts`. `client/src/api/agentTasks.ts` already reuses it. Implement D-3 in `client/src/features/orchestrator/PipelineStagesPanel.tsx` and `client/src/features/attention/attentionVisuals.ts`. Update the workspace section of `docs/ops-http.md` and incident B and triage in `docs/incident-runbook-server2-dispatch.md`. Replace count-only advice with both reasons, byte semantics, recovery and mixed-version limits. Preserve historical incident evidence.

## Existing tests affected

The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) on the proposed paths in [the impacted-classes table](../../../tests/impacted-classes.json) selected `contracts` → `ContractSnapshotTests`, `workspace-mutation-lock` → `C0824WorkspaceSlotCustodyTests`, `layering-guard`, `test-fixture-cleanup` and `test-lane-category`. The pipeline contract fixture only has a desktop row without a pool. No snapshot refresh expected. No migration, route, operation label, remote script function or statement-budget change. Re-resolve the actual diff for rc, including the derived Windows `AgentSessionServiceIntegrationTests` obligation. These are impact references outside ordinary checkpoints.

Direct edits cover C2440 and the two Vitest files. Keep the two-argument summary and strict count boundary used by `tests/Antiphon.SessionRunner.Tests/C2541QuarantineAutoReleaseTests.cs`. Preserve `tests/Antiphon.Tests/Scripts/C2503WorkspaceSlotsColdResetGateTests.cs` true/unknown behavior. No new project or broad suite.

## Compatibility and activation

`PhoneHomeFraming.Json` uses web defaults. This additive JSON change needs no protocol version or capability bump. A new server with an older runner has count-only evidence or no pool. Missing volume fields mean unknown disk state. An old server accepts new frames but ignores the extra properties and recomputes the count-only flag. A legacy panel against a new server still sees the boolean and counts. **Full reporting needs both binaries and the updated client.**

After the change reaches a qualified rc, verify inclusion of the landed commit in that rc. Follow the [CARD-0495 server activation check in section 0](../../orchestration-loop.md#0-what-the-orchestrator-may-read-and-what-it-must-send-out) from the canonical checkout. Restart the server onto that rc with the matching built client and confirm `GET /api/version`. Then follow the [staged server2 runner rollout](../../docker-stack.md#staged-server2-rolling-rollout-card-0934) with the same rc, including broker checks, temp smoke and canary, drain old, redeploy old, smoke and cache checks, drain and retire temp under its gates. Keep dispatch flowing. Verify runner build via its status and compare a fresh eligible catalogue row with the pipeline and panel. New runners should supply recorded bytes even at zero open. Verify free/floor when applicable. Never fill a live volume to force a refusal. No rollout from this plan or a master-only land.

## Known issues

A sample describes conditions when the runner prepares a heartbeat. It reserves no space. Other tasks and maintenance can change free space between observation and admission. A queued or failed send can delay the update. The next delivered heartbeat corrects it. The heartbeat period defaults to 15 s and the panel polls every 15 s. An omitted sample removes stale evidence, so disappearance alone cannot prove recovery. The existing synchronous local volume metadata read can delay a send on a stalled mount. There is no new directory scan or path recheck. Outside writes to owned paths are [unsupported](../../project-context.md#threat-model-operator-decision-2026-11-29).

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards) and [R1–R11](../../test-performance-standards.md). The measured cohorts below are proxies. Exact green p95 for these changed selections and Windows timings remain provisional. [CARD-2440 red observations](2026-12-19-card-2440-plan.md#red-evidence) on the same class and client files took 488.76 s and 174.49 s respectively, including a 348.86 s server build and 17.91 s Vitest phase. Failed early exits do not establish green p95.

| Batch and dependencies | Measurement source and nearest-rank p95 | Expected cost per invocation |
|---|---|---|
| CP-1/2 · Server Integration. Shared contracts → runner and server → `Antiphon.Tests` | [CARD-2605](2026-12-21-card-2605-two-parent-merge-publication-plan.md#measurements-and-bounds), Dec 18–21, Debian 12, 24 CPUs, load 2.61–56.01. Build 774.51 s (301). Driver 148.49 s, paired 877.47 s, median pair 547.74 s (91 green 6–12-result rows, run `20261220-005420-72c5`, `5c6aae3a5840d11c6b3de877b9db83ac82b5050b`). Admission 60/120 s build/driver. | **10 min**. Native build 480 s, discovery 20 s, shared PostgreSQL start/readiness 15 s, migration/template 15 s, isolated clones and seed 15 s, bodies 30 s (≤1 s local and 2–5 s warm service, allow 12 s first), teardown 10 s, other driver work 15 s. No web host or AppHost. |
| CP-3/4 · Client Vitest. Catalogue type → pipeline, existing Attention kind → hint | [CARD-2601](2026-12-18-card-2601-plan.md#performance-budget), Dec 16–18, Debian 12, 24 CPUs, load 4.3–61.8. 24 green gated commands, median 91 s, p95 193 s, admission 390 s. Run `20261217-015609-d8b9` CP-6 at `0cc1296c5b20cd9cb5f18d6a4a28b0fcfeb54963`. | **3 min**. Dependencies if missing 35 s, typecheck and lint 100 s, transforms and DOM 25 s, bodies 15 s (typically <1 s each), cleanup 5 s. No container, DB, migrations, clones or server. |

Ordinary estimate **26 min** across four separate invocations, excluding admission. Two builds at distinct source states, with native incremental reuse on green. One server fixture and migrated template per assembly, private DB clones for service cases. Keep runner cases in process with private scratch files, fixed `FakeTimeProvider`, socket barriers, no sleeps or external runner. Share client installation and module setup, isolate MSW, DOM and query cache, use fixed time and query completion. Zero per-case child starts in setup, product and teardown on either OS. Allow 6–12 shared launcher, compiler, host or Node starts per row, about 4–7 s on slow Windows plus cold install work. No new process limiter, CLI contract, timing assertion or product deadline. Splitting the class or files would repeat the dominant setup.

Target about twice measured p95. CP-1/2 use 26 min build/row (one coupled override), 5 min driver target, 30 min charged and 36 min wall. CP-3/4 use 7 min charged and 20 min wall. Wall caps allow 6 and 13 min admission headroom respectively, with the existing 45 min per-acquisition ceiling. Keep existing Integration 30 s and Vitest 20 s case guards provisionally under CARD-2679/CARD-1404. TestDesign should refine with available measurements. Record red separately and collect green plus the next three comparable rc observations per OS without extra runs. Recalibrate toward twice measured p95 when the sample supports it.

Retain ignored `.antiphon/checkpoints/<run-id>/` reports, fresh TRX or verbose client logs and available phase timing. Record SHA, platform, load, category, dependencies, exact roster, waits, build, wall, per-test durations and teardown. Separate DB, filesystem, stub HTTP, process and other spans within existing case and driver bounds. Mark unavailable splits unknown and report remainder. Any selection, row, batch or run expected or observed over 30 min goes to Debug with identity and timings before repetition.

## Verification design

### Inspection

| Bodies and nearest fixtures read | Boundary and evidence |
|---|---|
| All four `C2440WorkspacePoolVisibilityTests` bodies, `Check`, `ProbeAsync`, `Registration`, `Fleet`, `Link` and `AlarmDirectory`. C0824 `FakeDisk`, C2126 heartbeat fixture, C2541 admission, replay and replacement cases | V-1, V-2, R-1. Use a recording disk throughout, including every short-lived dispatcher. A real volume made the [Windows selection](../../investigations/2026-12-21-why-missed-heartbeat-disk-floor.md) host-dependent. |
| Ledger seed, summary and replace, pool `LeaseAsync`, `RequirePoolAdmission`, `PickAsync`, `FreeFloorBytes`, `BranchCheckedOut` and `RecoverAsync`, service root, physical probe, dispatcher construction and lazy workspace | V-1, V-2, R-1. Distinguish fresh admission, committed facts and current worktree space. |
| Capacity and pool contracts, framing options, registration, heartbeat construction, writer gate, `PhoneHomeTestWebSocket`, receive loop, directory descriptor, catalogue DTO and row, pipeline projection | V-1–V-3, R-1. Check both ends of real sends and inject independent old and contradictory inputs. |
| `AttentionService.GetAsync`, `BuildWorkspaceSlotPoolItemsAsync`, `AttentionServiceFixture`, shared store warmup and `TestDbFixture` clone lifecycle | V-3, V-4, R-1. Use the existing C2440 directory injection and isolated stores. |
| Both Vitest files in full, `runner`, `emptyDto`, `servePipeline`, test setup, `renderWithProviders`, `settleQueries`, `usePipeline`, panel and Attention visual | V-5, V-6, R-2. Observe a mounted row across refresh and the actual hint lookup. |
| Cold-reset summary and C2503 true/unknown cases, HTTP guide and Incident B | D-3 review only. The CLI consumes the same boolean. The two guides need the new interpretation. |

### Delivery inventory

One changed delivery carries a replaceable observation. The runner persists directory facts in the ledger. Only a successful replace changes the published snapshot. Free space belongs to the send and has no durable history. `SendHeartbeatAsync` → production `PhoneHomeConnectionWriter` → framed socket FIFO → `PhoneHomeLiveConnection.ReceiveLoopCoreAsync` → current eligible descriptor → catalogue. The pipeline reads that catalogue. Attention reads the descriptor. The UI reads the pipeline response. There is no durable outbox, caller queue, replay obligation or session input here.

- **Eligible** · V-1/V-2 and R-1 register east from the captured request, accept and mark recovered. Match runner ID, durable `RunnerStoreId` from the registration and `GetLiveStoreId`, and accepted epoch. Track each distinct frame by request ID and send order. Forward the actual frame via `AfterSend` to the peer. Await the FIFO health barrier, then require the matching serialized catalogue row for each state. A send, enqueue, health reply or ack alone proves no receipt. With a null store, assert capacity on the frame. V-3 checks occupied and capacity with a store.
- **Busy or interrupted** · R-1 obstructs the temporary write during Retiring → Free. Read back Retiring and require the previous aggregate. Recover successfully, fail the next send with I/O and require the old recipient state. Hold an old frame in the writer, queue the real update, verify it waits with the old row still visible, release in `finally` and join both. Require the new aggregate and zero overlaps. Recreate the dispatcher from the committed file and check the new seed. V-2 separates a failed volume read on a **delivered** heartbeat from a lost send. V-1 proves recovery without a ledger write.
- **Substitutes** · The 503 registration capture prevents real dialing. The channel-backed sockets replace TCP. The actual gate and receive loop run. The write obstruction, failed send and fresh dispatcher stand in for interruption, transport loss and restart. V-3/V-4 use raw peer frames to isolate server failures. MSW supplies HTTP in V-5. No crash daemon, external runner or transcript applies. The next delivered sample replaces the previous one. Omission leaves the condition unknown.

### Proves it works now

V-1–V-4 are single Integration methods in `C2440WorkspacePoolVisibilityTests` (CP-1/2). V-5/V-6 are single Vitest results (CP-3/4). On red use independent literals and raw JSON. Check presence and the decisive boolean **before** new keys. Keep the old three-key assertions for legacy samples until S1-green. Add the R-1 byte, probe and compatibility assertions in S1-green so both existing R-1 methods stay green on CP-1. Compare exact, unordered key sets and typed values at both boundaries, including absent keys versus null. Never derive expected bytes or flags with production helpers.

**V-1 · `Disk_floor_heartbeat_recovers_without_a_ledger_write`** — runner through catalogue. Write seven open rows of 28,000,000,000 B and one of 30,172,184,504 B, including two generations of one slot, plus a closed 101 B row. Set limit 100, no host stats and total 968,012,517,376 B. Use one dispatcher, its pool, a rejecting process starter and the existing synthetic held HEAD. A fresh request at 89,638,514,688 B free must refuse with `WorkspaceSlotCodes.PoolDegraded`. Hold the seeded ledger with `FileShare.None` across both sends and both receipts.

| Only change | Expected on the socket and on east in the catalogue |
|---|---|
| First send, still low | Exact eight fields from D-1, including 8/100, 226,172,184,504 B estimated, true, `disk_floor` and 7,162,737,049 B short. Reverting the dispatcher to the cached count alone gives **false** here. |
| Set free to 96,801,251,737 B | Same count, limit, estimate and floor, **false**, free equals floor, no reason or shortfall. Check the positive sample even if the warning disappeared. Reusing the first enriched copy leaves the old free value. |

No intervening lease, ledger write, dispatcher reset, reconnect or clock advance. Require one volume read per send, separately from admission. Release the file and repeat the request. Require `BranchCheckedOut` as the next refusal at equality. This proves passage through pool admission without starting Git. V-4 and V-5 use the same 8/100 pair to check warning removal independently of this real delivery.

**V-2 · `Disk_probe_loss_preserves_the_heartbeat`** — idle runner through catalogue. Seed one open row at limit one. Supply a workspace with no pool. Use `RunConnectionAsync` for registration as in R-1, bypassing the hosted startup transition seed. Prime the receiver with `Link.ReportAsync(Pool(2, 1), ct)` and require that breach in the catalogue. Keep a valid, roomy host sample for a different mount throughout (C2126 pattern).

1. Send with `Volume` throwing `IOException`. Require capacity 2 and the unchanged host sample on the frame. The pool must be absent on both frame and recipient. The old dispatcher sends a present, healthy pool.
2. Restore just the probe on a 100 GiB volume. At 21,474,836,479 B free require floor 21,474,836,480, true, `disk_floor` and **1 B** short. At equality require the healthy sample with the same count. Check the path against the literal slash-normalized scratch root plus `/worktrees`, one call per send including the fault, zero `Measure` calls and no lazy pool.
3. Inject `OperationCanceledException` from the probe with the writer token still live. Require propagation and no additional frame.

**V-3 · `Catalogue_and_pipeline_follow_the_live_epoch`** — server services. On the live east link inject D-1 numeric inputs with false, `quarantine_count` and a 1 B shortfall. The first catalogue flag must be true. The old count getter returns false. Require D-1 exactly on both serialized rows. Send equality on that epoch with contradictory true, `disk_floor` and stale deficit. Require the six healthy fields on both. Keep `AssertRowsAsync` checks for availability, dispatch eligibility, accepting work, no drain or staleness, capacity 2 and occupied 0. No sample on desktop or west. Compare the pool subobjects, excluding independent row timestamps and load.

**V-4 · `Attention_tracks_each_current_breach`** — server feed. Insert the disk episode after west's omission leaves zero warnings and before west reports again. Send east the incident then equality as in V-3. Read `GetAsync` at Warning after each barrier. Assert one pool item before selecting its key. The count-only getter yields zero. Check `workspace-slot-pool-degraded:east`, kind 68, Warning, runner, count 8 and limit 100, blocked leases, disk cause and 7,162,737,049 B deficit in the headline, evidence `workspace_slot_pool_degraded`, null start and no actions. Require zero pool items and no kind count at equality. Use a dedicated disk assertion so the old helper's west-first ordering cannot select the wrong runner.

**V-5 · `PipelineStagesPanel` / `C2679 shows and clears the disk floor warning`** — DOM. Serve `emptyDto()` with one `pool-east` and D-1 in a variable with literal reason. Require the empty message and the same runner's row with “below disk floor”, blocked leases, 8 open, limit 100 and individually labelled free, floor, shortfall and estimated quarantine bytes with units. Normalize grouping separators only. The old generic warning lacks the cause. Replace the MSW response first with the same breach lacking the estimate (R-2), then a fresh healthy object at equality. On each change refetch `agentTaskKeys.pipeline()`, await `settleQueries` and read the DOM again without remounting. At equality require the runner and counts still visible and no degraded, blocked, below-floor or deficit text/value. Dropping the row cannot pass.

**V-6 · `attentionVisuals` / `C2440 draws a workspace pool warning`** — Node. Extend the real `visualOf('WorkspaceSlotPoolDegraded')` lookup. Keep warning color, pool label and quarantine wording. Require a disk floor or low free-space explanation as an alternative cause. Restoring the count-only hint fails that assertion.

### Guards the regression

**R-1 · `Heartbeat_reports_committed_directories` and `Registration_hides_the_previous_pool_before_reconnect`**, plus the retained V-3/V-4 cases. In the first method use the dispatcher pool for all admissions.

- Give the two open generations 11 and 17 B and the closed row 101 B. Disabled and unreadable seeds omit the pool. A missing file gives known 0/1 false with zero estimated bytes. At 2/1 require 28 B and `quarantine_count`, even with a failing probe. Both count breach and zero open must skip volume and omit free, floor and shortfall. Keep aggregate-only keys and the private-path exclusion.
- Stage durable 1/1 while the cache still says 2/1. Require low-disk refusal, then held-branch refusal with ample space, then propagation of a probe I/O error on admission. Restore ample space before recovery. After the failed write still expect 2/1 and 28 B. Only after successful delivery expect 1/1 false, 17 B and both volume inputs. Keep generation-7 exact replay despite durable 2/1 and refusal of a fresh preparation.
- In a separate scratch ledger call `ObservePool` with limit one, then write two open estimates of `long.MaxValue` and 1. Verify successful readback, a count breach and omission of the estimate on the published summary.

Preserve V-3's wrong epoch, omission, replacement, ineligible, restored, expired (+61 s) and closed cases. A replacement registration hides the previous pool in both views and clears Attention even if the old socket reports again. Keep V-4's two-runner count breaches, repeated reads, Error floor with unchanged census, failing neighbour, no desktop reads, no extra RPC, omission and expiry.

| Compatibility direction | Decisive control |
|---|---|
| Old server receiving a new runner | Decode the actual V-1 low and recovered payloads and R-1 count breach with a test-local copy of the prior reader. Use web defaults, capacity and nullable pool, the old two-count constructor and **getter** `OpenQuarantines > MaxQuarantinedDirectories`. Require capacity 2, 8/100 **false** twice despite the initial wire true, and 2/1 true. Keep the older capacity-only reader too. A reader with a writable flag would mask the downgrade. |
| New server receiving an old runner | Use V-3's raw three-key `Pool` frames. Require 5/4 true with derived `quarantine_count`, 4/4 and 0/0 false without reason, and no byte fields in any of them on either view. A capacity-only frame removes a prior observation. No inferred disk recovery. V-4 retains count-only alerts. |
| New runner and server | V-1/V-2 exercise the full changed path. V-3 independently challenges the computed properties. Protocol v1 and registration stay unchanged. The compatibility seam is JSON, so no historical binary pair or old/old run is needed. |

**R-2 · `C2440 shows pool counts and warns only for the degraded runner` and `C2440 keeps the pool warning visible in an empty pipeline`**. Preserve count-only warning text, the healthy row, missing legacy row, empty state and 1-of-6 strip. Reject invented disk figures on count-only rows. In V-5 also refresh with just the estimate omitted on the breach and require the shortfall without an invented zero estimate. Keep this inside the same case. The previous panel reads only counts and the boolean, covered by the unchanged wire names and values.

### Guard inventory

| Guard | Safety or delivery invariant | Control |
|---|---|---|
| G-1 | D-2 Fresh ledger governs admission even when the published count differs | PC-1 |
| G-2 | D-2 Exact replay precedes refusal | PC-2 |
| G-3 | D-2 Low disk alone blocks a new preparation with the existing code | PC-3 |
| G-4 | D-2 Admission propagates volume errors | PC-4 |
| G-5 | D-1 Strict count boundary works without volume inputs from an old runner | PC-5 |
| G-6 | D-2 Count breach wins without consulting disk | PC-6 |
| G-7 | D-2 Zero open needs no disk observation | PC-7 |
| G-8 | D-2 Sum open generations only | PC-8 |
| G-9 | D-2 An unrepresentable estimate leaves the committed verdict usable | PC-9 |
| G-10 | D-2 Failed writes cannot publish replacement facts | PC-10 |
| G-11 | D-2 Successful replacement refreshes the estimated bytes with the count | PC-11 |
| G-12 | D-2 The waiting heartbeat reaches the recipient after writer release | PC-12 |
| G-13 | D-2 Transport failure remains visible to the sender | PC-13 |
| G-14 | D-2 Probe loss omits only the observation | PC-14 |
| G-15 | D-2 Cancellation escapes the observation fallback | PC-15 |
| G-16 | D-2 An idle runner samples the worktree volume | PC-16 |
| G-17 | D-2 The 20 GiB minimum applies on small volumes | PC-17 |
| G-18 | D-2 The larger percentage floor uses integer bytes | PC-18 |
| G-19 | D-2 The second send samples current space without another commit | PC-19 |
| G-20 | D-1 Equality clears a disk breach | PC-20 |
| G-21 | D-1 New frames retain the inputs used by the old count reader | PC-21 |
| G-22 | D-1 The new reader derives the verdict from inputs | PC-22 |
| G-23 | D-1 A delivered healthy sample supersedes the breach in the same epoch | PC-23 |
| G-24 | D-1 A delivered omission clears stale evidence | PC-24 |
| G-25 | D-1 The pipeline carries the catalogue's whole observation | PC-25 |
| G-26 | D-3 A disk warning leaves dispatch eligibility unchanged | PC-26 |
| G-27 | D-3 The keyed warning explains the actual deficit | PC-27 |
| G-28 | D-3 The feed clears the warning at recovery even with open rows | PC-28 |
| G-29 | D-3 The panel identifies the disk refusal in an empty pipeline | PC-29 |
| G-30 | D-3 A healthy refresh clears the blocked indication | PC-30 |
| G-31 | D-3 The hint covers both causes | PC-31 |
| G-32 | D-3 An unknown estimate stays unknown | PC-32 |

### Positive controls

**guards=32, mapped=32, missing=0, duplicate PC maps=0.** One variant A per recipe, all `higher-tier-required` (`binding-missing`), **binding required after Code**. Code runs ordinary V/R. Review checks the diff, reachability and receipts before land. Post-land SourceLanding Mutation runs every PC and audits for gaps. Bind unique compiling edits against verified L, file and output identities, exact assertion sites, commands and restore bytes under the [mechanical contract](../../mechanical-pc-contract.md). Do not edit a test to induce red.

| Case | Exact single result per phase |
|---|---|
| R-1a | `/*/*/C2440WorkspacePoolVisibilityTests/Heartbeat_reports_committed_directories` |
| V-1 | `/*/*/C2440WorkspacePoolVisibilityTests/Disk_floor_heartbeat_recovers_without_a_ledger_write` |
| V-2 | `/*/*/C2440WorkspacePoolVisibilityTests/Disk_probe_loss_preserves_the_heartbeat` |
| V-3 | `/*/*/C2440WorkspacePoolVisibilityTests/Catalogue_and_pipeline_follow_the_live_epoch` |
| V-4 | `/*/*/C2440WorkspacePoolVisibilityTests/Attention_tracks_each_current_breach` |
| V-5 | `src/features/orchestrator/PipelineStagesPanel.test.tsx -t '^PipelineStagesPanel C2679 shows and clears the disk floor warning$' --reporter=verbose` |
| V-6 | `src/features/attention/attentionVisuals.test.ts -t '^attentionVisuals C2440 draws a workspace pool warning$' --reporter=verbose` |

Use the [method-only checkpoint driver](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451) for `tests/Antiphon.Tests`, Min 1. Use a gated `scripts/antiphon test-client` command with only the indicated file and title for Vitest. Retain higher-tier execution until a command oracle is bound. For V-3/V-4 bind a custody-compatible isolated PostgreSQL fixture. Ordinary server2 Docker access does not extend to SourceLanding. A missing prerequisite leaves the PC outstanding. Allow only local inherited children with snapshot access.

For each variant force a fresh green baseline, break and rebuild for the named red, restore exact bytes even on failure, rebuild and require green. Expect exit 0/1/0, one selected result each, passed 1/0/1, failed 0/1/0, no selected skips or extra failures. Check fresh TRX or verbose Vitest and both gates. Discovery, build, fixture and timeout failures earn no credit. Keep per-attempt phase evidence, output provenance and restoration records outside the snapshot. Never commit there.

| Recipe | Case | Production defect and how the case reaches it | First decisive red, expected → mutant |
|---|---|---|---|
| PC-1 | R-1a | Prefer `LastCommittedSummary` in admission. After staging 1/1 the cached 2/1 still refuses even when the disk becomes roomy. | Held branch → pool refusal. |
| PC-2 | R-1a | Move entry admission before replay. The final matching IDs and existing directory coexist with durable 2/1. | Generation 7 → pool refusal. |
| PC-3 | V-1 | Return on the disk-only branch of `RequirePoolAdmission`. The held HEAD is ready before the first lease. | Pool refusal → held branch. |
| PC-4 | R-1a | Catch volume I/O in admission and allow passage. Arm only at 1/1 after the two controlled refusals. | Probe I/O exception → held branch. |
| PC-5 | V-3 | Change the count comparison to ≥. The legacy 4/4 frame has neither byte input. | Catalogue degraded false → true. |
| PC-6 | R-1a | Remove the count fast return from the volume helper. Arm an unreadable probe at 2/1 and check the call delta before shape. | First enabled send, 0 → 1 call. |
| PC-7 | R-1a | Remove the zero-open return. The last `ProbeAsync` uses an enabled empty root with a working probe. | Empty send, 0 → 1 call. |
| PC-8 | R-1a | Include closed bytes in the accumulator while retaining the open predicate for count. Both open generations still count. | First estimate 28 → 129. |
| PC-9 | R-1a | Saturate a positive overflow at `long.MaxValue`. Only the separate observed write exceeds the range. | Published estimate key absent → present. |
| PC-10 | R-1a | Publish before creating the temporary file. The obstructed write still throws and leaves Retiring durable. | First post-fault catalogue count 2 → 1. |
| PC-11 | R-1a | On successful publication copy the old estimate into the new summary. The recovered count changes to one. | Delivered estimate 17 → 28. |
| PC-12 | R-1a | In the writer remember a heartbeat arriving at a busy gate and discard it only after acquiring the gate. The old frame still sends. | Post-join catalogue count 1 → 2. |
| PC-13 | R-1a | Swallow only heartbeat write I/O in the writer. Arm the single send failure after recovery. | Expected IOException → normal return. |
| PC-14 | V-2 | Return cached counts in the heartbeat I/O catch. No count breach masks the injected failure. | First frame pool absent → present. |
| PC-15 | V-2 | Include cancellation in that catch. Trigger it after the three ordinary sends with an uncancelled writer. | Expected cancellation → normal return. |
| PC-16 | V-2 | Pass allowed root alone to the heartbeat probe. Record the path before the probe throws. | First path ends in `/worktrees` → parent only. |
| PC-17 | V-2 | Use only total divided by ten. After the fault, 20 GiB minus one byte exceeds 10 GiB. | First restored frame degraded true → false. |
| PC-18 | V-1 | Round the percentage up using `(total + 9) / 10`. The incident total has remainder six and both floors still refuse. | First floor 96,801,251,737 → 96,801,251,738 B. |
| PC-19 | V-1 | Memoize the first enriched result in a dispatcher field. No further ledger write or replacement dispatcher can invalidate it. | Second frame free 96,801,251,737 → 89,638,514,688 B. |
| PC-20 | V-1 | Use ≤ for the disk comparison. The first frame is unchanged and the second has fresh equal operands. | Second frame degraded false → true. |
| PC-21 | R-1a | Rename the serialized maximum to `limit` on the shared record. Decode the first 2/1 payload with the old reader before checking its keys. | Legacy maximum 1 → 0. |
| PC-22 | V-3 | Give the getter a nullable backing override populated by a JSON init setter. Only the raw incident frame supplies a false override for low disk. | First disk catalogue flag true → false. |
| PC-23 | V-1 | Retain a previous degraded live sample on a non-null healthy update. Verify the fresh second wire frame first. | Second catalogue free 96,801,251,737 → 89,638,514,688 B. |
| PC-24 | V-2 | Skip live assignment for an omitted pool. The primed breach was visible before the I/O fault and the new frame itself omits the field. | Catalogue pool absent → present. |
| PC-25 | V-3 | In the pipeline row copy clear only a disk-breached pool. The independent catalogue still passes. | East pipeline pool present → absent. |
| PC-26 | V-3 | In the catalogue row set dispatch eligibility false on disk breach. The link is current, recovered and undrained. | East dispatch eligible true → false. |
| PC-27 | V-4 | Use the count-only headline for a disk warning. Keep its key and evidence. Both old count warnings already cleared. | Disk cause and 7,162,737,049 B in headline → missing. |
| PC-28 | V-4 | Admit a warning also for a non-degraded sample with a floor reading. Legacy healthy frames lack that reading. | Pool items at equality 0 → 1. |
| PC-29 | V-5 | Replace the disk cause text with a generic pool warning, keeping the numeric rendering. | Empty pipeline east row loses “below disk floor”. |
| PC-30 | V-5 | Mark a row blocked whenever it has a floor reading. That field remains after recovery. | Refreshed blocked text absent → present. |
| PC-31 | V-6 | Restore the old count-only hint for this kind. Label, color and quarantine check still pass. | Disk explanation present → absent. |
| PC-32 | V-5 | Render `quarantinedBytes ?? 0` even when the estimate is absent. Refresh the breach without that member. | Estimated zero absent → shown. |

For deterministic failure sites, check the named call deltas in R-1a before the shape, then old-reader values, then open count before the verdict. On V-1 compare floor before shortfall and second free before the healthy verdict or call delta. On V-2 verify the primed row, then frame omission, recipient omission and path.

### Out of scope

Keep the existing registration, eligibility fences, scheduler, cold-reset CLI and slot policy. Their unchanged controls stay in R-1 or rc. Review the two admission sites, reservation lock, logs and refusal code, and the absence of new locks, ledger reads, scans or Git in heartbeat preparation. A supported retry can open another quarantine before reservation. A later heartbeat can see different free space. Neither calls for repeating path checks. Rechecking owned paths for outside writers is unsupported complexity under CARD-2590. No direct-mode, live disk exhaustion, browser, rollout or release qualification claim.

### Existing tests affected

The [impact inventory](#existing-tests-affected) still applies. The additive public pool DTO and client API implicate `ContractSnapshotTests`. Planned paths also select `C0824WorkspaceSlotCustodyTests`, `C1729LayeringGuardTests`, `TestLaneCategoryGuardTests` and `TestFixtureCleanupGuardTests`. Retain the derived Windows obligation and the C2541/C2503 references above for rc. No migration, route change, operation label, remote script function or statement-budget change. Only C2440 and the two client files enter ordinary scope.

### Cost

**Code ordinary V/R floor = 74 min** (30 + 30 + 7 + 7). The [performance budget](#performance-budget) estimates **26 min typical** including two 8 min builds, two 2 min fixture/driver phases and two 3 min gated client runs. The table reserves twice comparable p95 rounded up. [91 Linux build/driver pairs](2026-12-21-card-2605-two-parent-merge-publication-plan.md#measurements-and-bounds) give 877.47 s → 30 min. Build and driver targets are 26 and 5 min from 774.51 and 148.49 s. The row flag couples their limits, with 30 min charged overall. [24 gated client runs](2026-12-18-card-2601-plan.md#performance-budget) give 193 s → 7 min. [C2440 red timings](2026-12-19-card-2440-plan.md#red-evidence) were 379/1,330/2,599 ms for the three partial server bodies and 516/118/20 ms for the three client failures. Preserve those as red observations only.

**Mutation floor = 1,076 min.** Use the exact filters above, one result per invocation. [43 single-result Linux pairs](2026-12-21-card-2605-two-parent-merge-publication-plan.md#cost) had median 700.29 s and p95 936.44 s. Estimate 12 min per forced server phase including build, fixture and method. Keep 3 min per client phase since the gates still run. Allow 1 min per variant for restoration and identity checks.

| Filters | Variants | Baseline | Mutant | Restore | Green | Minutes |
|---|---:|---:|---:|---:|---:|---:|
| R-1a and V-1–V-4, PC-1–28 | 28 | 336 | 336 | 28 | 336 | 1,036 |
| V-5 and V-6, PC-29–32 | 4 | 12 | 12 | 4 | 12 | 40 |

**Combined floor = 1,150 min.** Excludes authoring, launcher bootstrap, admission, binding, discovery outside drivers, reporting and retries. The 96 phase invocations are separate. Do not schedule a combined battery. Any forecast or actual selection, row, batch or run over 30 min goes to Debug with roster, SHA, run, host/load and phase evidence before repetition.

**R10 and R11**

- **1–4.** Every case starts 0/0/0 children in setup/product/teardown, including helper descendants. That adds 0 s on Linux and at 0.6 s/start on slow Windows. Allow the shared 6–12 launcher, build, host or Node starts per row (about 4–7 s on Windows) plus cold installation as needed. Three service methods each use a private clone from one assembly PostgreSQL template. The other three need only private scratch state. Construct the nine-row incident directly. One open row suffices for the small-volume branch. Two open generations, one closed row and one Retiring intent suffice for publication. No real data volume or history replay.
- **5–8.** Use `FakeTimeProvider`, the writer hold, FIFO barrier, fixed `Date.now` and query completion. The rejecting starter, disk probe, stub HTTP and sockets exercise decisions without CLI contracts or elapsed-time assertions. Share one immutable ledger summary per successful publication. The count and sum are one linear pass. Each relevant send needs one fresh volume result. Doubling the ledger must not introduce a per-record directory walk or a scan per send. The existing catalogue and alert traversals stay linear in runners.
- **9–12.** Methods may overlap with private fleets, clocks, paths and clones. Serialize transitions on each link and keep MSW handlers, DOM and query cache isolated per case. Use existing clone limits. No process limiter change. One potentially cold native build and one incremental build at different SHAs, no Unit shards. Combine the two client files behind each pair of gates. No further build or gate can be shared across red and green, so **0 additional minutes saved** against the four-row outline. Splitting by test would duplicate setup.

No missing ordinary seam. Exact green method, forced rebuild and Windows timings remain provisional. Keep the existing 30 s Integration and 20 s Vitest hang guards and the bounded green plus three comparable rc observations per OS under CARD-2679/CARD-1404. Use the phase inventory above and record total, waits, wall, build, fixture, clones, body, cleanup, external-call timings and remainder by source, host and method. The registration timeout, linked cancellation, existing DB command bounds and driver deadlines remain in effect. Synchronous filesystem work has no separate call deadline. Mark missing spans unknown under CARD-1514. Do not widen budgets or add calibration runs.

### Round-one repair after Review 8b04e336

Keep the four selections and budgets below. The table records the original slices.
The repair uses distinct build names and raises the server minimum to 12 for the six
added methods in `C2440WorkspacePoolVisibilityTests`. Five should fail on Linux before
repair, with the mounted-directory case already passing there. Expect 12 passes after
repair. Both client rows now exercise unchanged views and should each pass 50 cases.

| Finding | Additional receipt | Required outcome |
|---|---|---|
| B-1 | `Held_probe_allows_heartbeat_shutdown_and_reconnect` | Hold an off-thread read. Advance one fake second. A real frame clears the prior warning, the connection joins and the replacement sends without another read. Only then release the worker. |
| B-2 | `Heartbeat_uses_the_mounted_volume_and_rejects_a_missing_directory` | Use the dispatcher's production probe on a local directory and a link to another volume of distinct size. Require the target total, the delivered floor and omission after unlink. Run the same case separately on Windows with two distinct fixed volumes. Linux uses `/dev/shm` and earns only Linux credit. |
| B-3 | `Invalid_volume_readings_leave_the_pool_unknown`, `Invalid_wire_bytes_cannot_invent_a_deficit`, `Negative_estimate_cannot_cancel_open_bytes` | Reject impossible volume readings, discard partial or negative wire operands, retain valid count breaches and the maximum representable deficit, and omit an aggregate contaminated by a negative estimate. |
| B-4 | `Enrichment_yields_to_the_legacy_frame_budget` | At the exact old frame size, deliver all prior fields with count-only semantics for both causes. One byte less still fails. Propagate send errors. |

The one-second observation budget supersedes the stalled-mount limitation above.
No connection waits for a late result. A permanently stalled call occupies one worker
until process exit. Admission retains the original synchronous probe and drive semantics.
The added cases start no processes, create no database clones and use private state.
The [repair recipes](../mutations/CARD-2679/pool-heartbeat.md) update the affected
sites and add eight pending variants. Use the same method-only three-phase budget as
PC-1 through PC-28, 37 minutes per variant split across individual phases. The two
Windows controls need native custody and provisional timings under CARD-1404.

### Round-two repair after Review 32f092e4

Keep the four filters and budgets below with unique build labels per repair.
CP-1 now expects 12 passes and the four failures below. CP-2 requires all 16.
CP-3 and CP-4 each retain the 50 passing client results. No new process or
shared fixture is needed. Use the existing controlled clock and socket barriers.

| Finding | Method in C2440WorkspacePoolVisibilityTests | Required outcome |
|---|---|---|
| B-1 | `Held_second_probe_leaves_time_for_heartbeat_delivery` | Activate both watchdogs at two seconds. Require the initial sample, wait one second, then hold the next probe. Receive and acknowledge the omission while the connection remains open and the worker remains held. |
| B-1 | `No_deadline_slack_skips_the_optional_volume_read` | With the runner period as long as the advertised deadline, deliver the initial frame without starting the read. |
| B-4 | `Registration_limits_heartbeat_to_the_smaller_peer_budget` | Use the ticket's receive limit and the smaller of the two caps. Exercise the exact original and enriched sizes for both causes. One byte below the original must fail on send and on independent receive. |
| B-4 | `Unadvertised_receive_limit_keeps_the_count_only_wire` | A response missing the limit cannot establish room for any extension. Skip the probe and preserve the original three keys for count breach, positive open and empty. |

The runner reserves 500 ms for delivery out of the interval after its own
cadence. A late wake or outstanding acknowledgement can further reduce the
one-second maximum. The limit is optional in registration JSON. The server
advertises the same limit that the ticket supplies to the receive loop.
Roll out the server and matching client first, then the runner. Either mixed
order retains count-only compatibility.

B-2 retains `Heartbeat_uses_the_mounted_volume_and_rejects_a_missing_directory`.
On each OS require a delivered observation via an owned local directory link,
omission with its target missing, recovery on recreation and omission after
unlink. Linux also requires the distinct capacity of `/dev/shm`. Windows uses
a junction. On a single-volume host record the distinct-capacity comparison as
outstanding in test output. A second fixed volume of different size remains
necessary for that evidence and PC-35. The [mutation candidate](../mutations/CARD-2679/pool-heartbeat.md)
adds the round-two variants at the same 37 minutes per variant across separate phases.

### Checkpoints

Portable **Any** lane. The closed roster is one exact Integration class (four existing methods plus two new), one panel file (12 + 1) and one visual file (31 + 6 parameter rows). Run only the row for each pushed, clean slice. Use `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-23-card-2679-pool-heartbeat-disk-floor-plan.md --rows CP-n --expected-source-sha "$(git rev-parse HEAD)" --max-wait 570s` with the flags below. The importer derives 90/21 min row timeouts, including two server advisories. The total formula `max(30, 2 × sum + 10)` gives 158 min for the unused union and 70/30 min for one server/client row. The explicit override reasons limit charged execution to the measured budgets.

- CP-1/2 use `--row-timeout 26m --total-timeout 30m --hard-wall-timeout 36m --total-timeout-override-reason "CARD-2679 one server row near twice paired p95"`.
- CP-3/4 use `--row-timeout 7m --total-timeout 7m --hard-wall-timeout 20m --total-timeout-override-reason "CARD-2679 one client command near twice measured p95"`.

TestDesign validated this table with `scripts/antiphon checkpoints import --plan docs/superpowers/plans/2026-12-23-card-2679-pool-heartbeat-disk-floor-plan.md`. All four rows imported with two distinct build labels, Min 6 on each class row and two command rows. The only warnings were the 90 min defaults above. Import validates the manifest. Code must establish discovery and outcomes.

The checkpoint runner acquires slots. Wait through exit 75 with `scripts/antiphon checkpoints wait <run-id> --max-wait 570s`. Freeze source until completion. Exit 4 is unrun. Keep original CHECKPOINT lines, counts, failure sites, source and build provenance for each SHA. Keep fresh `rows/CP-n/run.trx` per TUnit row and separate verbose logs per command row. Both client gates must pass before Vitest. No skips or unrelated failures. Only the listed assertions count as intended red. Verify actual discovery against this roster.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | tests/Antiphon.Tests -> bin-c2679-pool-red/ | pool-red | `/*/Antiphon.Tests.Application/C2440WorkspacePoolVisibilityTests/*` | V-1, V-2, V-3, V-4, R-1 | Only V-1 through V-4 fail, 2 passed, 0 skipped | 6 | 30 |
| CP-2 | S1-green | tests/Antiphon.Tests -> bin-c2679-pool-green/ | pool-green | `/*/Antiphon.Tests.Application/C2440WorkspacePoolVisibilityTests/*` | V-1, V-2, V-3, V-4, R-1 | 6 passed, 0 failed or skipped | 6 | 30 |
| CP-3 | S2-red | n/a | views-red | `scripts/antiphon test-client src/features/orchestrator/PipelineStagesPanel.test.tsx src/features/attention/attentionVisuals.test.ts --reporter=verbose` | V-5, V-6, R-2 | 48 passed, only V-5 and V-6 failed, 0 skipped | n/a | 7 |
| CP-4 | S2-green | n/a | views-green | `scripts/antiphon test-client src/features/orchestrator/PipelineStagesPanel.test.tsx src/features/attention/attentionVisuals.test.ts --reporter=verbose` | V-5, V-6, R-2 | 50 passed, 0 failed or skipped | n/a | 7 |
