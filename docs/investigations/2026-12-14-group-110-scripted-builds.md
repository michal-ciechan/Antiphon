# Group-110: scripted builds for checkpoint tool-logic tests (2026-12-14)

The operator approved isolating the code that starts `dotnet build` (driver seams in
`tools/Antiphon.Checkpoints.Driver`). Tests whose subject is the checkpoint tool's own logic now use a
scripted fake below `ProcessDriver`. A small set of real-build tests stays as the MSBuild contract.

## The fake

`tests/Antiphon.Tests/Checkpoints/ScriptedBuildProcessFactory.cs` (test code, Antiphon.Tests.Checkpoints only):

- `ScriptedBuildProcessFactory : IProcessHandleFactory`. Use it as `new ProcessDriver(factory)`, `factory.Driver(evaluator)`
  or `factory.ToolRuntime(git, output, evaluator)`. Its scripts are `Build`, `Run` and `Other`, each a
  `Func<ScriptedChild, int>` that returns the exit code. The defaults are `StandardBuild()` and `NotRunnable()`
  (the run step of a library: no TRX, exit 1). Use `Passing(names)` for a passing TRX. `Children`, `Builds` and `Runs`
  record the children. `FixtureGitCli(git, root, args)` runs
  `git --git-dir=.git --work-tree=. ...` through the fixture's isolated environment.
- A child's script runs when the driver waits for it: after the launch, inside the confinement window. Its stdout is
  replayed to the driver's readers. Every file it writes through the child is older than the moment the handle reports
  its exit (`AfterFileClock`). `HoldUntilKilled()` keeps the child running until the driver kills it or cancels.
- `ScriptedChild` provides `OutputRoot`, the rewritten absolute OutputPath, and asserts that it is absolute. It also
  provides `ArtifactsRoot`, `Property`, `Project`, `Write`, `WriteBytes`, `WriteOutput`, `Out`, `Err`, `StandardBuild`,
  `Succeeded` (for a classic project), `Failed`, `PassingRun` and `NotRunnable`.
- `ScriptedBuildLayout.Library(project)`: the bin and `artifacts/obj/<project>/` files that a real library build leaves.
- `ScriptedGraphEvaluator : IProjectGraphEvaluator` answers with declared references (`References`, `Fails`,
  `Answer`). An undeclared project has no references. `ScriptedGraphs` (in the fidelity test file) holds the
  graph answers that the converted tests share.

Fidelity contracts, in `CheckpointScriptedBuildFidelityTests` on the tool lane:

- `scripted_build_writes_the_file_set_of_a_real_build`: runs the standard App/App.csproj library row through a real build
  and through the fake. Both must leave the same relative file set under App/bin-probe. Both must print
  `Build succeeded`, show the same `buildSource`, report the same `(runner exit 1)` for the run step, and exit with the
  same row exit.
- `scripted_graph_answers_match_the_real_evaluator`: checks each scripted graph answer against `MsBuildGraphEvaluator`.
  The shapes are: no references, App to Lib through an imported props file, and the seal fixture's Absent.csproj toggle
  in both states.
- `scripted_child_held_until_cancelled_is_tree_killed`: the fake's own cancellation and kill contract.

## Old to new, per test

C = converted to the fake (process level, so Prepare, Settle, the ledger and custody still run). E = evaluator seam only.
R = reduced to a real graph evaluation with no build. K = kept as a real build.

| class.test | was | now | the build's effect / note |
|---|---|---|---|
| TrackedBaseline.local_output_property_tampering_is_reported | real build | C | writes an MZ assembly over tracked App/legacy/App.dll |
| TrackedBaseline.intermediate_output_path_tampering_is_reported | real | C | rewrites App/generated/App.AssemblyInfo.cs with AssemblyVersion |
| TrackedBaseline.generated_target_file_tampering_is_reported | real (classic) | C | App/GeneratedVersion.txt = "generated version 1" |
| TrackedBaseline.imported_props_reference_tampering_is_reported | real | C | graph App to Lib (ScriptedGraphs); writes MZ over Lib/legacy/Lib.dll |
| TrackedBaseline.transitive_reference_tampering_is_reported | real | K | the one real OutputPath-escape contract |
| TrackedBaseline.dirty_tracked_tree_is_refused_and_unmodified | real driver, no build | C | also asserts that no child was created |
| TrackedBaseline.clean_untracked_output_build_exits_zero | real | C | standard build, run with no TRX; also asserts the absolute OutputRoot |
| TrackedBaseline.fresh_checkout_run_executes_a_test | real | K | strict-mode SDK and TUnit contract |
| TrackedBaseline.tracked_snapshot_contains_committed_files | real eval | E | |
| TrackedBaseline.staged_untracked/staged_ignored/index_added_file_is_kept_and_indexed | real (classic Exec git) | C | the same git add, add -f or update-index --add through the isolated git CLI |
| TrackedBaseline.passing_script_requires_writable_source_receipt | real | C | MakeDir of the report.json directory, standard build, passing ReceiptProbe.one |
| ShapeConflict.shape_* (16 cases) | real (classic Exec, pwsh on Windows) | C | the mutate-shape.ps1 operations in C#, including the precondition checks; index changes through the git CLI |
| ShapeConflict.shape_clean_build | real SDK and TUnit | C | standard build, passing ShapeCleanProbe.one (the real fact is fresh_checkout) |
| CleanSource.C2274_head_row_does_not_read_... | real | K | the head-mode SDK contract |
| CleanSource.C2274_deprecated_alias_... | real | C | standard build, passing CustodyWitness.Passes |
| CleanSource.C2274_head_validator_refuses_a_green_row_with_tracked_edits | real | C | as above |
| CleanSource.C2122_real_row_refuses_hard_link_in_active_output | real (Linux only) | C | LinkedBuildOutput wraps the fake; now runs on every platform (expected-platform-skips row removed) |
| OutputConfinement.imported_props/directory_build_props/conditional_import_build_preserves_... | seed, real build, run | R | strict Prepare with the real evaluator: EvaluatedProjects = [App, Lib] |
| OutputConfinement.transitive_import_build_preserves_the_tracked_dependency | real | K | multi-hop redirect contract |
| OutputConfinement.unevaluable_import_is_refused_before_the_build | real eval | K | |
| OutputConfinement.windows_confined_build_leaves_use_app_host_unset | real eval | E | |
| WarmBuild.invalidation_refusal_rebinds_cold | real eval | E | ScriptedGraphs.SealToggle |
| WarmBuild.unlaunched_build_preserves_partition(graph-refused) | real eval | E | SealToggle answers Absent.csproj; the tool refuses it as missing |
| WarmBuild.C2378_ReferencingProject_second_fresh_bin_skips_core_compile | real | K | |
| LargeStamp (all C1532/C1363 cases) | real eval | E | |
| ConfinementLedger (five Prepare cases) | real eval | E | |
| ColdBuild.C1734_Real_tampering_keeps_a_red_terminal_report | real (Linux only) | C | keep.txt = CHANGED; now runs on every platform (expected-platform-skips row removed) |
| ColdBuild.C1734_Cold_build_preserves_native_obj_... (tool, row) | real (Linux) | K | (row) kept: its assertion, that the native obj survives, is the MSBuild fact |

Untouched: CrossShaParity (cross-SHA contract), and the RepeatBuildIsolation real leg (process lane contract).

No assertion was weakened. The three R cases drop the bin-confined redirect and tracked-Lib checks, which are one
MSBuild fact for every graph shape. The transitive K case still proves that fact.

## Duplicates

- The real SDK and TUnit strict row: kept `fresh_checkout`. Converted `shape_clean_build` and `passing_script`, whose
  remaining assertions are tool logic.
- The head-mode row: kept `C2274_head_row`. Converted `deprecated_alias` and `head_validator`.
- Referenced-output redirect: kept `transitive_import`. Reduced the other three to evaluation only.
- OutputPath escape detection: kept `transitive_reference`. Converted the other four.
- Native obj (Linux): kept both entries (see above).

## Spawn limiters

- ShapeConflict: CheckpointToolSpawnLimit changed to CheckpointGitSpawnLimit. It has no dotnet child left, so it is also no
  longer Slow (its slow-tests-allowlist entry is removed).
- Unchanged: TrackedBaseline, CleanSource, OutputConfinement, WarmBuild and ColdBuild still hold a kept real build, so
  they stay on the tool lane. The contracts were not moved into one class: their class/method names are pinned by
  `tests/fixtures/checkpoint-historical-case-selections.json` and `ReleaseGatePlatformTests`. LargeStamp and
  ConfinementLedger stay on the git lane.

## Fidelity risks

- The fake writes the library file set for every SDK fixture, including the TUnit Exe fixtures. A real TUnit build
  also copies the package assemblies and an apphost. The tool's custody does not depend on that set, but the fidelity
  contract covers only the library fixture.
- The layout depends on the tool's default `RunAnalyzers=false` (BuildWithSkipAnalyzers) and on implicit usings being
  off. An SDK that changes what it writes fails the fidelity contract, which is intended.
- Classic-project mutations reproduce the Windows mutate-shape.ps1. The POSIX `sh` semantics (for example `mv` of a
  directory over a deleted file) are now the .NET calls on every platform.

## Times

Measured on the 8-logical desktop with Windows Debug. TRX durations were summed per class with g110trx.py.
The before and after runs used the same seven-class filter, on the same quiet machine.

| class | before s | after s |
|---|---:|---:|
| CheckpointCleanSourceTests | 102.5 | 42.4 |
| CheckpointOutputConfinementTests | 82.2 | 33.7 |
| CheckpointTrackedBaselineTests | 77.2 | 32.3 |
| CheckpointShapeConflictTests | 66.3 | 11.8 |
| CheckpointLargeStampTests | 55.2 | 39.7 |
| CheckpointWarmBuildTests | 45.9 | 43.9 |
| CheckpointConfinementLedgerTests | 43.1 | 28.4 |
| sum | 472.4 | 232.4 |
| wall window of the seven-class run | 132.2 | 56.8 |

The full Antiphon.Tests.Checkpoints project took 195 s in the after run (1082 tests: 997 passed, 80 not executed, and
5 failed, which are the known symlink/junction privilege tests). The earlier baseline was about 238 s, from a full
run that was not back to back. The new fidelity class adds about 10 s summed, one real build.
