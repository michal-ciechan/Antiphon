# CARD-2126 phone-home host stats on the heartbeat

Card `35cf5692-eb99-4c55-9d93-d16e88f28d91` on board Antiphon (`8988ca03-7414-47ad-b0b6-51556c701703`), In Progress, Critical/Now. This slice gives `WorkspaceDiskPressure` a sample for each phone-home Linux runner. The temp-clone family slice and the pull-shaped `C2126HostStatsSampleTests` stay as they are on `origin/master`.

Ground truth for the line numbers below is `origin/master` `4b8d429181a1e659ee8693640dbe7c0945dae5aa`. This branch tip at plan time is `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`, an ancestor of that master. Host-stats, phone-home, and dispatcher files cited here are unchanged from `a0613cf35f85511262dd4672e7b435e0e1929036` through `4b8d42918`. This plan does not tell Code to rebase. Landing rebases.

No session in this slice waits for input. Parking and CARD-1083 do not apply.

Platform: `GET /api/runner-defaults` revision 2, `globalRunnerId` `server2`, empty kind defaults, read 2026-12-10. Checkpoints omit `--runner` and `--platform`.

## Decisions

### D-1. Send the snapshot on the existing heartbeat

`PhoneHomeCapacityHeartbeat` gains an optional `RunnerHostStatsDto? HostStats` with `JsonIgnore(Condition = WhenWritingNull)`, after `RepositoryMaintenance`. The runner attaches `IHostStatsSource.Snapshot()` only when `At` and `Current` are both set. The server, after the existing capacity / CLI / maintenance handling, calls one directory method that stores through `TryApplyHostPollResult` into `HostStatsCache.Record`. `WorkspaceDiskPressure.Read` already reads that cache.

The heartbeat is the path the disk gate depends on for a phone-home runner. Operation `HostStats = 29` stays as a pull fallback. The desktop HTTP poll stays. `PhoneHomeLiveConnection` does not reference `HostStatsCache`. The directory owns the apply, matching `ObserveCodexCli` and `ObserveRepositoryMaintenance`.

Why this path: both live Linux rows advertise `hostStatsV1`, answer a local snapshot, and deliver heartbeats, and `GET /api/hosts/stats` still has `observedAt` null for both. `HostStatsCache.Record` keeps the previous `observedAt` when `At` is unchanged and `RecordFailure` keeps the previous snapshot, so `observedAt` null means this process never stored a sample. An in-process peer that answers operation 29 already fills the cache (`HostStatsEndpointTests`). The four `C2126HostStatsSampleTests` already pass for a pull-shaped result. A new red witness cannot be "the poller stores a sample." The server log of that pull was not re-opened for this plan; the twelve desktop lines in the brief were not re-counted from a file. The API rows are enough: the ids are polled, and no sample has been stored. The gate must not depend on operation 29 finishing inside the poller's 3 second wait.

A heartbeat is every `PhoneHomeProtocol.DefaultHeartbeatSeconds` (15). `WorkspaceDiskAlarm:SampleFreshMinutes` is 15, so a 15 second heartbeat stays inside the gate. `HostStats:StaleAfterMs` is 15000, so the hosts page can still show `stale` when a heartbeat is slightly late. That flicker stays. This slice does not change `StaleAfterMs`.

### D-2. Rejected alternatives

- Event-channel push. CARD-0718 rejected it. Events are session-scoped, unknown names are dropped, and overflow closes the socket.
- A new `PhoneHomeOperation`. Operation 29 already exists. Another request has the same wait.
- Raising `RequestTimeoutMs` above 3000. The previous CARD-2126 plan rejected this. A late reply still misses the waiter. The four sample tests pin 3000.
- Deleting the epoch fence. `TryApplyHostPollResult` returns false, stores nothing, and logs nothing when `slot.Epoch` or `slot.Live.Epoch` disagrees. A superseded socket must not publish.
- Dialing the runner over HTTP. The server cannot dial a phone-home runner.
- Treating a missing "became unavailable" log line as a missing `KnownRunnerId`. `TickOnceAsync` polls every `KnownRunnerIds` entry. `LogAvailability` runs only when the unavailable flag changes and `TryApplyHostPollResult` returns true, or on the directory-null path (`HostStatsPollService` lines 181–260, warning at line 253). A steady timeout logs once. A dropped apply logs never. A body with null `At` or `Current` records `Transient` and does not flip `Unavailable`. `DescribeAsync` sets `reason` from `SessionRunnerCatalogue.IneligibleReason`, which returns `"unavailable"` for an eligible runner that is not retired, draining, or stale. API reason `"unavailable"` is not proof of a closed socket. Live rows for `server2` and `server2-temp` prove those ids are in the poll set.
- Polling only dispatch-eligible runners. The poll set is already `KnownRunnerIds`.
- Scraping the runner's local `/host-stats` from the server.

### D-3. Compatible contract, both images

Old servers ignore the extra JSON. Old runners omit the field (`WhenWritingNull`), and the pull remains the only path, so the gate stays blind until the runner image that sends the field is running. Roll the temp runner first: it is accepting, it already advertises `evidenceRetentionV1` and `tempSweepAuthorityV1`, and it holds the unregistered `/tmp` bytes. The standing runner was draining on image `ac8339c754` at the 2026-12-10T13:22Z read. No `appsettings.json` change. No new public HTTP route. No new operation number. `TempSweep.Execute` stays false. `server2-temp` stays out of `TempSweep.Runners`.

### D-4. What a live sample does today

At 2026-12-10T13:21:22Z the temp runner's local `GET /host-stats` reported `at` and `current` set. `/`, `/tmp`, `/work`, and `/state` each had `freeBytes` 383185022976 and `totalBytes` 968012517376 (about 357 GiB free of about 901.5 GiB), the same logical volume. Hold floor is 20 GiB and warn floor is 60 GiB, so that sample would not hold and would not warn. The tests use 10 GiB free of 100 GiB so `Hold` is true. Postgres on volume `antiphon-server2-postgres_pgdata` stays on that volume; splitting it is a later card.

### D-5. Single apply method

`PhoneHomeRunnerDirectory` gains `internal void ObserveHeartbeatHostStats(PhoneHomeLiveConnection connection, RunnerHostStatsDto sample)`. It returns without `Record` unless `sample.At` and `sample.Current` are both set. Otherwise it calls `TryApplyHostPollResult(connection.RunnerId, connection.Epoch, () => cache.Record(...))`. The receive loop invokes the new optional callback for every non-null `HostStats`, including `At` null, and the callback is that method. One site stores. `HostStatsCache` null means the callback is not registered.

The new callback parameter is last on `PhoneHomeLiveConnection`, after `heartbeatDeadline`. The new `HostStatsCache?` parameter is last on `PhoneHomeRunnerDirectory`, after `desktopRunnerOff`. Existing positional and named call sites stay source-compatible. `AntiphonComposition` (lines 586–596) passes `GetRequiredService<HostStatsCache>()`. The cache is registered at line 325, before the directory. `ReviewOnlyComposition` does not construct the directory.

The runner accessor is one method on `PhoneHomeCommandDispatcher`, which already holds `_hostStats`. It calls `Snapshot()` once and returns null unless `At` and `Current` are set. `PhoneHomeConnectionService.SendHeartbeatAsync` (lines 500–504) already has `_dispatcher` and puts that value on the heartbeat. `Program.cs` already passes `IHostStatsSource` when host stats are enabled. Do not edit `Program.cs`.

## Ground truth

| Claim | What the tree and the live API show |
|---|---|
| The poller polls only the desktop runner. | `HostStatsPollService.TickOnceAsync` polls every `ISessionRunnerDirectory.KnownRunnerIds` (`local` plus configured slots). Live `GET /api/hosts/stats` at 2026-12-10T13:22Z included `server2` and `server2-temp`. |
| Linux host stats are offline. | Same read: both Linux rows `state=offline`, `reason=unavailable`, `observedAt=null`, `current=null`. `server2` had `sessionsLive` 2. `server2-temp` had `sessionsLive` 8. Desktop was `live`. |
| The sockets are down. | `GET /api/session-runners/{id}/status` (the list DTO omits heartbeat fields): both epoch 1, `pendingEvents` 0, `reconnects` 1, `dispatchEligible` true, `lastHeartbeatUtc` within seconds of 13:22Z. `server2` draining and not accepting. `server2-temp` accepting. Builds `ac8339c754` and `45a97f99`. Both images contain `HostStats = 29` and the dispatcher case. Both advertise `hostStatsV1`. `unsupported` is a different projected state. |
| `hostStatsV1` is an event the poller should read. | It is a capability flag. Frame kinds are Request, Result, Error, Event, Heartbeat, EventWindow, HeartbeatAck. The event channel does not carry host stats. |
| The four sample tests already cover a pushed sample. | They inject a pull result into a fake directory. They pass on the unchanged poller. This slice does not edit them and does not edit `HostStatsPollService`. |
| Production poller source differs from master. | Live server SHA `57d4ec4a22e205cd55f473aca6344f14b47f40f3` is not an ancestor of `origin/master` (merge-base `abf7d1d14dc62f8cd45fb3d9eacc1d97ea38b8d3`). The poller files have an empty diff from that SHA to `origin/master`. |
| Investigate `1fcc0995` | Succeeded. CARD-2126 cannot close on retention alone: deletion is dry-run. Disk then was about 395 GiB free of 901.5 GiB. `/tmp` on the temp runner was 42G of unregistered names. Those families are the landing slice, not this one. |

`server/appsettings.json` keeps `PhoneHomeRunner:Enabled` false, `HostStats:RequestTimeoutMs` 3000, and `WorkspaceDiskAlarm` enabled for `server2` and `server2-temp` at `/work`, `IncludeRootAndTemp` true, `SampleFreshMinutes` 15, `HoldFreeGiB` 20, `WarnFreeGiB` 60, `MinFreeGiB` 40. Checked-in `docker-compose.server2-server.yml` enables phone-home for `server2` and `desktop-win`. `server2-temp` comes from `PhoneHome__RunnerId` in `docker-compose.server2-runner.temp.yml`. Slots are created only from configured runners. `Register` rejects an unknown id.

`hostLoadHistoryV1` is on `server2` and absent on `server2-temp`. History push stays out of this slice.

## Slices

### S1. Red server witness

New `tests/Antiphon.Tests/Application/C2126PhoneHomeHostStatsTests.cs`, `[Category("Unit")]`, `[Timeout(10_000)]`. Construct `PhoneHomeRunnerDirectory` the way `PhoneHomeDirectoryTests.Directory` does (no AppHost, no Postgres, no `PhoneHomeTestHost`), with `HostStatsCache` and `WorkspaceDiskPressure` whose runners map is `server2` = `/work`. Register `server2`, `AcceptConnectAsync` on a `PhoneHomeTestWebSocket`, start `ReceiveLoopAsync`. Set `HeartbeatDeadlineSeconds` to 0 so the handler does not wait on an ack.

Enqueue one Heartbeat whose payload is `JsonNode` JSON: a capacity heartbeat plus `hostStats` with `at` set and `current.disks` for `/`, `/tmp`, and `/work`, each 10 GiB free of 100 GiB (`10L << 30` free, `100L << 30` total). `JsonNode` keeps the test compiling before the property exists. After the frame is consumed (`LastHeartbeatUtc` moves), assert:

`pressure.Read("server2").ShouldNotBeNull()`

then `.Hold.ShouldBeTrue()`.

Today the extra JSON is ignored, `Latest` stays null, and `Read` returns null. The failing assertion is `ShouldNotBeNull`. Threading `HostStatsCache?` into the directory without reading `hostStats` is allowed in the red commit. The assertion still fails.

Filter `/*/*/C2126PhoneHomeHostStatsTests/heartbeat_sample_is_stored_and_the_hold_reads_it`. Project `tests/Antiphon.Tests`. Min 1. Run it through `scripts/antiphon build-slot`. This witness is not a checkpoint row.

### S2. Server records under the epoch fence

Same class, two more methods. Keep S1's assertion. Do not edit `HostStatsPollService`, `RequestTimeoutMs`, or `C2126HostStatsSampleTests`.

`epoch_mismatch_heartbeat_records_nothing`: accept connection A, accept connection B so B supersedes A (`slot.Live` is B before the method runs). Call `ObserveHeartbeatHostStats` on A with a full disk sample. `cache.Latest("server2").ShouldBeNull()`. Dispose of A cancels `_creditStop` immediately, so this test does not enqueue on the superseded socket.

`null_at_heartbeat_does_not_hold`: enqueue a heartbeat whose `hostStats.at` is null and whose `current.disks` are populated. The loop still invokes the callback. Assert `cache.Latest("server2")` is null, `pressure.Read("server2")` is null, and `cache.Project` of one available `server2` catalogue row (`SessionRunnerCatalogueEntryDto`, `Available` true) has `State` `offline`. `Record` of a null-`At` body stores a snapshot and projects `stale`, which fails that last assertion. `Latest` alone would stay null and would not catch it.

### S3. Runner attaches the snapshot

New `tests/Antiphon.SessionRunner.Tests/C2126HeartbeatHostStatsTests.cs`, same category and timeout. Build `PhoneHomeConnectionService` the way `PhoneHomeConnectionServiceTests.Service` does, and pass a fake `IHostStatsSource` into `PhoneHomeCommandDispatcher` (the parameter already exists). Do not edit the shared `Service` helper. Drive `SendHeartbeatAsync` and read the sent frame with `JsonNode`, so the red test compiles before the property exists.

`heartbeat_carries_disks_when_the_snapshot_has_at_and_current`: `Snapshot()` has `At`, `Current`, and a `/work` disk. The sent JSON's `hostStats.current.disks` includes path `/work`. Today the property is absent, so this fails.

`heartbeat_omits_host_stats_when_the_snapshot_has_no_at`: `At` is null. The sent JSON has no `hostStats` property. `PhoneHomeConnectionServiceTests.Concurrent_reply_and_heartbeat_never_drop_a_reply` still asserts `.Capacity` only. `WhenWritingNull` leaves that assertion valid. That class is not in the checkpoint filter.

## Files

Touch, against `origin/master` `4b8d42918`:

| File | Range | Change |
|---|---|---|
| `src/Antiphon.SessionRunner.Contracts/PhoneHomeContracts.cs` | 183–186 | Optional `HostStats` after `RepositoryMaintenance`, `WhenWritingNull`. |
| `src/Antiphon.SessionRunner/PhoneHomeCommandDispatcher.cs` | 1299–1303 and a new accessor beside it | One `Snapshot()` call, null unless `At` and `Current` are set. |
| `src/Antiphon.SessionRunner/PhoneHomeConnectionService.cs` | 500–504 | Put that value on the heartbeat. |
| `server/Infrastructure/Agents/SessionRunner/PhoneHomeLiveConnection.cs` | constructor ends at 83; heartbeat parse 634–660 | Optional callback after `heartbeatDeadline`. Invoke it when `HostStats` is non-null. |
| `server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerDirectory.cs` | constructor 47–59; `TryApplyHostPollResult` 199–216; `new PhoneHomeLiveConnection` 463 | Optional `HostStatsCache?` last. `ObserveHeartbeatHostStats`. Pass the callback. |
| `server/Composition/AntiphonComposition.cs` | 586–596 | Pass the existing cache. |
| `tests/Antiphon.Tests/Application/C2126PhoneHomeHostStatsTests.cs` | new | S1–S2. |
| `tests/Antiphon.SessionRunner.Tests/C2126HeartbeatHostStatsTests.cs` | new | S3. |

Leave unchanged: `server/Application/Services/HostStatsPollService.cs` (295 lines), `tests/Antiphon.Tests/Application/C2126HostStatsSampleTests.cs`, `RequestTimeoutMs`, `StaleAfterMs`, `server/Application/Services/AgentTaskDispatcher.cs` (10438 lines; disk hold at 1590–1591; field at 152), `server/Application/Services/AgentTaskDispatcher.Admission.cs` (391 lines), `server/Application/Services/SessionMessageQueueService.DispatchBrief.cs` (321 lines), `server/Infrastructure/Agents/SessionRunner/RunnerTerminalSession.cs` (527 lines; `StopWatching` at 461), `src/Antiphon.Agents.Pty/GrokStartupReadiness.cs`, `server/Infrastructure/Agents/SessionRunner/GrokStartupCaptureStore.cs`, the CARD-2269 disk-census command, Postgres compose, `TempSweep.Execute`, the four temp-family registrations, and `src/Antiphon.SessionRunner/Program.cs`.

`WorkspaceDiskPressure` (55 lines) and `HostStatsCache` (140 lines) stay as they are. The new tests read them.

## Existing tests affected

No migration, no public HTTP route, no operation label, no remote script, and no statement budget. CARD-1782 impacted-classes table: none.

`PhoneHomeCapacityHeartbeat` is a public contract record. The new property has a default and is omitted when null, so existing `new PhoneHomeCapacityHeartbeat(...)` call sites and the Capacity-only heartbeat assertion stay valid. Directory and connection constructors gain optional parameters at the end, so `PhoneHomeDirectoryTests`, `PhoneHomeServerHeartbeatDeadlineTests`, and the other positional `new PhoneHomeLiveConnection` sites stay source-compatible.

## Performance budget

Standards: `docs/test-performance-standards.md` R1–R5, pointed at by `docs/testing-and-build.md`.

Both new classes are in-memory. No shared Postgres, no AppHost, no new database write. Class `[Timeout(10_000)]`. One build at a time, native `bin/` and `obj/`, no `-o`. On the 24-core host, start a build only when the one-minute load is under 16. A checkpoint row takes its own build slot. The S1 red run uses `scripts/antiphon build-slot`.

`EstimatedMinutes` 12 on each row is provisional. The wall is the build, not a measured test p95. Do not treat 12 as a p95. Each row is under the 15 minute advisory, so the derived row timeout is `max(15, 3 * 12)` = 36 minutes, under the 45 minute warning. Two rows sum to 24 minutes, under the 30 minute R1 debug trigger for a single row. Do not set `totalTimeoutMinutes`. The run allowance comes from `DeriveTotalMinutes`: `max(30, 2 * 24 + 10)` = 58 minutes.

The heartbeat grows by one snapshot. The live temp-runner document was 4854 bytes. Two runners, every 15 seconds, stay under `DefaultMaxMessageUtf8Bytes` (16 MiB, `PhoneHomeContracts.cs` line 17). `Snapshot()` is the same call the local route already served. No new measured p95 is claimed for that call.

### Cost

Ordinary Code floor is the checkpoint column: 24 minutes. The S1 red run is the same shape of build, another 12 minutes, before the fix. Mutation floor is below. Whole-card verification floor is 12 + 24 + 180 = 216 minutes. Code runs the red witness and the two green rows. Mutation runs the pack.

## Mutation pack

Method-scoped, after land. Five variants, one method each. 5 × 3 phases × 12 minutes = 180 minutes. Do not mutate the 3 second timeout. Do not touch the dispatcher.

| PC | Mutant | Failing assertion | Method |
|---|---|---|---|
| PC-1 | Return without storing when `HostStats` is present. | `pressure.Read("server2").ShouldNotBeNull()` | `heartbeat_sample_is_stored_and_the_hold_reads_it` |
| PC-2 | `Record` without `TryApplyHostPollResult`. | `cache.Latest("server2").ShouldBeNull()` | `epoch_mismatch_heartbeat_records_nothing` |
| PC-3 | `Record` when `At` is null. | Projected `State` is `offline`. | `null_at_heartbeat_does_not_hold` |
| PC-4 | Omit `hostStats` when `At` and `Current` are set. | Sent JSON has a `/work` disk. | `heartbeat_carries_disks_when_the_snapshot_has_at_and_current` |
| PC-5 | Attach `hostStats` when `At` is null. | Sent JSON has no `hostStats` property. | `heartbeat_omits_host_stats_when_the_snapshot_has_no_at` |

## Operator rollout

A new server image must accept and record the field, and a new runner image must send it. Until the runner image rolls, the rows stay without a sample. Roll the temp runner first. The standing runner can follow on its next image. A sample of the current free space does not hold and does not warn. The gate can see the volume once the field arrives. `TempSweep.Execute` stays false. The Postgres volume split stays a later card.

## Verification design

Appended by TestDesign `3db0f0a3`. The fix design above is unchanged. This section is the ordinary scope. The file keeps one `### Checkpoints` heading, the table at the end of this section. TestDesign ran zero builds, zero tests, and zero positive controls. Payloads below are bound. Head mode, `--expected-source-sha` the commit under test.

### Inspection

- `WorkspaceDiskPressure.cs` (55 lines). `Read` returns null when `Latest` is null. A volume counts when its path equals the runners-map value, or when `IncludeRootAndTemp` is true and the path is `/` or `/tmp`. `Hold` is `Below(disk, HoldFreeGiB)`. The freshness filter is `now - ObservedAt <= TimeSpan.FromMinutes(SampleFreshMinutes)`, inclusive, with the extra `retainStaleHold && Hold` arm. | V-1, V-3, freshness bound below. This slice does not edit the file.
- `HostStatsCache.Record` / `Latest` / `Project` (`HostStatsCache.cs`). `Record` stores the dto even when `At` is null. `ObservedAt` moves only when `At` changes. `Latest` returns that stored dto whenever the snapshot object and `ObservedAt` are both set; it does not look at `At`. `Project` is `offline` when the snapshot is null, `live` when `ObservedAt` is inside `StaleAfterMs` (15000), and `stale` after that. A fresh `Record` of a null-`At` body therefore makes `Latest` non-null and projects `live`, not `stale`. | V-1, V-2, V-3, PC-3
- `HostStatsPollService.PollHostAsync` (this tip, lines 181–239). A body with null `At` or null `Current` does not call `Record`. It calls `RecordFailure(Transient)` inside `TryApplyHostPollResult`. `RequestTimeoutMs` is 3000. `PollIntervalMs` is 5000. | R-1. Unchanged. Not a row.
- `PhoneHomeLiveConnection` heartbeat arm. On this tip (`c3fcbf387`) the arm is lines 569–591: `NoteHeartbeat`, then deserialize, then the Codex and repository callbacks. There is no ack write. On plan ground truth `4b8d42918` the same arm is lines 634–660 and, when `HeartbeatDeadline` is greater than zero, awaits `WriteHeartbeatAckAsync` after `NoteHeartbeat` and before the callbacks. `NoteHeartbeat` moves `LastHeartbeatUtc` before either the ack or the new callback. | V-1 reachability. Code on this tip inserts the callback beside the repository callback. The plan's 634–660 citation is the same arm after landing rebases. This task does not rebase.
- `PhoneHomeRunnerDirectory.TryApplyHostPollResult` (lines 199–216) returns false, stores nothing, and logs nothing when `slot.Epoch` or `slot.Live.Epoch` disagrees. `AcceptConnectAsync` publishes the new socket before the caller returns. | V-2
- `PhoneHomeCapacityHeartbeat` (lines 182–185) and `PhoneHomeFraming.Json` (`JsonSerializerDefaults.Web`). The record has no `HostStats` member on this tip. Web defaults skip unknown members. | V-1 red base, deploy order
- `PhoneHomeCommandDispatcher` constructor already takes `IHostStatsSource?`. `Capabilities` adds `hostStatsV1` only when that field is non-null (lines 177–181). `HostStatsResult` (lines 1299–1304) is the operation-29 pull and errors when the source is null. `SendHeartbeatAsync` (lines 447–451) sends one frame and does not call `Snapshot`. | V-4, V-5
- `PhoneHomeDirectoryTests.Directory` (lines 310–330) and `NoScopeFactory`. `PhoneHomeConnectionServiceTests.Service` (lines 802–859) builds the dispatcher without a host-stats source. `PhoneHomeTestWebSocket` is compiled into `Antiphon.Tests` by the csproj link. `HostStatsCacheTests.Sample` is the disk-sample helper the landed pull tests use. `C2126HostStatsSampleTests` on ground truth `4b8d42918`: four methods, fake directory, no socket. The class is absent on this tip. | recipe for V-1..V-5, R-1
- `AgentTaskDispatcher.cs:1590` calls `Read(runnerId, retainStaleHold: true)`. | exclusion, avoid range

### Delivery inventory

One new delivery. Producer: the runner's `SendHeartbeatAsync`, one `PhoneHomeFrame` of kind Heartbeat, no request and no wait. Destination: the server receive loop's new callback, then `ObserveHeartbeatHostStats`, then `TryApplyHostPollResult`, then `HostStatsCache.Record`. Persistence boundary: the in-memory cache only. No database write, no outbox, no replay log. A process restart drops the sample. Recovery is the next heartbeat (`PhoneHomeProtocol.DefaultHeartbeatSeconds`, 15), which stores again when `At` and `Current` are set. Observable receipt is `HostStatsCache.Latest("server2")` and `WorkspaceDiskPressure.Read("server2")`, identity the runner id, plus `Project` state for the null-`At` case.

The tests substitute `PhoneHomeTestWebSocket` for the real socket. That substitute is declared here. It is not a session transcript, and no `UserPrompt` applies. Busy / already eligible is V-1 (the live epoch owns the slot). Already superseded is V-2 (apply returns false, nothing stored). There is no durable enqueue to crash. A failed apply stores nothing. The witness does not start `HostStatsPollService` and does not write an operation-29 request.

### Proves it works now

Shared server recipe for V-1..V-3. Class `C2126PhoneHomeHostStatsTests`, `[Category("Unit")]`, `[Timeout(10_000)]`, project `tests/Antiphon.Tests`. Construct `PhoneHomeRunnerDirectory` as `PhoneHomeDirectoryTests.Directory` does, with one `FakeTimeProvider` frozen at `2026-12-10T12:00:00Z` passed to the directory, the cache, and `WorkspaceDiskPressure`. Runners map is `server2` = `/work`. `HoldFreeGiB` stays 20. `IncludeRootAndTemp` is true. `SampleFreshMinutes` stays 15. Do not advance the clock. Do not construct `HostStatsPollService`. Pass the cache as the directory's last argument. On a tree whose `PhoneHomeRunnerSettings` has `HeartbeatDeadlineSeconds` (ground truth `4b8d42918`, line 60, default 60), set it to 0 before register so the receive arm does not await an ack. That member is absent on this tip. Do not add it. On this tip the arm has no ack write, so the red test omits the assignment.

Disk sample, bound: `HostStatsCacheTests.Sample(at)` with `Current.Disks` replaced by three `RunnerHostDiskDto` values, paths `/`, `/tmp`, and `/work`, each `freeBytes` `10L << 30` and `totalBytes` `100L << 30`. Heartbeat payload, bound: a `JsonObject` with `capacity` 1 and `hostStats` set to `JsonSerializer.SerializeToNode(sample, PhoneHomeFraming.Json)`. Frame epoch equals the live connection's epoch. Register `server2`, `AcceptConnectAsync` on a `PhoneHomeTestWebSocket`, start `ReceiveLoopAsync`. After the frame, `CompleteIncoming` and await the loop. `LastHeartbeatUtc` moving is the plan's consume signal and happens before the callback, so the assertions run only after the loop task has returned.

V-1: `C2126PhoneHomeHostStatsTests.heartbeat_sample_is_stored_and_the_hold_reads_it`. A live heartbeat stores the disks and the gate holds. First failing assertion `pressure.Read("server2").ShouldNotBeNull()`.

Layer: server receive loop into the cache and WorkspaceDiskPressure. Variant: At and Current both set, connection is slot.Live. Case: one frame, then the loop returns. Today the extra member is ignored, Latest stays null, and Read returns null. The test must not throw before that assertion. The next assertion is Hold true (10 GiB is under the 20 GiB floor). Also assert socket.Sent has no frame whose operation is PhoneHomeOperation.HostStats (29). Reachability: the callback runs in the heartbeat arm, synchronously, with no TickOnceAsync, no PollHostStatsAsync, and no clock advance. Classification: unit, in-memory socket substitute. This method is the S1 red witness. It is not a checkpoint row. Red run: scripts/antiphon build-slot, project tests/Antiphon.Tests, filter `/*/*/C2126PhoneHomeHostStatsTests/heartbeat_sample_is_stored_and_the_hold_reads_it`, Min 1. Threading the cache into the directory without reading hostStats stays red at that assertion.

V-2: `C2126PhoneHomeHostStatsTests.epoch_mismatch_heartbeat_records_nothing`. A superseded connection stores nothing. First red assertion `cache.Latest("server2").ShouldBeNull()`.

Layer: TryApplyHostPollResult. Variant: accept A, accept B, B is slot.Live, call ObserveHeartbeatHostStats on A with the full disk sample. Do not enqueue on A. Case: one direct call. On the unfixed base this method does not exist, so it is not the red witness. The unfixed server already stores nothing. The first red is this assertion under PC-2. Reachability: apply returns false before Record. Classification: unit, no socket read.

V-3: `C2126PhoneHomeHostStatsTests.null_at_heartbeat_does_not_hold`. A heartbeat with no At stores nothing and an available catalogue row stays offline. First red assertion `cache.Latest("server2").ShouldBeNull()`.

Layer: the callback's early return, then Project. Variant: the same heartbeat JSON with at null and the three disks populated. The loop still invokes the callback. Case: one frame, loop returns. Oracle order after the Latest assertion: pressure.Read("server2") is null, then cache.Project of one SessionRunnerCatalogueEntryDto for server2 with Available true has State offline, written `row.State.ShouldBe("offline")`. Catalogue shape matches the private Host helper in HostStatsCacheTests: display name server2, platform linux, available true, dispatch-eligible true, capacity kind sessions, stale false, empty features. On the unfixed base the member is ignored, so this method is green and is not the red witness. Under PC-3 the first red is the Latest assertion, because Record stores the dto. The offline assertion fails too if reached: a fresh Record projects live, not stale, while ObservedAt is inside StaleAfterMs. Reachability: callback invoked, Record not called. Classification: unit.

V-4: `C2126HeartbeatHostStatsTests.heartbeat_carries_disks_when_the_snapshot_has_at_and_current`. The runner's sent heartbeat JSON includes /work when the snapshot has At and Current. First failing assertion `payload["hostStats"].ShouldNotBeNull()`.

Layer: SendHeartbeatAsync. Same category and timeout, project tests/Antiphon.SessionRunner.Tests. Build PhoneHomeConnectionService the way Service does, with a PhoneHomeCommandDispatcher whose IHostStatsSource returns one snapshot: At set, Current set, one disk path /work. Do not edit Service. Drive SendHeartbeatAsync through PhoneHomeConnectionWriter and PhoneHomeTestWebSocket. Read the sent payload with JsonNode. The property is absent today. Then hostStats.current.disks contains path /work. Reachability: one Snapshot call inside the accessor, one SendAsync, no operation-29 round trip. Classification: unit. The accessor returns null when At or Current is missing, and returns null without calling Snapshot when the source is null.

V-5: `C2126HeartbeatHostStatsTests.heartbeat_omits_host_stats_when_the_snapshot_has_no_at`. The runner omits hostStats when At is missing, and a runner with no hostStatsV1 sends nothing. First red assertion `payload["hostStats"].ShouldBeNull()`.

Same class. Two arrangements, one executed method. First: the source's At is null and Current.Disks contains /work. Second: the dispatcher is constructed with a null IHostStatsSource, which is the runner that does not advertise hostStatsV1 (Capabilities leaves the feature off). On the unfixed base the property is already absent, so it is not a red witness. The first red is this assertion under PC-5. Reachability: accessor returns null, WhenWritingNull omits the member, SendHeartbeatAsync still sends capacity. Classification: unit.

Deploy order, both witnessed by the same methods. A new runner against an old server sends the extra member. `PhoneHomeFraming.Json` skips unknown members, the old record has no `HostStats` property, and the receive arm does not throw. V-1's red base is that order: `Read` stays null. A new server against an old runner, or against a runner with no `hostStatsV1`, receives no member. The callback is not registered for a null `HostStats`. The cache stays empty. V-5 is the sender half of that order.

Freshness bound. A sample older than the limit is not current, and this slice does not add a witness for that. `SampleFreshMinutes` stays 15 (`server/appsettings.json` and the settings default). `Read` excludes an `ObservedAt` older than that window unless the caller passes `retainStaleHold` and the reading is a Hold. `Record` stamps `ObservedAt` from the server clock when `At` changes, and keeps the old stamp when `At` is unchanged, so a repeated runner `at` does not refresh the gate. A 15-second heartbeat that carries a new `At` stays inside the 15-minute window. `StaleAfterMs` stays 15000, so the hosts page can still show `stale` when a heartbeat is slightly late. The new tests freeze the clock at the sample and do not advance it, so V-1's Hold is the 10 GiB floor, not an aged clock. `C1677DiskAlarmTests` already pins the inclusive 15-minute bound, the 16-minute exclusion, and the skewed runner clock. Those methods are not rows and are not edited. The dispatcher `Read` at line 1590 keeps `retainStaleHold: true`, so an already-stale Hold can still hold dispatch. That call stays untouched. Missing and null-`At` samples take the other path: `Read` returns null, so the gate does not hold (V-2, V-3).

Push path. The callback is a direct call on the receive arm. It does not start the pull timer, does not call operation 29, and does not add a wait. V-1's empty operation-29 check is that oracle. The class timeout of 10 seconds is the hang cap if a poll or an ack wait is inserted. It is not a host-speed result. The pull poll is not widened: `HostStatsPollService`, `RequestTimeoutMs` 3000, and `PollIntervalMs` 5000 stay as they are.

### Guards the regression

R-1: the four pull-shaped methods on C2126HostStatsSampleTests stay green and the file stays unedited. The class is on ground truth 4b8d42918 and absent on this tip. Do not port it and do not add a row. Add the class to a run only if Code touches HostStatsPollService. The 3000 ms cancel method is what pins the pull deadline.

R-2: `PhoneHomeConnectionServiceTests.Concurrent_reply_and_heartbeat_never_drop_a_reply` keeps Capacity equal to 1. A null HostStats is omitted, so the Capacity-only read stays valid. The class is not in either checkpoint filter.

### Guard inventory

- G-1: D-1 / D-5. A heartbeat whose `HostStats` has `At` and `Current` is stored from the receive arm, and `Read("server2").Hold` is true for the 10 GiB sample. The arm does not send operation 29. | PC-1
- G-2: D-2 epoch fence. `TryApplyHostPollResult` stores nothing when the connection is not `slot.Live`. | PC-2
- G-3: D-5 early return. Null `At` does not call `Record`, so `Latest` is null, `Read` is null, and an available row stays `offline`. | PC-3
- G-4: S3 accessor. `Snapshot()` is attached only when `At` and `Current` are both set. | PC-4
- G-5: D-3. The sent heartbeat has no `hostStats` member when `At` is null or the source is null (no `hostStatsV1`). | PC-5

Five guards, five controls, each control used once. The freshness filter, the `retainStaleHold` dispatcher read, and the 3000 ms pull deadline are existing guards in files this slice does not edit. They are not given a new control. Zero new controls for them is the closed pack below, which has five variants and does not mutate `RequestTimeoutMs`.

### Positive controls

Method-scoped, after land. One method each. Break, observe red, restore, observe green. Code runs V/R only. Review judges the pre-land pack.

| PC | Defect | Filter | Expect |
|---|---|---|---|
| PC-1 | break G-1 by returning from the heartbeat arm without storing when HostStats is present | `/*/*/C2126PhoneHomeHostStatsTests/heartbeat_sample_is_stored_and_the_hold_reads_it` | `C2126PhoneHomeHostStatsTests.heartbeat_sample_is_stored_and_the_hold_reads_it` assertion `pressure.Read("server2").ShouldNotBeNull()` |
| PC-2 | break G-2 by calling Record without TryApplyHostPollResult | `/*/*/C2126PhoneHomeHostStatsTests/epoch_mismatch_heartbeat_records_nothing` | `C2126PhoneHomeHostStatsTests.epoch_mismatch_heartbeat_records_nothing` assertion `cache.Latest("server2").ShouldBeNull()` |
| PC-3 | break G-3 by calling Record when At is null | `/*/*/C2126PhoneHomeHostStatsTests/null_at_heartbeat_does_not_hold` | `C2126PhoneHomeHostStatsTests.null_at_heartbeat_does_not_hold` assertion `cache.Latest("server2").ShouldBeNull()` |
| PC-4 | break G-4 by omitting hostStats when At and Current are set | `/*/*/C2126HeartbeatHostStatsTests/heartbeat_carries_disks_when_the_snapshot_has_at_and_current` | `C2126HeartbeatHostStatsTests.heartbeat_carries_disks_when_the_snapshot_has_at_and_current` assertion `payload["hostStats"].ShouldNotBeNull()` |
| PC-5 | break G-5 by attaching hostStats when At is null | `/*/*/C2126HeartbeatHostStatsTests/heartbeat_omits_host_stats_when_the_snapshot_has_no_at` | `C2126HeartbeatHostStatsTests.heartbeat_omits_host_stats_when_the_snapshot_has_no_at` assertion `payload["hostStats"].ShouldBeNull()` |

PC-3's later State assertion is `row.State.ShouldBe("offline")`. It fails with live if execution reaches it. The first red is the Latest assertion.

### Out of scope

- Editing `WorkspaceDiskPressure`, `HostStatsCache`, `HostStatsPollService`, `RequestTimeoutMs`, `StaleAfterMs`, `PollIntervalMs`, `Program.cs`, `TempSweep.Execute`, the temp-family registrations, Postgres compose, and the CARD-2269 disk-census command. The pull-shaped sample class stays the previous slice's row (`bin-c2126-host-stats/`).
- A new witness that ages the clock past `SampleFreshMinutes`. The bound is the existing `Read` filter, described above.
- CARD-2400 ranges, whole files left untouched: `RunnerTerminalSession.cs` (527 lines; `StopWatching` at 461; `WaitForExitAsync` at 463) and `AgentSessionService.cs` (`RecoverRunningDispatchBriefAsync` at 1305). Also `GrokStartupReadiness.cs` and `GrokStartupCaptureStore.cs`.
- CARD-2145 and CARD-2291 dispatcher ranges, whole files left untouched: `AgentTaskDispatcher.cs` (10438 lines; disk hold at 1590–1591 with `retainStaleHold: true`; `DescribeAgentWaitAsync` at 1828; `withholdKill` at 2877–2880; `TryFailArm2ConditionalAsync` at 8504; `PlaceOnStandingAgentAsync` at 9387), `AgentTaskDispatcher.Admission.cs` (391 lines), and `SessionMessageQueueService.DispatchBrief.cs` (321 lines). Line numbers are plan ground truth `4b8d42918`.

### Touch

Only the Files table above. `PhoneHomeContracts.cs` 183–186. `PhoneHomeCommandDispatcher.cs` 1299–1303 and the new accessor beside it. `PhoneHomeConnectionService.cs` 500–504 on the plan's ground-truth numbering; on this tip the send is lines 447–451. `PhoneHomeLiveConnection.cs` optional callback after `heartbeatDeadline`, invoked when `HostStats` is non-null. `PhoneHomeRunnerDirectory.cs` optional `HostStatsCache?` last, `ObserveHeartbeatHostStats`, and the callback passed at the `new PhoneHomeLiveConnection` site. `AntiphonComposition.cs` 586–596 passes the existing cache. The two new test files.

### Existing tests affected

No migration, no public HTTP route, no operation label, no remote script, and no statement budget. CARD-1782 impacted-classes table: none.

Classes named for the compatibility note: `PhoneHomeDirectoryTests`, `PhoneHomeServerHeartbeatDeadlineTests`, and `PhoneHomeConnectionServiceTests` stay source-compatible because the new parameters are optional and at the end, and a null `HostStats` is omitted. They are not checkpoint rows. `C2126HostStatsSampleTests` is not edited. The new classes are `C2126PhoneHomeHostStatsTests` and `C2126HeartbeatHostStatsTests`.

### Cost

Standards: `docs/test-performance-standards.md` R1–R5 and R10. Both new classes are in-memory. Process starts per test, setup and code under test: 0. No git, dotnet, or shell child. The runner construction creates one temp directory and a secret file, the same way `Service` does. No AppHost, no Postgres, no real socket. The frozen `FakeTimeProvider` is not advanced, so pass/fail does not depend on host speed. The 10-second class timeout is a hang cap, about the plan's provisional row and not a measured p95. No seam or budget gap. Do not route back to Plan.

`EstimatedMinutes` 12 on each row stays the plan's build wall. It is not a measured test p95, and this design does not invent one. Each row is under the 15-minute advisory. Derived row timeout `max(15, 3 * 12)` = 36 minutes. Do not set `totalTimeoutMinutes`. `DeriveTotalMinutes` is `max(30, 2 * 24 + 10)` = 58.

Per-row floors, ordinary Code, sum of the checkpoint column: CP-1 12 minutes, CP-2 12 minutes, ordinary V/R floor 24 minutes. The S1 red run is the same shape of build, another 12 minutes, and is not a third row. PC floor is the closed pack: 5 controls × 3 phases × 12 minutes = 180 minutes. Total = 12 + 24 + 180 = 216 minutes. Leaving the four pull-shaped methods out of the table saves that class's 12-minute build. The poller and the class are unchanged, so the saving is the whole row.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests -> bin-c2126-heartbeat/` | phone-home-hold | `/*/*/C2126PhoneHomeHostStatsTests/*` | V-1, V-2, V-3 | 3 executed, 0 failed, 0 skipped | 3 | 12 |
| CP-2 | S3 | `tests/Antiphon.SessionRunner.Tests -> bin-c2126-heartbeat-send/` | heartbeat-send | `/*/*/C2126HeartbeatHostStatsTests/*` | V-4, V-5 | 2 executed, 0 failed, 0 skipped | 2 | 12 |

Importer fields, platform omitted on every row. CP-1 project `tests/Antiphon.Tests`, filter `/*/*/C2126PhoneHomeHostStatsTests/*`, Min 3, output `bin-c2126-heartbeat/`. CP-2 project `tests/Antiphon.SessionRunner.Tests`, filter `/*/*/C2126HeartbeatHostStatsTests/*`, Min 2, output `bin-c2126-heartbeat-send/`. The two rows build different projects. Neither output path contains the substring `ref`. Both paths end with `/`.

The S1 red witness, filter `/*/*/C2126PhoneHomeHostStatsTests/heartbeat_sample_is_stored_and_the_hold_reads_it`, project `tests/Antiphon.Tests`, Min 1, failing assertion `pressure.Read("server2").ShouldNotBeNull()`, is the commit before the S2 fix. It is not a third row. After S2 that method is one of the three executions in CP-1.

`C2126HostStatsSampleTests` is not a row. The prior plan's `bin-c2126-host-stats/` row covered the pull-shaped gates. This slice leaves that class and the poller unchanged.
