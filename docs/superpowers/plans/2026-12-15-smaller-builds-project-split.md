# Smaller builds: where the compile time goes and how to split it

Status: step 1 done and the Review half of step 2 done (2026-12-16, see below); the rest is still the investigation of 2026-12-15. Numbers come from emulating the csproj globs over the tree
at master `615742d1c5` plus the #275-#279 batch, and from identifier-level dependency matching; rows marked *estimate* are
not measured. Phases 8 and 10 of `docs/superpowers/specs/2026-11-05-solution-split-by-dependency.md` already plan the host
and Services splits (steps 4 and 5 below); this plan orders the cheaper steps in front of them.

## Where the lines are

`server/Antiphon.Server.csproj` compiles 1,153 files / 321k lines. Most of the 1.76M lines under `server/` are compiled
by the `src/Antiphon.Server.*` projects by link (`<Compile Include="..\..\server\X\**\*.cs">`, removed again in
`server/Antiphon.Server.csproj`), so paths and namespaces stay put.

| Assembly | Compiles | Lines |
|---|---|---|
| Antiphon.Server.Persistence | `server/Infrastructure/Data`, **`server/Migrations`** | **1,348k** (migrations 1,309k) |
| Antiphon.Server | Application/Services 178k, Application/Review 97k, Infrastructure 26k, Api 11k, rest | 321k |
| Antiphon.Server.Core | Domain, Application/{Interfaces,Dtos,Exceptions,Settings,Core} | 69k |
| Antiphon.Tests | Application 523k, Scripts 134k, Review 83k, TestHelpers 55k | 895k |

The migrations are 165 files: 82 migrations since `20261128220532_Baseline`. Each `.Designer.cs` file carries a full model copy
(13-19k lines each, growing about 16k per migration); `AppDbContextModelSnapshot.cs` is 19k.

## Plan, cheapest first

| # | Step | Effect on the hot projects | Work and risk |
|---|---|---|---|
| 1 | Migrations into their own assembly (`Antiphon.Server.Migrations`, by link) | Persistence 1,348k -> 39k: an `Infrastructure/Data` edit (358 of 4,190 commits since 15 Nov) stops recompiling 1.31M lines | Mechanical. `MigrationsAssembly("Antiphon.Server.Persistence")` is repeated 89 times in 78 files (`server/Composition/AntiphonComposition.cs:126`, `TestDbFixtureLifecycle.cs`, `tests/Antiphon.E2E/Fixtures/AntiphonAppFixture.cs`, ...): one constant. Three places assume the migrations live in AppDbContext's assembly (`TestMigrationFingerprint.cs:41`, `tests/Antiphon.Migrations.Tests/MigrationDatabase.cs:28`, `ProbeModelGenerator.cs:73`). `legacy-chain.txt` stays embedded in Persistence. Docs: `docs/database-migrations.md`. A Core API change still rebuilds the migrations through transitive references (not avoidable without `DisableTransitiveProjectReferences`, which the land-graph audit does not allow today). Low risk. |
| 1b | Re-baseline the migrations again | Migrations 1.31M -> about 46k (*estimate*) | Done before (Baseline, `legacy-chain.txt`, `server/Program.cs:266`). Needs every production and desktop database at head first, and stales the test schema caches: an operator step, not just code. |
| 2 | Move the Review tests that need no web host (about 300 files) and the Scripts tests that reach no server type into their own test projects with `git mv` | Antiphon.Tests 895k -> about 800k; a Review test edit (627 commits) compiles about 70k | The selector assigns classes to projects by source folder (`ImpactedClassesInputs.cs:546`), so files must move, not be linked. Registry to update: `Antiphon.sln`; `tests/test-selection-policy.json` (`remainderProjects`), `tests/test-execution-policy.json`, `tests/rc-project-categories.json` and their hashes; `tests/derived-impact-index.json`; `scripts/lib/rc-input-owners.json`; `scripts/lib/Antiphon.Nightly/ReleaseAuthority.cs:274`; `scripts/lib/Antiphon.LiveLane/LiveLaneInputDigest.cs`; 11 fixtures in `scripts/fixtures/nightly/tests-regression/`; `TestSelectionCatalogTests.cs:43`, `SolutionImpactTests.cs:94` (and its fixture .sln), `ReleaseGateFixture.cs`, `ReleaseGatePlatformTests.cs`; `InternalsVisibleTo` in each server and Support csproj; the land-graph build manifest. `scripts/antiphon server-tests` runs only `tests/Antiphon.Tests` and Agents.Pty.Tests (`ServerTestsCommand.cs:58`), so it must learn the new projects. Each test assembly needs its own `AssemblyHooks.cs` and `ReflectionMode.cs`. Medium work, low risk. |
| 3 | Extract `Application/Review` + `Infrastructure/Review` as `Antiphon.Server.Review` | Antiphon.Server 321k -> 217k; a Services edit (544 commits) skips 104k | Review is close to a leaf: outside it uses `SafeYaml`, `DiagnosticsRedactor`, `AntiphonVersion` (move down to Core), the `AgentTaskReviewGateway` adapter (`ReviewTaskGateway.cs:89`, stays in the server), and one use each of `FlowService` (`ReviewPoller.cs:700`, needs an interface), `AskService.GateSubjectKind`, `DelegationUsageRollup`, `StartRefAvailability`, `GitHubReviewGitCredentials`. Infrastructure/Review <-> Application/Review is the allowlisted cycle, so both move together. Needs the ASP.NET Core framework reference and Kafka, and a `Review` layer in `tests/Antiphon.Tests/Layering/LayeringGuardEngine.cs:41`, `layers.txt` and the allowlist. Medium. |
| 4 | Split the host (Api, Composition) from Application | A Composition/Api edit (560 commits) compiles about 33k, not 321k | Spec phase 8. Allowlisted Application -> Git/Host rows, adapters left in the host, explicit resource names. Medium-high. |
| 5 | Split the Application tests, then Application/Services | By area | Spec phase 10. `AntiphonWebAppFactory` (468 test files), `PhoneHomeTestHost` (621) and `BridgeQueueHarness` (567) move into a Support project first; Services needs ports around its 121-file / 72.5k-line AgentTask/AgentSession/Card/Channel tangle (*approximate*). High. |

Constraints for every step: a new csproj must pass the default-deny land-graph audit (allowed properties in
`tools/Antiphon.LandGraphAudit.Core/LandGraphPrecheck.cs:221`; ProjectReference metadata limited to Aliases,
ReferenceOutputAssembly, Private and IsAspireProjectResource), and the build-graph digest is re-recorded after it. Every
extracted assembly carries a long `InternalsVisibleTo` list, so its reference assembly includes internals and an internal
signature change still rebuilds what references it. Not blockers: no partial types span folders, there are no custom source
generators (only `[GeneratedRegex]`), and there are no global usings.

## Step 1, done (2026-12-16)

`src/Antiphon.Server.Migrations` compiles `server/Migrations/**/*.cs` by link and references only Persistence (the migrations
use nothing but the public `AppDbContext`, so it needs no `InternalsVisibleTo`). `AppDbContext.MigrationsAssembly` names it in the
89 options builders that set `MigrationsAssembly`; the server and `Antiphon.Tests.Support.Persistence` reference it, so every host
and test assembly that migrates gets the DLL beside it. Three readers assumed the migrations sat in the context's own assembly
and now name it: `TestMigrationFingerprint` (loads it by name, as EF does), `MigrationDatabase.Open` and the model-only contexts
of `AppDbContextModelTests` and `SessionTranscriptSummaryMigrationInvariantTests` (the snapshot behind `HasPendingModelChanges`
and the baseline are read from it). `ProbeModelGenerator` scaffolds a compiled model only and needs no migrations. `dotnet ef`
takes `--project src/Antiphon.Server.Migrations`. Debug output: Persistence 4.7 MB (20.0 MB in a build of 15 Dec), Migrations 16.3 MB.

## Step 2, Review half, done (2026-12-16)

`tests/Antiphon.Server.Review.Tests` holds 191 of the 370 files under `tests/Antiphon.Tests/Review` (about 51k lines, 1,933
tests, 12 s for the whole assembly), moved with `git mv`, folders and namespaces unchanged. The set was found by a type-level
scan: partial classes move together; a class stays when it uses a web host or the database (`AntiphonWebAppFactory`, a
`ClassDataSource` factory, `TestDbFixture`, `AppDbContext`, ...), when the CARD-2082 roster, `impacted-classes.json` or the
checkpoint selections name it, when kept code reaches it, or when it reaches kept code. Test-free helpers that kept code still
uses stay and are linked (`ReviewEndToEndFakes`, whose `ScriptedCodeHost` the TeamHome tests use, `ScriptedRepoAccess`,
`ReviewTestLog`, `OidcTestProvider`), as are `InMemoryReviewStore`, `MockEventBus`, `ScratchGitRepo`, `ProcessSpawnLimit` and
the libgit2/pty hooks. `ReviewGateAskIdentityTests` stays: its `RecordingHttpHandler` lives in `C545World.cs`. Listing parity:
Antiphon.Tests 27,524 before; 25,591 + 1,933 after, the same names.

Registered like the earlier mirrors: sln, the `server-review` suite (default, nightly, rc) and primary row, catalog rule
`P-SERVER-REVIEW` and set `server.review`, rc category, rc input owner consumer (it links Antiphon.Tests files),
`ReleaseAuthority.DispositionSuites`, `ReleaseGateFixture`, `ReleaseGatePlatformTests`, `TestSelectionCatalogTests`,
`TestLaneCategoryGuardTests`, the nightly parity recordings; catalog hash, policy hash and `LiveLaneInputDigest.Pinned`
resealed. `scripts/antiphon server-tests` still runs only Antiphon.Tests and Agents.Pty.Tests, as it did after every earlier
extraction.

Left in `tests/Antiphon.Tests/Review`: the web-host and database classes (about 37k lines) and the classes that need them.
They move once `AntiphonWebAppFactory` is in a support project (step 5). The Scripts half of step 2 is mostly done already:
CARD-1729 phase 4 moved the server-free Scripts tests to `Antiphon.Tests.Scripts`; the 328 files left reach the server or
Antiphon.Tests helpers.

## Recommendation

Do step 1 first: it is mechanical, removes 1.31M lines from the project behind every data-layer edit, and makes 1b a later
operator decision. Then the test half of step 2. Steps 3-5 follow the existing spec.
