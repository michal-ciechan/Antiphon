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

## Checkpoint outline for TestDesign

Use the portable **Any** lane for all rows. Runner defaults and catalogue checked. No host or OS pin. One matching C2440 class, one exact path per client file. Four existing Integration results plus two new ones. The panel has 12 cases plus one new case. Attention has 31 plain cases and six parameter rows. No suffix collisions. TestDesign should retain one table when appending its verification design.

### Checkpoints

Select only the row for each committed slice. Run `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-23-card-2679-pool-heartbeat-disk-floor-plan.md --rows CP-n --expected-source-sha "$(git rev-parse HEAD)" --max-wait 570s` with the following flags for that row. The runner otherwise derives 30/15 min row defaults and a 30 min single-row total. The unused whole-table derived total is 62 min.

- CP-1/2 use `--row-timeout 26m --total-timeout 30m --hard-wall-timeout 36m --total-timeout-override-reason "CARD-2679 one server row near twice paired p95"`.
- CP-3/4 use `--row-timeout 7m --total-timeout 7m --hard-wall-timeout 20m --total-timeout-override-reason "CARD-2679 one client command near twice measured p95"`.

The checkpoint runner acquires slots. Wait through exit 75 with `scripts/antiphon checkpoints wait <run-id> --max-wait 570s`. Freeze source until completion. Exit 4 is unrun. Keep original CHECKPOINT lines, counts, failure sites, source and build provenance for each SHA. Both client gates must pass before Vitest. No skips or unrelated failures.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | tests/Antiphon.Tests -> bin-c2679-pool-red/ | pool-red | `/*/Antiphon.Tests.Application/C2440WorkspacePoolVisibilityTests/*` | V-1, V-2, V-3, V-4, R-1 | 4 intended failures, 2 passed | 6 | 10 |
| CP-2 | S1-green | tests/Antiphon.Tests -> bin-c2679-pool-green/ | pool-green | `/*/Antiphon.Tests.Application/C2440WorkspacePoolVisibilityTests/*` | V-1, V-2, V-3, V-4, R-1 | 6 passed, 0 failed | 6 | 10 |
| CP-3 | S2-red | n/a | views-red | `scripts/antiphon test-client src/features/orchestrator/PipelineStagesPanel.test.tsx src/features/attention/attentionVisuals.test.ts --reporter=verbose` | V-5, V-6, R-2 | 48 passed, only V-5 and V-6 failed | n/a | 3 |
| CP-4 | S2-green | n/a | views-green | `scripts/antiphon test-client src/features/orchestrator/PipelineStagesPanel.test.tsx src/features/attention/attentionVisuals.test.ts --reporter=verbose` | V-5, V-6, R-2 | 50 passed, 0 failed | n/a | 3 |
