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

## Known issues

Warm outputs can retain stale helper files. Check the declared build-only items instead of testing directory absence or deleting outputs. If compilation or a runtime consumer establishes a real dependency, record the caller and return that edge to Plan. Do not weaken the test to obtain a pass. Outside writers to the worktree or evidence are unsupported under [sole ownership](../../project-context.md#threat-model-operator-decision-2026-11-29) and could invalidate a reading. Use existing admission once, with no additional scans, hashes or child processes.

## Performance budget

Both portable rows run serially on the default eligible runner. Allow one native build and one TUnit host per project per committed SHA. Allow 15 s startup/discovery including assembly hooks, under 1 s body and 5 s teardown/reporting per row. No new method timeout. [Cost](#cost) refines the initial build and restore allowances (150 s Linux, 210 s Windows) and gives the provisional deadlines. The earlier [two Linux Scripts builds](../../investigations/2026-12-10-task-bbee02b0-checkpoint-warm-builds.md) took 114–127 s. The [Contracts suite](../../testing-and-build.md#checkpoint-contracts-suite-group-110-round-16) took 2.7 minutes on a laptop including the build-slot probe. Neither measures these methods.

## Verification design

### Inspection

Neither S1 test exists at `b0bd62cd9e7301dbd9971c01dd397166847658f3`. Code owns the two new test files and the red commit. The following bodies establish their boundaries.

| Read | Consequence |
|---|---|
| Contracts, Support.Core and main project items, `CheckpointShadowCustodyTests.Wait`, `CheckpointFixtures.RepoRoot` → `DockerStackDocuments.FindRoot` | V-1/R-1 use the running test assembly and the checkout containing Antiphon.sln. Support.Core provides the linked fixture and friend access. Main still stages the Contracts census. |
| `CopyStagedHelpers` in `tests/Shared/StagedHelpers.targets`, `RerunFilterHostTests`, `CheckpointTempLifecycleTests.Verify`, `CheckpointRepeatHostTests.RunHost`, GitFixture project | R-1 checks both halves of each retained pair. The target resolves a producer and copies its glob into its folder. A leftover directory proves nothing about this build. |
| Scripts project, `LiveLaneProjectIsolationTests.Project_references_nothing_outside_the_allow_list`, `BootstrapCheckTests`, `SolutionImpactTests`, `ReleaseImpactTypeProofFixture` | V-2/R-2 distinguish the Nightly consumer and linked compiler input reader from a project name in solution fixture data. |
| `BuildSlotBrokerFixture.StartAsync`, `CheckpointSlotExecutorTests`, `ExpectedDurationRoster.Differences`, `ExpectedDurationSyncTests.RosterMatchesCostFile`, `TimingJournalTests`, `CheckpointReceiptStallBudgetTests` | Exclude broker, roster scan and script host execution here. Their other owners keep those dependencies. |
| Both `AssemblyHooks`, libgit2 isolation, temp sweep, warm compiler shutdown, pty environment clearing, timing registration, `AnalyzerPolicy` and `CheckpointAnalyzerDefaultTests` | Keep local initialization, reflection discovery and analyzer policy unchanged. No new host or analyzer test. |

### Delivery inventory

None. These tests read local files after the build finishes. No queue, session input, persistence or recovery path changes. No delivery substitutes.

### Proves it works now

Use one public sealed `[Category("Unit")]` class per S1 path, one public parameterless `[Test]` returning `Task` per class and no fixture base. Read the owning assembly's sibling manifest once. Use `System.Text.Json`, `Antiphon.Tests.TestHelpers`, `TUnit.Core` and `Shouldly`. The following C# sketch uses the Contracts type. Substitute `ScriptProjectDependencyTests` in Scripts.

```csharp
var assembly = typeof(CheckpointContractDependencyTests).Assembly;
var ct = TestContext.Current!.Execution.CancellationToken;
byte[] bytes;
using (TestTrace.Span("read test dependencies"))
    bytes = await File.ReadAllBytesAsync(Path.ChangeExtension(assembly.Location, ".deps.json"), ct);
using var deps = JsonDocument.Parse(bytes);
var projects = deps.RootElement.GetProperty("libraries").EnumerateObject()
    .Where(p => p.Value.GetProperty("type").GetString() == "project")
    .Select(p => p.Name.Split('/')[0]).ToHashSet(StringComparer.Ordinal);
```

Require the owning project name and Antiphon.Tests.Support.Core in each set. These anchors prevent a wrong or empty input from passing. Compare exact identities, including transitive projects. SessionRunner.Contracts and NightlyWatchdog are distinct names. An unused project may never appear in CLR assembly references. The cached Linux manifests contain all four unwanted runtime names across the two owners. Neither lists ScriptHarnessHost. Fresh CP results must establish red.

Collect all differences before one Shouldly assertion per method. For example, use `string.Join(Environment.NewLine, differences.Order(StringComparer.Ordinal)).ShouldBe("", "contracts-dependencies")`. Identify each difference by missing/unexpected, item kind and exact project. This exposes every failure in one result without depending on item order, whitespace or line endings.

| ID | Unit witness | Required failure on the test-only SHA → fixed result |
|---|---|---|
| V-1 | `CheckpointContractDependencyTests.Contracts_keep_only_the_required_hosts` | At assertion `contracts-dependencies` require exactly five unexpected items together. The project libraries are Antiphon.SessionRunner, Antiphon.LiveLane and Antiphon.Nightly. The ProjectReference and StagedHelper each name Antiphon.ScriptHarnessHost. After S1 the difference list is empty. |
| V-2 | `ScriptProjectDependencyTests.Scripts_build_without_the_land_graph_auditor` | At assertion `scripts-dependencies` require only unexpected project library Antiphon.LandGraphAudit.Core. After S1 the difference list is empty. |

### Guards the regression

| ID | Same execution | Decisive check on both SHAs |
|---|---|---|
| R-1 | `CheckpointContractDependencyTests.Contracts_keep_only_the_required_hosts` | Include missing anchors or missing fixture halves in assertion `contracts-dependencies`. No required item may be missing. Detect either forbidden harness declaration independently, even if the other is absent. |
| R-2 | `ScriptProjectDependencyTests.Scripts_build_without_the_land_graph_auditor` | Include missing anchors or missing Antiphon.Nightly in assertion `scripts-dependencies`. NightlyWatchdog alone cannot satisfy it. Leave Scripts' own staged harness intact. |

For R-1 parse the S1 Contracts csproj once with XDocument via `CheckpointFixtures.RepoRoot`. Normalize Include separators and the literal `$(MSBuildThisFileDirectory)` prefix. Compare the project file names on ProjectReference and StagedHelper separately. Require the four Antiphon.Checkpoints producers below as build-only references (`ReferenceOutputAssembly=false`, `Private=false`) with matching staging metadata. Ignore unrelated items. No directory probes or nested MSBuild.

| Producer suffix | Folder | Glob |
|---|---|---|
| FilterHost | checkpoint-filter-host | `**/*` |
| LifecycleHost | checkpoint-lifecycle-host | `**/*` |
| RepeatHost | checkpoint-repeat-host | `**/*` |
| GitFixture | checkpoint-git-fixture | `*` |

### Guard inventory

The four invariants concern build and fixture integrity. Each has one distinct control, with none missing or duplicated. Assembly identity and positive library anchors qualify the same observations. No product safety, delivery or recovery guard changes.

| Guard | S1 invariant | Control |
|---|---|---|
| G-1 | Contracts runtime excludes the three unused project libraries (V-1) | PC-1 |
| G-2 | Contracts excludes both build-only harness items (V-1/R-1) | PC-2 |
| G-3 | Contracts preserves the four usable fixture pairs (R-1) | PC-3 |
| G-4 | Scripts keeps Nightly and excludes the auditor (V-2/R-2) | PC-4 |

### Positive controls

One variant per ID, one case per filter, no companion results. All are **higher-tier-required** (`binding-missing`), **binding required after Code**. At confirmed operation O and landed L bind each unique XML edit to only the named S1 project, its preimage, payload, allowed path, commands and oracle per the [mechanical contract](../../mechanical-pc-contract.md). Use the original item paths and attributes from the S1 diff. No test edits.

| PC | Variant, compiling defect and reachability | Detecting filter | Only acceptable red, from a clean difference list |
|---|---|---|---|
| PC-1 | Runtime. In Contracts restore the three ordinary ProjectReferences together. Restore/build emits all three project libraries even without a C# caller. Keep the broker and roster excluded. | `/*/*/CheckpointContractDependencyTests/Contracts_keep_only_the_required_hosts` | `contracts-dependencies` reports exactly unexpected Antiphon.SessionRunner, Antiphon.LiveLane and Antiphon.Nightly libraries. Require all three. |
| PC-2 | Harness. In Contracts restore just the ScriptHarnessHost build-only reference and its staging item. The host builds its own dependencies. The XML read reaches both items despite their absence from runtime metadata. | `/*/*/CheckpointContractDependencyTests/Contracts_keep_only_the_required_hosts` | `contracts-dependencies` reports exactly unexpected ProjectReference and StagedHelper for Antiphon.ScriptHarnessHost. |
| PC-3 | Lost fixture. Delete only the Contracts FilterHost StagedHelper. Its build-only reference still builds, no child runs, and an old copy cannot mask the missing declaration. | `/*/*/CheckpointContractDependencyTests/Contracts_keep_only_the_required_hosts` | `contracts-dependencies` reports only missing StagedHelper for Antiphon.Checkpoints.FilterHost. |
| PC-4 | Auditor. Restore just the ordinary LandGraphAudit.Core reference to Scripts. Its net9.0 project enters the manifest while Nightly, linked source and fixture data stay unchanged. | `/*/*/ScriptProjectDependencyTests/Scripts_build_without_the_land_graph_auditor` | `scripts-dependencies` reports only unexpected Antiphon.LandGraphAudit.Core library. |

Code runs V/R. Review judges the evidence and recipes. Post-land SourceLanding Mutation runs all four controls and checks for omissions. Follow the [method-only driver procedure](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451) with the corresponding CP project and Min 1. In a fresh external attempt per control run baseline green, apply the defect, run red, restore exact bytes and run green. Rebuild each phase with verified fresh output, including the dependency manifest for runtime edits. Require one execution, zero skips, exits 0/1/0 and failures 0/1/0 at the specified assertion. Keep separate TRX, logs, receipts and restoration evidence externally. Use only local inherited children. No snapshot commits or pushes.

### Out of scope

The S1 diff and successful builds establish source links, package/framework removal and direct edge counts. Runtime metadata alone cannot prove every build-only edge or a speedup. Leave actual child execution to the existing contracts, and broader assembly moves to CARD-1729. No policy, solution, index, digest, OS branch or product change. Additional checks for outside writers on owned paths would add complexity under CARD-2590.

### Existing tests affected

[CARD-1782 impact lookup](../../testing-and-build.md#impacted-classes-card-1782) for the four paths selected `solution-test-project-membership`, `spawn-limit-rosters` and `test-fixture-cleanup` (`TestProjectSolutionMembershipTests`, `TestSelectionCatalogTests`, `ProcessSpawnLimitTests`, `TestFixtureCleanupGuardTests`). These stay with rc. No migrations, public DTOs/routes, operation labels, remote script functions or statement budgets change.

### Cost

**Provisional, CARD-2153.** Retained server2 checkpoint reports from December 15 through run `20261222-092134-0aaf`, Debian 12, 24 cores, analyzers off. Count each successful scheduled producer once by run/build ID with its first verified row executing 1–2 tests, including red results. Sum build and row `executedSeconds` excluding admission. The nearest-rank sample tails below are proxies, all before the native-output change. Neither new method has a measured p95.

| Owner | n, load range | Median build + row total | Sample p95 total | Tail run and source | Rounded 2× minutes |
|---|---|---:|---:|---|---:|
| Contracts | 7, 15.14–34.36 | 80.7 s | 180.2 s | `20261217-163444-9b80` at `b30940bb298c7b469790e5619162006f347d38ec` | 6 |
| Scripts | 11, 12.00–36.10 | 58.4 s | 111.4 s | `20261219-060632-b36b` at `a822398c3b1fff674d06b6c8caa876244d6999b8` | 4 |

Newer build walls give context only. Contracts took 13.3 s with analyzers on in `20261222-080332-8ed7` (212 tests). Scripts took 34.9 s with analyzers off in `20261222-092134-0aaf` (50 tests in its first row). Windows has no matched sample. Keep its 210 s build estimate plus 21 s overhead, doubled and rounded to 8 minutes. Use the first five ordinary receipts per project/platform to revisit 2× p95, separating warm, cold and unknown builds without extra runs.

| Scope | Linux minutes | Windows minutes |
|---|---:|---:|
| Expected per SHA, using median Linux builds of 66 s and 47 s plus 21 s per row | 2.6 | 7.7 |
| Ordinary V/R floor per SHA | 6 + 4 = 10 | 8 + 8 = 16 |
| Code red and green floor, two separate runs | 20 | 32 |
| Mutation per PC-1, PC-2 or PC-3, three phases each | 18 | 24 |
| Mutation PC-4, three phases | 12 | 24 |
| Mutation red and restored green alone | 44 | 64 |
| Mutation floor including baselines | 66 | 96 |

Each PC is a separate cycle. Expected Linux time is 4.4 min each for PC-1 through PC-3 and 3.4 min for PC-4, Windows 11.6 min each. Keep admission and one-time launcher setup (allow about 1 min if cold) separate. Any selection, batch or run expected or observed over 30 minutes requires Debug with selection, run ID, SHA, host/load and timings. This includes a combined Windows battery. Credit **0 minutes saved** until comparable builds measure the effect of the five removed edges.

**[R10](../../test-performance-standards.md#r10-cheap-seams) and [R11](../../test-performance-standards.md#r11-stage-checklists) for both cases**

1. Setup/body/teardown start 0/0/0 children each, 0 s spawn cost on either OS, including Windows launcher descendants. Outer SDK build and TUnit host costs are above.
2. Existing assembly hooks run once. No repeated fixture, server, Docker, readiness, DB, migration, clone or seed work.
3. Read final build artifacts and source directly. No generated history or checkout.
4. One manifest each, plus one Contracts XML file. Local examples are about 92/142 kB JSON and 6.5 kB XML.
5. Build completion supplies readiness. No sleep, polling, product deadline, fake clock or elapsed-time assertion.
6. In-process JSON and XML expose the decision. No fake, CLI contract, command matching or missing seam.
7. Share the parsed sets within each method. Read each file once.
8. One pass per input with fixed membership probes. Doubling the input doubles the scan.
9. Methods own only local data and can coexist. Serialize the outer rows per S1.
10. No child or shared mutable test resource needs a process limiter. Keep assembly limits unchanged.
11. Two distinct producers per SHA, at most two cold starts. Each serves V and R together. Reuse native intermediates across commits.
12. One exact method per owner covers removal and retention. The rest of each owning assembly compiles. Main's downstream Contracts census and wider consumers stay with rc.

### Checkpoints

Closed list for S1. Use the default Any lane. Commit and push both witnesses first, then run both rows. Require exit 1 with both specified failures (one executed and failed per TRX). Only then commit and push the two project edits and repeat both rows, expecting exit 0 and one pass each. No skips, extra cases or automatic retries. Build, parse, missing-input, timeout, discovery or other failures give no red credit. A real dependency goes back to Plan with its caller.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-22-card-2153-test-project-dependencies-plan.md --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 6m --max-wait 570s
```

Use `8m` on Windows. The suffix matters because `Program.ParseDuration` reads bare numbers as seconds. One override covers the slowest producer and every row. Derived execution caps are `max(30, 2*sum+10)` = 30/42 min Linux/Windows. Admission allows 45 min per acquisition, with default wall caps 75/87 min. On exit 75 repeat `scripts/antiphon checkpoints wait --run <id> --expected-source-sha <same-sha> --max-wait 570s` to completion. Exit 4 means unrun.

Keep the unedited CHECKPOINT lines, report, logs and each fresh `rows/<CP>/run.trx` under ignored `.antiphon/checkpoints/<run-id>/`. Match exact class/method, SHA, clean tracked source, verified build and default analyzers off. Record suite (`checkpoint-contracts` or `antiphon-scripts`), Unit, group, OS, load, slot wait, build, discovery, body, teardown and wall time. Use a separate TestTrace span and TUnit cancellation token for each local file read within the row deadline. Report absent spans as unknown and unattributed time as remainder. No database, HTTP or CLI calls in either case.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | EstimatedMinutesWindows | Serial |
|---|---|---|---|---|---|---|---:|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests.Checkpoints.Contracts -> bin-c2153-contracts/` | portable-contracts | `/*/Antiphon.Tests.Checkpoints/CheckpointContractDependencyTests/Contracts_keep_only_the_required_hosts` | V-1, R-1 | all listed, 0 failed | 1 | 6 | 8 | true |
| CP-2 | S1 | `tests/Antiphon.Tests.Scripts -> bin-c2153-scripts/` | portable-scripts | `/*/Antiphon.Tests.Scripts/ScriptProjectDependencyTests/Scripts_build_without_the_land_graph_auditor` | V-2, R-2 | all listed, 0 failed | 1 | 4 | 8 | true |
