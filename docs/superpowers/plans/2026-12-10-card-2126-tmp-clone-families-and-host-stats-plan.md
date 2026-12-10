# CARD-2126 unregistered temp clones and Linux host-stats samples

Base `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`. No production code in this commit. Two independent slices. Slice A registers four historical `/tmp` families on the existing dry-run sweep. Slice B does not change the poller unless a new witness fails on this tree.

`GET /api/runner-defaults` was revision 2, global runner `server2`, kind defaults empty. `GET /api/session-runners` was read. These checkpoints are portable. Omit `--runner` and `--platform`.

Code stays fast-forward-only on its task branch. Landing rebases onto the target. This plan does not tell Code to rebase or merge, and it does not merge master into the branch.

This plan adds no session that waits for input.

## Decisions

D-1. Register four families on `RunnerTempSweep.RegisteredFamilies`. Each pattern is anchored with `^` and `\z`, and none of them contains `.*`, `.+`, `\S`, `\w`, `.?`, or `$`.

| Id | Pattern | Measured sample |
|---|---|---|
| `land-clone` | `^antiphon-[0-9a-f]{8}-land\.[A-Za-z0-9]{6}\z` | `antiphon-d3005598-land.bIYSW6` |
| `master-clone` | `^antiphon-[0-9a-f]{8}-master\.[A-Za-z0-9]{6}\z` | `antiphon-77ea6da9-master.zN4vha` |
| `rc-checkout` | `^antiphon-rc[0-9]{1,4}-[0-9a-f]{8}\z` | `antiphon-rc25-9e44e4dd` |
| `card-wt` | `^c[0-9]{4}-[A-Za-z0-9]{1,32}-wt\z` | `c2152-red-wt` |

`DefaultEnabled` is true. `MinAgeHours` is 48. The request age stays 24, and the sweep already keeps a candidate until `max(request age, family age)`. Producer and literal are null: no repository file creates these names. The shipped count goes from 20 to 24.

Rejected: a looser `c<NNNN>-*-wt` pattern. The registry test forbids `.*`. A hyphen inside the middle token stays unregistered (`c2152-red-blue-wt`). Rejected: `DefaultEnabled` false. The server sends only `claude-scratch=false` and `review-clone=true`, and a missing key uses `DefaultEnabled`. False would hide these names as `family_disabled` and would never show `would_remove` while `Execute` stays false.

D-2. `C1677TempFamilyRegistryTests` grows its null-producer allow-list. Today a null producer is legal only for `claude-scratch` and `dotnet-sdk-empty`, and both must stay `DefaultEnabled` false. The four new ids may have a null producer and `DefaultEnabled` true. The other twenty families keep a producer pin. The count assertion becomes 24. The comment on `TempFamily` that says a null producer is only those two families is updated in the same commit.

Rejected: invent a producer literal. A search of this tree found no `antiphon-<8 hex>-land.<6>`, `antiphon-<8 hex>-master.<6>`, `antiphon-rc<N>-<8 hex>`, or `c2152-red-wt` writer. Pinning a file that does not create the name would make the registry test a lie.

D-3. A live task is kept by a new optional list, not by the existing evidence-owner list. `ListEvidenceOwnersAsync` returns only terminal, slot-released tasks with no live session and no pending land (`EligibleEvidenceOwners`). A live task is absent from that list. Treating "no match" as eligible would delete a live `land-clone` or `master-clone`. Review-clone already requires a match in that terminal list; this slice does not change that rule.

Add optional `LiveOwners` at the end of `EvidenceRetentionRequest` (`IReadOnlyList<Guid>? LiveOwners = null`). The server fills it from a new store read of non-terminal tasks for that runner, reusing the store's existing terminal-status set. Cap 1000 ids. A successful query with zero rows sends an empty list. A failed query, or a result over the cap, sends null and does not stop the rest of the sweep.

The runner, for `land-clone`, `master-clone`, and `rc-checkout`, takes the first `[0-9a-f]{8}` in the name and compares it with `id.ToString("N")` prefix, ordinal:

- `LiveOwners` null: keep, reason `owner_not_terminal`. The census is unknown.
- One or more live ids share that prefix: keep, reason `owner_not_terminal`.
- Empty list, or no live id has that prefix: not a known live task. Age, holder, owner, and the other existing keeps still apply.

`card-wt` has no 8-hex task token. A null `LiveOwners` keeps it (`owner_not_terminal`). A non-null list does not keep it by owner. It is then eligible only when it is old, unheld, runner-owned, and not denied or a symlink. Residual: an idle `card-wt` with no open holder and no 8-hex owner, older than 48 hours, can be `would_remove`. `Execute` stays false, so that row is a preview.

Rejected: copy the review-clone positive proof (the name must match a terminal owner). The rc 8 hex is often a commit prefix, and `card-wt` has no task id. That rule would keep the measured trees forever and would not show `would_remove`. Rejected: put live ids into the existing `Owners` list. Review-clone treats membership of that list as permission to delete after `VerifyTerminalAsync`.

D-4. The four families use a 20 GiB inventory ceiling, the same size review-clone already uses when evidence protection is on. The global `InventoryBytes` stays 1 GiB. `Walk` applies `max(InventoryBytes, family ceiling)` only when the evidence request is present and the family's ceiling is set. A checkout over 100,000 entries stays `inventory_limit`. This slice does not count files under the host `/tmp`.

The removal loop today reports `tick_bound` before the owner refusal. For these four families only, the live-owner refusal runs first and does not consume the tick budget. An eligible tree larger than the remaining `MaxBytesPerTick` (checked-in 12884901888, 12 GiB) stays `tick_bound`. Emergency mode already raises that request budget; this slice does not change it.

Rejected: raise global `InventoryBytes` or the checked-in 12 GiB tick budget. Every other family would inherit that ceiling.

D-5. `TempSweep.Execute` and `RunnerWorktreeRetention.Execute` stay false. `Runners` stays `["server2"]`. The one-shot preview already forces DryRun. Deletion remains the operator's per-runner `TempSweep.Execute` switch, and `CheckTempExecutionAsync` already refuses Execute unless that flag is true and the runner is in `Runners`. Adding `server2-temp` to `Runners` is an operator step after the image roll, not a line in this commit.

The existing deny list is the keep list: `antiphon-pty-hosts`, `antiphon-pty-`, `CoreFxPipe_`, `dotnet-diagnostic-`, `clr-debug-pipe-`, `.X`, `systemd-`, `node-compile-cache`, and the CARD-0826 exact names. A symlink is not followed and is not deleted. Tests use `C1677TempSweepTests.Scratch` (a private directory under the test temp). They do not enumerate the host `/tmp`.

D-6. Slice B does not patch the poller on a guess. On 2026-12-10 the two Linux phone-home runners were `available` and `dispatchEligible`, with a current heartbeat and `hostStatsV1` advertised, while `GET /api/hosts/stats` showed them `offline`, with no `observedAt` and no disks. The desktop row on the same poller was `live`. The reason string `unavailable` is `SessionRunnerCatalogue.IneligibleReason`'s fallback. `HostStatsPollService.DescribeAsync` calls that fallback even when the runner is eligible, and it does not read drain state for an eligible runner. It is not evidence of a closed socket. `server2` was draining and still dispatch-eligible; `server2-temp` was not draining. Drain does not explain the empty samples.

The server poll does not consult `hostStatsV1`. A missing feature would be state `unsupported`. HTTP `GET /host-stats` and phone-home operation HostStats both return `IHostStatsSource.Snapshot()`. A body is stored only when `At` and `Current` are both set (`HostStatsPollService.PollHostAsync`). `TryApplyHostPollResult` drops the apply, and records neither a sample nor a failure, when the slot epoch or the live connection epoch disagrees with the client's `ConnectionEpoch`. The poller's own `RequestTimeoutMs` is 3000, while `PhoneHomeLiveConnection.RequestTimeoutFor` gives HostStats the 60-second default. HostStats on the runner is not behind `MutationLock`.

`HostStatsPollCancellationTests` already stores a sample and projects `live` when `ConnectionEpoch` is null (the interface default applies the result). That does not reproduce the production gap. The new class below locks the four gates. If all four pass at the parent commit, Code commits the tests and does not edit `HostStatsPollService`, `PhoneHomeRunnerClient`, `PhoneHomeRunnerDirectory`, or `RequestTimeoutMs`.

Rejected: poll runners that are not dispatch-eligible. Both Linux runners were eligible. Rejected: scrape a container-local HTTP port. Rejected: raise the 3-second timeout, or delete the epoch fence, without a failing witness. A superseded connection must not publish.

D-7. Postgres stays on the named volume `antiphon-server2-postgres_pgdata` (`docker-compose.server2-postgres.yml`). That volume is on the same LV as `/work` and `/tmp`. Splitting it is a later slice. This plan does not edit that compose file.

D-8. Out of scope, and not to be edited: `AgentTaskDispatcher.cs`, `RunnerTerminalSession.cs`, the CARD-2145 S3/S4 dispatcher work, CARD-2399, CARD-2400, the CARD-2269 disk-census grammar, and mirror retention of `/work/worktrees` (measured 56 GB in 16 directories; `RunnerWorktreeRetention.Execute` stays false). CARD-1896's `review-clone` and `session-ansi` rows stay as they are. Adding families to the existing sweep is not a new architectural seam.

## Ground truth

| Card assumption | What this tree does |
|---|---|
| Temp sweep and evidence retention exist | Yes. `server/appsettings.json` `RunnerWorktreeRetention.Execute` is false (line 258). `TempSweep.Enabled` is true, `Execute` is false, `EvidenceEnabled` is true, `MinAgeHours` is 24, `MaxBytesPerTick` is 12884901888 (line 273). `Runners` is `server2` only. |
| The measured `/tmp` names are swept | No. They are outside `RegisteredFamilies` (`RunnerTempSweep.cs` lines 66–139, 20 families). Unregistered names are counted by `Normalize` and never deleted. |
| Those names have a producer pin | No current repository literal. `.NET` `CreateTempSubdirectory` / `mktemp` with a dotted prefix explains `antiphon-<8 hex>-land.<6>`. |
| A non-terminal task id in the name is kept | Not by the owner list alone. That list is terminal-only (`RunnerWorktreeRetentionStore.EligibleEvidenceOwners`). Review-clone keeps a name that does not match it. The new families need `LiveOwners` (D-3). |
| 11–12 GB trees become removable once registered | Not under the 1 GiB walk ceiling. Review-clone is the only family raised to 20 GiB, and only with evidence protection (`Walk`, around line 734). A tree larger than the remaining 12 GiB tick budget is `tick_bound`. |
| Standing runner image can dry-run while `EvidenceEnabled` is true | No. `SweepTempAsync` returns `runner_not_eligible` unless the runner advertises `evidenceRetentionV1` (and `tempSweepV1`). Execute also needs `tempSweepAuthorityV1`. The standing image `ac8339c754` lacks `evidenceRetentionV1` and `tempSweepAuthorityV1`. The temp image `45a97f99ef` advertises `tempSweepV1`, `evidenceRetentionV1`, and `tempSweepAuthorityV1`, and it is not in `Runners`, so the cron tick does not visit it. |
| Linux host stats feed the 60 GiB warning and 20 GiB hold | The thresholds exist (`WorkspaceDiskAlarm` `WarnFreeGiB` 60, `HoldFreeGiB` 20, `IncludeRootAndTemp` true, both Linux runner ids mapped to `/work`). `WorkspaceDiskPressure.ReadVolumes` uses a fresh `/`, `/tmp`, or `/work` disk. The poller had no sample for either Linux runner, so the hold does not evaluate. The desktop row was live. |
| `hostStatsV1` gates the server poll | No. The server never reads that feature for HostStats. Phone-home auth is the connection itself. |
| Postgres is a separate volume | It is a named volume on the same LV. Later slice (D-7). |

## Slices

S1, red, commit first. Add `tests/Antiphon.SessionRunner.Tests/C2126CloneFamilySweepTests.cs`, namespace `Antiphon.SessionRunner.Tests`, `[Category("Unit")]`, `[Timeout(10_000)]`. Reuse `C1677TempSweepTests.Scratch`. Do not add `ParallelLimiter`. Eight `[Test]` methods, no `[Arguments]` rows:

1. `four_families_match_measured_samples_and_reject_variants` — the four ids exist, `RegisteredFamilies.Count` is 24, each sample matches, and a trailing newline, a prefix, a suffix, `c2152-red-blue-wt`, and `antiphon-land-verify-` plus 32 hex do not. Each new family's inventory ceiling is `20L << 30`. `claude-scratch` and `dotnet-sdk-empty` stay null-producer and `DefaultEnabled` false.
2. `dry_run_would_remove_an_old_unheld_clone_and_leaves_the_directory` — `antiphon-d3005598-land.bIYSW6`, a few small files aged 49 hours, runner uid, empty holder scan, `LiveOwners` empty. DryRun verdict `would_remove`. The directory remains.
3. `a_live_owner_prefix_is_kept_in_execute` — the same tree, `LiveOwners` contains a guid whose `N` form starts with `d3005598`, mode Execute. Verdict kept, reason `owner_not_terminal`, directory remains.
4. `a_null_live_owner_list_keeps_the_clone` — `LiveOwners` null, Execute, same keep. This is the fail-closed census.
5. `an_open_holder_is_kept` — empty `LiveOwners`, holder scan returns one pid. Kept, `live_process`, in Execute.
6. `a_clone_younger_than_48_hours_is_kept` — 47 hours, `too_young`.
7. `denied_symlink_and_unknown_names_are_not_removed` — `antiphon-pty-hosts` and a name under `antiphon-pty-` are not removed; a symlink candidate is not followed; `antiphon-not-a-clone` stays unregistered.
8. `two_live_prefixes_and_card_wt_follow_the_owner_rule` — two live guids sharing `d3005598` keep the land clone; `c2152-red-wt` at 49 hours with a non-null empty live list and no holder is `would_remove` in DryRun and the directory remains; the same `card-wt` with a holder is kept; `card-wt` with null `LiveOwners` is kept.

S1 is red because the four ids and `LiveOwners` are absent. The class compiles against the current sweep types and fails assertions. Reason to report: `S1 red witness: land-clone, master-clone, rc-checkout, and card-wt are not registered`.

S2, green. In `RunnerTempSweep.cs`, add the four families, the per-family ceiling, and the refusal in D-3 and D-4. Update `C1677TempFamilyRegistryTests` in this same commit (count 24 and the allow-list). Add `LiveOwners` to `EvidenceRetentionRequest`. Add `ListLiveOwnerIdsAsync` on `IRunnerWorktreeRetentionStore` and `RunnerWorktreeRetentionStore`, and set the field in `SweepTempAsync` only. Update the nested store fake in `RunnerWorktreeRetentionServiceUnitTests` and add one method, `live_owner_query_sets_or_withholds_the_list`: a successful query of one id sends that id; zero rows sends an empty list; over the cap sends null. One short paragraph in `docs/docker-stack.md` under "Runner temp sweep": these four historical families, 48 hours, the 20 GiB ceiling only for them, `LiveOwners` null keeps them, and `Execute` stays false. Do not rewrite the older family table in that section.

S3, characterization. Add `tests/Antiphon.Tests/Application/C2126HostStatsSampleTests.cs`, `[Category("Unit")]`, four methods, built the way `HostStatsPollCancellationTests` builds `HostStatsPollService` and `WorkspaceDiskPressure` over the cache. No AppHost, no socket, no production runner.

1. `matching_epoch_stores_disks_and_the_hold_reads_them` — the directory applies only when the slot epoch and the live epoch equal the client's non-null `ConnectionEpoch`, matching `PhoneHomeRunnerDirectory.TryApplyHostPollResult`. The body has `At`, `Current`, and disks `/`, `/tmp`, and `/work`, free under 20 GiB, total above zero, observed inside 15 minutes. One tick projects `live`. `WorkspaceDiskPressure.Read` for a runner id mapped to `/work` has `Hold`.
2. `epoch_mismatch_records_nothing` — epochs disagree. The cache stays empty. No failure is recorded. The directory remains offline.
3. `three_second_cancel_stays_offline` — `PollHostStatsAsync` does not finish before `RequestTimeoutMs` 3000. Status is the timeout result. State stays `offline`. No disk. Do not change the timeout.
4. `null_at_does_not_hold` — status Received, `At` null. No hold.

Run S3 at the parent of that commit, through the build slot, before editing any poller file. If all four pass, commit the test file only. If one fails, the smallest production change that makes that method pass is the slice, and the other three stay as they are specified. A green base means the production drop is outside this tree: read the server log for `Host stats poll fault` and `became unavailable` for the two Linux runner ids, and stop. A runner image does not fix a server that never records the frame.

## Existing tests affected

`tests/impacted-classes.json` id `temp-family-registry` lists `src/Antiphon.SessionRunner/RunnerTempSweep.cs` and class `C1677TempFamilyRegistryTests`. That class is CP-1. `WorkspaceRetentionContracts.cs`, `RunnerWorktreeRetentionService.cs`, `HostStatsPollService.cs`, and `PhoneHomeRunnerDirectory.cs` are not rows in that table. No migration, route, operation label, remote script, or statement budget. `C2126EvidenceRetentionTests` and the C1677 sweep classes construct `RegisteredFamilies` and do not assert the count 20. If one of them fails because a fixture name now matches, that failure is in this slice.

## Performance budget

Selection, three rows, no AppHost, no Postgres, no container, no network. CP-1 is `tests/Antiphon.SessionRunner.Tests`: eight new unit tests plus `C1677TempFamilyRegistryTests` (three tests, Integration, reads the repo once). CP-2 is one new method on `tests/Antiphon.Tests`. CP-3 is four unit tests on `tests/Antiphon.Tests`. Fixture setup is per test: `C1677TempSweepTests.Scratch` creates a handful of small files and deletes them. No shared host. The host-stats tests build the poller in memory the way `HostStatsPollCancellationTests` does.

No measured p95 exists for these classes. `EstimatedMinutes` 12 on each row is a provisional build-dominated ceiling, the same figure CARD-2269 used, chosen so `3 * 12 = 36` stays under the importer's 45-minute row advisory. It is not a measured p95 and not a 2x body timeout. The test body should be seconds. `C1677TempFamilyRegistryTests` already has `[Timeout(10_000)]`. The new classes use the same 10 second cap. No selection over 30 minutes is expected. No Debug task is owed for duration unless a row exceeds 30 minutes. Code records each row's wall on the checkpoint line. TestDesign replaces 12 if a measured wall says so.

Recording: the checkpoint TRX under each row's run directory. Phase times are the checkpoint line's build and test fields. External calls: none. Build and build-slot wait are outside the test body. S1's red run is one extra native build of `tests/Antiphon.SessionRunner.Tests`, unlisted, reason above.

Linux builds of these rows use `UseAppHost=false`, `TEMP=/tmp`, and `ANTIPHON_LINUX_COMPILER_POLICY=0`. Start a build only when the one-minute load is below 16. Native `bin/` and `obj/`. No `-o`. A checkpoint row takes its own slot. Exit 4 is a slot timeout: report the row as not run. Do not retry it unleased.

## Activation

| Change | What has to roll |
|---|---|
| Family table, ceiling, live-owner refusal | Session-runner image. The temp runner first: its current image can enter a sweep, and the measured 42 GB is there. The standing runner also needs an image that advertises `evidenceRetentionV1`, or `EvidenceEnabled` keeps the sweep at `runner_not_eligible` no matter which families exist. |
| `LiveOwners` on the sweep request | Server deploy. An old runner ignores the new JSON field. A new runner with a null list keeps all four families. Safe in either order. Samples appear as `would_remove` only after both are running and someone requests a dry run. |
| Visit the temp runner | Operator, after that image. Post the existing one-shot preview, or add the temp runner id to `RunnerWorktreeRetention.Runners`. Not this commit. |
| `TempSweep.Execute=true` | Operator only, per runner, and only after a dry-run page shows the paths. `tempSweepAuthorityV1` is required for that delete. Not this commit. |
| Host-stats samples | No runner image. If CP-3 is green at the base, do not deploy a poller change. Read the server poll log. Desktop already shows the poller process is alive. |
| Postgres volume split | Later slice. No compose edit here. |

## Verification design

This section replaces the checkpoint sketch. There is one `### Checkpoints` table. The three rows are portable: one Min integer, no `EstimatedMinutesWindows`, and no `--runner` or `--platform`. Head mode, `--expected-source-sha` the committed HEAD. S1 stays unlisted because it is red and the table's Expect is green. CP-1 and CP-2 run after S2. CP-3 runs after S3.

### Inspection

| Bodies read | Boundary |
|---|---|
| This plan at `a3deaad9823d2aa832901484bc5b306f4ea0cbf0`: D-1 through D-8, Slices, Existing tests affected, Performance budget, Activation | V-1 through V-13 and R-1 through R-4. The sketch that stood here is replaced by this section. |
| `src/Antiphon.SessionRunner/RunnerTempSweep.cs` `RegisteredFamilies` (20 families, lines 66–139), `TempFamily` (no per-family ceiling), `Walk` (20 GiB only when `reviewClone`, line 734), removal loop (tick bound before holder and owner, lines 505–524) | V-1, V-2, V-3, V-5, V-6, V-7, R-1, R-2. S1 compiles against these members. |
| `src/Antiphon.SessionRunner.Contracts/WorkspaceRetentionContracts.cs` `EvidenceRetentionRequest` (no `LiveOwners`) and `TempSweepCodes` | V-3, V-4, V-9. `owner_not_terminal` is a string, not a `TempSweepCodes` constant. |
| `tests/Antiphon.SessionRunner.Tests/C1677TempFamilyRegistryTests.cs` (3 `[Test]`, 0 `[Arguments]`, count assertion 20) and `C1677TempSweepTests.Scratch` | CP-1 roster and the fixture. New sweep tests reuse `Scratch`. They do not add `ParallelLimiter`. |
| `tests/Antiphon.Tests/Application/RunnerWorktreeRetentionServiceUnitTests.cs` nested `Store` (no live-owner method) and `C1677RetentionSettingsTests.Shipped_defaults_are_on_for_server2_with_execute` | V-9 and the Execute pin. The settings method is not a checkpoint row. |
| `server/Application/Services/HostStatsPollService.cs` `PollHostAsync` (sample only when `At` and `Current` are set; `CancellationTokenSource` of `RequestTimeoutMs` 3000 on the injected `TimeProvider`; record only inside `TryApplyHostPollResult`) and `ISessionRunnerDirectory.TryApplyHostPollResult` (null epoch applies; non-null epoch returns false) | V-10 through V-13, R-4. `PhoneHomeRunnerDirectory.TryApplyHostPollResult` is the production fence. CP-3 does not open a socket. |
| `server/appsettings.json` `RunnerWorktreeRetention.Execute` false, `TempSweep.Execute` false, `Runners` `["server2"]`, `MaxBytesPerTick` 12884901888 | G-4. Code does not change these values. |

On this commit no `C1677` sweep fixture and no `C2126EvidenceRetentionTests` fixture name matches the four patterns. `Card2269DiskCensusCommandTests` uses the strings `antiphon-0123abcd-master.suffix` and `c2152-red-wt` as census grammar. Those strings are not sweep entries.

### Delivery inventory

No new queue and no session input. There is no `UserPrompt` transcript.

Slice A adds `LiveOwners` on the sweep request. The producer is `SweepTempAsync`, only, after `ListLiveOwnerIdsAsync`. The destination is the runner sweep. The request is not stored. The runner receipt is the `TempSweepCandidate` verdict plus the directory still on disk, matched by the fixture name. The server receipt is the `LiveOwners` value on the `PhoneHomeTempSweepRequest` the client double records: one id, an empty list, or null. A queue insert, a lane row, or an ack is not that receipt. The in-process `RunnerTempSweep` over `C1677TempSweepTests.Scratch`, and the in-memory store and client doubles, are the substitutes. They stand in for the phone-home RPC. CP-2 still requires the request the service built, not a stub that assigns the list itself.

Slice B's producer is `HostStatsPollService.PollHostAsync`. The destination is `HostStatsCache`, then `WorkspaceDiskPressure.Read`. The receipt is the projected state and the `Hold` flag for a runner mapped to `/work`. The in-memory poller, cache, and directory double are the substitute for the phone-home frame. A socket is not the receipt.

### Red before green

S1 adds `tests/Antiphon.SessionRunner.Tests/C2126CloneFamilySweepTests.cs` only. Namespace `Antiphon.SessionRunner.Tests`, `[Category("Unit")]`, `[Timeout(10_000)]`. It compiles against the current sweep types. `LiveOwners` is carried as a `liveOwners` member on the anonymous evidence object deserialized with `PhoneHomeFraming.Json`, the same shape `C2126EvidenceRetentionTests` uses. `JsonSerializerDefaults.Web` ignores an unknown member, so the file compiles today and binds after S2 adds `IReadOnlyList<Guid>? LiveOwners = null` at the end of `EvidenceRetentionRequest`. The per-family ceiling is read by name:

`family.GetType().GetProperty("InventoryCeiling")`

S2 adds public `long? InventoryCeiling` on `TempFamily`, null on the existing twenty families and `20L << 30` on the four new ones. The reflection assertion compiles today. `Walk` uses `max(InventoryBytes, InventoryCeiling)` only when the evidence request is present and `InventoryCeiling` is set. The global default stays `1_073_741_824`.

The witness method is `four_families_match_measured_samples_and_reject_variants`. Its first assertion is:

`RunnerTempSweep.RegisteredFamilies.ShouldContain(family => family.Id == "land-clone");`

On this commit that assertion fails. The table has 20 families and no `land-clone`. Shouldly reports the missed predicate. The same method then asserts `master-clone`, `rc-checkout`, `card-wt`, `Count.ShouldBe(24)`, each measured sample matches, a trailing newline, a prefix, a suffix, `c2152-red-blue-wt`, and `antiphon-land-verify-` plus 32 hex do not, `MinAgeHours` is 48, producer and literal are null, `DefaultEnabled` is true, `InventoryCeiling` is `20L << 30`, and `new TempSweepLimits().InventoryBytes` is `1_073_741_824`. Those lines are not reached. `claude-scratch` and `dotnet-sdk-empty` stay null-producer and `DefaultEnabled` false.

Reason to report: `S1 red witness: land-clone, master-clone, rc-checkout, and card-wt are not registered (48 h, 20 GiB ceiling). First failing assertion: C2126CloneFamilySweepTests.four_families_match_measured_samples_and_reject_variants RegisteredFamilies.ShouldContain id land-clone.`

The other seven methods also fail, on the candidate assertion, because those names are unregistered. They are not the witness.

Run S1 once, unlisted, through the host slot, native output, only when the one-minute load is below 16. Pass no `-o`, `--output`, or `OutputPath`. Exit 4 means the witness did not run. Do not retry it unleased or with `--no-slot`.

`TEMP=/tmp ANTIPHON_LINUX_COMPILER_POLICY=0 scripts/antiphon build-slot --label c2126-s1-red -- dotnet run --project tests/Antiphon.SessionRunner.Tests --property:UseAppHost=false -- --treenode-filter "/*/*/C2126CloneFamilySweepTests/*"`

The table's Expect is green, so this run is not a checkpoint row.

### Test recipe

Reuse `C1677TempSweepTests.Scratch`. A handful of small files, a fake clock, a scripted uid, and a scripted holder scan. Zero child processes. Do not enumerate the host `/tmp`. Request `MinAgeHours` is 24 on every new sweep call. The family floor is 48, and the sweep keeps a candidate until `max(request age, family age)`. A request age of 48 would hide a broken family floor.

`dry_run_would_remove_an_old_unheld_clone_and_leaves_the_directory` plants `antiphon-d3005598-land.bIYSW6` at 49 hours with `LiveOwners` empty and DryRun. The sweep limits for this method set `InventoryBytes` to 100, below the planted bytes (the scratch default is three 64-byte files, 192 bytes) and far below `20L << 30`. Verdict `would_remove`. The directory remains. With the family ceiling missing, those 192 bytes are `inventory_limit` and this assertion fails. The production default `InventoryBytes` is not changed. The other methods use the default limits unless the live-owner budget arrangement below says otherwise.

`a_live_owner_prefix_is_kept_in_execute` uses the same tree, Execute, and a `liveOwners` array whose `Guid.ToString("N")` starts with `d3005598`. First arrangement: the tree fits the tick budget. Verdict kept, reason `owner_not_terminal`, directory remains. Second arrangement, same method: `MaxBytes` below the planted bytes. The reason is still `owner_not_terminal`, because the live-owner refusal runs before the tick budget and does not consume it. Two guids that share `d3005598` are the same keep, asserted in `two_live_prefixes_and_card_wt_follow_the_owner_rule`.

`a_null_live_owner_list_keeps_the_clone` sends JSON `liveOwners: null`, Execute, and expects the same keep. `two_live_prefixes_and_card_wt_follow_the_owner_rule` also keeps `c2152-red-wt` when `liveOwners` is null. A non-null empty list does not keep `card-wt`: at 49 hours, DryRun, no holder, verdict `would_remove`, directory remains. The same `card-wt` with a holder is kept, reason `live_process`.

`an_open_holder_is_kept`: empty `LiveOwners`, one pid, Execute, reason `live_process`, directory remains. `a_clone_younger_than_48_hours_is_kept`: 47 hours, request age 24, reason `too_young`. `denied_symlink_and_unknown_names_are_not_removed`: `antiphon-pty-hosts` and a name under `antiphon-pty-` are not removed; a symlink candidate is reason `symlink` and its target is not walked; `antiphon-not-a-clone` is unregistered and remains.

CP-2's `live_owner_query_sets_or_withholds_the_list` drives `SweepTempAsync` with `TempSweep.Enabled` and `EvidenceEnabled` true, `Execute` false, and a directory double whose features contain `tempSweepV1` and `evidenceRetentionV1`. The client double records the request. The nested store grows `ListLiveOwnerIdsAsync`. One method, three outcomes in this order, plus the failed query last: one id sends that id; zero rows sends an empty list; 1001 ids sends null; a thrown query sends null and the sweep request is still recorded. Cap 1000. No Postgres.

CP-3 builds `HostStatsPollService` and `WorkspaceDiskPressure` the way `HostStatsPollCancellationTests.CreatePoll` does. `[Category("Unit")]`, `[Timeout(10_000)]`. The directory double's `TryApplyHostPollResult` applies only when the slot epoch and the live epoch equal the client's non-null `ConnectionEpoch`, and it does not invoke the callback otherwise. That is the same condition as `PhoneHomeRunnerDirectory.TryApplyHostPollResult`. The double is the substitute for a live socket. A null epoch is not a case in this class. The three-second test leaves `PollHostStatsAsync` waiting on the linked token and advances the `FakeTimeProvider` by 3000 ms. It does not `Task.Delay`. `RequestTimeoutMs` stays 3000.

`matching_epoch_stores_disks_and_the_hold_reads_them`: epochs equal, body has `At`, `Current`, and disks `/`, `/tmp`, and `/work`, free under 20 GiB, total above zero, observed inside 15 minutes. One tick projects `live`. `WorkspaceDiskPressure.Read` for a runner mapped to `/work` has `Hold`. `epoch_mismatch_records_nothing`: epochs disagree, the callback is not invoked, the cache stays empty, no failure is recorded, the row stays offline. `three_second_cancel_stays_offline`: status is the timeout result, state stays `offline`, no disk. `null_at_does_not_hold`: status Received, `At` null, no hold.

### Slice B gate

CP-3 is a gate on the unchanged poller. Add `C2126HostStatsSampleTests` and run that filter before editing `HostStatsPollService`, `PhoneHomeRunnerClient`, `PhoneHomeRunnerDirectory`, or `RequestTimeoutMs`. If all four pass, commit the test file only. Do not edit those files. Read the server poll log for `Host stats poll fault` and `became unavailable` for the two Linux runner ids, and report that text. A runner image does not fix a server that never records the frame. If one method fails on the unchanged poller, the smallest production change that makes that method pass is the slice, and the other three stay as specified. That gate run is CP-3 when the test-only commit is S3. It is a second, unlisted run only when a poller edit follows and CP-3 is repeated after that commit.

### Proves it works now

- V-1 | `four_families_match_measured_samples_and_reject_variants`. The four ids exist, count is 24, each measured sample matches, the listed variants do not, `MinAgeHours` is 48, producer and literal are null, `DefaultEnabled` is true, `InventoryCeiling` is `20L << 30`, and `new TempSweepLimits().InventoryBytes` is `1_073_741_824`. The two existing null-producer families stay off.
- V-2 | `dry_run_would_remove_an_old_unheld_clone_and_leaves_the_directory`. 49 hours, request age 24, empty `LiveOwners`, DryRun, `InventoryBytes` 100, planted bytes 192. Verdict `would_remove`. The directory remains.
- V-3 | `a_live_owner_prefix_is_kept_in_execute`. A guid whose `N` form starts with `d3005598`, Execute. Reason `owner_not_terminal` both when the tree fits and when `MaxBytes` is below the planted bytes. The directory remains.
- V-4 | `a_null_live_owner_list_keeps_the_clone` and the null arm of `two_live_prefixes_and_card_wt_follow_the_owner_rule`. JSON null `liveOwners` keeps the land clone and `c2152-red-wt` with reason `owner_not_terminal`.
- V-5 | `an_open_holder_is_kept`. Empty `LiveOwners`, one pid, Execute, reason `live_process`, directory remains.
- V-6 | `a_clone_younger_than_48_hours_is_kept`. 47 hours, request age 24, reason `too_young`.
- V-7 | `denied_symlink_and_unknown_names_are_not_removed`. Deny-list names are not removed. A symlink is reason `symlink` and its target is not opened. `antiphon-not-a-clone` is unregistered and remains. `c2152-red-blue-wt` does not match `card-wt` (asserted in V-1).
- V-8 | `two_live_prefixes_and_card_wt_follow_the_owner_rule`. Two live guids sharing `d3005598` keep the land clone. `c2152-red-wt` at 49 hours with a non-null empty list and no holder is `would_remove` in DryRun and the directory remains. The same name with a holder is kept.
- V-9 | `live_owner_query_sets_or_withholds_the_list`. One id is sent. Zero rows send an empty list. 1001 ids send null. A thrown query sends null and the request is still captured.
- V-10 | `matching_epoch_stores_disks_and_the_hold_reads_them`. Equal non-null epochs store the three disks and one tick projects `live`. `Read` has `Hold`.
- V-11 | `epoch_mismatch_records_nothing`. The cache stays empty. No failure is recorded. The row stays offline.
- V-12 | `three_second_cancel_stays_offline`. The fake clock advances 3000 ms. State stays `offline`. No disk. `RequestTimeoutMs` stays 3000.
- V-13 | `null_at_does_not_hold`. Status Received, `At` null. No hold.

### Guards the regression

- R-1 | A live prefix, a null `LiveOwners` list, an open holder, an age under 48 hours at request age 24, and a symlink each keep the path. Methods for V-3, V-4, V-5, V-6, and V-7.
- R-2 | `c2152-red-blue-wt`, a trailing newline, a prefix, a suffix, `antiphon-land-verify-` plus 32 hex, and `antiphon-not-a-clone` are not removed. Methods for V-1 and V-7.
- R-3 | A live-owner query over 1000 ids, or a thrown query, sends null and does not send an empty list. V-9.
- R-4 | An epoch mismatch, a 3000 ms timeout, and a null `At` store no disks and do not hold. V-11, V-12, V-13.

### Guard inventory

| Guard | Plan invariant | Control |
|---|---|---|
| G-1 | D-3. A live 8-hex prefix keeps `land-clone`, `master-clone`, and `rc-checkout` in Execute, including when the tree is larger than the remaining tick bytes. The refusal does not consume the tick budget. | PC-1 |
| G-2 | D-1. Family age is 48 hours. With request age 24, 47 hours is `too_young`. | PC-2 |
| G-3 | D-3. A null `LiveOwners` list keeps all four families (`owner_not_terminal`). `card-wt` and the three hex families share that null site. | PC-3 |
| G-4 | D-5. `TempSweep.Execute` and `RunnerWorktreeRetention.Execute` stay false in `server/appsettings.json`. | PC-4 |
| G-5 | D-1 and D-5. A name that does not match a family is not a candidate. `c2152-red-blue-wt` does not match `card-wt`. | PC-5 |
| G-6 | D-5. An open holder keeps the path, reason `live_process`. | PC-6 |
| G-7 | D-5. A symlink is not followed and is not deleted. | PC-7 |
| G-8 | D-3. Over 1000 live ids, or a failed query, sends null. An empty list is the zero-row success. One withhold site covers both failure arms. | PC-8 |
| G-9 | D-6. A false `TryApplyHostPollResult` records nothing and records no failure. | PC-9 |
| G-10 | D-6. A body with null `At` does not hold. | PC-10 |
| G-11 | D-4. `TempSweepLimits.InventoryBytes` stays `1_073_741_824`. | PC-11 |
| G-12 | D-4. The four families' `InventoryCeiling` is `20L << 30`, and `Walk` uses it when evidence is present. | PC-12 |
| G-13 | D-6. A timeout result stores no disk and leaves the row offline. The 3000 ms value stays. | PC-13 |

13 guards, 13 controls, none missing, no control mapped twice. The deny list is unchanged. Removing `antiphon-pty-hosts` from it leaves that name unregistered, so V-7 stays green. The keep V-7 proves for that name is G-5. A null `LiveOwners` keep for `card-wt` shares G-3's site with the land clone. If Code splits that site, binding adds one variant per branch before Mutation.

### Positive controls

Code runs V/R only. Review judges these recipes before land. SourceLanding Mutation runs them after land, method-scoped, one variant at a time, on the landed SHA. Each variant is a baseline, a compiling edit, a red run, a restore, and a green run. Zero executed tests, a compile error, or an extra failed assertion is not a red result. Restore every edit. These payloads are unbound: **binding required after Code**. Classification of every row is `higher-tier-required` with reason `binding-missing`. Bind file, context, preimage, and the assertion text at the landed sources. Local inherited phases only.

| PC | Variant | Case | Compiling defect | Oracle and reachability |
|---|---|---|---|---|
| PC-1 | v1 | `a_live_owner_prefix_is_kept_in_execute` | Delete the live-prefix keep so Execute removes the tree. | The fitting-tree arrangement fails at `Reason.ShouldBe("owner_not_terminal")`. |
| PC-1 | v2 | `a_live_owner_prefix_is_kept_in_execute` | Move that keep to after the tick-budget check. | The fitting-tree arrangement still keeps. The `MaxBytes`-below-tree arrangement fails at `Reason.ShouldBe("owner_not_terminal")` and reports `tick_bound`. |
| PC-2 | v1 | `a_clone_younger_than_48_hours_is_kept` | Set the four families' `MinAgeHours` to 0. | Request age is 24, so 47 hours fails at `Reason.ShouldBe(TempSweepCodes.TooYoung)`. |
| PC-3 | v1 | `a_null_live_owner_list_keeps_the_clone` | Treat a null `LiveOwners` list as an empty list. | Execute fails at `Reason.ShouldBe("owner_not_terminal")`. The `card-wt` null arm shares this site. |
| PC-4 | v1 | `Shipped_defaults_are_on_for_server2_with_execute` | Set `TempSweep.Execute` to true in `server/appsettings.json`. | The C# default assertion stays false. The JSON assertion `temp.GetProperty("Execute").GetBoolean().ShouldBeFalse()` fails. |
| PC-5 | v1 | `four_families_match_measured_samples_and_reject_variants` | Allow a hyphen in the `card-wt` middle token (`[A-Za-z0-9-]`). | The id and count assertions pass. `c2152-red-blue-wt` fails at `IsMatch` false. The pattern still has no `.*`. |
| PC-5 | v2 | `denied_symlink_and_unknown_names_are_not_removed` | Evaluate `antiphon-not-a-clone` as `land-clone`. | The deny and symlink assertions pass. The unknown name fails at `Candidates.ShouldNotContain`. |
| PC-6 | v1 | `an_open_holder_is_kept` | Skip the holder-count keep. | Fails at `Reason.ShouldBe(TempSweepCodes.LiveProcess)`. |
| PC-7 | v1 | `denied_symlink_and_unknown_names_are_not_removed` | Follow the symlink and classify the target. | Fails at `Reason.ShouldBe(TempSweepCodes.Symlink)`. The unknown-name assertion is later. |
| PC-8 | v1 | `live_owner_query_sets_or_withholds_the_list` | Return an empty list from the withhold site (over cap and thrown query). | The one-id and zero-row arrangements pass. The 1001-id arrangement fails at `ShouldBeNull()`. The thrown-query arrangement is the same site. |
| PC-9 | v1 | `epoch_mismatch_records_nothing` | In `PollHostAsync`, record the sample when `TryApplyHostPollResult` returns false. | Fails at the empty-cache assertion. |
| PC-10 | v1 | `null_at_does_not_hold` | Treat a null `At` as a stored sample. | Fails at no `Hold`. |
| PC-11 | v1 | `four_families_match_measured_samples_and_reject_variants` | Change `TempSweepLimits.InventoryBytes` default to `20L << 30`. | The id assertions pass. `new TempSweepLimits().InventoryBytes.ShouldBe(1_073_741_824)` fails. |
| PC-12 | v1 | `four_families_match_measured_samples_and_reject_variants` | Set the four ceilings to null. | Fails at `InventoryCeiling` `ShouldBe(20L << 30)`. |
| PC-12 | v2 | `dry_run_would_remove_an_old_unheld_clone_and_leaves_the_directory` | Keep the ceiling property and make `Walk` use only `InventoryBytes`. | The property assertion is in the other method. This method fails at `Verdict.ShouldBe(TempSweepCodes.WouldRemove)` with `inventory_limit`. |
| PC-13 | v1 | `three_second_cancel_stays_offline` | On the timeout result, record a disk sample. | Fails at state `offline` with no disk. Removing the deadline instead would hang the method and is not this variant. |

15 variants. Filter for a sweep variant: `/*/*/C2126CloneFamilySweepTests/<method>`. PC-4: `/*/*/C1677RetentionSettingsTests/Shipped_defaults_are_on_for_server2_with_execute`. PC-8: `/*/*/RunnerWorktreeRetentionServiceUnitTests/live_owner_query_sets_or_withholds_the_list*`. PC-9, PC-10, and PC-13: `/*/*/C2126HostStatsSampleTests/<method>`. Each baseline and restored phase: 1 executed, 1 passed, 0 failed, 0 skipped, exit 0. Each mutant phase: 1 executed, 0 passed, 1 failed, 0 skipped, exit 1, and the failed assertion is the one named for that variant.

### Argument count

The plan's counting rule is executed TUnit results. A `[Test]` method with no `[Arguments]` is one result. Arrangements inside a method are not results. An `[Arguments]` row would be its own result, and these classes have none.

| Row | Methods | `[Arguments]` rows | Min |
|---|---:|---:|---:|
| CP-1 `C2126CloneFamilySweepTests` | 8 | 0 | 8 |
| CP-1 `C1677TempFamilyRegistryTests` | 3 | 0 | 3 |
| CP-1 total | 11 | 0 | 11 |
| CP-2 `live_owner_query_sets_or_withholds_the_list` | 1 | 0 | 1 |
| CP-3 `C2126HostStatsSampleTests` | 4 | 0 | 4 |

CP-2's four query outcomes are one executed result. Do not add `[Arguments]`. `C1677TempSweepTests` has `[Arguments]` rows and is outside these filters, so those rows are not counted. Internal assertions are not counted.

### Out of scope

`AgentTaskDispatcher.cs`, `RunnerTerminalSession.cs`, CARD-2145 S3/S4, CARD-2399, CARD-2400, the CARD-2269 disk-census grammar, and mirror retention of `/work/worktrees`. `review-clone` and `session-ansi` stay as they are. Postgres stays on `antiphon-server2-postgres_pgdata`. No compose edit. Code does not add `server2-temp` to `Runners` and does not set either `Execute` flag.

### Operator rollout

These are operator steps. They are not Code steps and they are not checkpoint rows.

The family table, the per-family ceiling, and the live-owner refusal take effect only in a session-runner image. Roll the temp runner image first. Its current image can enter a sweep, and the measured bytes are there. The standing runner needs an image that also advertises `evidenceRetentionV1`. Without that feature, `EvidenceEnabled` keeps the sweep at `runner_not_eligible` no matter which families exist. `tempSweepAuthorityV1` is required before any later delete. After that image, the operator posts the existing one-shot preview or adds the temp runner id to `RunnerWorktreeRetention.Runners`. `TempSweep.Execute=true` stays an operator switch, per runner, after a dry-run page shows the paths. An old server with a new runner sends no `LiveOwners` field, and a new runner treats the missing list as null and keeps all four families. Samples appear as `would_remove` only after both are running and someone requests a dry run.

Host-stats samples need no runner image. A green CP-3 at the unchanged poller is not a poller deploy. Read the server poll log.

### Existing tests affected

`C1677TempFamilyRegistryTests` (count 20 becomes 24, and the null-producer allow-list gains the four ids). `RunnerWorktreeRetentionServiceUnitTests` (the nested store implements `ListLiveOwnerIdsAsync`, and the new method is CP-2). New classes: `C2126CloneFamilySweepTests`, `C2126HostStatsSampleTests`. `C2126EvidenceRetentionTests` and the C1677 sweep classes construct `RegisteredFamilies` and do not assert the count 20. No fixture name in those classes matches the four patterns on this commit. A later match is in this slice. `C1677RetentionSettingsTests` is unchanged and is the PC-4 oracle. It is not in the three rows. No migration, public DTO route, operation label, remote script, or statement budget. `WorkspaceRetentionContracts.cs` gains an optional field. Callers that omit it keep compiling.

### Cost

Ordinary Code floor is the table sum, 36 minutes, plus authoring S1, S2, and S3. The S1 red witness is one extra native `build-slot` run of `tests/Antiphon.SessionRunner.Tests`, provisional 12 minutes, unlisted with the reason above. It is not part of the 36.

No measured p95 exists for these classes. `EstimatedMinutes` 12 on each row stays. It is a provisional build-dominated ceiling, the figure this plan already chose, not a measured p95 and not a 2x body timeout. `3 * 12 = 36`, which is under the importer's 45-minute row advisory, so the importer emits no row-timeout warning. The derived row timeout is `max(15, 3 * 12)` = 36 minutes. The derived total is `max(30, 2 * 36 + 10)` = 82 minutes. No `totalTimeoutMinutes` line and no `totalTimeoutOverrideReason`. The test body should be seconds. The new classes keep `[Timeout(10_000)]`. No selection over 30 minutes is expected. No Debug task is owed for duration unless a row exceeds 30 minutes. Code records each row's wall on the checkpoint line.

R1: each row is 12 minutes, under 30. R3: no AppHost, Postgres, container, or shared host. Fixture setup is per test and deletes the scratch directory. R4: the checkpoint TRX under each row's run directory. Phase times are the checkpoint line's build and test fields. External calls: none. Build and build-slot wait are outside the test body. R5: the 12 is labelled provisional. The 10-second class cap is the plan's bound, not a measured 2x p95. R6: no database, HTTP, or CLI call in the new bodies. The registry test's existing producer-file reads stay in CP-1. R10: new sweep tests start 0 git, dotnet, shell, or probe processes. They write a handful of small files. The 20 GiB ceiling is proven with `InventoryBytes` 100 and 192 planted bytes, not a 1 GiB file. CP-2 starts 0 processes. CP-3 starts 0 processes and advances `FakeTimeProvider` by 3000 ms, so the timeout does not wait on the host clock. No seam sends this back to Plan.

Each PC phase rebuilds through its own slot and runs one method. Provisional 12 minutes per phase, the same build-dominated shape, with no measured phase p95. 15 variants × 3 phases × 12 minutes = 540 minutes. The variants that edit `RunnerTempSweep.cs` touch one file, so they run one at a time. The saving against a class-wide or full-suite phase is the unrun remainder of the assembly. `Antiphon.Tests` is about 25.5 minutes of test body. The build remains. Start every build, the S1 witness, and every checkpoint only when the one-minute load is below 16. One build at a time in this worktree. Exit 4 ends that phase as not run.

Code floor 36 minutes. S1 witness 12 minutes. PC floor 540 minutes. Total verification time 588 minutes before authoring and before slot queue time. All 15 variants run at Mutation. guards=13, mapped=13, missing=0, duplicate PC maps=0.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.SessionRunner.Tests -> bin-c2126-families/` | clone-families | `/*/*/(C2126CloneFamilySweepTests*)\|(C1677TempFamilyRegistryTests*)/*` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, V-8, R-1, R-2 | 11 executed, 0 failed, 0 skipped | 11 | 12 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2126-live-owners/` | live-owners | `/*/*/RunnerWorktreeRetentionServiceUnitTests/live_owner_query_sets_or_withholds_the_list*` | V-9, R-3 | 1 executed, 0 failed, 0 skipped | 1 | 12 |
| CP-3 | S3 | `tests/Antiphon.Tests -> bin-c2126-host-stats/` | host-stats | `/*/*/C2126HostStatsSampleTests/*` | V-10, V-11, V-12, V-13, R-4 | 4 executed, 0 failed, 0 skipped | 4 | 12 |

Importer fields, platform omitted on every row. CP-1 project `tests/Antiphon.SessionRunner.Tests`, filter `/*/*/(C2126CloneFamilySweepTests*)|(C1677TempFamilyRegistryTests*)/*`, Min 11, output `bin-c2126-families/`. CP-2 project `tests/Antiphon.Tests`, filter `/*/*/RunnerWorktreeRetentionServiceUnitTests/live_owner_query_sets_or_withholds_the_list*`, Min 1, output `bin-c2126-live-owners/`. CP-3 project `tests/Antiphon.Tests`, filter `/*/*/C2126HostStatsSampleTests/*`, Min 4, output `bin-c2126-host-stats/`. CP-2 and CP-3 share a project and differ in `After`, so each keeps its own output. None of the output names contains the substring `ref`.
