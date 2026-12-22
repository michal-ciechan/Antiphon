# CARD-2153 – Trim the Scripts and Checkpoints build graphs

**Plan for master `3a1e9a0d8c3865e0394073df569719f84321fe68`, 2026-12-22.** Keep the existing analyzer policy and split. Remove five unnecessary project references from two existing test assemblies. No production changes, new assemblies or test moves. Separate **TestDesign** comes next to finalize the two dependency tests and their costs.

The Antiphon card has one history entry, the Plan dispatch. The project task list including checks, filtered by `cardIdentifier == CARD-2153`, returned only Plan `25b78154-29ac-4b0e-b9f4-d5536769a84a`. The overlapping work landed separately.

## Ground truth

| Card assumption | Evidence at the assigned SHA | Consequence |
|---|---|---|
| Code and Review still pay for analyzers. | `bd96cc8313` added `tools/Antiphon.Checkpoints/Execution/AnalyzerPolicy.cs`. `RowCommand` and `Program` apply it to row and run/start. Receipts record the mode. `CheckpointAnalyzerDefaultTests` covers the default, explicit overrides and Merge selection. | Already delivered for inner-loop checkpoints. Keep `--analyzers`, explicit MSBuild properties and `CP-merge-subset-*` handling. Ordinary builds, the Merge solution compile and `scripts/lib/Antiphon.Nightly/NightlyTests.cs` rc builds retain SDK defaults. |
| Start by creating Scripts and Checkpoints. | CARD-1729 landed `Antiphon.Tests.Checkpoints` (`cad0e9cf31`) and `Antiphon.Tests.Scripts` (`7c43f651f3`). `517293bbed` separated real contracts into `Antiphon.Tests.Checkpoints.Contracts`. Main compiles only two local Checkpoints fixture files. | Reuse all three owners. Main still has 137,728 lines under Scripts and 493,555 under Application. Folder names alone do not identify movable tests. |
| A single 840k-line project has 37 direct references. | Linux SDK 10.0.405, slot-gated `dotnet msbuild <csproj> -getItem:Compile,ProjectReference,StagedHelper`. Main has 2,271 inputs / 761,818 lines and 47 direct edges, 27 build-only. Scripts has 164 / 42,440 and 12 edges. Checkpoints has 108 / 25,582 and 10. Contracts has 78 / 14,750 and 10. Counts include linked source and exclude compiler-generated output. | The remaining duplication includes two identical Checkpoints reference lists despite different fixture consumers. Keep main's eight staged census projects used by `CompiledCheckoutCases`. |
| The derived index still needs assembly selection. | `ImpactedProjects.Of` in `scripts/lib/Antiphon.Nightly/ImpactedClassesInputs.cs` uses catalog directories and the linked Checkpoints exception. The read-only `impacted-classes --release-uncapped --json` lookup for `tests/Antiphon.Tests/Checkpoints/CheckpointTestBase.Diagnostics.cs` and `tests/Antiphon.Tests/Scripts/Nightly/RecordingLauncher.cs` returned `CheckpointAnalyzerDefaultTests` in Checkpoints, `CheckpointColdBuildTests` in Contracts and `BootstrapCheckTests` in Scripts (owed). | Keep the index, catalog and namespace rules. A checkpoint still names its owning project explicitly. |

## Decisions

- **D-1.** Follow [CARD-1729 decisions 1, 4–7](../specs/2026-11-05-solution-split-by-dependency.md#decisions-operator-2026-11-05) and the [smaller builds plan through 5q](2026-12-15-smaller-builds-project-split.md). Review, ReviewWeb, Git, Tui, Runners, PhoneHome, SessionQueue and infrastructure mirrors already exist. Further dispatcher/admission, sessions and host extractions belong with that work. A second area split would duplicate ownership and put shared helpers, assembly hooks, process limits and historical case discovery at risk. This slice makes no claim that the remaining main assembly has reached the card's one-fifth estimate.
- **D-2.** Remove only edges with no consumer in the evaluated inputs. Leave shared files at their current owners. Reject a global `Directory.Build.props` analyzer switch because it would change Merge and qualification. Leave the separate CS0436 consolidation, compiler-server experiment and build reuse out of scope.
- **D-3.** Measure the dependency change directly. Following literal `ProjectReference` paths recursively, counting the root once and including build-only and all platform branches, predicts **32 → 16** reachable projects for Contracts and **32 → 31** for Scripts. These are graph projections. The [November timings](../../investigations/2026-11-30-dev-loop-speed.md) predate warm native outputs and cannot establish today's speedup.

## S1 – Remove the unused dependencies

**Red commit.** Add one portable Unit method in each file below. Read the current assembly's generated `.deps.json` once, matching exact project library names without version suffixes. Require `Antiphon.Tests.Support.Core` as a positive anchor. Use the actual project XML for the build-only host because it is absent from runtime dependency metadata even on the red tree.

| New file and method | Failure required before the fix |
|---|---|
| V-1 · `tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/CheckpointContractDependencyTests.cs` · `Contracts_keep_only_the_required_hosts` | Report the unexpected `Antiphon.SessionRunner`, `Antiphon.LiveLane` and `Antiphon.Nightly` dependencies and the `Antiphon.ScriptHarnessHost` project/staging items together. Read the Contracts project via `CheckpointFixtures.RepoRoot`. Confirm the filter, lifecycle, repeat and Git fixture pairs remain. |
| V-2 · `tests/Antiphon.Tests.Scripts/Scripts/ScriptProjectDependencyTests.cs` · `Scripts_build_without_the_land_graph_auditor` | Report `Antiphon.LandGraphAudit.Core` in the built project's dependencies. Keep the positive `Antiphon.Nightly` dependency used by `BootstrapCheckTests`. |

**Green commit.** Change only these project files and rerun the same rows.

1. In `tests/Antiphon.Tests.Checkpoints.Contracts/Antiphon.Tests.Checkpoints.Contracts.csproj`, exclude `../Antiphon.Tests/Checkpoints/BuildSlotBrokerFixture.cs` from the linked glob and drop the `../Shared/ExpectedDurationRoster.cs` link. The broker serves logic tests such as `CheckpointSlotExecutorTests`. The roster scanner uses Nightly types for main's `ExpectedDurationSyncTests`. Neither has a Contracts caller. Remove the SessionRunner, LiveLane and Nightly project references, the broker's ASP.NET Core TestHost package and framework reference, and both the ScriptHarnessHost reference and its `StagedHelper`. That host itself builds Nightly. Its callers `TimingJournalTests` and `CheckpointReceiptStallBudgetTests` stay in the unchanged logic project. Keep the four contract helpers, Support.Core, GitInProcess, timing and local hooks.
2. In `tests/Antiphon.Tests.Scripts/Antiphon.Tests.Scripts.csproj`, drop the LandGraphAudit.Core project reference. The only name hit in the evaluated sources is solution fixture data in `SolutionImpactTests`. Keep that data and the separate linked `ReleaseCompilerInputs.cs` used by `ReleaseImpactTypeProofFixture`.

At this base the direct reference counts should fall from 10 to 6 for Contracts and 12 to 11 for Scripts. Report the removed edges from the diff and the two builds' actual times, distinguishing warm and cold results where known. Preserve all existing test identities and suite membership. No solution or policy edits. Leave `tests/derived-impact-index.json` regeneration and the [land-graph refresh](../../orchestration-loop.md#land-graph-refresh) to the normal landing path. No standalone digest update.

## Existing tests affected

[CARD-1782 impact lookup](../../testing-and-build.md#impacted-classes-card-1782) for the four paths selected `solution-test-project-membership`, `spawn-limit-rosters` and `test-fixture-cleanup` (`TestProjectSolutionMembershipTests`, `TestSelectionCatalogTests`, `ProcessSpawnLimitTests`, `TestFixtureCleanupGuardTests`). These stay with rc. No migrations, public DTOs/routes, operation labels, remote script functions or statement budgets change.

## Known issues

Warm outputs can retain stale helper files. Check the declared build-only items instead of testing directory absence or deleting outputs. If compilation or a runtime consumer establishes a real dependency, record the caller and return that edge to Plan. Do not weaken the test to obtain a pass. Outside writers to the worktree or evidence are unsupported under [sole ownership](../../project-context.md#threat-model-operator-decision-2026-11-29) and could invalidate a reading. Use existing admission once, with no additional scans, hashes or child processes.

## Performance budget

Both rows use the portable lane, serially, on the default eligible runner. One native build and one TUnit host per project per committed SHA. Each method reads local metadata only, with zero test-driven children on Linux and Windows, no product deadline, external service, database, container, migration, clone or seeding. Existing assembly initialization runs once. Allow 15 s startup/discovery, under 1 s body and 5 s teardown/reporting per row. Allow about 150 s for build and restore on Linux, 210 s on Windows. Estimated batch including both projects is 6 or 8 minutes respectively, twice for red and green. Report slot wait separately.

These are provisional CARD-2153 estimates. [Linux Scripts receipts](../../investigations/2026-12-10-task-bbee02b0-checkpoint-warm-builds.md) had two builds at 114–127 s. The [Contracts suite](../../testing-and-build.md#checkpoint-contracts-suite-group-110-round-16) had a 2.7-minute laptop run including the build-slot probe. Neither measures these methods. No matched p95 yet. TestDesign should use comparable retained timings, then use the first five ordinary receipts per project/platform to refine provisional bounds without extra runs. Target about 2× measured p95. Provisionally use `--row-timeout 6` on Linux or `8` on Windows for the shared build/row override. No new method timeout. Runner admission is bounded separately at 45 minutes per acquisition. Retain SHA, OS, load, group, slot, build, execution phases and TRX in ignored `.antiphon/checkpoints/<run-id>/`. Record missing spans as unknown. A selection, batch or run expected or observed over 30 minutes goes to Debug with the timing evidence.

### Checkpoints

Closed list for S1. Commit and push the red witnesses before the project edits. Run `scripts/antiphon checkpoints run --plan <this-plan> --expected-source-sha <full-committed-HEAD> --row-timeout 6` on Linux, using the Windows override above when applicable. Await the same run on exit 75. Save both assertion failures, then repeat on the pushed fix SHA. Require exactly the named method in each fresh TRX. Neither class name occurs on the base. A failed build, a missing file or zero discovery cannot count as red.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | EstimatedMinutesWindows | Serial |
|---|---|---|---|---|---|---|---:|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests.Checkpoints.Contracts -> bin-c2153-contracts/` | portable-contracts | `/*/Antiphon.Tests.Checkpoints/CheckpointContractDependencyTests/*` | V-1 | all listed, 0 failed | 1 | 3 | 4 | true |
| CP-2 | S1 | `tests/Antiphon.Tests.Scripts -> bin-c2153-scripts/` | portable-scripts | `/*/Antiphon.Tests.Scripts/ScriptProjectDependencyTests/*` | V-2 | all listed, 0 failed | 1 | 3 | 4 | true |
