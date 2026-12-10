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

## Checkpoint sketch

TestDesign owns the recipe prose and may replace this sketch. The table is the contract. There is no folded verification section, so the next stage is test-design.

S1 stays unlisted: it is red, and the table's Expect is green. CP-1 and CP-2 run after S2. CP-3 runs after S3. Head mode, `--expected-source-sha` the committed HEAD. Omit `--runner` and `--platform`.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.SessionRunner.Tests -> bin-c2126-families/` | clone-families | `/*/*/(C2126CloneFamilySweepTests*)\|(C1677TempFamilyRegistryTests*)/*` | D-1, D-2, D-3, D-4, D-5 | 11 executed, 0 failed, 0 skipped | 11 | 12 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2126-live-owners/` | live-owners | `/*/*/RunnerWorktreeRetentionServiceUnitTests/live_owner_query_sets_or_withholds_the_list*` | D-3 | 1 executed, 0 failed, 0 skipped | 1 | 12 |
| CP-3 | S3 | `tests/Antiphon.Tests -> bin-c2126-host-stats/` | host-stats | `/*/*/C2126HostStatsSampleTests/*` | D-6 | 4 executed, 0 failed, 0 skipped | 4 | 12 |
