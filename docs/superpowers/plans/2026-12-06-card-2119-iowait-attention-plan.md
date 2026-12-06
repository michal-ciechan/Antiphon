# CARD-2119 sustained iowait attention

## Problem and evidence

At 19:47 UTC on 2026-11-27, server2 recorded 39-44% iowait, load 81-96 on 24 cores, and 20-22 blocked processes. The card records five 15-second health timeouts between 18:30 and 19:47. Build, checkout and container traffic shared the LVM root device with production Postgres. Satisfy item 5 of the public card description: raise an Attention item when iowait stays above 25% for five minutes. The incident numbers come from the card and Investigate task `dc786ca0`. The incident measurement alone does not establish five uninterrupted minutes above the threshold.

On 2026-12-06, the runner's existing `GET /host-stats/history?limit=1` returned a host-scoped iowait sample at 08:18:43 UTC for physical host `server2`, binding revision 1, with a five-second interval and 0% iowait. The server's `GET /api/hosts/server2/load` at 08:17:30 returned a null current sample and zero coverage. Its raw history GET at 08:17:18 returned `binding-unknown`. This reproduces the server-side symptom from the [CARD-1893 binding investigation](../../investigations/2026-11-16-card-1893-binding-and-broker.md). The response establishes that the server could not resolve exactly one current binding. It does not establish whether the ingest cursor moved or whether unbound rows were committed.

Source base: `acc6d847bc9fb795b4782db5bb3e72252ea043e4`.

## Ground truth

| Card or slice assumption | What the base code does | Consequence |
|---|---|---|
| The Linux metric already exists. | [LinuxHostStatsProbe](../../../src/Antiphon.SessionRunner/LinuxHostStatsProbe.cs) computes the iowait jiffy delta divided by total jiffy delta. First observation and invalid deltas can be null. Host CPU busy excludes iowait. | Consume the nullable percentage with its original timestamp. |
| Host-load and host-stats samples can supply the metric. | [HostLoadProjection](../../../src/Antiphon.SessionRunner/HostLoadProjection.cs) carries it into `HostLoadSample`. [HostLoadMetrics](../../../server/Application/Services/HostLoadMetrics.cs) records it as `ioWaitPercent`. The live DTO used by [HostStatsPollService](../../../server/Application/Services/HostStatsPollService.cs) has no iowait field. | Use the existing history ingest path. |
| Receiving history gives fresh, independent samples per host. | [HostLoadIngestPump](../../../server/Infrastructure/HostLoad/HostLoadIngestPump.cs) polls and serially consumes bounded pages. [HostLoadIngestService](../../../server/Infrastructure/HostLoad/HostLoadIngestService.cs) commits raw samples, durable source identities and the cursor together. A page can contain backlog or several boot IDs. Only matching, sole primary bindings mark rows primary. | Evaluate newly committed primary samples with explicit age, identity and continuity checks. |
| The current and aggregate consumers can supply an alert window. | [HostLoadHistoryService](../../../server/Infrastructure/HostLoad/HostLoadHistoryService.cs) first resolves a current binding. It computes CPU command/dispatch advice and exposes raw and aggregate history. Hourly rollups and task-window histograms do not establish an uninterrupted iowait streak. | Use raw observations already available on ingest. Keep history, rollup and Attention reads independent. |
| An existing Attention condition can be reused. | [AttentionService.Alarms](../../../server/Application/Services/AttentionService.Alarms.cs) projects workspace disk pressure and runner availability into the Attention feed. [CARD-2130 queue-stall code](../../../server/Application/Services/AgentTaskDispatcher.Admission.cs) raises a warning through the alert service, with a durable queue-entry anchor. That path has task/revision semantics. | Add a condition beside the disk row using the same feed and summary. Carry forward the stable episode identity idea from queue stall. |
| The existing tables hold all state required to keep an episode through a server restart. | History stores observations and cursors, with raw retention capped at seven days. There is no iowait episode record. CARD-2290's disk-alert design made the first crossing durable in a dedicated state table. | This slice uses a process-local episode. A durable latch and first-high identity would require dedicated persisted state and a separate migration slice. |

## Decisions

- D-1. Apply the card's strict `>25%` threshold for five minutes. Require at least 61 distinct consecutive observations spanning at least 300 seconds between the first and last sample timestamps. At the nominal cadence the endpoints are inclusive. A rolling mean can hide low readings, and a count alone can qualify a burst. Use the original sample time for both duration and freshness.
- D-2. Evaluate after the existing history transaction commits. Use only newly inserted rows with a matching primary binding. For Attention, that same binding must be the sole primary for its physical host across epochs both as of the sample timestamp and as of publication. An overlap at the sample timestamp remains ambiguous even after the competing binding expires. Only `MetricScope == "host"` supplies a numeric reading. Other authoritative observations reach the state as unknown. Key state by authoritative physical host key so runner aliases or new boot IDs share the same host episode. Add `HostLoadHistory:IoWaitAttentionHosts` as an opt-in list of physical host keys, empty by default. Enable only the measured production host at first. An unbound desktop, an unsupported Windows sample, an unbound or nonprimary temp collector, and absent history all provide no qualifying evidence. An explicitly configured second physical host gets independent state.
- D-3. Use a synchronous in-memory handoff from `HostLoadIngestService` after commit to a singleton `HostIoWaitAttentionState`. Feed each bounded page in sample-time order, with source identities as a deterministic tie-breaker. Keep constant state per allow-listed host and expose a thread-safe snapshot to the Attention service. A failed commit publishes nothing. The existing serial consumer orders production pages, with duplicate and older observations harmless even on replays. No second history scan, SQL statement, runner RPC or sample loop is needed. A fresh point dropped by a server crash between commit and projection becomes a gap.
- D-4. Use a 30-second freshness budget and at most 10 seconds between consecutive samples. Within a collector stream require a strictly increasing timestamp and consecutive sequence. Treat a change of runner, spool, boot, binding revision or source epoch as a continuity break. The first usable fresh sample after a break may start a new streak. Ignore duplicates and older timestamps without replacing newer evidence. Stale, future, missing, null, non-finite and out-of-range readings never advance either streak. A newly observed unknown or source gap breaks the streak. Age without samples breaks the streak before further progression. Reject observations sampled before the evaluator's server-process start even if their cursor arrives later. This prevents historical catch-up from creating or recovering a condition.
- D-5. Clear only on `<=15%` for at least 60 seconds across at least 13 qualifying observations with the same continuity rules. Values in the dead band cancel the recovery streak. A data gap, disconnect or runner restart preserves any active row and its anchor. After 30 seconds without a valid sample, or immediately when the next observation is unknown, mark the row's current value unknown and show the last valid sample and its time. Recovery starts from fresh evidence, including after a newly authoritative collector takes over.
- D-6. On raise, freeze the first high sample's durable identity `(RunnerStoreId, BootId, Sequence)` and use it with physical host key for the feed `ConditionKey`. Use the input timestamp as `SinceUtc`. Additional high readings, feed refreshes and runner restarts keep the same key. After a real clear, a later episode has a different first-high identity. A server restart removes the in-memory projection as a process reset, with no recovery event. Ignore replay and require a fresh full window from the new process before showing one row again. An outage spanning that restart can requalify under a new key. A rolling restart query would move the anchor on long or gapped episodes. Skip persistence for this slice rather than assign that sliding key or write alarm state into ingest cursors. Document the reset explicitly for operators.
- D-7. Project one `Warning` of new additive kind `HostIoWaitSustained` per open episode beside `WorkspaceDiskLow`. Allocate the next unused enum ordinal at implementation. The existing client generic visual fallback renders the row, headline, evidence and stable key, so the first slice needs no client edits. Example title is "server2 sustained I/O wait". The headline reads "40.0% iowait, above 25% for at least 5 minutes, since 2026-12-06 08:20:00 UTC" when currently high. When recovering, give the current reading and say the episode awaits 60 seconds at or below 15%. When stale, say "Current iowait unknown" and label the last known percent and timestamp. Use invariant numeric and UTC formatting. Keep the same severity floor, summary census and normal Attention refresh. No task, board or call-to-action association is needed.

### Operator decisions

- The card sets the raise threshold and window. Confirm the proposed 15%/60-second clear and the 30-second freshness/10-second maximum spacing after measuring production cadence. The plan uses D-4 and D-5 as test-design defaults.
- Accept the D-6 server-restart reset for first rollout. If continuity across server restarts is required, commission separate durable state carrying the first-high identity and the last processed source frontier.
- Identify the effective primary binding and authorize enabling the production physical host after the activation witness below. Leave desktop and temporary collectors outside the initial allow-list.

## Implementation slice

| Slice | Files | Test first |
|---|---|---|
| S1 red | [HostLoadIngestUnitTests.cs](../../../tests/Antiphon.Tests/Application/HostLoadIngestUnitTests.cs). Extend the existing in-memory ingest harness with a fake clock, primary binding setup and multi-page generator. Introduce the minimum compiling projection seam if needed for the red commit. | Commit the sustained-40% witness before behavior. It must reach the same committed-input and row projection used by the feed and fail because the qualifying row is absent. |
| S1 green | Add `server/Application/Services/HostIoWaitAttentionState.cs`. Update `server/Application/Settings/HostLoadHistorySettings.cs`, `server/Infrastructure/HostLoad/HostLoadRegistration.cs`, `server/Infrastructure/HostLoad/HostLoadIngestService.cs`, `server/Application/Services/AttentionService.cs`, `server/Application/Services/AttentionService.Alarms.cs`, and `server/Application/Dtos/AttentionDtos.cs`. Document settings, stale and restart semantics in `docs/ops-http.md` under Host load telemetry. | Add the remaining direct witnesses to the same class. The feed call and summary use the tested row builder. Assert the serialized kind, percentage, since-time and stable condition key in the primary witness. |

Named witnesses for TestDesign, all using production-shaped `HostLoadSample` pages, canonical source IDs, valid binding fields and a fake UTC clock:

| Witness | Expected assertion |
|---|---|
| `Sustained_40_percent_raises_one_attention_item` | At +295 s the feed projection has zero rows. The 61st five-second point at +300 s yields one Warning with 40.0%, the five-minute requirement and the first sample's since-time and identity. Further high points and repeated reads keep exactly one row and the same key. |
| `Single_spike_and_exact_threshold_do_not_raise` | One 40% point among ordinary values and a full window exactly at 25% produce no row. Short elapsed duration and insufficient distinct count also fail qualification. |
| `Sustained_recovery_clears_and_next_episode_has_new_identity` | Keep the row until the 13th low point at +60 s. A dead-band point restarts recovery. Then clear and requalify with a different first-high key. |
| `Missing_stale_and_invalid_samples_never_raise_or_clear` | A stale initial backlog, a gap and unknown/invalid points cannot open an episode. Stale and unknown telemetry keep a raised episode visible under its original key and stop an incomplete recovery streak. |
| `Two_physical_hosts_qualify_independently` | Interleave primaries for two allowed hosts and verify separate windows and recovery. A desktop/null sample and a temp runner without the authoritative binding make no contribution. Verify a second source on the same physical host cannot add a duplicate item. |
| `Runner_restart_resets_streaks_and_retains_active_identity` | Split a pending high window across boots and require a full fresh window. Reboot again with a raised episode, apply first-delta unknown, and verify that neither the key nor the row changes until a full recovery. |
| `Server_restart_requires_new_evidence_without_replaying_an_episode` | Reconstruct the singleton against the same ingest store. Reloading or retrying the previous page creates no row. Only a full post-start high window may requalify. |
| `Failed_commit_and_replayed_samples_do_not_advance_the_window` | Force the real in-memory transaction boundary to fail before commit. Assert neither projection nor stored cursor advanced. Retry and duplicate a page, then verify each durable identity counts only once. |

Existing tests affected under the [CARD-1782 table](../../../tests/impacted-classes.json) include `contracts` (`ContractSnapshotTests`), `attention-action-contract` (`UnmarkedWaitingContractTests`), `test-lane-category` and `test-fixture-cleanup`. The new kind also touches the surface guarded by `AttentionKindWireTests`. The direct witness pins the additive JSON name and row shape. Existing disk alarms, runner-wire tests and host-load ingest/history readers remain relevant in rc. This slice changes no migrations, routes, operation labels, remote script functions or statement budgets.

The [verification design](#verification-design) records the final test placement and baseline evidence for both S1 rows.

## Performance budget

TestDesign used the existing PostgreSQL fixture once for real Attention reads. Ingest storage and commits use the existing in-memory port fixture. Each case owns its provider, state, clock and transaction. There is no per-case database, clone, seed, AppHost or runner launch. The five-minute and one-minute product windows are advanced on the fake clock.

| Phase | Measured on server2, CP-red-20261206-112012-bfe1 |
|---|---:|
| Build slot | 0 s wait, six MSBuild nodes |
| Cold MSBuild, including restore | 419.0 s |
| Test host | 142.4 s wall, including 19.1 s startup, 121.6 s cases and 1.8 s teardown |
| Shared feed database | 2.6 s database start span and 8.4 s EF model span. The image-backed schema cache reported 5.2 s for its image path. These phases overlap and are included in the host wall. |
| Baseline class | 57.7 s summed over eight cases. The longest took 8.4 s rounded up. Seven reached the expected early failures. |
| Whole row | 783.6 s wall. The 222.1 s outside MSBuild and the test host was unattributed. |
| Fixture cleanup guard | 14.9 s test run, 16 s lease, 0 s wait, from the same build. |

CP-1 uses a provisional 12-minute estimate and a 24-minute row deadline. The 121.6-second C2082 guard dominated the baseline case wall. Replacing that case wall with the longest direct baseline case yields about 11.2 minutes on this host. The estimate rounds up to allow for post-raise assertions. The checkpoint scheduler derives a 34-minute total allowance. One Linux sample supplies the estimate. Keep the green receipt and up to five comparable rc samples on CARD-2119, including exact roster, host/load, platform, SHA, slot wait, build, startup, fixture, cases and teardown. Fixture teardown detail and per-query timing were unavailable. The retained phase journal supplies the observed fixture spans and the TRX supplies the case timings.

## Activation and risks

- Designation is **SERVER** after qualifying rc activation. The runner code already collects the required metric. Binding or collector configuration repair is a separate operational change. If that repair changes collector startup settings, its owner separately classifies the runner restart.
- Before enabling the alarm, verify effective readiness with the existing host-load APIs. Have the configuration owner check the allow-listed binding fields `RunnerId`, `PhysicalHostKey`, `Revision`, `SourceEpoch`, `From`, `To` and `Primary` for the runner and overlapping collectors. Measure at least one naturally occurring six-minute window in existing runner history and server raw history. Report inter-sample gaps, valid iowait count, boot/revision identity, sample-to-ingest lag and newest age. Require one current authoritative binding, at least 61 fresh-at-ingest consecutive usable points over five minutes, and the same primary source on both sides. If the cursor lags, trace existing ingest diagnostics and collector append/queue losses. A capability flag alone provides no readiness evidence. This measurement can run independently of TestDesign.
- Alert spam risk is limited by hysteresis, the first-high key and the production-host allow-list. Desktop rc traffic and the temporary runner cannot contaminate the production streak. A long live episode can retain a stale row. Its evidence states that telemetry is unknown so the operator can distinguish it from recovery. A one-server restart blind period and a possible new row after requalification are explicit costs of the migration-free design.
- Saturation can slow Postgres and history delivery together. With a missing binding, missing telemetry or excessive lag, this alarm can miss a real saturation event. Keep the existing runner availability and health signals in use. The slice adds no probe I/O and no synchronous DB work to the Attention request.
- Out of scope are new probes, per-device or journal metrics, Postgres health changes, telemetry provisioning repair, I/O admission (CARD-2117), npm/checkout throttling, tmpfs, storage isolation, durable alarm migrations and paging or automated remediation.

## Verification design

### Inspection

| Bodies and fixture read | Boundary |
|---|---|
| `LinuxHostStatsProbe.Read`, `HostLoadMetrics.Values`, `HostStatsPollService` | The Linux jiffy delta and host-load wire already carry the nullable metric. The live host-stats cache belongs to the existing disk alarm. Probe, collector and wire transport are outside the changed path. |
| `HostLoadIngestPump`, `HostLoadIngestService.IngestAsync`, `Binding`, `IsSolePrimary`, `AddHostLoadHistory` | The committed raw row and source identity are the projection input. V-1 and V-2 exercise the actual ingest service and registration. R-4 covers failed commit, retry and replay through that transaction boundary. |
| `AttentionService.GetAsync`, `GetSummaryAsync`, `BuildWorkspaceDiskLowItems`, `AttentionItemDto`, `AttentionSummaryDto.From`, queue-stall admission alert | The feed composes host alarms and calculates kind counts before applying the severity floor. V-1 observes the actual row and unfiltered census. Code and Review check that the summary still derives from that feed and that iowait uses no alert sink. |
| `HostIoWaitAttentionTests`, `HostLoadIngestUnitTests`, `InMemoryTransactions`, `AttentionServiceTests.FakeRunnerClient`, `TestDbFixture` | Add the eight witnesses in a single Integration class since the existing feed uses PostgreSQL. Reuse the Unit cursor fixture, retaining its Unit category and its original cursor case. No production seam is needed for baseline red. The shared fixture owns one database per run. The feed only reads it. Each test has a private service provider, clock, store and ingest transaction. |

### Delivery inventory

D-3 adds a synchronous handoff. Its producer is `HostLoadIngestService` after cursor, identity and raw rows commit. The destination is the process singleton and then the existing pull-based `AttentionService.GetAsync` recipient. V-1 observes the recipient's row using the host and frozen store/boot/sequence anchor. Commit refusal rolls back in R-4, and the same durable input completes the same episode when retried. R-3 recreates the provider while keeping the same committed store. Cursor success and replay receipts are setup and transaction assertions. The decisive delivery oracle is the feed row. There are zero new or changed asynchronous delivery paths. The existing runner history queue is upstream of this change, with its enqueue, busy and spool retry behavior unchanged. The tests call its production consumer service directly with the same bounded page contract. The suite substitutes the in-memory transaction store, fake time and an empty session directory. It exercises the real feed queries and does not boot the web host, runner or background workers.

### Proves it works now

| ID | Method and recipe | Recipient oracle and baseline classification |
|---|---|---|
| V-1 | `Sustained_40_percent_raises_one_attention_item`. Submit real ingest pages with a sole agreed host binding and a controlled clock. Probe +295 s, +300 s and added high input. | Absent at +295 s, one Warning at +300 s with title, current value, threshold, duration, since-time, source identity and additive JSON kind. Error floor hides it while kind census retains it. Additional readings retain the key. **Baseline red** at the +300 s feed count. |
| V-2 | `Two_physical_hosts_qualify_independently`. Submit unsupported desktop, unbound temp, valid disabled, ambiguous across epochs and non-host data, then stagger two allowed physical hosts. | Zero rows for excluded inputs. One host then both hosts have distinct anchored rows. An unbound temp stream cannot add a duplicate, and one host's recovery leaves the other row. **Baseline red** at the first qualifying host feed count. |
| V-3 | `Direct_key_change_starts_a_new_cursor`. Exercise the unchanged Unit cursor case using the same in-memory port. | Direct key rollover makes a new committed cursor and leaves the prior cursor intact. **Baseline green** (parity). |

### Guards the regression

| ID | Method and variation | Decisive assertion and baseline classification |
|---|---|---|
| R-1 | `Single_spike_and_exact_threshold_do_not_raise` | All four feed reads are empty. The spike, exact 25%, 31 observations spanning five minutes and 61 points in four minutes each isolate a raise boundary. **Baseline green** (expected absence); V-1 proves the projection is reachable after Code. |
| R-2 | `Sustained_recovery_clears_and_next_episode_has_new_identity`, `Missing_stale_and_invalid_samples_never_raise_or_clear` | A 12-point low window remains active, dead band resets it, and a fresh 13th point clears. Separate 48-second and seven-low-point probes pin both recovery floors. A stale backlog, declared missing sequence, 11-second gap, tied timestamp, future boundary point and out-of-range input fail the raise probes. Missing and null telemetry show last known value/time, preserve the key, and invalidate partial recovery. **Baseline red** in both, at the read that establishes the active episode. |
| R-3 | `Runner_restart_resets_streaks_and_retains_active_identity`, `Server_restart_requires_new_evidence_without_replaying_an_episode` | Boot changes restart the streak and preserve an open key despite first-delta unknown. Recreating the server provider removes the row, ignores a committed replay and pre-start data, and requires a full post-start window for a new key. **Baseline red** in both, at the first qualifying row assertion. |
| R-4 | `Failed_commit_and_replayed_samples_do_not_advance_the_window` | A replayed/duplicated identity cannot turn 60 observations into an episode. Commit fails after staging the boundary point and before transaction commit. The cursor and raw row count stay at the prior frontier. A successful retry shows exactly one anchored row. **Baseline red** at the successful retry feed count. |
| R-5 | `Delayed_ambiguous_sample_cannot_open_an_episode`, `Delayed_ambiguous_sample_cannot_clear_an_episode` | Queue the would-be 61st high or 13th low observation while two epochs are primary. Process through the real pump after the overlap expires. The committed high leaves the feed empty and the committed low retains the existing Warning key. |
| R-6 | `Delayed_sample_cannot_open_an_episode_when_publication_is_ambiguous` | Queue the 61st high while its binding is sole primary. Start a competing binding before the pump consumes the page. The feed remains empty. |
| R-7 | `Authoritative_unknown_scope_marks_the_same_episode_unknown_immediately` | A matched secondary's unknown scope leaves the current 40% headline and key intact. An authoritative unknown-scope observation at T+5 s immediately shows unknown with the percentage and UTC time of T under the same key. An unknown-scope low number at the recovery boundary keeps the episode open. |

### Guard inventory

| ID | Decision and guard | Control |
|---|---|---|
| G-1 | D-1 strict raise threshold | PC-1 |
| G-2 | D-1 minimum first-to-last elapsed time | PC-2 |
| G-3 | D-1 minimum distinct sample count | PC-3 |
| G-4 | D-2 physical host allow-list | PC-4 |
| G-5 | D-2 matching primary binding | PC-5 |
| G-6 | D-2 one current primary across epochs | PC-6 |
| G-7 | D-2 only host metric scope supplies a percentage | PC-7 |
| G-8 | D-2 independent physical host state | PC-8 |
| G-9 | D-3 publish only after commit | PC-9 |
| G-10 | D-3 count only newly committed identities | PC-10 |
| G-11 | D-4 age budget for catch-up pages | PC-11 |
| G-12 | D-4 reject future observations | PC-12 |
| G-13 | D-4 reject invalid numeric data | PC-13 |
| G-14 | D-4 reset streak at sequence gaps | PC-14 |
| G-15 | D-4 reset streak beyond ten seconds and ignore older or tied timestamps | PC-15 |
| G-16 | D-4 break continuity when collector identity changes | PC-16 |
| G-17 | D-4 reject pre-process observations | PC-17 |
| G-18 | D-5 low recovery threshold and duration/count | PC-18 |
| G-19 | D-5 reset recovery in the dead band | PC-19 |
| G-20 | D-5 age an active item to unknown without clearing | PC-20 |
| G-21 | D-5 unknown observation keeps a latched row and resets recovery | PC-21 |
| G-22 | D-6 freeze anchor on first high sample and rotate on next episode | PC-22 |
| G-23 | D-6 server restart drops only the projection and requires a new window | PC-23 |
| G-24 | D-7 feed identity, kind, Warning, operator copy and count | PC-24 |
| G-25 | D-2 one primary across epochs at the sample timestamp | PC-25 |
| G-26 | D-5 authoritative unknown scope updates freshness immediately | PC-26 |
| G-27 | D-2 nonprimary unknown scope leaves current telemetry intact | PC-27 |

### Positive controls

The [SourceLanding Mutation candidate](../mutations/2026-12-06-card-2119-iowait-candidate.md)
binds these controls to the implemented symbols and exact method filters. The
committed pre-fix red supplies the ordinary test-first evidence. All controls
await method-scoped SourceLanding Mutation.

| PC | Compiling defect and exact method | Predicted red assertion |
|---|---|---|
| PC-1 | G-1 compare with `>= 25`. `Single_spike_and_exact_threshold_do_not_raise`. | Empty at exact 25%. |
| PC-2 | G-2 omit the elapsed-duration check. `Single_spike_and_exact_threshold_do_not_raise`. | Empty after 61 points at four-second spacing. |
| PC-3 | G-3 omit the minimum raise count. `Single_spike_and_exact_threshold_do_not_raise`. | Empty after 31 points spanning 300 seconds. |
| PC-4 | G-4 bypass configured host selection. `Two_physical_hosts_qualify_independently`. | Zero rows after the bound disabled-host stream. |
| PC-5 | G-5 accept the unbound collector's host key as authority. `Two_physical_hosts_qualify_independently`. | Zero rows for the temp stream before the valid first-host window. |
| PC-6 | G-6 count primaries only within the incoming epoch at publication. `Delayed_sample_cannot_open_an_episode_when_publication_is_ambiguous`. | Empty feed after the competing binding starts before consumption. |
| PC-7 | G-7 credit the numeric percentage of an unknown-scope observation. `Two_physical_hosts_qualify_independently`. | Zero rows for the otherwise qualified non-host stream. |
| PC-8 | G-8 share one state across hosts. `Two_physical_hosts_qualify_independently`. | Both independently anchored rows appear. |
| PC-9 | G-9 move publication before `CommitAsync`. `Failed_commit_and_replayed_samples_do_not_advance_the_window`. | Empty feed after rollback. |
| PC-10 | G-10 credit replays or repeats toward the count. `Failed_commit_and_replayed_samples_do_not_advance_the_window`. | Empty feed after only 60 distinct points spanning more than 300 seconds. Bind at the common accepting boundary if duplicate defenses are redundant. |
| PC-11 | G-11 remove the stale-at-ingest limit. `Missing_stale_and_invalid_samples_never_raise_or_clear`. | Empty after the complete stale backlog. |
| PC-12 | G-12 allow future samples. `Missing_stale_and_invalid_samples_never_raise_or_clear`. | Empty when the would-be 61st point is five seconds in the future. |
| PC-13 | G-13 treat any finite number as valid. `Missing_stale_and_invalid_samples_never_raise_or_clear`. | Empty when the would-be 61st high is 101%. |
| PC-14 | G-14 ignore sequence jumps. `Missing_stale_and_invalid_samples_never_raise_or_clear`. | Empty when the first eligible point follows a lost sequence with ten seconds between times. |
| PC-15 | G-15 accept a longer inter-sample gap or allow equal timestamps to advance a stream. `Missing_stale_and_invalid_samples_never_raise_or_clear`. | Empty after the 11-second boundary gap or the 61st identity with a tied timestamp. |
| PC-16 | G-16 stop treating a boot change as a reset. `Runner_restart_resets_streaks_and_retains_active_identity`. | Empty one point before the full fresh window on the new boot. Select a compiling break that bypasses both boot and any sequence-restart defense that would mask it. |
| PC-17 | G-17 remove process-start cutoff. `Server_restart_requires_new_evidence_without_replaying_an_episode`. | Empty immediately before the 61st post-start point despite the fresh-at-ingest pre-start sample. |
| PC-18 | G-18 make the recovery boundary too short or change `<= 15` to `< 15`. `Sustained_recovery_clears_and_next_episode_has_new_identity`. | Same row at 12 readings and absent at the 13th reading of exactly 15%. |
| PC-19 | G-19 keep the recovery streak on a dead-band reading. `Sustained_recovery_clears_and_next_episode_has_new_identity`. | Same row after the dead band and the next 12 low readings. |
| PC-20 | G-20 clear a stale active row on read. `Missing_stale_and_invalid_samples_never_raise_or_clear`. | Exactly one same-key unknown row at 31 seconds without a sample. |
| PC-21 | G-21 retain partial recovery across null. `Missing_stale_and_invalid_samples_never_raise_or_clear`. | Same key after the post-null 12-low prefix. |
| PC-22 | G-22 replace the first-high anchor with each current source identity. `Sustained_40_percent_raises_one_attention_item`. | Same key and since-time after additional high readings. |
| PC-23 | G-23 hydrate the prior episode when constructing the new process state. `Server_restart_requires_new_evidence_without_replaying_an_episode`. | Empty after service provider recreation and duplicate replay. |
| PC-24 | G-24 omit the feed projection or use the wrong enum, severity or visible copy. `Sustained_40_percent_raises_one_attention_item`. | One `HostIoWaitSustained` row with Warning, operator details and a census of one. |
| PC-25 | G-25 omit the sample-time cross-epoch check. Exact raise and clear methods in R-5. | Delayed high leaves the feed empty. Delayed low keeps the open key. |
| PC-26 | G-26 drop unknown-scope candidates during ingest. `Authoritative_unknown_scope_marks_the_same_episode_unknown_immediately`. | Headline immediately shows unknown with the last valid 40% and time. |
| PC-27 | G-27 admit a matched secondary reporting unknown scope. `Authoritative_unknown_scope_marks_the_same_episode_unknown_immediately`. | The same-key headline stays current at 40% after secondary input. |

TestDesign mapped the original 24 guards. Round two adds three guarded behaviors, bringing the total to 27 mapped guards. Candidate controls use the committed-input and feed boundaries. The wire does not admit non-finite values, so PC-13 exercises the numeric range boundary with 101%.

### Out of scope

- No wire change, extra sink, runtime deployment or activation. Review inspects the unchanged transport and sink paths. Activation still needs the measured production binding and freshness evidence already specified.
- No web process, HTTP request or runner launch. The test reaches the actual feed via its application service. The production API enum setting is mirrored by the existing wire-test serializer configuration.
- JSON has no finite numeric representation for NaN or infinity. The runner serializer rejects them before history ingest; 101% exercises the committed invalid-reading boundary. No test claims a non-finite input reached that boundary.

### Existing tests affected

`HostLoadIngestUnitTests` retains its Unit cursor parity case. `ContractSnapshotTests`, `UnmarkedWaitingContractTests` and `AttentionKindWireTests` are affected by the additive Attention shape and remain in rc scope. The test-only changes are checked by `TestLaneCategoryGuardTests`, `TestFixtureCleanupGuardTests` and `PlanCheckpointClassSelectionGuardTests` including `C2082_Repository_readers_belong_to_the_invariant_namespace`. No migrations, routes, statement budgets, operation labels or remote script functions change.

### Cost

- Code ordinary V/R floor **12 minutes estimated**, all in CP-1's two-class filter below. The observed inputs are about 11.0 minutes of build, fixture startup, teardown and wrapper overhead plus about 0.2 minutes of direct cases. The estimate rounds up and includes that setup. The planned slot wait allowance is separate.
- TestDesign evidence cost **20.0 minutes measured** for the two row attempts and the fixture guard, including the first build refusal and slot wait. The verified red row and guard alone took **13.3 minutes measured**. The Code owner can reuse the verified red receipt at its original SHA.
- Mutation floor **0 minutes for this assignment** under policy v2. No mutation runs were commissioned. Code verification total is **12 minutes estimated** with setup included. One shared isolated build for the two direct classes avoids one further cold MSBuild of about **7.0 minutes measured**, plus its preflight and output binding.

### Checkpoints

Code runs CP-1 on the committed implementation. Use the default portable Linux-capable runner placement. Confirm the 13-case roster in the fresh TRX, including the original nine and the four round-two witnesses. The impacted-classes table governs separately selected repository guards.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2119-iowait/` | server-host-iowait | `/*/Antiphon.Tests.Application/(HostIoWaitAttentionTests*)\|(HostLoadIngestUnitTests*)/*` | V-1, V-2, V-3, R-1, R-2, R-3, R-4, R-5, R-6, R-7 | 13 passed, 0 failed/skipped | 13 | 12 |

Schedule the plan against committed HEAD with a 24-minute row deadline. If the current-assignment route still refuses the plan launcher with HTTP 422, retain the refusal and use the single-row checkpoint with a five-minute slot wait:

```sh
scripts/antiphon checkpoints row --name CP-1 --project tests/Antiphon.Tests --output-path bin-c2119-iowait/ --filter '/*/Antiphon.Tests.Application/(HostIoWaitAttentionTests*)|(HostLoadIngestUnitTests*)/*' --expect HostIoWaitAttentionTests,HostLoadIngestUnitTests --min-executed 13 --results-root .antiphon/c2119-checkpoints/green --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 24m --slot-wait-minutes 5
```

#### TestDesign evidence

The first row, at `a5e01a5961ee742ec072435f14e6dd2bbcead293`, stopped before execution at CS0119 in the array length assertion. Its 397.6-second wall and 75-second slot wait are recorded as build refusal, with zero red credit. The corrected isolated build at `6a3e1d054850feb02c2d2419a0c6a0f1727871f8` executed the forecast seven assertion failures and ten passes with zero skips. Each red had `items.Length should be 1 but was 0` at the feed read. The primary case said `61 committed host samples at 40% over 300 seconds: expected exactly one HostIoWaitSustained Attention item`. The spike and exact-threshold case and original cursor case passed. Evidence is under `.antiphon/c2119-checkpoints/`.

| Required guard | Fixture or exact filter | Result |
|---|---|---:|
| `TestLaneCategoryGuardTests` | `/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/*` in the baseline batch | 2 passed |
| `PlanCheckpointClassSelectionGuardTests` | `/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/*` in the baseline batch | 6 passed |
| `C2082_Repository_readers_belong_to_the_invariant_namespace` | The named method in the six above | 1 passed |
| `TestFixtureCleanupGuardTests` | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/Git_fixtures_use_read_only_safe_directory_cleanup` via the invariant assembly from the same build | 1 passed |

The class-cost and duration-roster owners exported Linux baseline candidates at 8 cases and 57.7 serial seconds for `HostIoWaitAttentionTests`, and 1 case and 0.6 seconds for `HostLoadIngestUnitTests`. The tracked nightly cost table is Windows-primary. The cost owner cannot seed a new Windows-primary row from a Linux sample. Use a Windows green TRX to seed the tracked row during qualification, then refresh its Linux secondary sample with green evidence. The CP-1 roster and wall estimate are bound by the checkpoint importer.

#### Code handoff

Start from the pushed TestDesign tip. Implement D-1 through D-7 in the existing ingest registration and Attention projection. Keep the in-memory process start tied to the service provider startup seam used by the fake clock. The existing fixture resolves the ingest service at provider creation. Bind the planned controls to the implemented symbols, use the recorded red evidence and run only CP-1 for green. The activation designation is **SERVER**.
