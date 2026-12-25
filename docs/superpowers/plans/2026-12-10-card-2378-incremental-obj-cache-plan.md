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

Verification design binds these behaviors. Argument counts and minutes are only in that section's checkpoint table.

- A producing standalone row with a matching expected SHA attaches the cache, seals it, and a second fresh bin of that commit prepares the same partition.
- A producing standalone row without an expected SHA, or with a dirty tree, does not attach the cache.
- Two fresh bins of a two-project graph share a partition; the second skips `CoreCompile` for the leaf and the referencing project; DLL hashes match; a current-mtime source edit changes the owning DLL.
- `PathFor` for a different commit is a different directory (`intermediate_cache_is_shared_by_matching_builds_and_survives_bin_cleanup` already asserts this). That assertion stays.
- A pre-existing bin or a pre-existing stamp still refuses (`unlaunched_build_preserves_partition` argument `output-exists`, `unqualified_build_keeps_invalid_seal` argument `receipt-refused`).
- Two equivalent build ids in one `After` group produce one SDK build and a later `build=reused` row on the first bin. A different `After` produces a second fresh bin.

One `tests/Antiphon.Tests` build after S3. Later rows reuse that bin. Omit `--runner` and `--platform`. `GET /api/runner-defaults` at plan time was revision 2 with a null global default and an empty kind list. `GET /api/session-runners` showed two available dispatch-eligible Linux runners and one available dispatch-eligible Windows runner. Re-read both when dispatching. Code and Review are portable.

## Out of scope

Cross-commit partition keys, the persistent head-mode root, slot keep-list changes, the removed CI parity workflow, and a second full `Antiphon.Tests` build used only as a benchmark.

## Verification design

Tip checked: `cd1c6ecc8966c55b65cd5fa2e6f97598e2e5aaee`. `origin/master` at this design is `4170e7165a64ec1c6509231a3ff36ecd42f94fd1` (merge-base `90cc09eb9e9aafab4589996e617bd0e1657ec76b`). `git diff` of `tools/Antiphon.Checkpoints` and `tests/Antiphon.Tests/Checkpoints` between the plan commit and that master is empty. No method on this tip is named `C2378_StandaloneRow_attaches_intermediate_cache`, `C2378_ReferencingProject_second_fresh_bin_skips_core_compile`, or `C2378_SameAfterGroup_second_row_reuses_the_first_bin`. `CheckpointCrossShaParityTests.C2378_Warm_candidate_agrees_with_the_fresh_oracle` already exists. The new filters name the class and the full method stem. A bare `C2378_*` prefix is a collision and is not used.

### Inspection

- `CheckpointIntermediateCache.TryOpen`, `PathFor`, `Prepare`, `PropsText`, `OverridesLayout` | V-1, V-2, R-3, G-4, G-7, G-8
- `CheckpointBuildBinding.Invalidate` and `Write` (`SourceRunGuard.cs`) | R-1, R-2, G-1, G-2, G-3
- `RunScheduler.BuildOneAsync` invalidate/publish and `reportedBuilds` reuse (`build=reused` only when the build id repeats) | V-4, G-5, G-6
- `RowCommand.ExecuteAsync` producing path (cache opens only in `ResolveReplay` for `--no-build`) and the `source_dirty` return | V-1, G-7
- `RowRunner` producing `AppendSharedLayout` with no intermediate root, then `binding.Invalidate` | V-1, G-1
- `CheckpointLine.Format` and `RowVerbTests.C585_line_format_is_pinned_between_the_slot_line_and_the_trailer` | V-5, R-4
- `CheckpointLineTests.tunit_line_matches_the_pinned_regex_with_slot_suffix` (`trx=.+$`, and `build=(ok|reused) filter=` with nothing between) | R-4
- `CheckpointWarmBuildTests.intermediate_cache_is_shared_by_matching_builds_and_survives_bin_cleanup`, `unlaunched_build_preserves_partition`, `unqualified_build_keeps_invalid_seal` | R-1, R-2, R-3
- `CheckpointShapeConflictTests.shape_existing_stamp` (`note.ShouldBe("ok")`, helper note `collision-not-refused-with-reason`) | G-2
- `SourceSnapshot.HeadObservation` (fingerprint is SHA-256 of the literal `head`, the commit, and status) | exclusion: removing only the commit field still separates two clean commits
- `C2368CheckpointSlotLayoutTests.C2368_WarmProjectPathIsSafe` | exclusion below: path witness, unchanged unless the relative path changes
- `PlanTableImporter` duplicate-build warning (`C1493_*`) | exclusion below: stays advisory
- Census `docs/investigations/2026-12-10-task-bbee02b0-checkpoint-warm-builds.md` at `dc4452da2c` | Cost. Scheduled `tests/Antiphon.Tests`: n=22, min 194 s, median 415 s, max 739 s. That note has no p90 of 784 s.

### Delivery inventory

No queue, session, or UserPrompt delivery is added. Two local observables:

- CHECKPOINT line. Producer: `CheckpointLine.Format`. Destination: row stdout and the row's `Line` in `report.json`. Persistence: the result file. Recovery: none. Receipt: the line text for that row id. Substitute for the new tests: the in-process `StringWriter` (`RowVerbTests`) or the scheduler row `Line`. A line without `cache=` stays valid.
- Seal file. Producer: `Publish` after the fresh bin is stamped and the owned ledger accepts it. Destination: `.antiphon/checkpoint-obj/obj/<partition>.seal`. Persistence: the file survives `bin-<id>/` cleanup. Recovery: the next `Prepare` requires a 32-byte seal that matches the partition. Receipt: length 32 and `Prepare` returning that same path. Substitute: the seal fixture's `FileInfo.Length` and `Prepare` result. Request, queue, and `Sent` are not this receipt.

### Proves it works now

The three new methods take no `[Arguments]`. Cold cases, the second `After`, the second `Repeat`, a different project, and producer failure are ordered arrangements inside the one method. One TUnit result per method. A green run of a new method before the slice that makes it pass is a stub: Code stops and says so. That red witness is a `build-slot` run of the new tests at the parent of the first production edit, committed before the fix. It is not a checkpoint row. A checkpoint `Expect` of zero failures would reject the red.

- V-1: A clean producing standalone row with `--expected-source-sha` passes `AntiphonCheckpointIntermediateRoot`, publishes a 32-byte seal, and a second fresh `bin-<id>` of that commit prepares the same partition. A pre-existing output directory is refused with `pre-existing-output`, the driver build count stays 0, and no seal is published. | in-process row, `FakeDriver` or `SealDriver` | `CheckpointWarmBuildTests.C2378_StandaloneRow_attaches_intermediate_cache` | 1 executed, 1 passed. 0 dotnet and 0 git processes. Source capture is injected, as in `RowVerbTests`.
- V-2: The same method's later arrangements leave the root unset and publish no seal: expected SHA absent on a clean tree (the build runs); dirty tree with no expected SHA (the build runs); dirty tree with an expected SHA (existing `source_dirty`, build count 0); a layout override (`ArtifactsPath` or `BaseIntermediateOutputPath`) with an expected SHA (the build runs). | same method | root property absent and no seal file
- V-3: Two package-free SDK projects, two fresh bins, one partition. The second bin's detailed build log skips `CoreCompile` for the leaf and the referencing project, and each implementation DLL's SHA-256 matches the first bin. A source edit of the referencing project, written and given a current UTC mtime, is a third build on that partition: that project's log does not skip `CoreCompile` and its DLL hash changes; the leaf still skips and its hash stays. | real `dotnet build -v:d` | `CheckpointWarmBuildTests.C2378_ReferencingProject_second_fresh_bin_skips_core_compile` | The skip sentence is `Skipping target "CoreCompile" because all output files are up-to-date with respect to the input files.` Default verbosity still prints `-> dll` when the target is skipped, so the log level is part of the oracle. Wall seconds are recorded and are not an assertion. Three serial builds, 60 s hang deadline each, no per-assertion process. No `PackageReference`. A local `nuget.config` with a cleared package source makes a network restore fail closed.
- V-4: Two build ids, same normalized project, same `After`, same `Repeat`: one driver build, the second row `build=reused` on the first bin, `buildSource=verified`. A different `After` builds a second fresh bin. A different `Repeat` builds a second fresh bin. A different project builds its own bin. Producer failure does not launch the alias and does not mark it `build=reused`. | in-process scheduler | `RunSchedulerTests.C2378_SameAfterGroup_second_row_reuses_the_first_bin` | The build count is driver calls. This class has no `CheckpointToolSpawnLimit`; the method starts no process.
- V-5: A producing line carries `cache=attached` when the build properties include the intermediate root and `cache=cold` when they do not, immediately after `build=` and before `filter=`. | `CheckpointLine.Format` and the `C585` row | `RowVerbTests.C585_line_format_is_pinned_between_the_slot_line_and_the_trailer` | The fixture row has no expected SHA, so its token is `cache=cold`.

### Guards the regression

- R-1: A producing build still refuses a directory that already exists. | `unlaunched_build_preserves_partition` argument `output-exists`: `refused.ExitCode.ShouldBe(expectedExit)` then `driver.Builds.ShouldBeEmpty()` and `build.SlotReason.ShouldBe("refused: pre-existing-output")`. 8 arguments, so the method is 8 results.
- R-2: A stamp that appears before publish still refuses. | `unqualified_build_keeps_invalid_seal` argument `receipt-refused`: `result.ExitCode.ShouldBe(expectedExit)` and `SlotReason` `refused: pre-existing-build-source`. 5 arguments, so the method is 5 results. This hits `Write`, not the pre-start `Invalidate` check.
- R-3: A different commit is a different partition. | `intermediate_cache_is_shared_by_matching_builds_and_survives_bin_cleanup`: `first.Cache.ShouldNotBe(otherSource.Cache)` after `source with { Commit = new string('b', 40) }`. One result.
- R-4: A line with no cache token still matches the pinned regex. | `CheckpointLineTests.tunit_line_matches_the_pinned_regex_with_slot_suffix`: `Pinned.IsMatch(line)` on a model that does not set the token. `Format` omits `cache=` unless the token is set. Inserting it on every line fails this match because the regex requires `build=(ok|reused) filter=`.
- R-5: The importer still warns and still imports two equivalent build ids. | `C1493_DuplicateBuild_second_equivalent_build_warns_once` expectations stay. Code does not edit `PlanTableImporter`. This class is outside the closed rows.

### Guard inventory

The fresh-output proof is these eight guards. The `cache=` token is receipt compatibility (V-5, R-4). It does not certify source bytes, so it has no PC.

- G-1: `Invalidate` returns `pre-existing-output` when the output path exists (`SourceRunGuard.Invalidate`). | PC-1
- G-2: `Invalidate` returns `pre-existing-build-source` when the stamp exists before the SDK starts. | PC-2
- G-3: `Write` returns `pre-existing-build-source` when the stamp exists at publish. | PC-3
- G-4: `PathFor` hashes `source.Commit` and `source.Fingerprint`. Removing only the commit still separates two clean head captures, because `HeadObservation` hashes the commit into the fingerprint. Removing both joins commits. | PC-4
- G-5: Inside one run, `build=reused` points only at the bin that run just sealed for the same normalized project, `After`, and `Repeat`. | PC-5
- G-6: A failed producer does not alias a later row onto that bin. | PC-6
- G-7: `TryOpen` returns null when the expected SHA is absent or `DirtyFiles != 0`, and the standalone row does not attach. | PC-7
- G-8: A layout override (`OverridesLayout`) leaves the root unset and publishes no seal. | PC-8

8 guards, 8 controls, none missing, no control mapped twice. G-7's null-expected and dirty clauses are one `TryOpen` condition. G-5's `After` and `Repeat` are one reuse key. If Code splits either site, binding adds one variant per branch before Mutation. That split is an adequacy gap until the extra variant exists. S1 calls the same `Invalidate` as the scheduler. A second copy of the refusal in `RowRunner` is the same gap.

### Positive controls

Code runs V/R only. Review judges these recipes before land. SourceLanding Mutation runs them after land, method-scoped, one variant at a time, on the landed SHA. Each variant is a baseline, a compiling edit, a red run, a restore, and a green run. Zero executed tests, a compile error, or an extra failed assertion is not a red result. Restore every edit. Local inherited phases only.

PC-1, PC-3, and PC-4 quote assertions that exist at `cd1c6ecc`. PC-2 quotes `shape_existing_stamp`'s helper. PC-5 through PC-8 name arrangements Code adds in V-1 and V-4. Those four payloads are unbound: binding required after Code (file, context, preimage, and the assertion text at the landed sources). Their classification is `higher-tier-required` with reason `binding-missing`.

| PC | Variant | Case | Compiling defect | Oracle and reachability |
| --- | --- | --- | --- | --- |
| PC-1 | v1 | `unlaunched_build_preserves_partition` | Delete the `pre-existing-output` return in `Invalidate`. | Argument `output-exists` fails first at `refused.ExitCode.ShouldBe(expectedExit)`. `Builds.ShouldBeEmpty()` and `refused: pre-existing-output` are the next assertions. The other seven arguments stay green. Filter `/*/*/CheckpointWarmBuildTests/unlaunched_build_preserves_partition`. Mutant: 8 executed, 7 passed, 1 failed, 0 skipped. |
| PC-2 | v1 | `shape_existing_stamp` | Delete the pre-start `pre-existing-build-source` return in `Invalidate`. | `note.ShouldBe("ok")` fails with helper note `collision-not-refused-with-reason pre-existing-build-source`. Filter `/*/*/CheckpointShapeConflictTests/shape_existing_stamp`. Mutant: 1 executed, 0 passed, 1 failed, 0 skipped. This method starts MSBuild. It is a PC case, not a checkpoint row. |
| PC-3 | v1 | `unqualified_build_keeps_invalid_seal` | Delete the `pre-existing-build-source` return in `Write`. | Argument `receipt-refused` fails first at `result.ExitCode.ShouldBe(expectedExit)`. The `SlotReason` assertion is next if the exit stays invalid. The other four arguments stay green. Filter `/*/*/CheckpointWarmBuildTests/unqualified_build_keeps_invalid_seal`. Mutant: 5 executed, 4 passed, 1 failed, 0 skipped. |
| PC-4 | v1 | `intermediate_cache_is_shared_by_matching_builds_and_survives_bin_cleanup` | Remove `source.Commit` and `source.Fingerprint` from the `PathFor` payload. | The same-commit `ShouldBe`, the `UseAppHost` difference, and the other-project difference stay green. `first.Cache.ShouldNotBe(otherSource.Cache)` fails. Filter `/*/*/CheckpointWarmBuildTests/intermediate_cache_is_shared_by_matching_builds_and_survives_bin_cleanup`. Mutant: 1 executed, 0 passed, 1 failed, 0 skipped. |
| PC-5 | v1 | `C2378_SameAfterGroup_second_row_reuses_the_first_bin` | Drop `After` and `Repeat` from the reuse key. Project stays in the key. | The same-group arrangement stays one build and `build=reused` on the first bin with `buildSource=verified`. The different-`After` arrangement fails at "second fresh bin". The different-`Repeat` arrangement shares that key and would fail next. A different project still builds. Filter `/*/*/RunSchedulerTests/C2378_SameAfterGroup_second_row_reuses_the_first_bin`. Mutant: 1 executed, 0 passed, 1 failed, 0 skipped. |
| PC-6 | v1 | `C2378_SameAfterGroup_second_row_reuses_the_first_bin` | After a failed producer, still mark the later row `build=reused` on that bin. | The success arrangements stay green. The producer-failure arrangement, ordered last, fails at "alias not launched". Filter as PC-5. Mutant: 1 executed, 0 passed, 1 failed, 0 skipped. |
| PC-7 | v1 | `C2378_StandaloneRow_attaches_intermediate_cache` | In `TryOpen`, use `expected ??= source.Commit` and delete the `DirtyFiles != 0` clause. | The warm arrangements stay green. The SHA-less clean arrangement fails at "root unset". The dirty arrangement with no expected SHA shares that condition and would fail next. Dirty plus an expected SHA still returns `source_dirty` before `TryOpen`, so that arrangement stays green and cannot mask the SHA-less failure. Filter `/*/*/CheckpointWarmBuildTests/C2378_StandaloneRow_attaches_intermediate_cache`. Mutant: 1 executed, 0 passed, 1 failed, 0 skipped. |
| PC-8 | v1 | `C2378_StandaloneRow_attaches_intermediate_cache` | `OverridesLayout` returns false. | SHA-less, dirty, and the warm path stay as they are. The layout-override arrangement fails at "root unset" and "no seal". Filter as PC-7. Mutant: 1 executed, 0 passed, 1 failed, 0 skipped. |

8 variants. Each baseline and restored phase uses the same executed count as the mutant phase, with failed=0 and exit 0. Each mutant phase exits 1.

### Out of scope

Cross-commit key reuse and the restored-mtime probe. A shared partition copies the previous compile's bytes into a fresh bin; that stays behind the landed parity witness. The persistent head-mode root, the slot keep-list, and a second full `Antiphon.Tests` build used only as a benchmark. `C2378_Warm_candidate_agrees_with_the_fresh_oracle`. `C2368_WarmProjectPathIsSafe` unless the evaluated relative path changes: it stays `<project>/apphost-<bool>/`. `C1493_*`. `shape_existing_output_directory` reaches the same `Invalidate` return as PC-1 and is not a second control. Desktop and Windows checkpoint rows.

### Existing tests affected

`CheckpointWarmBuildTests` gains V-1 and V-3 and already holds R-1, R-2, and R-3. `RunSchedulerTests` gains V-4. `RowVerbTests` updates the `C585` regex in the S4 commit. `CheckpointLineTests` stays as it is while `Format` omits an unset token. `C2368CheckpointSlotLayoutTests` is unchanged while the relative path stays. No migration, public DTO, route, operation label, remote script function, or statement budget. CARD-1782 names `CheckpointReceiptSafetyTests`, `CheckpointTerminalReceiptTests`, and `HostCleanupCheckpointReceiptTests`; none of them require `build=(ok|reused) filter=` with the token absent. They are rc impact, not closed rows. `ProcessSpawnLimitTests` is the spawn roster. The real `dotnet` starts sit in `CheckpointWarmBuildTests`, which already has `CheckpointToolSpawnLimit`.

### Cost

Ordinary Code floor is the table sum, 23 minutes. The red witness is one extra native `build-slot` build of `tests/Antiphon.Tests` before the first production edit, 15 minutes, unlisted: a checkpoint row that expects zero failures would reject that red. A sliced Code that commits one failing test at a time pays one rebuild per slice. A green red-witness method is a stub.

No p95 exists for the new methods. The census at `dc4452da2c` gives scheduled `tests/Antiphon.Tests` n=22, min 194 s, median 415 s, max 739 s. It does not record a p90 of 784 s, and neither does this plan. CP-1's 15 minutes covers that max (739 s) plus the three inner builds at the measured 2–4 s. The 60 s deadlines are hang bounds. 739 s plus three 60 s hangs is 919 s, inside the derived row timeout of 45 minutes. `3 × 15` equals the 45-minute advisory and does not warn. Two times the median is 830 s, inside the 15-minute estimate. Two times the max would be about 25 minutes and would warn, so the row keeps the plan's ceiling over the measured max.

CP-1 has three `dotnet build` starts in V-3 and none in V-1. CP-2, CP-3, and CP-4 start no dotnet, git, or shell. Pass and fail read the log sentence, the DLL hashes, the seal length, and the driver call count. R10 is met. There is no seam or budget gap to return to Plan.

Each PC phase rebuilds `tests/Antiphon.Tests` through its own slot and runs one method. Provisional 9 minutes per phase: census median build about 7 minutes, plus at most the 120 s `shape_existing_stamp` timeout. No measured phase p95. 8 variants × 3 phases × 9 minutes = 216 minutes. The variants edit shared production files, so they run one at a time. The saving against a class-wide phase is the unrun remainder of `CheckpointWarmBuildTests` and of `Antiphon.Tests` (about 25.5 minutes). The build remains.

Code floor 23 minutes. Red witness 15 minutes. PC floor 216 minutes. Total verification time 254 minutes before authoring and before slot queue time. All 8 variants run at Mutation. guards=8, mapped=8, missing=0, duplicate PC maps=0.

Derived total is `max(30, 2 × 23 + 10)` = 56 minutes. No `totalTimeoutOverrideReason`. Derived row timeouts are 45, 15, 15, and 15 minutes. Start every build and every CP-1 only when the one-minute load is below 16. One build at a time in this worktree. Exit 4 ends that phase as not run.

Rows run on server2, where the checkpoint tool runs. No method is `[LinuxOnly]` or `[WindowsOnly]`. V-3's oracle is the English SDK skip sentence plus DLL hashes, measured on Linux SDK 10.0.404. A Windows placement that skips the method fails `Expect` at 0 skipped. There is no Windows row and no `EstimatedMinutesWindows` column. The plan's provisional Windows figures (18 and 3) are not a measured Windows distribution.

CP-1 builds `tests/Antiphon.Tests.Checkpoints`. CARD-1729 already removes `Checkpoints/**/*.cs` from `tests/Antiphon.Tests` at this plan's base, so that project executes none of these filters. The filters, counts, and 15-minute ceiling stay as written.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
| --- | --- | --- | --- | --- | --- | --- | --- | ---: | --- |
| CP-1 | S3 | `tests/Antiphon.Tests.Checkpoints -> bin-c2378-cache/` | incremental-cache | `/*/Antiphon.Tests.Checkpoints/CheckpointWarmBuildTests/(C2378_StandaloneRow_attaches_intermediate_cache*)\|(C2378_ReferencingProject_second_fresh_bin_skips_core_compile*)` | V-1, V-2, V-3 | 2 executed, 2 passed, 0 failed, 0 skipped | 2 | 15 | true |
| CP-2 | S3 | CP-1 | after-group-reuse | `/*/Antiphon.Tests.Checkpoints/RunSchedulerTests/C2378_SameAfterGroup_second_row_reuses_the_first_bin` | V-4, G-5, G-6 | 1 executed, 1 passed, 0 failed, 0 skipped | 1 | 2 | true |
| CP-3 | S3 | CP-1 | cache-token | `/*/Antiphon.Tests.Checkpoints/RowVerbTests/C585_line_format_is_pinned_between_the_slot_line_and_the_trailer` | V-5, R-4 | 1 executed, 1 passed, 0 failed, 0 skipped | 1 | 2 | true |
| CP-4 | S3 | CP-1 | source-proof | `/*/Antiphon.Tests.Checkpoints/CheckpointWarmBuildTests/(unlaunched_build_preserves_partition*)\|(unqualified_build_keeps_invalid_seal*)\|(intermediate_cache_is_shared_by_matching_builds_and_survives_bin_cleanup*)` | R-1, R-2, R-3, G-1, G-3, G-4 | 14 executed, 14 passed, 0 failed, 0 skipped | 14 | 4 | true |
