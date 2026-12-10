# CARD-2378 · Same-commit incremental checkpoint intermediates

2026-12-10 · Plan task `817b2d84` · Base `90cc09eb9e9aafab4589996e617bd0e1657ec76b`

Make a second checkpoint build of an unchanged commit incremental, and build each project once per `After` group. The fresh `bin-<id>/` directory, its stamp, and the owned-output ledger stay the source proof. This plan does not reopen the landed parity harness or the persistent `bin/checkpoint-head-v1/` root in [the 2026-12-08 plan](2026-12-08-card-2378-head-mode-warm-output-plan.md).

Census, read-only, at `dc4452da2c6ba6ed32bdd8e12b5d5a3ba20e9bd6` on `feat/card-task-bbee02b0`: [checkpoint warm builds](../../investigations/2026-12-10-task-bbee02b0-checkpoint-warm-builds.md). In 48 hours, 8 of 72 server2 checkpoint rows were `build=reused`. `tests/Antiphon.Tests` scheduled builds were median 415 s (n=22, min 194, max 739). A second build of the same commit and fingerprint took 401 s after 374 s.

## Source-proof guard

A producing build still creates a new `bin-<id>/` and still refuses `pre-existing-output` and `pre-existing-build-source`. `build=reused` is a later row in the same run, against the bin that run just sealed, for the same project, `After` group, and `Repeat`. No row mounts a `bin-<id>` left by another commit.

`CheckpointIntermediateCache.PathFor` keeps `source.Commit` and `source.Fingerprint`. Head mode already hashes the commit into the fingerprint (`SourceSnapshot.HeadObservation`), so removing only the commit field does not join two clean commits. Removing both fields is rejected. A fresh bin whose compile was skipped can still contain the previous compile's bytes: on SDK 10.0.404, restoring the old source text and setting its mtime to 2000-01-01 made `CoreCompile` skip, and the new bin's DLL hash matched the newer compile (`70112b8a…`), not the restored source (`2c2e2d05…`). A verified stamp on that bin would certify the wrong commit. Cross-commit partition reuse stays behind the landed parity witness and a later plan.

## Decisions

| Decision | Reason and rejected alternative |
| --- | --- |
| D-1. Attach the existing intermediate cache to a producing standalone `row` under the same open predicate the scheduler already uses (`--expected-source-sha`, clean, known fingerprint). | 24 of 59 census runs were standalone rows. `RowRunner` calls `AppendSharedLayout` with no intermediate root, and `RowCommand` opens the cache only for `--no-build` replay. Rejected: opening the cache when the expected SHA is absent. `TryOpen` returns null in that case today, and a dirty or unbound row must keep compiling into its fresh bin. |
| D-2. Keep one cache transition. Standalone producing rows and `RunScheduler.BuildOneAsync` both prepare the partition, invalidate the seal immediately before the SDK starts, and publish the 32-byte digest only after the fresh bin is stamped and the owned ledger accepts it. | The seal protocol already lives in the scheduler (`Invalidate` before start, `Publish` after `binding.Write`). A second copy in `RowRunner` would drift. Rejected: setting the intermediate property and skipping seal publish. An empty seal makes the next `Prepare` fail closed and the following build cold, which matches the 0-byte seals in the census. |
| D-3. Make a referencing project's compile-input hash use the stable intermediate reference, and keep copying outputs into the fresh bin. | SDK 10.0.404, two-project probe: the leaf skipped `CoreCompile` and copied from the cache into the fresh bin; the referencing project rebuilt because `CoreCompileDependencyHash` included `bin-<id>/Lib.dll`. `csc /reference` and `/out` were already under the cache, and both bins' DLL hashes matched (`App` `06d99b19…`, `Lib` `d2e84827…`). That hash input is why a same-commit `Antiphon.Tests` rebuild stayed at 401 s. Rejected: reusing the previous bin as the compiler output. The fresh directory and the stamp stay. |
| D-4. The generated props keep `BaseIntermediateOutputPath` at `<relative project>/apphost-<true\|false>/` inside the partition. | `C2368_WarmProjectPathIsSafe` evaluates that relative path. The hash fix is which reference path is hashed, not a new cache root. |
| D-5. Inside one run, build the first `bin-<id>` for each (normalized project, `After` key, `Repeat`) and run later equivalent rows as `build=reused` on that bin. | The importer already warns (CARD-1493) and the scheduler already skips a second `dotnet build` when two rows share a build id. Plans still emit two ids, so both compile. The census run `20261208-172409-f053` paid 365 s and 413 s for two `tests/Antiphon.Tests` outputs. Rejected: turning the warning into an import error. In-flight plans would stop until rewritten. Rejected: coalescing across `After` groups or across runs. A different `After` is a different source slice; another run's bin is another commit's proof. |
| D-6. Add an optional `cache=attached` or `cache=cold` token on the producing row's `CHECKPOINT` line, after `build=`. A line without the token stays valid. | `BuildProgress.CachePartition` is internal and absent from `report.json`, so the census could not tell a cache miss from a full compile. Rejected: a new required report field. Old receipts and the anchored line regexes must keep parsing. |

## Ground truth

| What the card and the census assume | What the code and the probe do | Consequence |
| --- | --- | --- |
| Checkpoint output is a fresh `bin-<id>/` every producing build. | `binding.Invalidate` plus `CreateFreshDirectory` refuse `pre-existing-build-source` and `pre-existing-output` before the SDK starts (`RunScheduler` around the invalidate call, `RowRunner` for a standalone build). `unlaunched_build_preserves_partition` covers `output-exists`. `unqualified_build_keeps_invalid_seal` covers a foreign receipt. | D-5 aliases rows onto the bin this run created. It does not skip those refusals for the producing build. |
| The intermediate cache is the incremental lever, and a same-key second build should get cheaper. | Scheduled runs with an expected SHA call `CheckpointIntermediateCache.TryOpen` (`CheckpointApp`). `PathFor` hashes project, property set, commit, and fingerprint. A sealed partition survives bin cleanup (`intermediate_cache_is_shared_by_matching_builds_and_survives_bin_cleanup`). A same-commit second fresh bin of one project skips `CoreCompile` (probe, hashes `2c2e2d05…`). A referencing project does not skip, because the hash includes the fresh copy of the referenced DLL. | S1 attaches the cache on standalone producing rows. S2 changes the hash input. The key stays. |
| Dropping the commit from the partition key joins builds whose project inputs are unchanged. | For a clean head capture the fingerprint is SHA-256 of the literal `head`, the commit, and status (`SourceSnapshot.HeadObservation`). Two clean commits never share a fingerprint. The restored-mtime probe copies stale bytes into a fresh bin when the partition is shared. | D-5 and S2 are the saving that stays inside the guard. Cross-commit key reuse is not a slice. |
| One build per project per `After` group already happens. | `reportedBuilds` marks `build=reused` only when the build id repeats (`RunScheduler`). Equivalent ids are an advisory warning in `PlanTableImporter` (`C1493_DuplicateBuild_second_equivalent_build_warns_once`) and both ids are built. | S3 performs the reuse the warning already recommends, inside the run. |
| A warm slot keeps the cache and deletes `bin-<id>/`. | `WorkspaceSlotResetPolicy.KeepList` matches an `obj` segment. The cache home is `.antiphon/checkpoint-obj/obj/`. This plan does not change the keep-list. The 2026-12-08 investigation's reset disagreement stays with that plan's deferred slot work. | No slot-policy edit. |

Probe conditions, not committed: SDK 10.0.404, Linux, scratch projects with no packages, `UseArtifactsOutput`, a fresh `ArtifactsPath` per bin, and `CheckpointIntermediateCache.PropsText` selecting `BaseIntermediateOutputPath`. Single-project second bin: `CoreCompile` skipped. Two-project second bin: leaf skipped, referencing project ran `csc` after `CoreCompileDependencyHash` changed. Restored-mtime case: skipped and copied the newer DLL.

## Slices

| Slice | Files and direct verification |
| --- | --- |
| S1. Standalone producing row uses the scheduler's cache transition | `tools/Antiphon.Checkpoints/Execution/RowCommand.cs`, `RowRunner.cs`, `RunScheduler.cs`. New `CheckpointWarmBuildTests.C2378_StandaloneRow_attaches_intermediate_cache`: a producing row with `--expected-source-sha` passes `AntiphonCheckpointIntermediateRoot`, publishes a 32-byte seal, and a second fresh `bin-<id>` of the same commit prepares that partition. Missing expected SHA, a dirty tree, and a layout override leave the root unset and publish no seal. |
| S2. Compile-input hash ignores the fresh bin path | `tools/Antiphon.Checkpoints/Execution/CheckpointIntermediateCache.cs` (`PropsText`) and `BuildStep.cs` only if a property must be passed beside the props. Keep the evaluated relative path `<project>/apphost-<bool>/`. New `CheckpointWarmBuildTests.C2378_ReferencingProject_second_fresh_bin_skips_core_compile`: two package-free SDK projects, two fresh bins, one partition; the second bin's log skips `CoreCompile` for both projects; implementation DLL hashes match the first bin; a source edit with a current mtime compiles the project that owns the file and changes its hash. `C2368_WarmProjectPathIsSafe` stays the explicit path witness and changes only if that relative path changes. |
| S3. One producing build per project per `After` group | `tools/Antiphon.Checkpoints/Execution/RunScheduler.cs`. New `RunSchedulerTests.C2378_SameAfterGroup_second_row_reuses_the_first_bin`: two build ids, same normalized project, same `After`, same `Repeat`, one `dotnet build`, the second row `build=reused` on the first bin, `buildSource=verified`. A different `After` or `Repeat` still builds a second fresh bin. Producer failure does not build the alias. `PlanTableImporter` stays advisory; `C1493_*` expectations stay. |
| S4. Visible cache token, same commit as S1 | `tools/Antiphon.Checkpoints/Report/CheckpointLine.cs`. Producing lines gain `cache=attached` when the build's properties include the intermediate root and `cache=cold` when they do not. Update the anchored pattern in `RowVerbTests.C585_line_format_is_pinned_between_the_slot_line_and_the_trailer` in that commit. `CheckpointLineTests` already allows a suffix after `trx=`. One sentence in `docs/testing-and-build.md` at the checkpoint-obj paragraph: a producing standalone row with an expected SHA uses this cache, and the partition key still includes commit and fingerprint. |

`tests/Antiphon.Tests/Checkpoints/CheckpointWarmBuildTests.cs`, `RunSchedulerTests.cs`, and `RowVerbTests.cs` are the test files. No new test project.

Architecture: the checkpoint tool already owns the cache, the fresh layout, and the stamp. S1 routes the standalone producer through that transition (canonical implementation). Removing the shared transition would put both producers back on the cold layout; the fresh-bin proof would still hold and the incremental hit would not. No new project, public route, or server DTO. [Architecture principles](../../architecture-principles.md).

### Existing tests affected

No migrations, public DTOs, routes, operation labels, remote script functions, or statement budgets. CARD-1782 `checkpoint-tool` matches `tools/Antiphon.Checkpoints/**` and names `CheckpointReceiptSafetyTests`, `CheckpointTerminalReceiptTests`, and `HostCleanupCheckpointReceiptTests`. The new line token is additive; those classes are the rc impact, not extra Code rows, unless one of them asserts a full line. `spawn-limit-rosters` matches `tests/Antiphon.Tests/Checkpoints/**` and names `ProcessSpawnLimitTests`. The new methods sit in classes that already carry `CheckpointToolSpawnLimit` where they start a process. [Impacted classes](../../testing-and-build.md#impacted-classes-card-1782).

## Files Code will touch

- `tools/Antiphon.Checkpoints/Execution/RowCommand.cs`
- `tools/Antiphon.Checkpoints/Execution/RowRunner.cs`
- `tools/Antiphon.Checkpoints/Execution/RunScheduler.cs`
- `tools/Antiphon.Checkpoints/Execution/CheckpointIntermediateCache.cs`
- `tools/Antiphon.Checkpoints/Execution/BuildStep.cs` (only if S2 cannot be expressed in `PropsText`)
- `tools/Antiphon.Checkpoints/Report/CheckpointLine.cs`
- `docs/testing-and-build.md` (the checkpoint-obj paragraph only)
- `tests/Antiphon.Tests/Checkpoints/CheckpointWarmBuildTests.cs`
- `tests/Antiphon.Tests/Checkpoints/RunSchedulerTests.cs`
- `tests/Antiphon.Tests/Checkpoints/RowVerbTests.cs`

Not in this slice: `src/Antiphon.SessionRunner.Contracts/WorkspaceSlotContracts.cs`, `CheckpointCrossShaParityTests.cs`, `CheckpointCrossShaParityFixture.cs`, and `PathFor`'s commit and fingerprint fields.

## Expected saving

Each `tests/Antiphon.Tests` build this slice avoids is the census median 415 s (n=22, min 194, max 739), about 7 minutes. S3 avoids that compile for every later equivalent row in the run. The census had 8 `build=reused` rows out of 72; the rest of a same-run duplicate paid a full compile.

S1 plus S2 are what make a same-commit second producing build incremental. The measured same-commit pair was 374 s then 401 s, so the cache was not hitting for that graph. The two-project probe shows the leaf already skips and the referencing project does not, because of the fresh DLL path in the hash. After S2, that second build should skip those `CoreCompile`s and copy into the new bin. This plan does not claim the native-direct 15.2 s figure: that measurement used project-local `bin/` and `obj/`, not a fresh `bin-<id>/`. The full-graph seconds after S2 are unmeasured. One later census, reading `cache=attached` and build wall, is the collection. A row whose wall exceeds 30 minutes is a Debug task with that receipt (R1).

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards) and [R1–R10](../../test-performance-standards.md).

| Check | This plan |
| --- | --- |
| R1 | The closed checkpoint is one `tests/Antiphon.Tests` build plus short rows. Census max for that build is 739 s, under 30 minutes. A run that exceeds 30 minutes goes to Debug with the receipt, SHA, and host load. Do not schedule a second outer build to measure the full graph. |
| R2 | The change stays in the checkpoint tool and its existing test classes. No new project. |
| R3 | No AppHost, database, Docker, or migration. The S2 witness creates one scratch SDK graph per test and builds it serially. |
| R4 | Inner SDK builds record wall and whether `CoreCompile` was skipped. Unavailable phases stay unknown. The new `cache=` token is the receipt field the next census joins to `wallSeconds`. Slot wait stays separate from build wall (CARD-1531). |
| R5 | No p95 exists for the new methods. The outer build uses the census median 415 s and max 739 s (n=22), labelled provisional. Row estimates below are that build plus a short body, not 2× a guessed p95. Inner SDK builds on this host were 2–4 s; the test deadline is 60 s per inner build so a hang fails closed. CARD-1404 owns replacing the importer floor later. |
| R6 | The inner `dotnet build` is the only external process. It has the 60 s deadline and the test asserts on the log and hashes, not on elapsed time. |
| R7 | Category stays Checkpoints / checkpoint tool. No messaging, server, or git-project boundary moves. |
| R8 | This section is the budget. TestDesign copies the costs into the checkpoint table if it adjusts a filter. |
| R9 | One checkpoint group after S3, not one full `Antiphon.Tests` build per slice. |
| R10 | S1 and S3 use the in-process seal driver and scheduler fakes. S2 starts real `dotnet` because the subject is `CoreCompile`'s up-to-date decision. Count three serial SDK builds in that one test (two fresh bins, then one edited source). No per-assertion process. Pass/fail is hashes and skip lines. |

| Selection or phase | Provisional bound |
| --- | --- |
| CP-1 outer build | Census median 415 s, max 739 s, n=22, Linux server2, `tests/Antiphon.Tests`. Estimate 15 minutes so the row covers that max plus the inner witness. |
| CP-1 inner witness | Three serial package-free SDK builds, about 2–4 s each on SDK 10.0.404 here, plus fixture setup. Deadline 60 s each. No NuGet feed required. |
| CP-2 | Reuses CP-1's bin. In-process scheduler test. Estimate 2 minutes. |
| Admission | Code passes `--slot-wait-minutes 5`. Exit 4 is a slot refusal, not a failed witness. The manifest default `slotWaitMinutes` stays 45. |
| Expected wall | One outer build plus both rows: about 8–15 minutes at the census median, up to about 15 minutes if the build matches the census max. The importer ceiling `max(30, 2×(15+2)+10)` is 44 minutes and is the deadline, not the expected wall. |

## Verification shape

TestDesign writes the V/R matrix and recounts executions against the tip, including argument expansion. The behaviors:

- A producing standalone row with a matching expected SHA attaches the cache, seals it, and a second fresh bin of that commit prepares the same partition.
- A producing standalone row without an expected SHA, or with a dirty tree, does not attach the cache.
- Two fresh bins of a two-project graph share a partition; the second skips `CoreCompile` for the leaf and the referencing project; DLL hashes match; a current-mtime source edit changes the owning DLL.
- `PathFor` for a different commit is a different directory (`intermediate_cache_is_shared_by_matching_builds_and_survives_bin_cleanup` already asserts this). That assertion stays.
- A pre-existing bin or a pre-existing stamp still refuses (`unlaunched_build_preserves_partition` argument `output-exists`, `unqualified_build_keeps_invalid_seal` argument `receipt-refused`).
- Two equivalent build ids in one `After` group produce one SDK build and a later `build=reused` row on the first bin. A different `After` produces a second fresh bin.

One checkpoint group after S3, so Code pays the `Antiphon.Tests` build once. CP-2 reuses CP-1 through the existing `CP-n` build cell (that path already works; S3 is what makes an unreused duplicate do the same).

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | EstimatedMinutesWindows | Serial |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| CP-1 | S3 | `tests/Antiphon.Tests -> bin-c2378-cache/` | incremental-cache | `/*/Antiphon.Tests.Checkpoints/CheckpointWarmBuildTests/(C2378_StandaloneRow_attaches_intermediate_cache*)\|(C2378_ReferencingProject_second_fresh_bin_skips_core_compile*)` | S1, S2, fresh bin still sealed | 2 executed, 2 passed, 0 failed, 0 skipped | 2 | 15 | 18 | true |
| CP-2 | S3 | CP-1 | after-group-reuse | `/*/Antiphon.Tests.Checkpoints/RunSchedulerTests/C2378_SameAfterGroup_second_row_reuses_the_first_bin` | S3 | 1 executed, 1 passed, 0 failed, 0 skipped | 1 | 2 | 3 | true |

`C2378_` is the prefix. TestDesign checks the tip for a suffix collision before import. Windows minutes are provisional: the census host was Linux. Omit `--runner` and `--platform`. `GET /api/runner-defaults` at plan time was revision 2 with a null global default and an empty kind list. `GET /api/session-runners` showed two available dispatch-eligible Linux runners and one available dispatch-eligible Windows runner. Re-read both when dispatching. Code and Review are portable.

## Out of scope

Cross-commit partition keys, the persistent head-mode root, slot keep-list changes, the removed CI parity workflow, and a second full `Antiphon.Tests` build used only as a benchmark.
