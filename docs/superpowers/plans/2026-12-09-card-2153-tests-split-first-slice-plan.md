# CARD-2153 first slice: Antiphon.Tests.Review

Date: 2026-12-09. Task branch base: `d15cb34c1d0ab0424664fd24490bc29861cfd34b`. At plan time `origin/master` was `d08f69d9bf5ee493bbaf1db005fdd659c3d6682b` (one commit ahead, no `CARD-2153` commit, empty diff on `tests/Antiphon.Tests/Antiphon.Tests.csproj`, `tests/Antiphon.Tests.Scripts`, and `tests/Antiphon.Tests.Checkpoints`). Do not merge master into the task branch.

CARD-2153's split is still open. The analyzers-off inner loop already landed as `bd96cc8313c4811e0ecd35a32abb9fe58b3ae4da` (`tools/Antiphon.Checkpoints/Execution/AnalyzerPolicy.cs`: inner-loop rows default `RunAnalyzers=false`). This plan does not touch that.

This card lands one carve: a new test project `tests/Antiphon.Tests.Review` that physically owns the Review tests a narrow checkpoint row compiles. Two follow-on cards own the rest. This slice is M. The card's L is the Application split, which stays a later card.

Lane for every checkpoint below: Linux. Omit `--runner` and `--platform`.

## Decisions

### D-1. First slice is `tests/Antiphon.Tests.Review`

Move `tests/Antiphon.Tests/Review/*.cs` with `git mv` into `tests/Antiphon.Tests.Review/Review/`, except the three roster files in D-7. Namespaces stay `Antiphon.Tests.Review`. The folder name stays `Review/`.

On-disk census of `tests/Antiphon.Tests` (this tree, `[Test]` tokens, not executed tests):

| Folder | Files | Lines | `[Test]` |
|---|---:|---:|---:|
| Application | 1420 | 515762 | 10940 |
| Scripts | 326 | 134376 | 2649 |
| TestHelpers | 345 | 60417 | 276 |
| Review | 259 | 58454 | 1364 |
| Checkpoints (on disk; removed from the main compile) | 128 | 36691 | 879 |
| Infrastructure | 97 | 34922 | 1161 |

Move: 256 files, 57664 lines, 1352 `[Test]`. Stay: 3 files, 790 lines, 12 `[Test]`.

A one-class checkpoint names `--project`. Today that project is `tests/Antiphon.Tests`, so the row compiles the whole main assembly. After this slice, a moved Review class is built as `tests/Antiphon.Tests.Review`. The saving on an incremental test edit is `csc` of that project. The server project stays a reference (`Aliases="global,server"`), so the first cold build still pays the server closure once.

Rejected: folding the remaining Scripts files into `tests/Antiphon.Tests.Scripts`. That project is server-free on purpose (`tests/Antiphon.Tests.Scripts/Antiphon.Tests.Scripts.csproj` references Support.Core, Nightly, LiveLane, CliLauncher, HostCleanup, SessionRunner, NightlyWatchdog, the checkpoints tool, and LandGraphAudit.Core; it has no `Antiphon.Server` reference). Files still under `tests/Antiphon.Tests/Scripts` include 14 that name `Antiphon.Server`. Adding the server reference would make the server-free suite pay the server closure.

Rejected: an Application-area split in this card. Application is one flat folder (515762 lines). CARD-1729 phase 10 already records that those areas reference each other. That split is L and needs its own Roslyn-level edge census.

Rejected: moving only a handful of Scripts files that look server-free. A type-name closure over that folder is too noisy to treat as a compiler fact, and the line count would not show up against a 231-second incremental rebuild of the monolith.

### D-2. Three cards, not one L card

1. CARD-2153 (this plan): the Review carve only.
2. Next card: the server-touching Scripts remainder, as its own new project. Leave `Antiphon.Tests.Scripts` server-free.
3. Later card: the Application area split, after a Roslyn-level edge census (CARD-1729 phase 10).

Do not start card 2 or card 3 here.

### D-3. Leave the landed carve-outs alone

Do not edit `AnalyzerPolicy`. Do not undo `<Compile Remove="Checkpoints/**/*.cs" />` at `tests/Antiphon.Tests/Antiphon.Tests.csproj:327`. Checkpoints sources stay in place and compile in `tests/Antiphon.Tests.Checkpoints`.

### D-4. The new project follows the Tui shape

Template: `tests/Antiphon.Tests.Tui/Antiphon.Tests.Tui.csproj` and `tests/Antiphon.Tests.Tui/AssemblyHooks.cs`.

- `RootNamespace` `Antiphon.Tests`, `IsTestProject` true, TUnit 1.44.0, `EnableTUnitSourceGeneration` false, `EnableMicrosoftTestingPlatformRunner` true.
- `ProjectReference` to `server/Antiphon.Server.csproj` with `Aliases="global,server"`, and to `tests/Antiphon.Tests.Support/Antiphon.Tests.Support.csproj`.
- Start from Tui's package and project-reference list, because 56 Review files name `TestDbFixture`, `AppDbContext`, or Testcontainers, and `ReviewSignInApiTests` / `ReviewPackDispatchApiTests` use the messaging bridge. Drop a reference only after the new project compiles without it.
- Do not `ProjectReference` `tests/Antiphon.Tests`. That assembly still compiles the three stayed files and would cycle through the staged-census references at `Antiphon.Tests.csproj` lines 335–342.
- Copy `AssemblyHooks` (`tests/Antiphon.Tests.Tui/AssemblyHooks.cs:12-22`): `PtyBackendEnvGuard.ClearInheritedPtyBackend`, `ProductionRunnerGuard.PointEveryProgramBootAwayFromTheProductionRunner`, `TestDbFixture.InitializeAsync` / `DisposeAsync`. A `[Before(Assembly)]` in another assembly does not run here.
- Link helpers with literal `<Compile Include>` entries, never a glob. The first compile's CS0246 and CS0122 close the list. Known before that compile:
  - `../Antiphon.Tests/TestHelpers/ProcessSpawnLimit.cs` (the class is `public sealed class ProcessSpawnLimit` at `tests/Antiphon.Tests/TestHelpers/ProcessSpawnLimit.cs:21`). Moved classes carry `[ParallelLimiter<ProcessSpawnLimit>]` (`ReviewCliProfileProcessTests`, `ReviewWorkflowScopedSaveApiTests`, `ReviewPackDispatchApiTests`, `ClaudeCliFailureTests`, `ClaudeCliLiveTests`, `C2272HistoricalLocalEvalTests`, and others). Link this file, not a copy from another test assembly. Tui links it at `Antiphon.Tests.Tui.csproj:154`.
  - `../Antiphon.Tests/TestHelpers/BridgeQueueHarness.cs` (`internal sealed class` at line 36).
  - `../Antiphon.Tests/Agents/FakeAgentProtocolAdapter.cs` (`internal sealed class` at line 12). `ReviewSignInApiTests.cs:20` and `ReviewPackDispatchApiTests.cs:17` use `Antiphon.Tests.Agents`.
- `InternalsVisibleTo Include="Antiphon.Tests.Review"` beside the existing `Antiphon.Tests` and `Antiphon.Tests.Tui` grants, only on projects the new csproj references. The server grant to copy is `server/Antiphon.Server.csproj:15`. Add the next grant only when CS0122 names that assembly. Do not grant on a project the new csproj does not reference.
- Add the project to `Antiphon.sln` (Tui's entry is `Antiphon.sln:180`).
- The new assembly runs alone, never overlapping `Antiphon.Tests` or `Antiphon.Agents.Pty.Tests`. `ProcessSpawnLimit` is assembly-local (CARD-1729 decision 6). Say so in `AGENTS.md:72` and in `docs/testing-and-build.md` under "Run both server test projects" (`docs/testing-and-build.md:171-177`). Do not add the project to `scripts/lib/Antiphon.Scripts/ServerTestsCommand.cs:58`. That command is the two-project `test-server` pair; Tui was not added to it.

One source edit on a moved file: delete the unused `using Antiphon.Tests.Infrastructure;` at `tests/Antiphon.Tests/Review/ReviewEvalCaseFormatTests.cs:6`. That namespace is absent from the new assembly and the using has no other token in the file, so it becomes CS0246. Leave every other using.

### D-5. The policy universe gains one primary suite, `review`

`NightlyPolicy.TestProjectPaths` (`scripts/lib/Antiphon.Nightly/NightlyPolicy.cs:171-187`) discovers every `IsTestProject`. `TestSelectionCatalogTests.C1313_ProjectAndCatalogUniverse` (`tests/Antiphon.Tests/Scripts/TestSelectionCatalogTests.cs:27-83`) fails unless the new project is a primary disposition. The extra-suite array is filtered with `File.Exists` (line 53), so a listed project counts only after its csproj exists.

Add suite id `review` (no collision with `review-artifacts-s3` and the other exact ids):

- `tests/test-execution-policy.json` `defaultSuites`, `profiles.nightly.requiredSuites`, `profiles.rc.requiredSuites`.
- A suite object beside `tui` (`tests/test-execution-policy.json:2249-2255`): project `tests/Antiphon.Tests.Review/Antiphon.Tests.Review.csproj`, assembly `Antiphon.Tests.Review`, `processGroup` `native-dotnet`, `mode` `unattended`.
- A primary `projectDispositions` row beside Tui (`tests/test-execution-policy.json:2544-2549`), `consumers` empty, reason naming CARD-2153 and the sequential spawn lane.
- The same project/suite pair in `ReleaseAuthority.DispositionSuites` (`scripts/lib/Antiphon.Nightly/ReleaseAuthority.cs:274-294`). `PolicyFromBytes` (`ReleaseAuthority.cs:412-424`) refuses an rc suite that is outside `RcSuites` plus that list (`policy-rc-suite-unknown`). C1313's counts stay `primary-count` `10 + extra + optIn`, `nightly` `10 + extra`, and `release-authority` `12 + extra` only when `review` is both an `extraSuites` entry and a `DispositionSuites` entry. Add it to the `extraSuites` array at `TestSelectionCatalogTests.cs:36-52` in the same commit as the csproj.
- `tests/test-selection-policy.json` set `main.remainder` `remainderProjects` (`tests/test-selection-policy.json:1553-1556`) gains `tests/Antiphon.Tests.Review/Antiphon.Tests.Review.csproj`. `LandVerificationProjects.Read` (`server/Application/Services/LandVerificationProjects.cs:17-28`) runs a land filter against exactly those projects. Exit 8 with zero executed tests is skipped; a filter that matches only a moved class, with the new project absent, fails `no_confirmed_passing_tests`.
- `tests/rc-project-categories.json`: add the csproj with category `server` (the block for Tui is lines 309-314; the `batches` array at line 328 does not list Tui or Scripts, so do not add Review to `batches` unless a guard names it).

`ImpactedProjects.Of` (`scripts/lib/Antiphon.Nightly/ImpactedClassesInputs.cs:544-554`) attributes a path to the longest `remainderProjects` directory. `tests/Antiphon.Tests.Review/Review/Foo.cs` matches the new directory. `tests/Antiphon.Tests/Review/Foo.cs` (the stayed files) still matches `tests/Antiphon.Tests`, because `tests/Antiphon.Tests.Review` is not a prefix of `tests/Antiphon.Tests/Review`. Do not add a Checkpoints-style hardcoded prefix. That special case exists only because Checkpoints sources stay under `tests/Antiphon.Tests/Checkpoints/` (`ImpactedClassesInputs.cs:547-550` and `DerivedImpactIndexTests.DeclaringProjects` at `tests/Antiphon.Tests/Scripts/DerivedImpactIndexTests.cs:1174-1179`).

Adding a remainder project costs every land an extra `dotnet run` host start (the investigation's narrow-row startup is about 12 seconds, including an exit-8 skip). That cost is the price of a land whose filter names only a moved class still executing.

Rejected: leaving the new project out of `main.remainder`. Rejected: putting the Review sources into `Antiphon.Tests.Scripts` to avoid a new suite.

### D-6. Re-pin hashes with the existing readers

`tests/test-execution-policy.json` is a protected input. Changing it changes `policyHash` (line 3; `NightlyPolicy.cs:107-111`, canonical JSON of every top-level key except `policyHash`). Changing `remainderProjects` changes the selection catalog hash. Today both copies are `91e832a37bacc7db0441afa389a5620ea1fd9f3cdab385830b3cb0b804589bd2`: `selectionCatalog.hash` inside `tests/test-execution-policy.json:2618`, and `catalogHash` in `tests/test-selection-policy.json:4092`. Recompute with `TestSelectionCatalog.Hash` (`scripts/lib/Antiphon.Nightly/TestSelectionCatalog.cs:30-34`, digest of every key but `catalogHash`) and `NightlyPolicy.Hash` / `HashText`. Write the same catalog digest into both files, then the policy hash. Do not hand-edit either digest.

Recompute `PinnedInputDigest` with `scripts/test-live-lane-run.ps1 -PrintInputDigest` after dotting `scripts/lib/nightly-common.ps1` before `nightly-policy.ps1`, then `Read-NightlyExecutionPolicy`. Update the witness constant the reader checks. `LegacyExclusionDigest` in `tests/Shared/NativeLinuxPolicyWitness.cs:97` (current pin `76f22e6dc981f42dfb1476189e51af65f80b4c514a0f489cc38a960c2107e577`) changes only when that witness says the digest moved. Do not copy an old master pin forward.

Regenerate `tests/derived-impact-index.json` when declaring projects change. Build `scripts/regenerate-derived-impact-index/Antiphon.DerivedImpactIndex.csproj` through `scripts/antiphon build-slot`, then `scripts/regenerate-derived-impact-index.ps1 -NoBuild` twice. Commit the index only if the first run changes bytes. The second run must report unchanged. This build is part of S2, with the reason that the index is the committed declaring-project map. It is not a checkpoint row.

`scripts/antiphon land-graph-audit` check verb may be run. Do not pass its update verb (forbidden outside the land path). If the check fails only because the new project is absent from a committed graph, report that and leave the refresh to the land batch.

Do not retarget, restart, or edit the checkout of the running qualification `9d694af1`. The roster change applies at the next rc cut. That run uses its own checkout.

### D-7. Three roster files stay in `Antiphon.Tests`

`docs/superpowers/plans/2026-12-01-card-1729-phase5-6.md:6-8`: classes named by `docs/superpowers/plans/2026-11-26-card-2082-candidate-roster.json` stay in `Antiphon.Tests`. Path hits under `tests/Antiphon.Tests/Review/`:

| File | Roster | On disk |
|---|---|---|
| `Review/AbfConformanceTests.cs` | inventory file at roster line 3343; deferred MOVE method at line 480 | 160 lines, 2 `[Test]`. Stays. `RepositoryInvariantRosterAudit.OwnersOfDeferredCase` (`tests/Antiphon.Tests/Invariants/RepositoryInvariantRosterAudit.cs:119-127`) looks the deferred owner up under assembly `Antiphon.Tests`. The Checkpoints exception does not cover `Antiphon.Tests.Review`. |
| `Review/ReviewDelegationRunnerApiTests.cs` | STAY row at roster line 12224, assembly `Antiphon.Tests` | 391 lines, 5 `[Test]`. Stays. |
| `Review/ReviewMirrorCheckoutTests.cs` | STAY row at roster line 12229, assembly `Antiphon.Tests` | 239 lines, 5 `[Test]`. Stays. One method carries `ProcessSpawnLimit` (line 132); it keeps compiling in `Antiphon.Tests`. |
| `Review/ReviewEngineMigrationTests.cs` | inventory file at roster line 3353 | Absent. No `ReviewEngineMigrationTests` type in the tree. Do not recreate the file and do not edit the roster. |

`tests/fixtures/checkpoint-historical-case-selections.json` names no Review path. Rejected: editing the ~19k-line roster in this slice.

### D-8. Checkpoint filters keep `/*/*/`

The namespace stays `Antiphon.Tests.Review`, so the treenode filter does not gain a project prefix. `--project` chooses the assembly. Among class declarations whose names end in `Tests` under `tests/Antiphon.Tests/Review` (170 names), no name is a prefix of another. `/*/*/ReviewEvalCaseFormatTests/*` does not collide.

### D-9. Measurement is report content, not a fourth checkpoint row

The card's published number is an incremental one-line test edit of `Antiphon.Tests`: 231 seconds wall, 217 seconds `csc`, and 190 / 176 seconds with `RunAnalyzers=false` (`docs/investigations/2026-11-30-dev-loop-speed.md`, desktop, 4 cores). Checkpoint receipt `buildSeconds` are cold builds and are a different number. Compare analyzers-off with analyzers-off. Checkpoint rows already default analyzers off.

After S2, one incremental touch-build of `tests/Antiphon.Tests` and one of `tests/Antiphon.Tests.Review`, each through `scripts/antiphon build-slot`, 1-minute load under 16, `RunAnalyzers=false`, one sample, labelled provisional. Record build, slot-wait, host start, and test time separately. The witness class for the after-sample must be a class that moved (`ReviewEvalCaseFormatTests`). A stayed Application row barely changes until the Application card.

Unlisted relative to the checkpoint table, with this reason: the saving the card asks for is an incremental test edit; the checkpoint rows are cold.

## Ground truth

| Card / investigation assumption | What this tree does |
|---|---|
| A one-class row compiles all of `Antiphon.Tests` | True for any class still in that project, including all of Application (515762 lines) and the Scripts files still compiled there. |
| Start with Scripts (then 153k lines) and Checkpoints (33k) | Stale. Checkpoints are `<Compile Remove>`'d (`Antiphon.Tests.csproj:327`) and compile in `Antiphon.Tests.Checkpoints`. The Scripts remainder cannot join the server-free Scripts project (D-1). |
| Skip analyzers in the inner loop | Landed. `AnalyzerPolicy` defaults inner-loop rows to `RunAnalyzers=false`. `Directory.Build.props` is unchanged, so a plain `dotnet build` still runs analyzers. |
| 2477 files, 840686 lines, 18012 tests, 37 project references | Stale against the folder census above. Do not use those totals as the compiled size. |
| Build p90 784 seconds (n=105); narrow row median 2 tests, startup about 12 seconds, execution about 9 seconds | Still the investigation's measured sample. Use it as the provisional cold-build and host-start budget. It is not a p95 measured on this runner for the new project. |
| Partial split already on master | CARD-1729 (Scripts, Checkpoints, Invariants, Tui, server mirrors). No `Antiphon.Tests.Review` project. `git log origin/master --grep CARD-2153` was empty. |

## Architecture

`docs/architecture-principles.md`: the new test assembly is a locality boundary for checkpoint compile time. Production Review code stays in the server. No public DTO, route, operation label, or remote-script function changes.

Deletion test: removing `tests/Antiphon.Tests.Review` puts those tests back on the `Antiphon.Tests` compile, and `main.remainder`, the nightly suite, and checkpoint `--project` would point at the monolith again. The contract that justifies the seam is the compile time of a Review-class row.

For this local refactor, the diff plus that sentence is the architecture evidence.

## Slices

Each slice is its own commit on the task branch. S1 is red on purpose and stays in history. The land tip is S2, green. Push after each commit. Do not rebase, amend, reset, or force-push.

### S1. Red ownership witness

Edit only `tests/Antiphon.Tests/Scripts/TestSelectionCatalogTests.cs`. Add one method on `TestSelectionCatalogTests`:

```csharp
[Test]
public void Review_assembly_is_owned()
{
    var project = "tests/Antiphon.Tests.Review/Antiphon.Tests.Review.csproj";
    File.Exists(Path.Combine(Repo, project)).ShouldBeTrue("CARD-2153 review project");
    var policy = NightlyPolicy.Read(Repo, "");
    policy.Object.Suites.ContainsKey("review").ShouldBeTrue("CARD-2153 review suite");
    policy.Object.Profiles["nightly"].RequiredSuites.ShouldContain("review");
    policy.Object.Profiles["rc"].RequiredSuites.ShouldContain("review");
    (policy.Object.DefaultSuites ?? Array.Empty<string>()).ShouldContain("review");
    policy.Object.ProjectDispositions.Count(r => r.Project == project && r.Role == "primary"
        && r.Consumers is { Length: 0 }).ShouldBe(1, "CARD-2153 review disposition");
}
```

Do not create the csproj in S1. Do not edit the policy. `C1313_ProjectAndCatalogUniverse` stays green because `extraSuites` ignores a project until `File.Exists`. `Review_assembly_is_owned` fails because the file is missing.

Commit message shape: `test(card-2153): Review assembly ownership is red until the project exists`.

### S2. Green carve

1. Add `tests/Antiphon.Tests.Review/Antiphon.Tests.Review.csproj` and `AssemblyHooks.cs` per D-4.
2. `git mv` the 256 files. Leave the three D-7 files in `tests/Antiphon.Tests/Review/`.
3. Delete the unused using at `ReviewEvalCaseFormatTests.cs:6` after the move.
4. Link the helpers the compile names, starting from the three paths in D-4. Literal includes only.
5. Add `InternalsVisibleTo` per D-4.
6. Add the solution entry, the suite, the disposition, `ReleaseAuthority.DispositionSuites`, the `extraSuites` row, `main.remainder`, and the rc category `server` (D-5).
7. Update `AGENTS.md:72` and the testing-and-build sequential sentence (D-4).
8. Recompute `catalogHash`, `policyHash`, and `PinnedInputDigest` (D-6). Touch `LegacyExclusionDigest` only if its witness moves.
9. Regenerate the derived-impact index (D-6).
10. The new project must compile before this commit. `Review_assembly_is_owned` passes. `C1313_ProjectAndCatalogUniverse` still passes with `extra` grown by 1.

Commit message shape: `feat(card-2153): move Review tests into Antiphon.Tests.Review`.

## Existing tests affected

No migrations, public DTOs, routes, operation labels, remote-script functions, or statement budgets. CARD-1782's impacted-classes table does not need a new production row; the moved files attribute themselves through `remainderProjects` (D-5).

Code's closed checkpoint list is the three rows below. Merge and rc keep running the digest guards. These classes change behavior or inputs:

- `TestSelectionCatalogTests`: new `Review_assembly_is_owned`, plus one `extraSuites` entry in S2. C1313 counts hold when `extra` grows by 1 and the policy lists the project (D-5).
- `NativeLinuxPolicyWitnessTests`: `PinnedInputDigest` moves because `tests/test-execution-policy.json` is a protected input. `LegacyExclusionDigest` moves only if the witness says so.
- `DerivedImpactIndexTests`: the regenerated index. No new Checkpoints-style exception.
- `ProcessSpawnLimitTests`: its `StrictClasses` floor does not name a moved Review class (the `Review` hits in that file are `CardReviewServiceIntegrationTests`, which stays under Application, plus comments). Moved classes keep their limiter attribute. Add a floor entry only if that file fails to compile. The floor list not naming the moved classes is a review note, not a code change.
- `C1514LandingSplitBudgetTests.C1584_E2EExpandedBudget` scans `tests/Antiphon.E2E` plus `tests/Shared/TestClassificationGuardTests.cs` (`C1514LandingSplitBudgetTests.cs:35-38`) against `scripts/fixtures/nightly/c1584-e2e-source-roster.txt`. A Review move does not change that roster.
- `HistoricalCheckpointCaseSelectionTests`: the historical fixture names no Review path.

`tests/Antiphon.Tests/slow-tests-allowlist.txt` has no Review classes. `tests/expected-platform-skips.json` has no `Antiphon.Tests.Review` rows. `linux-test-roster.json`, `solution-test-project-exclusions.json`, and `post-land-unit-shards.json` do not name `Antiphon.Tests.Tui` or `Antiphon.Tests.Scripts` as projects, so the new project gets an entry only if a guard fails and names it. `tests/live-lanes.json` keys Scripts rows by namespace; Review namespaces are unchanged, so those rows keep matching without a path edit.

## Performance budget

Standards: `docs/testing-and-build.md` performance section and `docs/test-performance-standards.md` R1–R6. Any selection, batch, or row whose observed wall exceeds 30 minutes gets a Debug task. Do not raise an estimate to absorb that overrun.

Phases:

- CP-1 and CP-2 compile `tests/Antiphon.Tests` (cold for that output path) and run one method of `TestSelectionCatalogTests`. That class is `[ParallelLimiter<ProcessSpawnLimit>]` (`TestSelectionCatalogTests.cs:15-16`). It reads the policy files and a temp fixture. Its C1313 resources set `postgres` false (the catalog set resources at `tests/test-selection-policy.json` around the core set; this method does not boot a container). Host start is about 12 seconds (investigation narrow-row median). The test body is a file and JSON read.
- CP-3 compiles `tests/Antiphon.Tests.Review` and runs `ReviewEvalCaseFormatTests` (category Unit, no database, no process spawn). Host start about 12 seconds. Ten test methods, no `[Arguments]`.
- Shared setup: one build per `After` group. The checkpoint tool takes its own build slot. Do not wrap it in `scripts/antiphon build-slot`.
- The incremental touch-builds in D-9 are separate from these rows and are one sample each.

No measured p95 exists for these rows on this runner. The investigation's Antiphon.Tests build p90 is 784 seconds (n=105), about 13.1 minutes, measured on a 4-core desktop. Estimates below are provisional. Timeouts stay at the tool default `max(15, 3 × EstimatedMinutes)`, about 2× a 1.5× pad over the estimate, and are the importer deadline rather than the expected duration.

Do not run CP-1, CP-2, and CP-3 as one `run --plan`. The estimates sum to 36 minutes and would cross the 30-minute batch line. Each row is its own invocation, and each estimate is under 30 minutes.

## Verification design

Witness, red then green:

- Red: S1, `Review_assembly_is_owned`, 1 executed and 1 failed, because `tests/Antiphon.Tests.Review/Antiphon.Tests.Review.csproj` does not exist. That receipt is the red witness. Do not re-run it green on the same commit.
- Green ownership: S2, the same method, 1 executed and passed.
- Green moved class: S2, `ReviewEvalCaseFormatTests`, 10 executed and passed, from the new project. The class moves, so the old project would execute 0 and fail Min.

`--list-tests` may be reported as parity. It is not execution evidence. Min is TUnit executed results. Do not set a total timeout below the derived row timeout. Head mode: `--expected-source-sha` is the committed HEAD of that slice. Reuse a build only inside the same `After` group. These three rows have three output paths.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| CP-1 | S1 | tests/Antiphon.Tests -> bin-c2153-red/ | review-ownership-red | `/*/*/TestSelectionCatalogTests/Review_assembly_is_owned` | D-5 red witness | 1 executed, 1 failed | 1 | 14 |
| CP-2 | S2 | tests/Antiphon.Tests -> bin-c2153-own/ | review-ownership | `/*/*/TestSelectionCatalogTests/Review_assembly_is_owned` | D-5 green witness | 1 executed, 1 passed | 1 | 14 |
| CP-3 | S2 | tests/Antiphon.Tests.Review -> bin-c2153-review/ | review-moved | `/*/*/ReviewEvalCaseFormatTests/*` | moved unit class | 10 executed, 10 passed | 10 | 8 |

CP-1 and CP-2 use an exact method filter (no star). CP-3's class filter is suffix-safe (D-8). CP-1's 14 minutes is provisional: investigation build p90 784 seconds plus about 12 seconds of host start. Its derived row timeout is 42 minutes. If the observed wall exceeds 30 minutes, file a Debug task and keep this estimate. CP-1's receipt `buildSeconds` is the cold monolith baseline, not the 231-second incremental number. CP-2 is a different `After` and a different output path because S2 changes `tests/Antiphon.Tests` (the new test method's policy assertions, the `extraSuites` row, and the stayed Review files are still in that project). CP-3's 8 minutes is provisional, scaled from the investigation's narrow-row shape plus a cold compile of the carved project. It is not a measured p95. Its derived timeout is `max(15, 24)` = 24 minutes. The server reference can make the first cold build longer; an overrun past 30 minutes is a Debug task.

## Out of scope

- Analyzers-off inner loop (`bd96cc8313c4811e0ecd35a32abb9fe58b3ae4da`).
- Sealed build reuse (CARD-2151, blocked on CARD-2054).
- CS0436 duplicate-type cleanup and a Windows `UseSharedCompilation` A/B.
- The Application split and the server-touching Scripts project (D-2).
- The E2E source roster.
- Editing the CARD-2082 roster, including the already-absent `ReviewEngineMigrationTests.cs` path.
- Qualification `9d694af1`: do not retarget, restart, or edit its checkout.

## Risks

- Rc required suites and `policyHash` change for the next rc cut. The running qualification keeps its own checkout and its own policy file.
- A land whose filter names only a moved class fails closed unless `main.remainder` contains the new project (D-5). Every such land pays about 12 extra seconds of host start.
- The new project must not be co-scheduled with `Antiphon.Tests` or `Antiphon.Agents.Pty.Tests` (D-4).
- The helper and `InternalsVisibleTo` lists are incomplete until the first compile. Close them from compiler errors in S2, before the green checkpoints.
- `origin/master` was one commit ahead at plan time and did not touch these test projects. Do not merge it. Land rebases.

## Restart and activation

None. A test-project land does not restart AppHost or server2. A master land is not activation. Do not restart.

## Complexity

Review carve: M, same shape as the Tui carve. Application split: L, and it is a follow-on card. The card text's "start with Scripts and Checkpoints" is a stale premise. The premise that a one-class row still compiles the whole main assembly is true for every class that this slice leaves in `Antiphon.Tests`.
