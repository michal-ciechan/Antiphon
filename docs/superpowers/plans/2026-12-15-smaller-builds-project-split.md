# Smaller builds: where the compile time goes and how to split it

Status: steps 1, 3 and 3b and the Review half of step 2 done (2026-12-16 and 2026-12-20, see below); the rest is still the investigation of 2026-12-15. Numbers come from emulating the csproj globs over the tree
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
| 3b | Point `tests/Antiphon.Server.Review.Tests` at `Antiphon.Server.Review` instead of the server | A server edit that changes a signature (any public or internal API in Services, Api, Composition) stops recompiling the review tests (about 51k lines), and a review test build no longer waits for the server | Eight files fail to compile without the server (first compile pass, 2026-12-16): `AgentTaskReviewGatewayUnitTests` and `ReviewIntakeGitTests` (server adapters), `ClaudeCliFailureTests` and `OidcSignInCoreTests` (`Antiphon.Server.Api`), `ReviewImageRevisionReaderTests` (`Composition`), `ReviewBackgroundLiveSettingsTests` and `ReviewFileAndArtifactLiveSettingsTests` (`Infrastructure/Configuration`, an `Antiphon.Review.*` artifact store), `ReviewStoredCredentialTests` (`Infrastructure/Security`). Move them back to Antiphon.Tests with `git mv` (or add the one project reference that is enough), with whatever they share with the files that stay; more may surface once these compile. Then listing parity, the rc-input-owners consumer and the derived index. Low risk. |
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

## Step 3, done (2026-12-16)

`src/Antiphon.Server.Review` compiles `server/Application/Review/**` and `server/Infrastructure/Review/**` by link (344
files, about 110k lines) and embeds the default `pr-review.yaml` and the seed checks under their old logical names. Among
the server layers it references Core and Persistence only. The server compiles about 211k lines instead of 321k. A
method-body edit in review code now recompiles only the review assembly: its reference assembly does not change, so the
server and the test projects are not recompiled.

What the review code used from the rest of the server, and where it went:

| Use | Now |
|---|---|
| `SafeYaml`, `ScheduleRecurrence`, `AntiphonVersion`, `ReviewEvidence`, `DelegationUsageRollup`, `DelegationCost`, `DiagnosticsRedactor` | `git mv` to `server/Application/Core` (Core), namespaces unchanged; Core gains YamlDotNet. `AntiphonVersion` reads Core's informational version, which `Directory.Build.props` stamps the same way. |
| `AgentTaskService.HashToken` | `AgentTaskTokens.Hash` in Core; `HashToken` forwards, so its 70 callers stay |
| `AskService.GateSubjectKind` | `AskSubjectKinds.ReviewGate` in Core |
| `FlowService.CommandAsync` (the `flow <name>` PR command) | `IReviewFlowCommands` in the review engine; FlowService implements it; the composition registers it over FlowService |
| `AgentTaskReviewGateway` (the adapter over `AgentTaskService` and `StartRefAvailability`) | split out of `ReviewTaskGateway.cs` into `server/Application/Review/AgentTaskReviewGateway.cs`, which the review project excludes and the server includes |

Registered: sln, rc category, the `server.review` selection rule also covers `src/Antiphon.Server.Review` (and the
`migrations` rule now covers `src/Antiphon.Server.Migrations`, which step 1 left unmatched), a `Review` layer (Review ->
Core, Persistence; Host and Application -> Review) in `layers.txt`, the guard engine and `RcBoundary.Layers`; the
Infrastructure/Review -> Application/Review allowlist rows went (same layer now). The guard engine no longer counts an
unqualified name as a nested type of a class the file never names (C# needs the container in scope: inside it, a derived
type or `using static`), which removed eight false hits (YamlDotNet `Parser`, Regex `Group`, `Claim`, and methods of
other partial files). Catalog hash, policy hash and `LiveLaneInputDigest.Pinned` resealed.

## Step 3b, done (2026-12-20)

`tests/Antiphon.Server.Review.Tests` now references `Antiphon.Server.Review` (plus `Antiphon.Review.Splitters.TreeSitter`
for unit verification), not the server; `Antiphon.Server.dll` is no longer in its output. Twelve classes (151 tests) moved
back to `tests/Antiphon.Tests/Review` with `git mv`: the eight above plus `CodeOwnersRefreshTests`,
`CodeHostCallSpendingTests`, `CardGrillUpstreamWatchTests` and `ReviewCodeOwnersResolveTests` (split out of
`ReviewCodeOwnersTests.cs`). `ReviewReadScopeTests` uses the Core `AgentTaskTokens.Hash`; the shared fixture proxy is
`ReviewTestPort` in `Antiphon.Tests.Support.Core`. Listing parity: 28,436 test instances before and after (review 2240 ->
2089, Antiphon.Tests 26196 -> 26347); review project 2089/2089 passed.

## Recommendation

Do step 1 first: it is mechanical, removes 1.31M lines from the project behind every data-layer edit, and makes 1b a later
operator decision. Then the test half of step 2. Steps 3-5 follow the existing spec.

## Step 5, slice plan

### Step 5 status through 5i

Counts are classes and discovered cases transferred at each slice. Data rows count separately. A zero means investigation or shared infrastructure only. Totals across slices do not account for unrelated changes on master.

| Slice | Destination or outcome | Classes | Cases |
|---|---|---:|---:|
| 5a | Antiphon.HostCleanup.Tests | 10 | 153 |
| 5b | Instruction dependency analysis, deferred | 0 | 0 |
| 5c | Antiphon.Tests.Support.Web | 0 | 0 |
| 5d | Antiphon.Server.Byoa.Tests | 5 | 44 |
| 5e | Antiphon.Server.TeamHome.Tests | 18 | 117 |
| 5f | Antiphon.Server.ApiSettings.Tests | 5 | 39 |
| 5g | Antiphon.Server.ApiKeys.Tests | 12 | 201 |
| 5h | Antiphon.Server.AgentTui.Tests | 8 | 130 |
| 5i | Antiphon.Server.Hosting.Tests | 5 | 66 |
| **Total** | | **63** | **750** |

After 5i, Antiphon.Tests discovers **25,630 cases**. At base e85a86ca9c plus this move, the directory contains 2,697 tracked C# files. MSBuild's evaluated Compile list has 2,618 inputs, including 2,549 local files and 69 external inputs. Of the local files, 2,136 contain `[Test]`. Counts below are direct type-name matches in those files and include comments. Wrappers can hide further consumers.

#### Ranked next moves

1. Review workflow HTTP tests. Start a Review web suite with the three ReviewWorkflow*ApiTests classes (four files, 37 methods). They use the shared factory and can reuse the existing ScriptedCodeHost link. Keep the current Review unit assembly independent of the web host.
2. Data protection. The three Security files have 33 methods and no direct bridge or phone-home dependency. Check the key ring startup notice and settings tests together. Support.Core already supplies DockerStackDocuments.RepoRoot.
3. Docker stack contracts. One class has 132 methods. Its factory reference reads source text. Check the repository paths and historical C1514 landing-budget fixture before moving it. Establish the base results first.

#### Remaining dependencies

- BridgeQueueHarness appears in 193 local test files, including 184 in Application, CallerWakeTests, ReviewPackDispatchApiTests and ReviewSignInApiTests. Ten of the 15 Application/SessionMessageQueue* test files mention it. Extract the adapter and delivery helpers with the bridge before attempting that group.
- PhoneHomeTestHost appears in 81 files, including 80 in Application and OperatorShutdownEndpointTests. Of 37 Application/PhoneHome* test files, 25 mention that host and 11 mention the bridge. Counts can overlap. Move PhoneHomeReceiveControl with the host and verify the existing linkers.
- A server-independent Instruction project still needs the production split described in 5b. The three current Instruction* files have 76 literal test attributes. Bundle composition, the formatter, contract providers, presets and seeding exceed the original move budget. A server-backed mirror remains possible.
- The remaining Review folder has 224 local test files with 944 literal test attributes. Separate HTTP coverage from concrete server adapter tests before attempting a narrower production reference.

### Initial harness census

At 796a5729d0 the three harnesses still live in `tests/Antiphon.Tests/TestHelpers/`. Counts below are direct type-name matches in C# files with a `[Test]` attribute under Antiphon.Tests, excluding build outputs, TestHelpers and the already split Checkpoints sources. They exclude indirect users of wrappers.

| Harness file | Test files | Dependencies to carry into server-tier Support |
|---|---:|---|
| AntiphonWebAppFactory.cs | 129 | MVC WebApplicationFactory over the aliased server Program, test service overrides, security and TestDbFixture's isolated PostgreSQL schema |
| PhoneHomeTestHost.cs | 81 | ASP.NET Core host, runner endpoints and middleware, WebSockets, runner client and optional AppDbContext |
| BridgeQueueHarness.cs | 190 | Server composition and session services, TestDbFixture, messaging fakes and FakeAgentProtocolAdapter from Agents |

Rank by whether the area can compile independently, then by the amount of coverage it moves. The large folders mix unrelated dependencies, so the first two rows use filename groups within a folder. Counts are test files and test methods before data expansion.

| Rank | Area | Files | Methods | Reason |
|---|---|---:|---:|---|
| 1 | Infrastructure/HostCleanup* | 11 | 139 | No server or host dependency. Support.Core already owns the checkpoint fixture. Ten classes (130 methods, 153 cases) can move immediately. |
| 2 | Application/Instruction* | 3 | 82 | No harness. The tests exercise concrete instruction services and seeding code still in the server. |
| 3 | AgentTui | 8 | 109 | Two files use the harnesses. The API and migration coverage needs host and database support, alongside TUI and security implementations. |

Slice 5a moves the ten classes and their private fixture to `Antiphon.HostCleanup.Tests/Infrastructure`. Keep `HostCleanupCheckpointReceiptTests` in Antiphon.Tests because the high-radius merge subset and impacted-classes roster select it there. Share HostCleanupClock through Support.Core with the Application worktree and receipt tests. The cleanup tests use simulated I/O and process observations and start no child processes. Keep the assembly-local checkpoint sweep. No new production port is needed here. Defer moving the three host harnesses until a slice consumes them.

### Step 5b, Instruction dependencies and cutoff (bc2766ba39)

The three classes use 82 test methods and no web host or database. Their integration assertions exercise real server output. The four Instruction files total 953 lines (332 bundles, 304 composer, 192 fragments, 125 file stamps). Moving just those and the 1,175-line formatter intact costs 2,128 lines. Even leaving the formatter in place, the three contract providers (105 + 357 + 100), presets (135) and preamble (200) bring a whole-type move to 1,850 lines before pin support. Extracting only literals would leave the forwarding and brief tests dependent on the server. Stop at the 1,500-line budget. AgentTui also exceeds it with RunnerProcessProbe (1,153 lines) and AgentTuiLaunchResolver (695) alone, plus host and database coverage.

Test locations below refer to `tests/Antiphon.Tests/Application` at bc2766ba39. B, F and S denote `InstructionBundleTests.cs`, `InstructionFragmentTests.cs` and `InstructionFileStampTests.cs`. Service paths are relative to `server/Application/Services`.

| Test locations | Concrete dependency and production location | Boundary decision |
|---|---|---|
| B:32,485,510, F:26,30,47,65,255, S:22,182 | InstructionBundles.cs:23,78,294, InstructionFragments.cs:44,84,169 and InstructionBundleComposer.cs:13,60,97 | The tests check the actual manifest, synthetic expansion, stamps and composed text. Keep the resource owners with their markdown (server/Antiphon.Server.csproj:36,39,42). The internal Compose overload already accepts a lookup and fragments. |
| B:224,388–389,707, F:247 | ChannelPreamble.cs:17,20,41 | Tests pin the real Telegram template and placeholders. InstructionFragments.cs:93 also uses the two constants. Shared constants could move down separately. |
| B:250,275,283,527,555,581,590–593,601, F:130 | DelegationReportFormatter.cs:28,181,620,652,681,713 | Tests inspect actual brief content, tokens and forwarding contracts. A stub formatter would bypass the assertions. |
| B:312–329 | AgentPresets.cs:14,117 and server/Infrastructure/Data/Seeding/DatabaseSeeder.cs:16 | The preset template is embedded. The test compares two independently declared template IDs. It never calls a seeder or queries a database. Keep the real comparison. |
| B:518–526,536–554,563–580 | CheckInterpretation.cs:33,49,52, Diagnosis.cs:35,43 and OutputDistillation.cs:31,40,43 | Tests check the forwarding properties, versions and output reminders in their consumers. Keep them with the consumers. |
| S:22–28,40–125,182–228 | InstructionFileStamps.cs:12,35 and InstructionBundleComposer.cs:84 | A file-reader port could isolate disk access but these tests check real file handling and compare against shipped bundle stamps. It would leave the catalog dependency intact. |
| S:130–176,237–261 | server/Application/Settings/SupervisionSettings.cs:9,102, SupervisionSettingsValidator.cs:6 and server/Application/Dtos/AgentDtos.cs:155,360 | Already Core. Move the six standalone settings, validation, JSON and update-default checks to PolicyRefreshContractTests in Antiphon.Server.Core.Tests. |

Core already supplies ReviewEvidence and VerificationScope (B:211,217), DelegationSettings (B:234, F:130,240), AgentTask, its enums and progress DTOs (B:30–32,244–272, F:119–127), AgentTaskRoles (B:712, F:242) and PolicyDrift.Of (S:184). None needs a service adapter.

A future narrower production split can separate named-agent delivery from catalog composition first. InstructionBundleComposer.cs:16,149–150,181,187 ties the result and renderer to AgentPinSnapshot, NamedAgentInstructionSelection, AgentPinSnapshotHasher and AgentPinRenderer. Lines 203–222 also reach AgentPinnedInstructionService.IsRuntimeSupported, ApiKeyPlaceholder and AgentKindIntegrations. Keep runtime support and payload delivery at the server boundary. A pin-rendering port would help only after separating the snapshot-bearing result. No interface or production change in 5b. The six moved methods retain their names and bodies but acquire a new class name. The other 76 methods remain in the original classes.

### Step 5c, shared web host (8ae22dfd7e)

Count the harness file itself and the transitive C# files defining the test types it uses. Count both TestTrace partials, nested types with their declaring file and each file once per closure. Counts include comments and blank lines. Exclude the production graph, packages, test callers and assembly startup hooks. The last column counts files still compiled locally in Antiphon.Tests before this slice, after following the existing Support project references.

| Root under TestHelpers | Files | Lines | Shared with the factory | Local files |
|---|---:|---:|---:|---:|
| AntiphonWebAppFactory.cs | 16 | 4,833 | 16 | 1 |
| PhoneHomeTestHost.cs | 2 | 863 | 0 | 2 |
| BridgeQueueHarness.cs | 24 | 6,711 | 15 | 7 |

The factory and bridge share 4,562 lines, all already compiled into Support libraries. PhoneHome shares no files with either. The union is 27 files and 7,845 lines.

- Support.Persistence compiles ProductionRunnerGuard, RequestedModelAliasSchema, SharedStoreWarmup, TestDbBakedImages, TestDbClonePool, TestDbContainerOwnership, TestDbFailureEvidence, TestDbFixture, TestDbFixtureLifecycle, TestDbServerSettings, TestMigrationFingerprint and TestSchemaCache. Support.Core owns Shared/TestTiming, Shared/TestTrace and Shared/TestTraceOtlp.
- Only AntiphonWebAppFactory.cs (271 lines) moves into Support.Web. The consumer keeps its production runner guard and database lifecycle hooks, worker modes, local parallel limiters and MVC testing content. The host declaration in tests/selector-runtime-inputs.json follows the source through the new project reference. Support.Web has no test classes, source-walker links or suite. It uses the test-support rc category.
- PhoneHomeTestHost needs PhoneHomeReceiveControl. BridgeQueueHarness needs Agents/FakeAgentProtocolAdapter, MockEventBus, QueueTestClock, RecordingSessionStopper, StoreAwareTranscript and ChannelOutboundTestDriver plus ApiKeys/ApiKeyStoreTests.FakeApiKeyProtector (Support) and ScaledTimeProvider (Support.Core). Its OptionsMonitorStub is nested. The similarly named stub in AgentTuiLaunchResolverTests is unrelated. Neither harness uses the web factory or shares a local file with it. Keep their Tui and LiveClaude links together for a separate move. The bridge also participates in the main assembly's model warm-up and has a pinned impacted-classes path.

**Seams for later slices**

- Support.Web/TestHelpers/AntiphonWebAppFactory.cs:163 uses ReviewOnlyComposition.ImplementationTypeOf (server/Composition/ReviewOnlyComposition.cs:147) solely to remove AskInboundHostedService. A registration option for disabling that hosted service would remove the need for the new server friend grant. Preserve the refusing runner and process census replacements.
- TestHelpers/BridgeQueueHarness.cs:438–439 uses AgentService.CreateAsync to create one agent. Lines 791–792 use ChannelOutboundDeliveryPump.TickAsync for one delivery step. A narrow creation port and a pump-step port could also serve the test driver. No production behaviour changes in this slice.

Split Byoa next. Its five classes have 40 test methods. ByoaGuideTests and ByoaKeyApiTests consume the factory directly. None requires PhoneHomeTestHost or BridgeQueueHarness. The new test assembly must install its own runner guard and database lifecycle hooks.

### Step 5d, Byoa and reusable web test startup

The five Byoa classes moved unchanged into `tests/Antiphon.Server.Byoa.Tests/Byoa`. Their 40 methods expand to 44 cases. The project references `Antiphon.Tests.Support.Web` for the factory and `Antiphon.Tests.Support` for `WebTestAssemblyBootstrap`. The server is transitive. Selection set `server.byoa` declares PostgreSQL and Docker for the two web classes. The unit cases fake the gateway command and HTTP transport.

For the next web mirror, use the Byoa project and its single local `AssemblyHooks.cs` as the template.

1. Link the existing `ProductionRunnerGuardAssemblyHook.cs` into the consumer. Its order 0 hook redirects server boots away from the production runner before the order 1 hook. Keep the linked libgit2 isolation hooks, reflection mode, timing and platform metadata. Grant the assembly access to Support.Core's timing internals.
2. Call `WebTestAssemblyBootstrap.InitializeAsync(context)` at order 1 and `DisposeAsync()` after the assembly. TUnit discovers these attributes in the consumer. The shared code clears inherited PTY settings and calls the selection-aware database fixture. The main assembly supplies its worker dispatch and extra EF model warm-up callbacks and retains its teardown barrier, checkpoint sweep and roster. Byoa needs none of those additions.
3. For tests that start child processes, compile the appropriate limiter locally and annotate the spawners. Byoa starts no child processes. Declare each factory consumer in `tests/selector-runtime-inputs.json` and cover its runtime edges in `ReleaseImpactRuntimeTests` alongside suite registration.

| Next | Candidate | Methods | Factory files | Work before moving |
|---|---|---:|---:|---|
| 1 | TeamHome | 93 | 8 | Reuse the established ReviewEndToEndFakes link for ScriptedCodeHost and compile ProcessSpawnLimit locally. |
| 2 | API settings (KeepSix*, SettingOverridesApi, OrchestratorInstructionsEndpoint) | 39 | 5 | These five files use the web factory without the delivery and phone-home harnesses needed elsewhere in Api. |
| 3 | ApiKeys | 156 | 2 | Separate the shared launch and in-memory store helpers and check AgentTui evidence dependencies first. |

### Step 5e, TeamHome

Moved all 17 files (18 classes, 93 test methods) unchanged into `tests/Antiphon.Server.TeamHome.Tests/TeamHome`. Eight files use the web factory. Neither BridgeQueueHarness nor PhoneHomeTestHost is required. The project follows Byoa's bootstrap and links ReviewEndToEndFakes for ScriptedCodeHost. The linked ProcessSpawnLimit is compiled into this assembly. FlowApiTests.cs:392–395 starts git and ScreensUnitTests.cs:223–238 runs git hash-object via ProcessScreensRunner. ScreensApiTests retains its class limiter.

The unit tests exercise internal server logic directly. Friend access covers Server, Persistence (ChangeUnitTests.cs:108–112, ChangeStore.RepoOf), Review (ConfigGuideExamplesTests.cs:50, ReviewTriggerRepoFile.ParsePolicy and ScenarioScoresUnitTests.cs:130–138, both UserContent implementations) and Support.Core for timing. Keep the pure parser and formatting assertions on their actual implementations.

Potential ports for later production work, with paths relative to the new TeamHome folder

| Test location | Concrete call | Narrow operation |
|---|---|---|
| TeamHomeApiTests.cs:236 | BoardService.CreateAsync | Create a board for the test project |
| FlowApiTests.cs:314, ScreensApiTests.cs:421, AfterMergeApiTests.cs:321 | FlowService.SweepAsync | Advance one flow sweep |
| AfterMergeApiTests.cs:328 | AfterMergeService.SweepAsync | Run one forced post-merge sweep |
| GuidesApiTests.cs:144,209 | ReviewTriggerSnapshot.ReloadAsync | Reload trigger settings after seeding |

ReviewOnlyNeedsMeTests.cs:37 deliberately checks ServerHostMode.ReviewOnly on the composed host. Keep that assertion on the actual host. No new production interface is needed for this move.

Next, split API settings (39 methods in five web files), then ApiKeys (156 methods) and AgentTui (109 methods). Resolve their shared conversion evidence and API key helpers together before separating the latter two. AgentTui also needs the Scripts dependency in RunnerProcessProbeTests.cs:16 checked.

### Step 5f, API settings

Moved the five API settings classes (39 methods) unchanged to `tests/Antiphon.Server.ApiSettings.Tests/Api`. They use the shared web bootstrap and production-runner guard. The tests use in-process HTTP and database scopes. No test starts a child process or uses BridgeQueueHarness or PhoneHomeTestHost. The project needs the Support.Core timing grant and server friend access for KeepSixShortfall.LockReminderAsync, its read probe and LiveOptions<T> assertions.

Potential ports, relative to the new Api folder

| Test location | Concrete member | Operation to preserve |
|---|---|---|
| KeepSixReminderTests.cs:575–576 | KeepSixReminderJob.ExecuteAsync | Run one reminder pass with cancellation. |
| KeepSixShortfallTests.cs:40–45 | KeepSixShortfall.LockReminderAsync | Take the reminder lock within the caller's transaction. Keep the two-scope database assertion. |
| OrchestratorInstructionsEndpointTests.cs:29–30 | OrchestratorInstructionsService.ReconcileNowAsync | Await reconciliation before reading the stored version. The existing signals interface only queues work. |
| SettingOverridesApiTests.cs:154–156 | ReviewFileClassifierSource.Current | Read the current classifier. Keep the identity assertion on the composed services. |

Next candidates by benefit and helper dependencies

1. ApiKeys (156 methods). Separate the shared launch and store helpers and account for AgentTuiConversionEvidence.
2. AgentTui (109 methods). Reuse the ApiKeys work and resolve the Scripts dependency of RunnerProcessProbeTests.
3. Dashboard login and SPA fallback (10 methods). Both use the web factory. SpaFallbackTests also uses FakeAntiphonMessagingClient from Antiphon.Messaging.Client.Testing.

### Step 5g, API keys

All 12 classes moved unchanged into `tests/Antiphon.Server.ApiKeys.Tests/ApiKeys`. The 156 methods expand to 201 cases. The new project uses Support.Web, Support and FakeLlmApi, the shared web bootstrap and the linked production-runner guard. ApiKeyLaunchPathTests keeps its Slow category and registry entry in the new project. No class requires the bridge or phone-home harness.

AgentTuiConversionEvidence, InMemoryApiKeyEnvironmentReader, InMemoryRows and InMemoryTransactions now compile once in Antiphon.Tests.Support. Tui consumes the last two through its existing Support reference. Support already compiles FakeApiKeyProtector from the original ApiKeys folder, where LiveClaude also links it. Keep that path until LiveClaude moves to Support. The dispatcher setup uses the existing linked helper pattern for DelegationTestServices, Phase9DispatcherStore, MockEventBus and RecordingSessionStopper.

ApiKeyLaunchPathTests.cs:433–434 resolves a launch specification. LaunchEnvLayersIntegrationTests.cs:1208–1214 exercises warm-agent reuse decisions with a temporary workspace. ProviderEndpointProjectionTests.cs:214–225 builds stub environments. These paths do not start child processes. No process limiter was added.

Potential ports for later production work, relative to the new ApiKeys folder

| Test location | Concrete call | Operation |
|---|---|---|
| ApiKeyLaunchPathTests.cs:433–434 | AgentTuiLaunchResolver.ResolveForAgentAsync | Resolve one agent launch specification |
| LaunchEnvLayersIntegrationTests.cs:941–942 | ApiKeyEnvResolver.ResolveSpecAsync | Apply project environment settings to a specification |
| DelegationCapabilityApiTests.cs:156–158 | BoardService.CreateAsync | Create the boards used in the fixture |
| DelegationCapabilityApiTests.cs:398 | AgentTaskService.AuthenticateAsync | Resolve the task identity for the fixture |

Next candidates

1. AgentTui (109 methods). Support now owns its shared stores and evidence. Check RunnerProcessProbeTests' Scripts dependency and retain its assembly-local limiter.
2. Hangfire and PostgreSQL startup safety (16 methods). Both factory consumers exercise server startup and can share one mirror.
3. Dashboard login and SPA fallback (10 methods). Include the messaging test client for SpaFallbackTests.

### Step 5h, Agent TUI

Moved all eight classes (109 methods, 130 cases) into `tests/Antiphon.Server.AgentTui.Tests/AgentTui`. The project references Support.Web and Support, keeps the linked production-runner guard and uses WebTestAssemblyBootstrap. Neither BridgeQueueHarness nor PhoneHomeTestHost is needed.

The two runner test classes only used ScriptHarnessProcessFixture for installed PowerShell discovery and Windows App Execution Alias detection. Those functions now live in `Antiphon.Tests.Support.Core/PowerShellLocator.cs`. The Scripts fixture delegates to that implementation, including for its Tui linker. InMemoryAgentTuiProfileReader moved with its sole consumer, AgentTuiLaunchResolverTests. RecordingLaunchSecretProtector and OptionsMonitorStub<T> moved from AgentTuiLaunchResolverTests.cs to Support/AgentTui because eight files in the main project also use them. RecordingLogger and ProcessSpawnLimit follow the existing link pattern.

RunnerProcessProbeTests.cs:35–36 runs the helper through the real probe. Lines 1420–1425 construct the PowerShell request, and server/Infrastructure/Agents/Tui/RunnerProcessReaper.cs:274 starts the process. The class retains its limiter. Its assembly hook checks the assembly-local limiter attribute before starting the database fixture. The Slow registry and tripwire now follow that class. The Runners friend grant allows the existing internal process start seams to stay internal.

Potential ports for later work, relative to the new AgentTui folder

| Test location | Concrete member | Operation |
|---|---|---|
| AgentTuiLaunchResolverTests.cs:858–859 | AgentTuiLaunchResolver.ResolveForAgentAsync | Resolve an agent launch specification |
| AgentTuiSecretMigratorTests.cs:480 | AgentTuiSecretMigrator.MigrateAsync | Run one migration pass with cancellation |
| AgentTuiSecretProtectorTests.cs:95–112 | DataProtectionKeyRingReadiness.IsReady | Read key ring readiness after setup |

Next candidates

1. Hangfire and PostgreSQL startup safety (16 methods). Both use the shared factory and exercise host startup.
2. Dashboard login and SPA fallback (10 methods). Include the messaging test client for SpaFallbackTests.
3. SessionQueueAbandonTests (11 methods). Check the Application helpers and FakeAgentProtocolAdapter dependency first.

### Step 5i, server hosting and operator HTTP coverage

The five classes share the real Program host. HangfireStartupSafetyTests covers worker suppression, recurring jobs and dashboard access. OperatorDashboardLoginTests checks the login and cookie flow used by that dashboard. PostgresStartupSafetyTests exercises startup migration and seed locking. SpaFallbackTests verifies static files and route fallback. SessionQueueAbandonTests drives operator-authorized session endpoints through the host, including queue races and audit records. Hosting keeps the HTTP coverage together without making these tests part of TeamHome or API settings.

All 37 methods moved with their namespaces intact. The 66 cases comprise 13 Hangfire, 3 PostgreSQL, 6 dashboard, 22 SPA and 22 queue cases. The project uses WebTestAssemblyBootstrap and the linked runner guard, in-memory Hangfire, a fake messaging client and the established FakeAgentProtocolAdapter link. The tests launch no child processes. PostgresStartupSafetyTests retains its Slow registration. The input-delivery-uncertainty selector keeps its class list and routes SessionQueueAbandonTests to Hosting via the catalog.

Potential seams in `Api/SessionQueueAbandonTests.cs`

| Lines | Concrete member | Narrow operation |
|---|---|---|
| 46, 62 | AttentionService.GetAsync | Read the operator feed without a progress probe |
| 164, 189–193 | GrokRulesRefreshService.ReconcileAsync | Reconcile pending rules for one session |
| 428 | AgentSessionRuntime.Register | Attach the fake protocol adapter to a session |

Keep the real SessionMessageQueueService lock at lines 380–382 for the serialization race. The PostgreSQL tests likewise need the real database lifecycle.

### Step 5j — shared bridge and phone-home harnesses

The server-tier `Antiphon.Tests.Support` already owns the web bootstrap and the fake API key protector. It now references Messaging.Client.Testing. All 11 helpers moved unchanged (3,266 lines). No test classes moved.

| Local files | Lines | Contents |
|---|---:|---|
| Bridge (7) | 2,064 | BridgeQueueHarness, QueueTestClock, ChannelOutboundTestDriver, FakeAgentProtocolAdapter, MockEventBus, RecordingSessionStopper, StoreAwareTranscript |
| Bridge extensions (2) | 339 | DelegationTestServices provides AddGitWorkspaceService. ClaudeDialogFixture provides EnableClaudeDialogObservationAsync and uses PhoneHomeScriptedPeer from PhoneHomeTestHost. |
| Phone-home (2) | 863 | PhoneHomeTestHost and PhoneHomeReceiveControl |

For a new bridge suite, reference Support, grant the assembly friend access there and pass `warmAdditionalModel: WebTestAssemblyBootstrap.WarmBridgeModel` to InitializeAsync. Keep runner guards, lifecycle hooks and process limiters in each test assembly. Tui and ApiKeys use their existing Support references. LiveClaude keeps its own database fixture and links the sources. Review links only MockEventBus to preserve its server-free dependency graph.

The calls in `Antiphon.Tests.Support/TestHelpers/BridgeQueueHarness.cs` at 438–439 (AgentService.CreateAsync) and 791–792 (ChannelOutboundDeliveryPump.TickAsync) use public services. The harness also composes the pump at 248–261. Defer ports until the consumer can shed that composition dependency.

Split Application/PhoneHome* next. Of 37 test files with 257 test methods, 25 use PhoneHomeTestHost and 11 use BridgeQueueHarness. Follow with Application/SessionMessageQueue* (15 files, 275 methods).

### Step 5k — Application phone-home tests

Moved 26 classes unchanged to `tests/Antiphon.Server.PhoneHome.Tests/Application`. The original census counted files with a literal `[Test]`. Including partial declarations gives 39 source files across 31 classes.

| Destination | Source files | Files with tests | Classes | Methods |
|---|---:|---:|---:|---:|
| PhoneHome | 32 | 30 | 26 | 189 |
| Antiphon.Tests | 7 | 7 | 5 | 68 |

The new assembly references SessionRunner, Support and Support.Web. It uses the production-runner guard and WebTestAssemblyBootstrap with WarmBridgeModel. PhoneHomeHostedRunner and PhoneHomeOutageHarness moved beside their consumers. PhoneHomeStrandedQueueFixture moved to Support because AgentSessionRuntimeActivityTests still calls ClaimCardAsync. Existing linked fixtures keep their established sharing pattern. The outage API factory boots Program, so the runtime selector includes the assembly for server changes.

| Retained class | Methods | Dependency to address first |
|---|---:|---|
| PhoneHomeRollingRunnerTests (three partial files) | 33 | Extract RunnerSettlementSyncTests.SyncWorld and DefaultRunnerKit.Saved from the settlement and default-runner test files. |
| PhoneHomeLaunchTransportTests and PhoneHomeRestartResumeTests | 27 | Extract SessionReconciliationServiceTests.BuildService and its private NoOpAlertService and StatedCensusProbe. Sixteen files call the builder by class name. |
| PhoneHomeMirrorJoinTests and PhoneHomeCompletedCardTransportTests | 8 | Migrate the frozen antiphon keys in NativeLinuxPolicyWitness.cs (120, 141), their Windows baseline and the rc exclusions together with the native witness runner. |

The process-spawning suites stay under the original assembly's limiters. For example, PhoneHomeMirrorJoinTests.cs starts children at lines 700 and 742. The moved classes use in-process hosts and fake transports. Both PhoneHome runs passed 213 cases. The combined listing matched all 25,630 cases (25,417 plus 213) after normalizing the generated DispatchHoldLedger GUID.

### Step 5l — Session message queue

| Destination | Files | Classes | Test methods |
|---|---:|---:|---:|
| Antiphon.Server.SessionQueue.Tests | 13 | 12 | 261 |
| Antiphon.Tests | 2 | 2 | 14 |

The new suite covers queue delivery, recovery, spill handling and supervision. Only SessionMessageQueuePhoneHomeDropTests uses PhoneHomeTestHost. It starts an in-process peer. The project references only Antiphon.Tests.Support and uses WebTestAssemblyBootstrap with WarmBridgeModel. ReleaseImpactRuntimeTests includes the queue project as a control outside the real Program host expansion. No host declaration is needed in selector-runtime-inputs.json.

RemoteControlRecoveryHarness moved to Support for the queue and remote-control suites. DeliveredSpillFixture moved there for the two spill suites. Phase9DispatcherStore retains its existing link pattern. The assembly compiles the load limiter for spill recovery locally.

SessionMessageQueuePtyIntegrationTests (8 methods) and SessionMessageQueueGrokPtyIntegrationTests (6) stay in Antiphon.Tests. They start real PTY sessions via DirectSessionRunnerClient (lines 105 and 242 respectively). Move these with the fake CLI and PTY host staging and the process-limiter roster. The new assembly needs no process-spawn limiter.

Both runs passed all 315 cases. The 25,102 remaining cases plus 315 moved matched the 25,417 baseline after DispatchHoldLedger GUID normalization.

### Step 5m — Review web and database tests

The remaining Review area from step 2 now uses Support.Web. The 226 files in Antiphon.Server.ReviewWeb.Tests cover 966 test methods in 76 classes, including the end-to-end API, polling, workflow, identity and code-host tests. The project uses the production-runner guard, libgit2 isolation, the shared web bootstrap with WarmBridgeModel and a local ProcessSpawnLimit. Its reviewweb-host declaration follows AntiphonWebAppFactory through Support.Web. ReleaseImpactRuntimeTests exercises that edge with ReviewWorkflowApiTests.

CapacityLockProbe, FullCommandCounter and ThrowOnceSaveInterceptor moved to Support for both consumers. ReviewEndToEndFakes and ReviewTestLog retain their existing links. The live GitHub and Claude tests, staged fake CLI and PTY tests, Kafka delivery, ReviewGateAskIdentityTests (RecordingHttpHandler) and ABF conformance corpus stay in Antiphon.Tests.

The first run exposed a shared counter in ReviewBotRoundLimitGateHoldTests. The gate-rights test and the behind:true search both list review runs. The counter now matches the repo query of the gate-rights request, preserving the one-call assertion for each viewer.

Before the rebase, the 23,887 remaining cases plus 1,215 moved matched the 25,102 baseline by name and multiplicity after normalizing the generated task GUID in the C672 lease case. All 144 selected guards in Antiphon.Tests and seven in Antiphon.Tests.Invariants passed.

#### ReviewWeb concurrency

The first two runs used DOTNET_PROCESSOR_COUNT=2 and passed in 36m 36s and 28m 49s. On the eight-logical-processor desktop, TUnit 1.44 defaults to 32 parallel workers. Neither project had an assembly cap. The ReviewEndToEnd key excludes the polling and end-to-end classes from one another, but unrelated factories can boot Program alongside them. Each factory has a separate database clone on one PostgreSQL server. A default-width run reproduced timeouts and slow queries while all 177 polling cases passed alone.

ReviewWeb now defaults MaximumParallelTests to one at discovery. TUnit still schedules keyed groups separately. The first corrected TRX recorded up to four overlapping cases, down from ten in the earlier successful runs. The workflow executor, class keys, process limiter, clone pool and timeout assertions are unchanged. Explicit TUnit CLI and environment overrides retain precedence.

Both corrected runs passed all 1,215 cases across 76 classes with zero skips at the host processor count. Wall times including build-slot were 12m 29s and 14m 28s.

#### Rebase onto 87060f5cf5

ReviewEndToEndApiTests gained CheckValue, OutOfDiff and Ownership. ReviewPollingApiTests gained DryRunRouting, LateEvents and Mentions. All six partials moved with their declaring classes. ReviewGateAskRecipientTests stays with ReviewGateAskIdentityTests in Antiphon.Tests because it uses no ReviewWeb fixtures.

The 23,893 remaining cases and 1,239 ReviewWeb cases matched all 25,132 baseline entries by name and multiplicity after C672 task GUID normalization. All 17 cases in the six new partials passed. The full run passed 1,231 cases and failed eight in unchanged test files. Six C2110 expectations cover the earlier summary format, C277 expects the earlier behind notice, and the C2574 fixture lacks the check-value store required by the new stats endpoint.

### Step 5n — Complexity routing and routing pins

Antiphon.Server.Routing.Tests owns 21 Application files with 193 test methods in 22 classes. The four-day history at 0b87111576 included 234 Review paths and 102 Application paths. None of the selected Complexity or RoutingPin files, shared stores or four remaining fixture callers changed in that window.

InMemoryComplexityChainStore and InMemoryModelAvailabilityStore moved to Support. RoutingPinFixture now provides the card seeding helper previously on RoutingPinServiceTests. RolePolicyEndpointTests, AgentTaskReplyC527Tests, DispatchHeldAttentionTests and MatrixDefaultComplexityCreateTests use it from Antiphon.Tests. WallRerouteFixture and Phase9DispatcherStore retain the linked helper pattern.

The routing-host declaration tracks the shared web factory. The assembly uses the production runner guard, libgit2 isolation and Support.Web bootstrap. As in ReviewWeb, the discovery hook defaults MaximumParallelTests to one to limit concurrent database clones and web hosts. Both runs passed 200 of 200 cases with zero skips at the host processor count, taking 1m 22s and 1m 19s including build-slot.

All 49 checkpoint rows selecting moved classes resolve to the Routing project. Mixed selections have separate project filters. Neither the historical case selections nor the card 2082 candidate roster includes a moved class, so their compiled owners and staging remain unchanged.

The 23,690 remaining cases plus 200 Routing cases matched all 23,890 baseline entries by name and multiplicity after normalizing the C672 task GUID.

### Step 5o — Channel ingress and agent messaging

Antiphon.Server.Channels.Tests owns the inbound debouncer, recovery and incident tests, channel contracts, paste collapse, machine-turn matching, agent and chat channel services, and the consumer identity and preamble endpoints. The four-day history at 472cd552db included 567 paths in Antiphon.Tests. None of the 16 selected files or two in-memory stores changed in that window. The outbound driver changed, so the outbound suites remain in place.

The 14 classes use the shared bridge queue, dialog and PostgreSQL fixtures. InMemoryChatChannelStore and InMemoryChannelIngressIncidentStore moved to Support. The web bootstrap and discovery hook follow Routing, with MaximumParallelTests defaulting to one. The channels-host declaration follows AntiphonWebAppFactory. The slow-test registry entries for inbound recovery and withheld input moved with their classes.

The historical case fixture contains no moved classes. All 34 inbound recovery methods in the CARD-2082 candidate inventory have the STAY disposition, outside its MOVE and SPLIT audit. No additional compiled-owner staging is required.

Both runs passed all 151 cases across 123 methods with zero skips at the host processor count. Wall times including build-slot were 2m 31s and 2m 30s.

After normalizing the C672 task GUID, the 23,540 remaining cases plus 151 channel cases matched the 23,691 baseline entries by name and multiplicity.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | 5o | `tests/Antiphon.Server.Channels.Tests -> bin-split-5o/` | channels | `/*/*/*/*` | Full channel assembly | All cases pass without skips | 151 | 8 |
| CP-2 | 5p | `tests/Antiphon.Server.Distillation.Tests -> bin-split-5p/` | distillation | `/*/*/*/*` | Full distillation assembly | All cases pass without skips | 189 | 5 |
| CP-3 | 5q | `tests/Antiphon.Server.Quotas.Tests -> bin-split-5q/` | quotas | `/*/*/*/*` | Full quota assembly | All cases pass without skips | 171 | 5 |
| CP-4 | 5r | `tests/Antiphon.Server.Boot.Tests -> bin-split-5r/` | boot | `/*/*/*/*` | Full boot assembly | All cases pass without skips | 163 | 5 |
| CP-5 | 5s | `tests/Antiphon.Server.WorktreeCleanup.Tests -> bin-split-5s/` | worktree-cleanup | `/*/*/*/*` | Full worktree cleanup assembly | All cases pass without skips | 150 | 5 |
| CP-6 | 5t | `tests/Antiphon.Server.HeldEvents.Tests -> bin-split-5t/` | held-events | `/*/*/*/*` | Full held event assembly | All cases pass without skips | 181 | 5 |
| CP-7 | 5u | `tests/Antiphon.Server.WorkspacePaths.Tests -> bin-split-5u/` | workspace-paths | `/*/*/*/*` | Full workspace path assembly | All 152 pass on Windows. Five drive-letter cases skip elsewhere. | 147 | 5 |
| CP-8 | 5v | `tests/Antiphon.Server.ReceiptScan.Tests -> bin-split-5v/` | receipt-scan | `/*/*/*/*` | Full receipt scan assembly | All cases pass without skips | 153 | 5 |
| CP-9 | 5w | `tests/Antiphon.Server.TaskProgress.Tests -> bin-split-5w/` | task-progress | `/*/*/*/*` | Full task progress assembly | All cases pass without skips | 153 | 5 |
| CP-10 | 5x | `tests/Antiphon.Server.Specialists.Tests -> bin-split-5x/` | specialists | `/*/*/*/*` | Full specialist assembly | All cases pass without skips | 168 | 5 |
| CP-11 | 5y | `tests/Antiphon.Server.Settings.Tests -> bin-split-5y/` | settings | `/*/*/*/*` | Full settings assembly | No failures. The Codex shim check may skip outside Windows or without the shim. | 158 | 5 |
| CP-12 | 5z | `tests/Antiphon.Server.Orchestrator.Tests -> bin-split-5z/` | orchestrator | `/*/*/*/*` | Full orchestrator assembly | All cases pass without skips | 152 | 5 |
| CP-13 | 5aa | `tests/Antiphon.Server.TrackerSync.Tests -> bin-split-5aa/` | tracker-sync | `/*/*/*/*` | Full tracker and workflow assembly | All cases pass without skips | 155 | 5 |

### Step 5p — Output distillation

Antiphon.Server.Distillation.Tests covers the output gate, policy, admission, deadlines, queue, requests, provisioning, service and HTTP endpoint. Its nine classes contain 67 methods and 189 cases. None of the nine test files or two shared helpers changed in the four-day history at 8d09ed6e22.

OutputDistillationHarness and InMemoryStandingSpecialistStore moved to Support for both assemblies. Delivery, apply races, dispatch and producer tests remain with their process limiters and settlement or dispatcher fixtures. Cleanup still uses the specialist deadline test helper. The new assembly shares the web bootstrap and defaults MaximumParallelTests to one during discovery. The distillation-host declaration covers the real server used by DistillationEndpointTests.

The historical case fixture has no moved entries. All 11 provisioner methods in the CARD-2082 inventory are marked STAY, outside its MOVE and SPLIT audit. The existing compiled-owner staging remains sufficient.

At the default host processor count both runs passed all 189 cases without skips. Wall times including build-slot were 47 and 37 seconds.

The 23,380 remaining cases plus 189 Distillation cases matched the 23,569 baseline entries by name and multiplicity after normalizing the C672 task GUID.

### Step 5q — Provider quotas and model availability

Antiphon.Server.Quotas.Tests owns the quota gate, subscription usage monitor, usage and refusal parsers, evidence transport, model availability and related HTTP endpoints. None of its 14 source files changed in the four-day history at 520998188f. They cover 140 methods in 15 classes. The dispatcher and refusal acceptance suites stay with their shared dispatcher setup.

The project uses Support and Support.Web, links Phase9DispatcherStore, and references SessionRunner for TranscriptSidecar. The usage parser reads the staged v0160 status panel. The quotas-host declaration covers the shared web factory. Discovery defaults MaximumParallelTests to one.

No moved class occurs in the historical case selections. The five subscription parser methods in the CARD-2082 inventory are marked STAY. The existing compiled-owner staging remains sufficient.

Both runs passed all 171 cases with zero skips at the host processor count. Wall times including build-slot were 60 and 57 seconds.

The 23,209 remaining cases plus 171 Quotas cases matched all 23,380 baseline entries by name and multiplicity after normalizing the C672 task GUID.

### Step 5r — Launch readiness and boot policies

Antiphon.Server.Boot.Tests owns launch readiness, runner absence evidence, boot stalls, prompt delivery, reply monitoring and standing boot observations. The four-day history at adca2e552f showed no edits to the nine test classes or their two private in-memory stores. StandingBootWatchPolicyTests stays with its documentation guard to preserve the compile-time reference.

The project uses Support.Core and links AbsenceCertificateShape. These unit tests run without a web host or database and use the default parallelism. No moved class occurs in the historical selections or CARD-2082 inventory, so compiled-owner staging stays unchanged.

Both runs passed 163 cases with zero skips at the host processor count. Each run took 13 seconds including build-slot.

The 23,046 remaining cases plus 163 Boot cases matched all 23,209 baseline entries by name and multiplicity after normalizing the C672 task GUID.

### Step 5s — Worktree cleanup classification and presentation

Antiphon.Server.WorktreeCleanup.Tests owns WorktreeIgnoredContentClassifierTests and WorktreeCleanupPresentationTests. The four-day history at 52ad999785 showed no edits to either file. Discovery expanded the 25 methods into 117 classifier cases and 33 presentation cases.

WorktreeCleanupFixture in Antiphon.Tests.Support shares the capture factory with WorktreeGuardedCleanupTests. The unit assembly clears the inherited PTY backend and uses default parallelism. It requires no web host or database. Neither class occurs in the historical case selections or CARD-2082 inventory.

Both whole-assembly runs passed 150 cases with zero skips at the host processor count. Test durations were 10.760 and 8.605 seconds. The build slot was held for 14 and 11 seconds respectively.

The 22,910 remaining cases plus 150 WorktreeCleanup cases matched all 23,060 baseline entries at d985d4d302 by name and multiplicity after normalizing the C672 task GUID. The retained cleanup suite passed 57 cases and skipped the empty junction case because Git listed the link on this host.

The parent and split runs reproduced the same three guard failures. Two plan guards reported pending classes in CARD-2153 and CARD-2190. Nightly parity reported extra chunk-attempt files in eight scenarios.

### Step 5t — SessionRunner held event delivery

Antiphon.Server.HeldEvents.Tests owns SessionRunnerHeldEventDeliveryTests and SessionRunnerHeldEventExitMatrixTests. The four-day history at 70144dcf07 showed no edits to either class. Discovery expanded the 13 methods into 131 delivery cases and 50 exit matrix cases.

The fixtures exercise SessionRunnerEventPump with in-process HTTP handlers and controlled time. Both harnesses stay private to their test classes. The assembly uses the shared PTY environment guard and default parallelism. It needs no web host or database. Neither class appears in the historical case selections or CARD-2082 inventory.

The PTY guard clears inherited environment state. Neither harness launches child processes, so the assembly needs no process spawn limiter. Both whole runs passed all 181 cases with no skips at the host processor count. Wall times including build-slot were 6.4 and 3.6 seconds. The retained event pump and stream readiness classes passed all 33 cases.

The 22,729 remaining cases plus 181 HeldEvents cases matched all 22,910 parent entries at 5e45a3d51c by name and multiplicity after normalizing the C672 task GUID. The parent and split reproduced the same three guard failures for CARD-2153, CARD-2190 and nightly parity.

### Step 5u — Workspace paths and directory identity

Antiphon.Server.WorkspacePaths.Tests owns working directory identity, directory browsing and matching, orchestrator workspace layout and runner working directory admission. The four-day history at f0c7952cb7 showed no edits to the five classes or the retained ProjectReadinessTests.PathIdentity.cs. The 45 methods yielded 152 cases. Five directory browsing cases require Windows drive letters. Both Windows runs at the default processor count passed all 152 cases without skips. Wall times including build-slot were 9.95 and 5.44 seconds.

WorkingDirectoryIdentityTests and ProjectReadinessTests share the Unicode corpus in WorkingDirectoryCaseData and the SQL prefilter model in CLocalePrefilterModel. Both helpers live in Antiphon.Tests.Support. OrchestratorWorkspaceLayoutTests starts Git in fixture directories and uses the assembly-local ProcessSpawnLimit. These tests require no database or web host.

No moved class occurs in the historical checkpoint case selections. The CARD-2082 inventory marks OrchestratorWorkspaceLayoutTests as STAY. Existing compiled-owner staging remains in place.

After normalizing the C672 task GUID, the 22,628 retained cases and 152 WorkspacePaths cases matched all 22,780 parent entries at 8db3a3d721 by name and multiplicity. Both revisions reported the same two plan guard failures for CARD-2531 and the same nightly parity failure for extra chunk-attempt files in eight scenarios.
Both also reported the same missing lane category for UnavailableReadinessFixture. All 83 retained ProjectReadinessTests cases passed.

### Step 5v — Land receipt scans and notification destinations

Antiphon.Server.ReceiptScan.Tests covers negative scan reuse, the session selected for receipt evidence and notification destinations that remain owed. The four days ending at origin/master 2a9b41b82f showed no edits to the three test files, the retained AgentTaskLandNotificationRecoveryTests or the receipt scan and notification service sources. Seven test methods yielded 153 cases, with 115 in LandReceiptScanCacheTests, 34 in ReceiptScanDestinationTests and four in LandNotificationDestinationUnitTests. Both whole runs at the default processor count passed all 153 cases without skips. Wall times including build-slot were 5.75 and 2.88 seconds.

LandNotificationDestinationAssertions in Support shares the in-memory store and clock assertions with AgentTaskLandNotificationRecoveryTests. The unit tests use no child processes, database or web host, so the assembly keeps default parallelism. The land-notification selector checks the new project separately. CARD-2082 keeps the original census key for C1157_RuntimeInvariantNamesTheScannedSession and checks the deferred method against the staged ReceiptScan assembly. No moved class appears in the historical case fixture or slow-test allowlist.

After normalizing the C672 task GUID, the 22,486 retained cases and 153 ReceiptScan cases matched all 22,639 entries at 024705087b by name and multiplicity. All 49 retained AgentTaskLandNotificationRecoveryTests cases passed. The compiled-owner check passed before the plan assertions. Both revisions reported the same two CARD-2676 plan failures, extra nightly chunk-attempt files in eight scenarios and the missing lane category for UnavailableReadinessFixture.

### Step 5w — Task progress and continuation policies

Antiphon.Server.TaskProgress.Tests covers the evidence used to credit progress, decide whether a task should continue and enforce stall, deadline, interruption and compaction rules. The four-day history at origin/master ade88cbf7e showed no edits to the six unit classes, their four helpers or the corresponding policy sources. The 88 methods yielded 153 cases. Both whole runs at the default processor count passed all 153 without skips. Wall times including build-slot were 5.72 and 3.03 seconds.

InMemoryGitRepository moves to Support.Core, which both checkpoint projects already reference. FakeTaskProgressGit and InMemoryTaskDeadlineStore move to Support for retained consumers. InMemoryTaskProgressStore stays with its sole consumer in TaskProgress. The Git adapter operates on an in-memory model. The tests start no child processes, database or web host and use default parallelism.

The selector follows the shared Git model and adapter to their new paths. The CARD-2082 inventory marks both task completion classes STAY. No moved class appears in the historical case selections or slow-test allowlist.

After normalizing the C672 task GUID, the 22,338 retained cases and 153 TaskProgress cases matched all 22,491 parent entries at 8c1b984d9c by name and multiplicity. Both checkpoint assemblies retained identical listings of 770 logic cases and 254 contract cases. Across the six classes using the checkpoint Git model, both revisions passed 57 cases and skipped the same Linux-only index age check on Windows.

The plan and lane guards passed on both revisions. Nightly parity reported the same extra chunk-attempt files in eight scenarios on both revisions.

### Step 5x — Check and diagnosis specialists

Antiphon.Server.Specialists.Tests covers check interpretation, diagnosis, specialist provisioning, launch policy, attempt evidence and failure decisions. The four-day history at origin/master d954d954dc showed no edits to the seven test files. Their 72 methods yielded 168 cases. Both whole runs at the default processor count passed all 168 without skips. Wall times including build-slot were 5.21 and 2.68 seconds.

The provisioners use InMemoryStandingSpecialistStore from Support and isolated temporary configuration files. They omit the optional agent control service. Launch policy tests construct launch specifications without starting a process. The assembly keeps default parallelism and needs no database or web host.

The CARD-2082 roster marks all 26 provisioner methods STAY because they check product behavior or test fixtures. They remain in the unit lane. RepositoryInvariantRosterAudit checks compiled owners only for MOVE and SPLIT. No moved class appears in the historical case selections or slow-test allowlist. The existing duration and nightly cost entries for DiagnoseProvisionerTests still match its unchanged namespace and class name.

After normalizing the C672 task GUID, the 22,195 retained cases and 168 Specialists cases matched all 22,363 parent entries at 734496e6e4 by name and multiplicity. The plan and lane guards passed on both revisions. Nightly parity reported the same extra chunk-attempt files in eight scenarios on both revisions.

### Step 5y — Server settings binding, defaults and validation

Antiphon.Server.Settings.Tests groups 12 fixtures covering settings binding, validators, the settings catalog and overrides. The four-day history at origin/master c4ab7f1b99 showed no changes to their source files. The 94 test methods yielded 158 cases. Both full runs at default parallelism passed all 158 without skips. Wall times including build-slot were 5.53 and 2.71 seconds.

After normalizing the C672 task GUID, the 22,046 retained cases and 158 Settings cases matched all 22,204 parent entries at d955441f9e by name and multiplicity. The plan, nightly and lane guards passed on both revisions. Both reported the same C1819 selector violation for CheckpointReceiptSafetyTests/C1233_FailurePaths.

MatrixDefaultComplexityBinding lives in Support because the retained MatrixDefaultComplexityRoutingTests uses the same binder. SettingsCheckout locates the shipped configuration for both checkout readers. The CARD-2082 census stages the new assembly for four deferred methods in AgentRegistrySettingsTests and C1677RetentionSettingsTests.

The fixtures build service providers without starting a host, opening a database or spawning a process. AgentRegistrySettingsTests resolves the Codex executable on PATH and can skip when the Windows shim is unavailable. Keep default parallelism.

### Step 5z — Orchestrator services and instructions

Antiphon.Server.Orchestrator.Tests covers instruction rendering, refresh and delivery, investigation detection and sweeps, service ticks, state projection, tracker cadence and workspace warnings. The 14 fixtures contain 119 test methods and yielded 152 cases (58 unit and 94 integration). Both full runs at default processor count passed all 152 without skips. Wall times including build-slot were 101.43 and 94.80 seconds. The parent Application Orchestrator* filter took 106.72 seconds for 154 cases including two retained dispatch-budget cases. Separate parent runs of the 14 moved classes took 209.14 seconds in total including repeated startup.

After normalizing the C672 task GUID, the 21,894 retained cases and 152 Orchestrator cases matched all 22,046 parent entries at 1fc5958df9 by name and multiplicity. Both revisions reported the same C1819 selector violation for CheckpointReceiptSafetyTests/C1233_FailurePaths. Both passed nightly parity on some runs and reported the same stopped-seed journal ordering difference on others.

The four-day history at origin/master daee0b8e4a showed no edits to the selected files. OrchestratorDispatchBudgetTests changed during that window and stays in Antiphon.Tests. The four CARD-2082 inventory entries are STAY and have no deferred owner obligations.

The database fixtures share PostgreSQL and default to one concurrent test at discovery. The assembly warms the bridge model for OrchestratorInstructionsRefreshTests and links Phase9DispatcherStore like the routing suite. OrchestratorWorkspaceWarningTests runs git init and uses the assembly-local ProcessSpawnLimit.

### Step 5aa — Issue tracker synchronization and workflow definitions

Antiphon.Server.TrackerSync.Tests covers tracker adapters, token resolution, bidirectional imports and pushes, sync notifications, API endpoints, workflow parsing, loading and tracker activation. The four-day history at origin/master 1fc5958df9 showed no edits to the 20 selected test files. Their 154 test methods yielded 155 cases (69 unit and 86 integration). Both full runs at default processor count passed all 155 without skips. Wall times including build-slot were 46.98 and 35.88 seconds. The same 20 classes passed on the parent in 246.68 seconds across separate invocations, including repeated startup.

After normalizing the C672 task GUID, the 21,751 retained cases and 155 TrackerSync cases matched all 21,906 parent entries at 5e57aac603 by name and multiplicity. Both revisions reported the same C1819 selector violations for C1233 and C2269. Nightly parity passed seven split runs and reproduced the parent's stopped-seed journal ordering difference on the eighth.

ExternalTrackerSyncIdentifierTests calls WorktreeManager.ValidateCardId. Antiphon.Server.GitOperations grants the split assembly internal access for this validation.

The database and web fixtures default to one concurrent test at discovery. CardServiceTrackerPushTests uses the bridge harness. CardTrackerPushApiTests and TrackerSyncEndpointTests use web application factories. The assembly warms the bridge model and runs the production runner guard before database initialization.

Support owns TrackedBoardFixture for the tracker sync, card verification and worktree caller tests, FakeBidirectionalTracker for tracker and published-card completion tests, and ListLogger for tracker and retained logging assertions. The two in-memory tracker and board workflow store files move with their consumers. WorkflowDefinitionLoaderTests stays in the ordinary lane under CARD-2082.

### Step 5ab — API error retries and capacity recovery

Antiphon.Server.CapacityRecovery.Tests covers API error classification and retry scheduling, wait registration and persistence, grant liveness, delivery, refusal, obsolete queue cleanup and orphan sweeps. The four-day history at origin/master 092e9465c2 showed no changes to the 14 test files or their shared helper. The 127 test methods yielded 184 cases (35 unit and 149 integration). Two full runs with the default processor count passed all 184 without skips in 107.58 and 98.13 seconds including build-slot overhead. The same classes passed on origin/master 838c22611b in 293.84 seconds across 14 separate invocations including repeated startup.

After normalizing the generated task GUID in C672, the 21,579 retained cases and 184 CapacityRecovery cases matched all 21,763 parent entries by name and multiplicity. The split compiled against the scoped HostLoad store from CARD-1729.

Ten classes use TestDbFixture. The discovery hook defaults to one concurrent test and the assembly warms the bridge model. The refusal tests use temporary directories and the Support worktree graph. No direct child process launches were found.

CapacityRecoveryTestSupport moves to Antiphon.Tests.Support for both assemblies. Admission, lock ordering, task recovery, supervision, transcript, standing restart and rerouting tests remain in Antiphon.Tests. The split keeps the two slow-test allowances with their classes.

### Step 5ac — Data retention and expiry

Antiphon.Server.DataRetention.Tests covers retention policy and pruning, audit archiving, queued message and land note expiry, outbound delivery evidence and log retention. The four-day history at origin/master 88f6619bff showed no changes to the eight selected test files. Their 102 test methods yielded 151 cases (32 unit and 119 integration). Both full runs at default processor count passed all 151 without skips in 77.57 and 67.58 seconds including build-slot overhead. The same classes passed on the parent in 159.93 seconds across eight invocations including repeated startup.

After normalizing the generated task GUID in C672, the 21,429 retained cases and 151 DataRetention cases matched all 21,580 parent entries at cda98a518a by name and multiplicity.

The discovery hook defaults to one concurrent test for the PostgreSQL and web fixtures. The assembly warms the bridge model. LandReceiptFixture and BridgeQueueHarness already compile through Support. LandNotificationTestServices moves to Support for both projects. LogRetentionTests reads DaemonSupervisorOptions through a project reference to Antiphon.Nightly. No direct process launches were found.

The CARD-2082 roster keeps the historical keys for the eleven deferred LogRetentionTests methods. The checkout census stages the new assembly as their ordinary owner. The land notification selector expects the queue expiry and data retention classes in their own project.

### Step 5ad — Outbound channel delivery and conversion

Antiphon.Server.OutboundDelivery.Tests covers outbound capture, policy, discovery, deadlines, materialization, retries, failure recording, metadata repair and conversion manifests. The four-day history at origin/master abbcc76204 showed no edits to the 21 selected test files or ChannelOutboundPumpTestFactory. The 20 classes contain 116 test methods and yielded 178 cases (49 unit and 129 integration). Two full runs at default processor count took 101.38 and 97.07 seconds including build-slot overhead. Each passed 177 cases with zero failures. The linked_file case skipped on both revisions because Windows denied file symlink creation. The parent took 357.29 seconds across 20 separate class invocations including repeated startup.

After normalizing the generated task GUID in C672, all 21,263 retained cases plus 178 OutboundDelivery cases matched the 21,441 parent entries at ba296189a7 by name and multiplicity.

The discovery hook defaults to one concurrent test for PostgreSQL and web fixtures. The conversion manifest junction fallback invokes cmd.exe on Windows. It and the deadline tests use the assembly-local process limiter. ChannelOutboundDeadlineTests includes its matrix partial. ChannelOutboundGateTests.cs stays with ChannelOutboundDeliveryTests in the original project.

ChannelOutboundPumpTestFactory moves to Support for both test assemblies. Antiphon.ChannelOutbound.Probe still compiles the same source by link. The probe built successfully against the relocated factory. Nine retained pump consumers passed 512 cases and two additional channel classes passed 46 cases. The new project links the fake runner client and Phase9DispatcherStore and carries the durability schema slow-test allowance.

### Step 5ae — Session context usage, compaction and delegate checks

Antiphon.Server.ContextCompaction.Tests covers session context accounting, compaction sweeps, delegate check probes, receipts, restart and recovery. The four-day history at origin/master 0732632d29 showed no edits to the 20 selected files. Their 178 test methods yielded 195 cases (73 unit and 122 integration). Two full runs at default processor count passed all 195 without skips in 65.26 and 59.34 seconds including build-slot overhead. The same classes passed on origin/master 005f73ef3a in 286 seconds across 20 separate class invocations including repeated startup.

After normalizing the generated task GUID in C672, all 21,069 retained cases plus 195 ContextCompaction cases matched the 21,264 parent entries at 005f73ef3a by name and multiplicity. After the rebase onto 3af9eafd5d the retained listing gained only the two cases master added.

The discovery hook defaults to one concurrent test because the bridge, sweep, probe and agent fixtures write to one shared PostgreSQL schema under different NotInParallel keys. The assembly warms the bridge model. DelegateCheckProbeTests starts Git and uses the assembly-local ProcessSpawnLimit. Process sampling during the full runs saw Git as the only child process. Both assemblies link the same fake session runner client. CheckCompactionCrashTests stays with its worker and SessionContextUsagePersistenceTests stays with SessionStateTestFixture.

The CARD-2082 deferred fact-load case follows CheckCompactionFactEquivalenceTests into the new assembly. The original project stages it for checkpoint class selection. The CARD-0822 compaction and endpoint row now builds Antiphon.Server.ApiSettings.Tests for its endpoint class. Its companion and the CARD-1259 companion require the seven cases CompactionRecoveryTests has.

### Step 5af — Cards and boards

Antiphon.Server.Cards.Tests covers board services and archive, card aliases, comments, corrections, diagnosis, identifiers, lifecycle, list pagination, search, ranking, relationships, reordering and threads. The four-day history at origin/master 29d5afd4cd showed no edits to the 28 selected test files or CardReadApiFixture. Their 218 test methods yielded 235 cases (39 unit and 196 integration). Two full runs at default processor count passed all 235 without skips in 70.68 and 69.85 seconds including build-slot overhead. The same classes passed on origin/master 49922174f7 in 535 seconds across 28 separate class invocations including repeated startup.

After normalizing the generated task GUID in C672, all 20,836 retained cases plus 235 Cards cases matched the 21,071 parent entries at 49922174f7 by name and multiplicity.

The discovery hook defaults to one concurrent test because the board, correction, diagnosis and web fixtures write to one shared PostgreSQL server under different NotInParallel keys. No bridge harness is used, so the assembly does not warm the bridge model. No moved class starts a process directly, but process polling and git tracing counted 13 git starts in each run through the server's own services: twelve from CardIdentifierResolutionTests and one from CardCorrectionIntegrationTests. Both classes carry the assembly-local ProcessSpawnLimit and the assembly hook checks for it. The plan catalog and board spawn cases start no process.

CardReadApiFixture moves to Support.Web because the retained C2667ReviewPublicationTests shares it with the list and search classes. InMemorySpecialistTaskStore moves from SpecialistTaskRunnerDecisionTests to Support because CardDiagnosisDecisionTests uses it. CardEstimateTests and CardPrivateNotesApiTests stay with CardFileSyncEndpointWebAppFactory. CardThreadServiceTests stays because its ScratchGitRepo starts git without a process limiter. CardWorkflowRunFactoryTests stays with C1281ProducerPackFixture. Card file, worktree, task settlement and grill classes also stay.

The four CARD-2082 roster entries are STAY and have no deferred owner obligations. The CARD-0100 renderer rows now build Antiphon.Server.Core.Tests, which owns CardTaskFileRendererTests. The CARD-1610 CP-53 floor is the 43 cases its remaining classes have in Antiphon.Tests.

### Step 5ag — Notifications, incidents and schedules

Antiphon.Server.Notifications.Tests covers alert persistence, away digests, blocked seat, blocked task, decision card and incident page notifiers, watchdog state, sign-in and transcript binding incidents, and schedule policy, recurrence, sweeps, event triggers and endpoints. The four-day history at origin/master eaa2fd9fee showed no edits to the 27 selected test files or the two in-memory stores. Their 154 test methods yielded 154 cases (67 unit and 87 integration). Two full runs at default processor count passed all 154 without skips in 76.63 and 63.64 seconds including build-slot overhead. The same classes passed on origin/master 808232b41a in 377 seconds across 27 separate class invocations including repeated startup.

After normalizing the generated task GUID in C672, all 20,730 retained cases plus 154 Notifications cases matched the 20,884 parent entries at 808232b41a by name and multiplicity.

The discovery hook defaults to one concurrent test because the notifier, schedule and bridge fixtures write to one shared PostgreSQL server under different NotInParallel keys. The assembly warms the bridge model for TranscriptBindingIncidentTests. No moved class starts a process directly, and process polling with git tracing over two full runs recorded no child process. The schedule fixtures stub card actions, the endpoint cases only preview card schedules and queue one prompt, and no case creates a task.

InMemoryProviderSignInIncidentStore and InMemoryTranscriptBindingIncidentStore move with their only consumers. AwayDigestNotifierTests and AlertRoutingTests changed during the window and stay. ScheduleCardActionTests stays with DelegateScriptRunner. The runner alarm classes stay because RunnerAlarmFakes changed during the window and RunnerStateAlarmExclusionTests shares it. ScheduledReviewRunsUnitTests stays with the review area.

The CARD-2082 roster names none of the moved classes. The CARD-1219 phone-home rows now build Antiphon.Server.PhoneHome.Tests, which owns their classes, and the binding incident row selects both TranscriptBindingIncidentTests and TranscriptBindingIncidentServiceUnitTests, which hold its original 15 cases. The floors lowered by this split are the real case counts of their filters, without platform-gated cases. Seven companion rows restore 99 CARD-1610 cases in CP-53, CP-63 and CP-65 whose classes left Antiphon.Tests in earlier splits.

### Step 5ah — Agent instructions and role policy

Antiphon.Server.AgentInstructions.Tests covers pinned instructions, pin paths and snapshots, presets, the reply style endpoint, policy refresh, deliverable bundles, role policy reads, refusals and tool bundles, provider contracts, model level binding, agent name pins and slash command parsing and catalogs. The four-day history at origin/master 49922174f7 showed no edits to the 23 selected test files or the three moved helpers. Two of the test files gain only the process limiter. Their 183 test methods yielded 231 cases (128 unit and 103 integration). Two full runs at default processor count passed all 231 without skips in 71.81 and 67.38 seconds including build-slot overhead. The same classes passed on origin/master 826028d22a in 356 seconds across 23 separate class invocations including repeated startup.

After normalizing the generated task GUID in C672, all 20,517 retained cases plus 231 AgentInstructions cases matched the 20,748 parent entries at 826028d22a by name and multiplicity.

The discovery hook defaults to one concurrent test because the pin, policy refresh and web fixtures write to one shared PostgreSQL server under different NotInParallel keys. The assembly warms the bridge model for PolicyRefreshServiceTests. DeliverableBundleServiceTests starts Git itself. AgentNamePinTests and RolePolicyInvalidValuesCreateTests start it when they create tasks, because DelegationWorkspaceResolver runs git rev-parse for the working directory. All three carry the assembly-local ProcessSpawnLimit and the assembly hook checks for it. Git tracing counted 73 git starts in each full run: 58, 4 and 11 from those classes in that order, and none from any other. The bridge harness registers no service that starts a process on the policy refresh path.

SeededWorkflowTemplates moves to Support because the retained agent service and project setup tests use it. InMemoryAgentPinnedInstructionStore moves with its only consumer. Its SequentialTrackedRows helper moves to Support because the retained InMemoryExpectationLedgerStore uses it too. AgentReplyStyleTests stays because five of its methods are CARD-2082 deferred owners. Moving it would make Antiphon.Tests build and stage this assembly. InstructionBundleTests changed during the window and stays with InstructionFragmentTests, AgentBundleAttachmentTests and the other C1213Expected consumers. SlashCommandMenuReconciliationTests stays with the process limiter census and RolePolicyToolBundleDispatchTests stays with PreDispatchFailureDeliveryTests.

The other CARD-2082 entries are STAY and have no deferred owner obligations. The CARD-2495 and CARD-0167 rows whose build had already moved now name the projects that own their classes. The floors lowered by this split are the real case counts of their filters, without platform-gated cases. Where a lowered row also named classes that left the project in earlier splits, companion rows or added classes restore them, so CARD-0822 CP-2, CARD-0262 CP-1 and CP-19, CARD-0167 CP-8 and CARD-1610 CP-52, CP-62 and CP-64 select at least their original counts again. CARD-0262 CP-6, CP-14 and CP-17 stay below their rosters because AgentPinMixedOsTransportTests, AgentPinPolicyTests, AgentPinLaunchIntegrationTests and AgentPinLocationTests were planned and never written. The CARD-2137 rows drop DeliverableBundleServiceTests because commit 728fdc3b08 deleted its C2137 cases along with the VerificationRoundDeliveryTests ones and one probe case. Their remaining cases now live in CardTaskFilePostgresTests and in Antiphon.Server.Git.Tests, and the rows select both. The CARD-1729 CP-4 row now builds Antiphon.Server.Core.Tests, which owns its other two classes.

### Step 5ai — Workflows and pipelines

Antiphon.Server.Workflows.Tests covers the workflow engine, stage cascades, workflow costs, pipeline definitions and resolution, stage outcomes and the seeded templates, pipelines and model routings. The four-day history at origin/master 808232b41a showed no edits to the 13 selected test files or the three moved helpers. Their 46 test methods yielded 63 cases (35 unit and 28 integration). Two full runs at default processor count passed all 63 without skips in 45.41 and 38.90 seconds including build-slot overhead. The same classes passed on origin/master 826028d22a in 148 seconds across 13 separate class invocations including repeated startup.

After normalizing the generated task GUID in C672, all 20,454 retained cases plus 63 Workflows cases matched the 20,517 entries left by step 5ah by name and multiplicity.

The discovery hook defaults to one concurrent test because the workflow, pipeline and web fixtures write to one shared PostgreSQL server. No bridge harness is used, so the assembly does not warm the bridge model. The engine and cascade cases use MockGitService. No moved class starts a process: polling and git tracing over two full runs recorded no child process. The project pointer route checks card file warnings with git only when the project has a local repository, and the seeded project has none.

InMemoryPipelineDefinitionStore and InMemoryWorkflowEngineStore move with their only consumers. MockGitService moves to Support because the card review and slot checkout tests use it.

The slice is smaller than usual so that the project keeps one subject. Projects form the next area: readiness, setup, deletion, cascades and worker defaults hold about 200 cases, but ProjectReadinessTests.PathIdentity.cs changed in step 5u during the window. CardWorkflowRunFactoryTests stays with C1281ProducerPackFixture. Card reviews, run attempt retries and stalls, Kanban persistence, home tasks, plan catalog, feature status, diagnostics, health and folder browsing do not fit this project.

The CARD-2082 roster names none of the moved classes. The floors lowered by this split are the real case counts of their filters. The CARD-1043 CP-1 row and the CARD-1281 CP-2 and CP-13 rows also select StageOutcomeSummaryUnitTests, where commit 99c0f07b98 moved four of the five summary cases.

### Seam step 1 — Shared helpers and the repository root question

The agent task classes cannot move while they share helpers inside Antiphon.Tests. ScratchGitRepo moves to Antiphon.Tests.Support.Core, beside the GitTreeTemplate it copies from. Phase9DispatcherStore and RecordingGitWorkspaceService move to Antiphon.Tests.Support, the only support library that references the server and can see the internals of Antiphon.Server.Git. Nothing in the three files changes.

Ten projects drop their link because they already reference the support library. Two keep a link to the new path: Antiphon.GitInProcess.Tests references no support library and Antiphon.ChannelOutbound.Probe takes only the server. LinkedTestHelperClosureTests now indexes Antiphon.Tests.Support.Core as well, so the first of those links stays checked.

DelegationWorkspaceResolver starts git to ask which checkout a directory is in. Its internal constructor already takes that one question as a delegate and nothing used it, so it is the seam and no production line changes. IGitWorkspace.GetRepoToplevelAsync looks the same but reads through libgit2, a process gate, another timeout and a configured executable, and IGitRepository has no such question. FakeRepoToplevel in Support answers the delegate from the shared InMemoryGitRepository, which gains the toplevel rule. RepoToplevelFidelityTests asks the production resolver and the fake about the same real directories. Without the seam each agent task fixture would again need a real repository and a git start per create.

Ten classes use the fake: AgentTaskAgentKindTests, AgentTaskAutoTitleTests, AgentTaskCallerResolutionTests, AgentTaskCardBindingTests, AgentTaskCheckInterpreterTests, AgentTaskCheckScheduleTests, AgentTaskConcurrencyLimitTests, AgentTaskInternalDecisionLifecycleTests, AgentTaskProjectScopeTests and AgentTaskServiceIntegrationTests. The last keeps three tests on git: the refusal of a worktree outside a repository, the default worktree of an orchestrator and the merge target of a child in its parent's repository. AgentTaskProjectScopeTests loses its git limiter because it now starts no process.

AgentTaskScopeOverlapCreateTests stays on git because its lease key depends on how git spells the root. AgentTaskWorktreeBaseCreateTests, AgentTaskDispatchBaseGuardTests and AgentTaskReplyIntegrationTests stay because they read real refs, worktrees and commits. The other agent task classes that register the resolver never ask it.

### Seam step 2 — The landing harness and the crash workers

LandingSafetyHarness could not leave Antiphon.Tests because its retirement worker method called WorktreeRetirementCrashWorker. That class leads to the TestWorkerModes registry, every crash worker and the compiled probe model, so the harness needed 30 more files from the project. The method body moves into WorktreeRetirementCrashWorker, its only caller, and the harness gains AttachWorker, which opens the parent's fixture with the model the worker loaded. The harness now needs three files.

A crash worker is the test assembly itself, started again with a marker variable. CrashWorkerProcess starts the assembly it is compiled into, and the assembly hook, the startup hook and the discovery hook of that assembly read the marker. The registry, the workers and CrashWorkerProcess therefore stay in Antiphon.Tests. AgentTaskLandCheckpointWorkerTests and PostLandMutationDeliveryTests found their child through the assembly of LandingSafetyHarness. They now use the class of the worker they start, because the harness assembly is a library.

LandingSafetyHarness, LandingProtocolHarness and ControlledLandingGit move to Antiphon.Tests.Support. LandingGitFixture, LandingFixtureGitInProcess and LandingEvidence are compiled there too and no longer in Antiphon.Tests, but the files stay in place because RunnerTempSweep names the path of LandingGitFixture as the producer of a temp family. Antiphon.GitInProcess.Tests and Antiphon.Server.Git.Tests keep their links because neither references this library. Antiphon.GitInProcess lets the library see its internals, as LandingGitFixture asks whether in-process reads are on.

The cached git template of LandingGitFixture is keyed by the build of the assembly that holds the fixture. LandNonCodeSkipTests adds its own assembly to the key of its graph template, because its seeding code no longer shares that assembly.

By the text trace 27 of the 65 AgentTaskLand classes, about 507 of 1,449 cases, need nothing more from Antiphon.Tests, against 12 classes and 199 cases before. The rest mostly wait for small helpers: LandMonitorTestServices, GitSubcommand, LandHalfResetFixture, RecordingLogger, Card0452LandingCases, LandObservation, LandOutcomeDeliveryHarness and TwoOwnerLandingWorld. AgentTaskLandRecoveryTests, AgentTaskLandCheckpointWorkerTests and AgentTaskLandNotificationRecoveryTests start crash workers and stay with the registry. The harness starts git, so a class that moves keeps its process limiter.

### Seam step 3 — The small landing helpers

After step 2 most landing classes waited for a few small helpers. LandMonitorTestServices, GitSubcommand, LandHalfResetFixture, Card0452LandingCases, LandObservation, LandOutcomeDeliveryHarness, LandReceiptScanHarness and TwoOwnerLandingWorld move to Antiphon.Tests.Support. ReceiptScanRecognizer moves with LandReceiptScanHarness, the only extra file. RecordingLogger and GitIndexModes need no server type, so they move to Antiphon.Tests.Support.Core. Nothing in the files changes.

Six links go away because those projects already reference a support library: RecordingLogger in the AgentTui, PhoneHome, ReviewWeb, Server.Git and Tui test projects and GitIndexModes in Antiphon.Tests.Scripts. Antiphon.Server.Git.Tests keeps one link, to GitSubcommand at its new path, because that helper reads a server type and the project does not reference Antiphon.Tests.Support.

No moved file or caller finds a child process or a cached template through the assembly of a moved type. By the text trace 49 of the 65 AgentTaskLand classes, about 1,041 of 1,449 cases, need nothing more from Antiphon.Tests. A later split must also follow the reverse direction. AgentTaskWorktreeContinuityTests calls helpers of AgentTaskLandStageOutcomeTests, and LandingAdmissionControlTests and LandingRemovalControlTests run cases of the admission and removal classes.

### Step 5aj — Land notifications, receipts and the land queue

Antiphon.Server.LandDelivery.Tests covers land notifications and their persistence, parking, reconciliation and rescan, receipts and the receipt scan watermark, the land queue, its ageing and sweep, holds and yields to a dispatch, land monitoring, and approval and landing persistence. The four-day history at origin/master 826028d22a showed no edits to the 22 selected test files or the moved helper. The 20 classes had 259 cases (18 unit and 241 integration) at their last discovery.

The discovery hook defaults to one concurrent test because the landing and bridge fixtures write to one shared PostgreSQL server under different NotInParallel keys. The assembly warms the bridge model. By source trace four classes start real git through LandingSafetyHarness: AgentTaskLandHoldVisibilityTests, AgentTaskLandDispatchYieldTests, AgentTaskLandHeldNotificationTests and AgentTaskLandNotificationPersistenceTests. The park, reconcile load and rescan classes carry the strict limiter too, although the trace found no process. All seven keep their limiter and the assembly hook checks each one. AgentTaskLandHoldVisibilityTests leaves the list in ProcessSpawnLimitTests for that reason. The two Slow classes move with their slow-tests-allowlist entries.

InMemoryAgentTaskLandMonitorStore moves with its only consumer. AgentTaskLandStageOutcomeTests stays because AgentTaskWorktreeContinuityTests calls its helpers. AgentTaskLandingStateTests, AgentTaskLandRequestTests and AgentTaskLandApprovalRequestTests changed during the window and stay.

Seven of the eight fixed land classes of the Merge subset move here. The selector derives its rows from the project of each class, so its output changes without a code change. The two land rows now build this project, and AgentTaskLandNotificationRecoveryTests, the one left in Antiphon.Tests, joins the ordinary fixed row. The floors in docs/orchestration-loop.md follow: 83, 32 and 55 instead of 31, 32 and 104. The first is the real count, 34 cases of the other three classes and 49 of the recovery class; none of them is limited to a platform.

The CARD-2082 entries for these classes are STAY and have no deferred owner obligations. Plan rows follow the moved cases, and a lowered floor is the real case count of its filter without platform-gated cases. CARD-0701 CP-12 and the three lease waiter rows also regain classes that left the project in earlier splits. Two floors drop by one because commit 1c645ba190 deleted a migration case of AgentTaskLandHeldNotificationTests and one of AgentTaskLandNotificationPersistenceTests. Verify discovery parity, checkpoint imports, guard results and two full runs after the seam steps land.

### Step 5ak — Land admission, identity, races and approval recovery

Antiphon.Server.LandProtocol.Tests covers land admission against dispatch, settlement and lease holders, source and target identity, the boundary and preparation fences, target races, index locks, source freshness and persistence, approval recovery, failure diagnostics and the land verifier. The four-day history at origin/master 1dff7854c3 showed no edits to the 17 selected files, and none has edits after the seam steps. The 17 classes had 433 cases (2 unit and 431 integration) at their last discovery.

AgentTaskLandBoundaryControlledTests stays because it changed during the window, and LandingSourceBoundaryControlTests stays with it because it runs its cases. LandingProtocolHarnessTests also stays. Its coverage check reads the source of the six boundary, admission and concurrency classes, so it now looks in both projects.

The discovery hook defaults to four concurrent tests, not one. Every test owns its schema and its temporary repositories, no class carries a NotInParallel key, four is the widest limiter in the group, and the row timeouts of AgentTaskLandSourcePersistenceTests were measured at a width of four. The assembly does not warm the bridge model because no class uses it. The hook checks the strict limiter on three classes, the git limiter on eight and the load limiter on one, and checks that LandingAdmissionControlTests has none. Those classes leave the lists in ProcessSpawnLimitTests. LoadTimeoutParallelLimit.cs is linked, and the five Slow classes move with their slow-tests-allowlist entries. The recursive delete entry of AgentTaskLandSourceFreshnessTests in TestFixtureCleanupGuardTests follows the file.

The project joins the friend list of Antiphon.Server.GitOperations as well, because AgentTaskLandTargetRaceTests calls the internal LandingGit.PathsEqual.

AgentTaskLandVerifierTests and two cases of AgentTaskLandSourceFreshnessTests also run dotnet, so they need the SDK and the TUnit package on the host. No class of the Merge fixed subset moves, and no impact table changes.

The CARD-2082 entries for these classes are STAY and have no deferred owner obligations. Plan rows follow the moved cases, and a lowered floor is the real case count of its filter without platform-gated cases. CARD-0688 CP-7 and CARD-0711 CP-3 also regain classes that left the project in earlier splits. Verify discovery parity, checkpoint imports, guard results and two full runs, one of them at the default of four.

### After step 5ak — Fewer real-git cases in the land projects

A land case that uses git only as setup does not need a git process when another real-git test covers the same behaviour. This step switches ten cases and moves nine. Case totals stay the same: 433 in Antiphon.Server.LandProtocol.Tests and 259 in Antiphon.Server.LandDelivery.Tests.

In AgentTaskLandApprovalRecoveryTests, C488_NotificationFailureCannotUndoPublication, which C488_PublicationReconciliationMatrix also runs, now uses the controlled git with the same assertions. The class drops the git limiter; only C494_GuardsAreScopedToTheirOwnOperation keeps it, because its two cases build two real repositories (TwoOwnerLandingWorld). AgentTaskLandPersistenceFailureTests.C448_V23_NotificationFailureCannotReplaceConfirmedPublication keeps that behaviour on real git.

AgentTaskLandSourceFreshnessRealGitTests takes the nine source freshness cases that start git and keeps the strict limiter. Two of them also run the real verifier. The other 50 cases stay in AgentTaskLandSourceFreshnessTests without a limiter. Method names do not change, and plan rows that select the moved cases name both classes.

LandingProtocolHarness passes the lease waiters to the land service, as LandingSafetyHarness does. In AgentTaskLandDispatchYieldTests the waiting dispatch, the waiting settlement and the exhausted budget use the controlled git. The interrupted retry in the same class repeats the dispatch hold and the exhausted budget on real git, and RunnerSyncLeaseFairnessTests holds a land for a real settlement sync. The other seven cases stay because no other real test covers them.

In AgentTaskLandNotificationPersistenceTests the two rollback cases and three of the four C467_V05 outcome rows use the controlled git: landed, refused and residue. AgentTaskLandPersistenceFailureTests.C467_V06_AtomicSettlementFaultMatrix covers the rollbacks and those three outcomes on real git. The already-present row stays on real git, because otherwise only AgentTaskLandDeliveryE2ETests would cover that outcome there. C467_V07 stays because it is the only concurrent settlement test, and C498 stays because its fault hooks a remote read that the model does not issue at that point. The class keeps its limiter.

The 31 real rows that CARD-0475 kept beside their controlled copies do not change.

### Step 5al — Land cleanup, removal, remote source retention and half-reset recovery

Antiphon.Server.LandCleanup.Tests covers the publication checkpoints and their recovery, guarded cleanup and worktree removal, the rule that no refusal deletes the remote source, recovery of a half-reset source checkout, corrupted worktree registrations and adoption races. The four-day history at origin/master c1ed585e62 showed no edits to the 14 selected files. The 14 classes had 338 cases, all integration, at their last discovery. Ten run on Windows only: the four half-reset cases, the four registration cases with a spaced path and the two file handle cases.

LandingRemovalControlTests moves with AgentTaskLandCleanupSafetyTests and AgentTaskLandRemovalMatrixTests because it runs their cases. AgentTaskLandRefusedRetryTests changed recently and stays. AgentTaskLandCheckpointWorkerTests stays because its worker is a copy of its own test assembly. ProcessSpawnLimitTests found that class through the assembly of AgentTaskLandCheckpointMatrixTests. It now names it directly, and the new assembly hook checks that the worker-death cases stay out of the matrix.

The discovery hook defaults to four concurrent tests. Every test owns its schema and its temporary repositories, no class carries a NotInParallel key, and four is the widest limiter in the group. The hook checks the strict limiter on four classes and the git limiter on ten. The seven Slow classes move with their slow-tests-allowlist entries. AgentTaskLandRemoteSourceRetentionDTests runs one real dotnet build in V34, so the host needs the SDK and the TUnit package, and starts pwsh for one second in V28. These are the only child processes other than git.

The project joins the friend list of Antiphon.Server.GitOperations as well, because the classes call LandingGit.PathsEqual, LandingGit.ParseRegistrations, WorktreeSetAside and RepositoryChildJournal, which are internal there.

One whole run at the default of four took 23 minutes on the development laptop. Eleven classes had 6,374 recorded seconds, most of them from October. They measured 3,091 test seconds in that run, and their cost rows now hold the measured values. AgentTaskLandCheckpointMatrixTests and AgentTaskLandPersistenceFailureTests keep their rows because C1404_Group10MeasuredBudget pins them as its evidence, and LandingRemovalControlTests keeps its October row. With the new rows C1410_MeasuredCostGroups packs its frozen listing into 147 launches instead of 149, and the core-golden plan is recorded again.

No class of the Merge fixed subset and no impact table entry moves. The checkpoint tool redirects the ordinary plan rows, so only the CARD-0883 rows are retargeted: that plan asks for strict source evidence, which refuses a redirect. The CARD-2082 entries for these classes are STAY and have no deferred owner obligations. Verify discovery parity, guard results and two full runs, one of them at the default of four.

### After step 5al — Delete the repeated land control classes

LandingRemovalControlTests, LandingAdmissionControlTests and LandingSourceBoundaryControlTests only called cases of other classes. CARD-0448 added them so that a mutation control could select one case. [Testing and build](../../testing-and-build.md) now selects a parameterized method by its prefix and reads the single rows in the TRX, so the classes have no use of their own. Each of their 106 cases runs the body of one original case with the same arguments and the same harness. The original classes have no setup or teardown hooks that a direct call would skip. LandingAdmissionControlTests also repeated six of its own cases, so its 42 cases map to 36 originals.

| Class | Deleted cases | Project | Cases before | Cases after |
|---|---:|---|---:|---:|
| LandingRemovalControlTests | 34 | Antiphon.Server.LandCleanup.Tests | 338 | 304 |
| LandingAdmissionControlTests | 42 | Antiphon.Server.LandProtocol.Tests | 433 | 391 |
| LandingSourceBoundaryControlTests | 30 | Antiphon.Tests | — | 30 fewer |

Braces mean every combination of the listed arguments.

| Deleted method | Cases | Original method | Original arguments |
|---|---:|---|---|
| LandingRemovalControlTests.C448_V27_RemoteChangedBeforeRetry | 3 | AgentTaskLandCleanupSafetyTests.C448_V18_CleanupRetryPreservesChangedWork | `{"remote-rewrite", "remote-delete", "remote-error"}` |
| LandingRemovalControlTests.C448_V20_RemoveError | 1 | AgentTaskLandRemovalMatrixTests.C448_V20_LastRemovalBoundaryPreservesEveryRemainingComponent | `"remove-error"` |
| LandingRemovalControlTests.C448_V20_RemoveTimeout | 1 | AgentTaskLandRemovalMatrixTests.C448_V20_LastRemovalBoundaryPreservesEveryRemainingComponent | `"remove-timeout"` |
| LandingRemovalControlTests.C448_V20_WindowsFileHandle | 1 | AgentTaskLandRemovalMatrixTests.C448_V20_LastRemovalBoundaryPreservesEveryRemainingComponent | `"windows-file-handle"` |
| LandingRemovalControlTests.C448_V20_BranchMoved | 1 | AgentTaskLandRemovalMatrixTests.C448_V20_LastRemovalBoundaryPreservesEveryRemainingComponent | `"branch-moved"` |
| LandingRemovalControlTests.C448_V20_NewCheckout | 1 | AgentTaskLandRemovalMatrixTests.C448_V20_LastRemovalBoundaryPreservesEveryRemainingComponent | `"new-checkout"` |
| LandingRemovalControlTests.C448_V20_RegistrationError | 1 | AgentTaskLandRemovalMatrixTests.C448_V20_LastRemovalBoundaryPreservesEveryRemainingComponent | `"registration-error"` |
| LandingRemovalControlTests.C448_V18_UnregisteredResidue | 1 | AgentTaskLandCleanupSafetyTests.C448_V18_CleanupRetryPreservesChangedWork | `"unregistered"` |
| LandingRemovalControlTests.C448_V18_FirstIgnoredContentGuard | 3 | AgentTaskLandRemovalMatrixTests.C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries | `1, {".antiphon/report.md", ".claude/settings.json", "bin-private/settings.local.json"}` |
| LandingRemovalControlTests.C448_V18_FinalIgnoredContentGuard | 3 | AgentTaskLandRemovalMatrixTests.C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries | `2, {".antiphon/report.md", ".claude/settings.json", "bin-private/settings.local.json"}` |
| LandingRemovalControlTests.C448_V36_Authority_* | 18 | AgentTaskLandRemovalMatrixTests.C448_V36_DirectRemovalRequiresEveryAuthorityCoordinate | `{"valid", "task", "repository", "path", "git-directory", "source-ref", "source-sha", "target-sha", "target-ref", "forged-lease", "missing-lease", "disposed-lease", "cleanup-intent", "schema", "destination", "operation-namespace", "inactive", "unconfirmed"}` |
| LandingAdmissionControlTests.C448_V14_AdmittedModes | 4 | AgentTaskLandConcurrencyControlledTests.C448_V14_EveryModeHonoursWriterAndLeaseHolds | `"lease", {"Fresh", "AlreadyPresent", "ResumePublication", "CleanupRetry"}` |
| LandingAdmissionControlTests.C448_V14_AlreadyPresentAttempt | 3 | AgentTaskLandConcurrencyControlledTests.C448_V14_EveryModeHonoursWriterAndLeaseHolds | `{"lease", "shared", "follow-up"}, "AlreadyPresent"` |
| LandingAdmissionControlTests.C448_V14_CleanupRetryAttempt | 3 | AgentTaskLandConcurrencyControlledTests.C448_V14_EveryModeHonoursWriterAndLeaseHolds | `{"lease", "shared", "follow-up"}, "CleanupRetry"` |
| LandingAdmissionControlTests.C448_V14_ClaimHoldAttempts | 8 | AgentTaskLandConcurrencyControlledTests.C448_V14_EveryModeHonoursWriterAndLeaseHolds | `{"shared", "follow-up"}, {"Fresh", "AlreadyPresent", "ResumePublication", "CleanupRetry"}` |
| LandingAdmissionControlTests.C448_V14_shared_land_first | 4 | AgentTaskLandAdmissionControlledTests.C448_V14_DispatchAdmissionAndEveryLandModeExcludeEachOther | `"shared", {"Fresh", "AlreadyPresent", "ResumePublication", "CleanupRetry"}, "land-first"` |
| LandingAdmissionControlTests.C448_V14_shared_dispatch_first | 4 | AgentTaskLandAdmissionControlledTests.C448_V14_DispatchAdmissionAndEveryLandModeExcludeEachOther | `"shared", {"Fresh", "AlreadyPresent", "ResumePublication", "CleanupRetry"}, "dispatch-first"` |
| LandingAdmissionControlTests.C448_V14_shared_dispatch_before_acquire | 4 | AgentTaskLandAdmissionControlledTests.C448_V14_DispatchAdmissionAndEveryLandModeExcludeEachOther | `"shared", {"Fresh", "AlreadyPresent", "ResumePublication", "CleanupRetry"}, "dispatch-before-acquire"` |
| LandingAdmissionControlTests.C448_V14_follow_up_land_first | 4 | AgentTaskLandAdmissionControlledTests.C448_V14_DispatchAdmissionAndEveryLandModeExcludeEachOther | `"follow-up", {"Fresh", "AlreadyPresent", "ResumePublication", "CleanupRetry"}, "land-first"` |
| LandingAdmissionControlTests.C448_V14_follow_up_dispatch_first | 4 | AgentTaskLandAdmissionControlledTests.C448_V14_DispatchAdmissionAndEveryLandModeExcludeEachOther | `"follow-up", {"Fresh", "AlreadyPresent", "ResumePublication", "CleanupRetry"}, "dispatch-first"` |
| LandingAdmissionControlTests.C448_V14_follow_up_dispatch_before_acquire | 4 | AgentTaskLandAdmissionControlledTests.C448_V14_DispatchAdmissionAndEveryLandModeExcludeEachOther | `"follow-up", {"Fresh", "AlreadyPresent", "ResumePublication", "CleanupRetry"}, "dispatch-before-acquire"` |
| LandingSourceBoundaryControlTests.C448_V10_after_fetch | 6 | AgentTaskLandBoundaryControlledTests.C448_V10_EachAcknowledgedBoundaryRechecksSource | `"remote", {"advance", "dirty", "metadata"}, {false, true}` |
| LandingSourceBoundaryControlTests.C448_V10_before_rebase_intent | 3 | AgentTaskLandBoundaryControlledTests.C448_V10_EachAcknowledgedBoundaryRechecksSource | `"BeforeRebaseIntent", {"advance", "dirty", "metadata"}, false` |
| LandingSourceBoundaryControlTests.C448_V10_before_rebase_child | 3 | AgentTaskLandBoundaryControlledTests.C448_V10_EachAcknowledgedBoundaryRechecksSource | `"RebaseStarted", {"advance", "dirty", "metadata"}, false` |
| LandingSourceBoundaryControlTests.C448_V10_before_verification | 3 | AgentTaskLandBoundaryControlledTests.C448_V10_EachAcknowledgedBoundaryRechecksSource | `"Prepared", {"advance", "dirty", "metadata"}, false` |
| LandingSourceBoundaryControlTests.C448_V10_before_target_intent | 3 | AgentTaskLandBoundaryControlledTests.C448_V10_EachAcknowledgedBoundaryRechecksSource | `"Verified", {"advance", "dirty", "metadata"}, false` |
| LandingSourceBoundaryControlTests.C448_V10_before_target_mutation | 3 | AgentTaskLandBoundaryControlledTests.C448_V10_EachAcknowledgedBoundaryRechecksSource | `"TargetAdvanceStarted", {"advance", "dirty", "metadata"}, false` |
| LandingSourceBoundaryControlTests.C448_V10_before_publication_observation | 3 | AgentTaskLandBoundaryControlledTests.C448_V10_EachAcknowledgedBoundaryRechecksSource | `"LocalTargetAdvanced", {"advance", "dirty", "metadata"}, false` |
| LandingSourceBoundaryControlTests.C448_V10_before_push_intent | 3 | AgentTaskLandBoundaryControlledTests.C448_V10_EachAcknowledgedBoundaryRechecksSource | `"BeforePushIntent", {"advance", "dirty", "metadata"}, false` |
| LandingSourceBoundaryControlTests.C448_V10_before_push | 3 | AgentTaskLandBoundaryControlledTests.C448_V10_EachAcknowledgedBoundaryRechecksSource | `"PushStarted", {"advance", "dirty", "metadata"}, false` |

Two attributes differ. LandingRemovalControlTests held the strict process limiter, and its originals hold the git limiter. The originals also carry the Slow category, which only prices the classes in the launch plan; no lane leaves Slow cases out. The bodies start only git, so the originals already have the limiter that they need. The hooks now check that the originals of LandingAdmissionControlTests have no limiter, and ProcessSpawnLimitTests checks the same for AgentTaskLandBoundaryControlledTests. Nine Windows-only cases stay in Antiphon.Server.LandCleanup.Tests.

The CARD-0448 ledger marks its rows as superseded and names the original rows. The CARD-0475 mutation rows name the originals too. CARD-1462 CP-21 already runs both original removal classes, so CP-20 only drops the operand. Completion wake CP-2 already runs the removal matrix, and its new CP-4-landcleanup row runs the cleanup retry cases. The cost and duration rosters lose three rows with 895 measured seconds. The CARD-1410 listing and the other discovery fixtures are frozen records and do not change.

Verify discovery parity in the three projects: only the 106 cases above disappear, and every original case is still listed.

### Step 5am — Project setup, readiness, settings and deletion

Antiphon.Server.Projects.Tests covers project creation and its worker workspace default, project setup, the readiness checks and their path identity, and project and board deletion with its cascade. The ten classes have 203 cases: 8 unit and 195 integration. No case is limited to a platform.

The four-day history at origin/master 6287169c43 shows one edit to the selected files. Step 5u changed ProjectReadinessTests.PathIdentity.cs, and the wait for that file is waived.

These neighbours stay where they are:

- AgentTaskProjectScopeTests tests task creation and changed during the window. CommitOnSettlePolicyTests tests tasks as well.
- RemoteWorkspaceReadinessTests and its unit class test runner workspaces, and the unit class changed during the window.
- The card file classes test card file publication. ProjectSetupServiceTests has two cases that use their helpers.
- ProjectCommandTests and ProjectScriptWorkspaceTests test the command line.
- GitRepositoryProbeBoundaryTests is a source guard and changed during the window.
- Archive tests, store tests and WorkingDirectoryIdentityTests already have their projects: Cards, Persistence and WorkspacePaths.

Four helpers move to Support because classes in Antiphon.Tests still use them: ExpectationDeliveryFixture, ExpectationTestWorld, CardFilePrivacyWorld and CardFileTestRepository. Antiphon.LiveClaude.Tests links the first two, and its links follow.

The discovery hook defaults to four concurrent tests. Most classes share the default database of the assembly, so the Board key and the one case that runs alone are still necessary. The case that runs alone deletes every workflow template. The hook also warms the bridge model for ProjectCascadeForeignKeyTests.

Git is the only child process. Three classes keep the git limiter. ProjectReadinessTests had no limiter, although 12 of its 83 cases start git: five run git init, and seven ask git about an existing plain directory. Those 12 methods now carry the git limiter, and the hook checks each one by name.

In some of these cases git is only setup, and this step does not switch them. In ProjectReadinessTests, git init only prepares the repository, and only the plain directory case asserts the answer that git gives. Eight cases of ProjectSetupServiceTests start git only because setup asks about a plain directory. ProjectReadinessBatchTests needs real git in its batch case, because it counts the processes.

ProjectSetupValidationTests has one case, and it runs the same body as ProjectSetupServiceTests.setup_rejects_a_subdirectory_of_a_git_repository. Only the category differs: the first is in the Unit lane and the second is Integration. The two prefilter cases of ProjectReadinessCollationTests call helpers of ProjectReadinessTests, but on a database with the C locale, so they are not repeats.

The checkpoint tool redirects 26 plan rows that select these classes, and they do not change. Three more rows are in documents that the tool refuses to import, so no redirect can reach them: CARD-0590 CP-31 gets a companion, and CARD-0700 CP-4 and CP-6 build this project. No class of the Merge fixed subset and no impact table entry moves. The CARD-2082 entries for ProjectReadinessTests and ProjectSetupServiceTests are STAY and have no deferred owner obligations. Verify discovery parity, a build of Antiphon.LiveClaude.Tests, guard results and two full runs, one of them at the default of four.

### Step 5an — Claude remote control

Antiphon.Server.RemoteControl.Tests covers the remote control policy and its gate on agents, the launch argument that turns automatic connection off, the menu screen, automatic arming and recovery through the session queue, and the watch for an open menu with its attention item. The eleven classes have 122 cases: 42 unit and 80 integration. One unit case runs on Windows only, because it uses CommandLineToArgvW.

Remote control and permission waits are two areas. Remote control has its own services, stores, entity and settings, and its tests share one harness and one NotInParallel key. The session queue delivers the arm request but does not decide it, so these classes do not join Antiphon.Server.SessionQueue.Tests. PermissionWaitTests is one class with 12 cases. It tests AgentTaskDispatcher, the provider wait reader and writer, task deadlines and task attention, so it waits for the task supervision step. It is too small for its own project.

The four-day history at origin/master c4b3fd20d1 shows edits to one of the eleven files, RemoteControlRecoveryTests. All three commits belong to CARD-0528, which landed on 2026-12-24, and no remote branch of the last week has another change to that file. The class moves without a text change, so a later edit follows the rename. If it stayed, the main class of the area would be apart from its harness users.

RemoteControlRecoveryPtyIntegrationTests stays with its nine cases. It starts the staged fake Claude on a real terminal, and two review test classes use the same RemoteControlPtyLane. AgentSessionLaunchFailureTests, AgentControlServiceIntegrationTests and the Herdr classes test other services, and the first two changed during the window.

EntityScalarSnapshot moves to Support because five retained files use it too. The captured permission dialog text moves from PermissionWaitFixture to ClaudeDialogFixture in Support, because one arm case shows that dialog. FakeSessionRunnerClient is linked, as in the PhoneHome, OutboundDelivery and ContextCompaction projects, and it needs the reference to Antiphon.SessionRunner. The project joins the friend list of Antiphon.Agents.Pty for ModernConPtyConnection.

The discovery hook defaults to one test at a time. A cap of four was not faster (91 and 83 seconds, against 77 and 67 at one), because the four classes that use the recovery harness hold most of the time and share the RemoteControlRecovery key. That key is still necessary for a wider run: those classes share the default database, and the attention read covers all of it. No class starts a process or reaches git, and none carries a limiter. The recovery harness registers the git workspace service for the card service and the project file reads, and none of these cases calls either. The three Slow classes move with their slow-tests-allowlist entries. EntityScalarSnapshotConsumerGuardTests and the S1 replay fixture follow the moved files.

The checkpoint tool redirects 11 plan rows that name these classes. Three of them are in CARD-2571 plans that the tool refused, because the filter pipes were not escaped. They are escaped now, so the classes that earlier steps moved out of those rows are redirected too. Four rows are out of reach of a redirect: CARD-0590 has the old table with eight columns, so CP-25, CP-27 and CP-32 get companions, and CP-6 of CARD-1362 is in a table before its checkpoint section, so it gets a companion too. The rows that select classes by first letter do not name a class and stay. No class of the Merge fixed subset and no impact table entry moves. The CARD-2082 roster does not name these classes. Verify discovery parity, builds of Antiphon.Tests and Antiphon.LiveClaude.Tests, guard results and two full runs, one of them at a cap of four.

### Antiphon.Tests builds no other test project

Antiphon.Tests built thirteen other test projects and staged a copy of each: twelve for the census of compiled test cases and Antiphon.LiveClaude.Tests for the roster of the live lane. An edit in one of them rebuilt it, and copied it again, with every Antiphon.Tests build.

The checks that need those assemblies move to Antiphon.Tests.AssemblyCensus. They read real discovery (the historical checkpoint rows and the CARD-2082 roster compare expanded TUnit identities, and the live roster compares argument expansions) or compiled attributes (the lanes of the Checkpoints classes, the slow test registry, the native Linux policy, the 27 identities of CARD-1199 and the attributes a split method keeps). A source index sees neither, so the checks keep the built assemblies and only their place changes. The new project builds the fourteen projects it lists, Antiphon.Tests among them, and compiles against none.

Nothing is staged. Each assembly is read in its own output folder, which is the folder of the census host with the other project name. A listed project that is not built fails by name, and one test holds the list equal to the build-only references of the project file. The host references Antiphon.SessionRunner, as the Checkpoints assemblies do: reflection loads those assemblies into this host, and they resolve newer package versions than the shared framework has. A staged copy needed a second private copy before each listing, because TUnit does not discover tests under a folder whose name starts with ref.

Four checks are divided. C2082_Repository_readers_belong_to_the_invariant_namespace keeps its source scan and gives its compiled roster to RepositoryInvariantRosterTests. C1199_WindowsRequiredRoster keeps the policy and coverage cases, and CheckpointAssemblyGuardTests compares the compiled roster with the same list. ProcessSpawnLimitTests keeps its rosters and counterexamples, and CheckpointLaneCensusTests applies the same census to the two Checkpoints assemblies; a Checkpoints type that cannot load is now an error, not a class left out. The two shared guards lose their hook for linked assemblies, and CheckpointAssemblyGuardTests runs the same checks on both.

The new suite assembly-census is in the default, nightly and rc lists. All its classes are repository invariants, so every Merge runs them through one row, as it ran them in the Antiphon.Tests row. A change in a listed project selects the suite in rc through the project references, and in the selection policy through the rules of the listed projects. The two CARD-2082 methods that leave ProcessSpawnLimitTests change from deferred to applied, and the live-claude-tests argument leaves the staged helper case.

AntiphonTestsProjectReferenceGuardTests in Antiphon.Tests.Invariants follows the project references, staged helpers and build tasks of Antiphon.Tests and refuses a test project among them. Its allowance list is empty. No other test project references or stages a sibling.

### Step 5ao — the server side of Herdr

Antiphon.Server.Herdr.Tests covers label following, the supervision evidence and its hold state, the status corroboration, the lane, the agent kind map and the launch context that names a workspace and a tab. The fourteen classes have 143 cases: 99 unit and 44 integration.

The cases cannot join Antiphon.Herdr.Tests. That suite is manual and runs in no nightly and no rc, so these cases would stop running, and it does not reference the server, which every one of these classes needs. The new project mirrors Antiphon.Server.Herdr.

No moved file has a commit since 2026-12-18, at origin/master or on another remote branch.

Six Herdr classes wait for another step because their harness belongs to it. HerdrSupervisionBackoffTests (30 cases) and HerdrPaneDisposalApplicationTests (14) run on the harness of AgentSupervisionTests, which about 25 files share, so they go with the supervision step. HerdrSupervisionAttentionTests (5) uses the scenario of AttentionServiceTests. AgentAttachHerdrTests (18) uses StandingSessionSelectionTests. HerdrPlacementSettingsTests and HerdrPlacementPreflightTests (14) use AgentControlServiceIntegrationTests, which changed in the last four days. The other pane disposal classes (23) share one fixture with the application class and with HerdrPaneScriptTests, so the disposal group stays together. HerdrLaunchReadRefusalTests uses a Grok rules fixture, HerdrRunnerObservationTests tests runner registration through phone home, and HerdrAlwaysOnChannelParityTests and the real CLI classes start programs.

The label fixtures move with their only users. GrokLinuxStartupFixture and UnownedLaunches get files of their own in Antiphon.Tests, because retained classes use them too, and the project links both. It also links AgentControlServiceFixture, DirectSessionRunnerClient with TestOwnedPtyHost, and FakeHerdrServer with its transport. The launch in the label flow needs an existing fakegrok executable, so the project stages FakeGrok; nothing runs it. The project joins the friend lists of Antiphon.Server.Herdr, Antiphon.SessionRunner and Antiphon.SessionRunner.Herdr.

The discovery hook defaults to one test at a time. HerdrLabelFollowFlowTests and HerdrLabelFollowWireTests carry the process limiter, which already runs them one at a time, and the hook checks it. The three Slow classes move with their slow-tests-allowlist entries. A change under src/Antiphon.Server.Herdr now selects this suite too. The project references no other test project, and Antiphon.Tests does not reference it.

The checkpoint tool redirects 11 plan rows that name these classes. Three of them have a floor of 29 that has been too high since ReviewReplyDispatcherPostgresTests left ReviewReplyDispatcherTests, so they name both classes now. Three rows are out of reach of a redirect and get companions: CP-24 and CP-31 of CARD-0590, and CP-2 in the superseded table of CARD-1020. No class of the Merge fixed subset and no impact table entry moves, and the CARD-2082 roster does not name these classes. Verify discovery parity, guard results, a Linux build because of the staged executable, and two full runs, one of them at a cap of four.

### Step 5ap — the attention feed

Antiphon.Server.Attention.Tests covers the feed that AttentionService builds: its rows, order and counts, the API, the noise rules, and one class for each kind of row that has its own tests. Those kinds are boot stalls, closed cards, held dispatches, Herdr holds, host cleanup, host I/O wait, the master CI run, runner alarms, seat occupancy, settlement sync debt, specialist health and unreadable task input. The eighteen classes have 310 cases: 13 unit and 297 integration.

AttentionServiceTests has one edit at origin/master in the last four days. CARD-2712 added one case on 2026-12-24, its fix and its review landed the same day, and no remote branch changes the file now. It is more than half of the area, and the other classes use its scenario, so it moves with them. The only text that leaves the file is its fake runner client. MasterCiAttentionTests (CARD-0271, 2026-12-25) builds the same feed with that client, so it moves too.

Five classes with attention in their subject stay. StandingBootAttentionTests (30 cases) runs on the harness of AgentSupervisionTests, and StandingContinuityAttentionTests (5) on the standing recovery fixture, so they go with the supervision step. TaskSupervisionVisibilityTests (22) belongs there too. C1081BlockedProjectionTests (4) shares helpers with C1081BlockedCeilingTests and changed on 2026-12-23. C2441UnboundReviewAttentionTests (2) uses the review recovery world. HostCleanupReportTests stays with the host cleanup fixture.

The fake runner client becomes a nested class of AttentionServiceFixture in Support, because fourteen retained files use it. In those files only the type name changes. SingleRunnerDirectory, CountingCommandInterceptor and TaskInputSpillFixture move to Support by a plain rename. The in-memory host load store leaves HostLoadIngestUnitTests for Support, because the I/O wait class uses it too.

The project needs the internals of the server, Support and Support.Core only, so it does not join the friend lists of Antiphon.Server.Core and Antiphon.Server.Persistence.

No class starts a process or reaches git, and none carries a limiter. The feed takes the git probe as an optional argument, and these cases pass none or a recording one. The API case has the production probe, but it runs only for a working task, and the case seeds a blocked one. The task input cases send a refinement in three places, and that path does not settle a task, so it does not ask git for a status. The discovery hook defaults to one test at a time, because the feed reads every row of a database and most of these cases share the default one.

The checkpoint tool redirects 63 plan rows that name these classes. Sixteen rows are out of its reach. CARD-0590 gets six companions, for CP-25, CP-29, CP-30, CP-31, CP-32 and CP-34. CP-4 of CARD-0650, CP-9 of CARD-0691 and CP-23 of CARD-0667 get one each, and CP-9 of CARD-0691 also gets one for a class that an earlier step moved to Hosting. Seven rows select only attention classes, so they build this project: CP-8 and CP-9 in the superseded table of CARD-0726, CP-5, CP-6 and CP-11 of CARD-0738, and CP-3 of CARD-1943. CP-11 of CARD-0726 reuses the build of CP-9. Three rows of CARD-1108 and CARD-1124 have had a floor that is too high since SeatOccupancySamplerPostgresTests left its class, so they name both classes now.

No class of the Merge fixed subset moves. The input delivery row of the impact table names AttentionServiceTests, and its test now expects this project. No CARD-2082 entry that the assembly census checks names one of these classes, so the census does not list this project. Verify discovery parity, the guards, both Slow classes in the new allowlist and one full run.

### Step 5aq — runner slots and capacity

Antiphon.Server.RunnerCapacity.Tests covers how many sessions a runner can hold and how a seat is freed: the runner slot rules, service, endpoint and reconcile job, the capacity endpoint, the host budgets and their endpoints, the eligibility observer, the seat occupancy sampler and projection, and the release of terminal, orphaned and ghost seats. The nineteen classes have 174 cases, 41 unit and 133 integration. None of their files changed at origin/master after 2026-12-20.

Six groups that look related stay. The dispatch concurrency classes (54 cases) and AgentTaskConcurrencyLimitTests create and dispatch agent tasks, so they go with that area. HostBudgetAdmissionTests.cs and HostBudgetPipelineTests.cs are parts of DispatchHoldVisibilityTests and AgentTaskPipelineStatusTests. The runner default and default runner classes place tasks and share one kit. The workspace slot classes (CARD-0824, CARD-1960, CARD-2440, CARD-2503, CARD-2546, CARD-2682) test slots for worktrees, not seats, and most of them changed after 2026-12-20. The host load and host stats classes (about 90 cases) share the nested helpers of HostStatsCacheTests and HostStatsPollServiceTests with alert, disk and desktop classes, so they are an area of their own. The build slot classes test the CLI and the landing check.

RunnerSeatReleaseFixture runs the real session runner in process, and ten classes for parked and synced tasks use it too. Support does not reference the runner, and a reference there would add it to every test project. The two files of the fixture therefore stay in Antiphon.Tests and this project links them. Its git helper leaves TaskParkPublicationTests for a file of its own, ParkGit.cs, which is linked as well. The files that used the nested name change only that name. JumpingClock and the in-memory stores for host budgets and seat reservations move to Support by a plain rename. TerminalSeatReleaseLimit has no other user and moves with its class.

The project joins the friend lists of the server, Antiphon.Server.Persistence, Support and Support.Core. The linked fixture needs those of Antiphon.SessionRunner, its Abstractions and its Codex project. Antiphon.Server.Core is not needed.

TerminalRunnerSeatReleaseTests is the only class that starts git. It prepares a parked source in a repository that the fixture owns, and it keeps its limiter of four. Its 39 cases take about half of the test time, and each case has a database schema of its own. The discovery hook defaults to four tests at a time, which is the limit the class already had: three runs took 133 to 225 seconds at four and 236 to 247 at one. GhostSeatReleaseTests stays NotInParallel.

The checkpoint tool redirects 187 plan rows that name these classes. Twenty-one rows are out of its reach. Thirteen rows of CARD-0667 select only these classes, so they build this project, and four of them had a floor above the real count. CP-23 of that plan gets a companion and its own build. CP-9 of CARD-0710, CP-4 and CP-12 of CARD-0727, and CP-1 and CP-2 in the superseded table of CARD-0726 get one companion for each project that now holds one of their classes, because earlier steps had left some of those without one. Every class of CP-8 of CARD-0679 has left Antiphon.Tests, so the row builds the phone-home project and has three companions. Rows of CARD-1079, CARD-1108, CARD-1124, CARD-1137 and CARD-1144 name the class that holds their methods now.

No class of the Merge fixed subset moves. The CARD-2082 roster names two of these classes, both to stay, so the assembly census does not list this project. Verify discovery parity, the guards, the parked task classes that keep using the fixture, and one full run.

### Step 5ar — host load and host stats

Antiphon.Server.HostLoad.Tests covers what the server knows about the load of a runner host: the stats cache, poll and counters, the phone-home samples, the ingest of load history and top consumers, the hourly aggregates, the load API, the recommendation, the load window of a task, and the host-load command that reads them. The nineteen classes have 106 cases: 39 unit and 67 integration.

HostStatsEndpointTests (5 cases) stays. Antiphon.SessionRunner.Tests has a class of the same name, so the checkpoint tool could not redirect the thirteen plan rows that name it. AlertRoutingTests, WorkspaceDiskAlertIntakeTests and C2639DesktopDiskFloorTests use the poll service but test alerts and the disk floor, with Slack, Kafka or the dispatcher, and C2639 changed after 2026-12-21. DesktopLaunchMemoryAdmissionTests tests task admission, so it goes with the dispatch concurrency step. HostIoWaitAttentionTests is in the attention project already.

The sample and the poll setup leave HostStatsCacheTests and HostStatsPollServiceTests for HostStatsFixture in Support, because five retained files use them. RecordingHostStatsEventBus and InMemoryDispatchConcurrencyShop move to Support by a plain rename, and so does DispatchConcurrencyTestHost, whose seed that shop reads. The load fixture runs the real runner history in process, and only the moved classes use it, so it moves with them. Its empty runner runtime gets a file of its own in Antiphon.Tests, because three workspace slot classes use it, and the project links that file. Support does not reference the runner.

The crash cases start Antiphon.HostLoad.Probe from its own output, under the owned-process harness of the script tests. The project links the three files of that harness, as Antiphon.Tests.Tui does. The harness finds PowerShell through PowerShellLocator directly now, so it no longer needs its own test fixtures. Antiphon.Tests keeps its reference to the probe, because BuildOutputNestingTests pins it.

C1514HostLoadHistoryTests and HostTopConsumerUpgradeReplayTests start the probe and carry the process limiter, and the hook checks both. The discovery hook defaults to one test at a time, because the classes on the shared load server run one at a time under their key. No class carries a slow allowlist entry. The impact table finds the load fixture and the task load window by a project wildcard, so that the recorded commit ranges in its tests keep their selections.

The checkpoint tool redirects 28 plan rows that name these classes. CP-6 of the two CARD-1744 plans selects a wildcard and gets a companion. CP-4 and CP-5 of the CARD-1514 completion plan, which the tool does not import, build this project, and CP-5 gets two companions. No class of the Merge fixed subset moves, and no CARD-2082 entry that the assembly census checks names one of these classes, so the census does not list this project. Verify discovery parity, the guards, the crash cases on both systems and one full run.

### Step 5as — supervision of agents and tasks

Antiphon.Server.Supervision.Tests covers what the server does about an agent or a task that stops, hangs or waits: the agent supervisor with its restart ladder, holds and capacity waits, the watch of a standing boot, the continuity hold, the provider permission wait of a delegate, and the notices and visibility of a failed task. The twenty-one classes have 337 cases: 41 unit and 296 integration.

StandingBootAttentionTests and StandingContinuityAttentionTests come here, not to the attention project. The first drives the boot watchdog and the incident prune of the supervisor on the fixture that it shares with four other standing boot classes. The second holds, stops and restarts a standing agent and reads the attention row between those steps. Both need the real runner reference and the supervision fixtures, which the attention project does not have.

The harness of AgentSupervisionTests becomes AgentSupervisionHarness, a file of its own in Antiphon.Tests that this project and the Herdr project link. Six retained files use it, and it needs FakeSessionRunnerClient, which reads the formats of the real runner. The reconciliation service builder and the runner of SessionReconciliationServiceTests move to SessionReconciliationFixture in Support, because sixteen retained files and HerdrSupervisionBackoffTests use them. ListedInventoryRunner, SessionExitObservation and InMemoryTaskSupervisionNoticeStore move to Support by a plain rename. In the files that use these helpers only the type name changes.

The pane disposal classes (HerdrPaneDisposalApplicationTests, HerdrPaneDisposalEndpointTests and HerdrPaneDisposalHttpWireTests, 37 cases) waited for this harness. They test a Herdr service and its routes, so they join Antiphon.Server.Herdr.Tests, which has 180 cases now.

These groups stay. TaskSupervisionReceiptTests (42) shares its harness and a static import with the task ceiling classes, and it changed on 2026-12-23. C2683StandingRecoveryTests (8) delivers through a fake Slack server and changed on 2026-12-22. CapacityLockOrderTests (17) uses the helpers of four admission classes, and Card1619ExitConsumerTests (11) those of the parked tasks. The standing session classes (selection, switch, queue switch, ownership, receipt readiness and recovery over HTTP) and the specialist seats are an area of their own, and AgentAttachHerdrTests (18) depends on it. HerdrAlwaysOnChannelParityTests (28) starts fake provider programs under ptys. The two Herdr placement classes (14) use AgentControlServiceIntegrationTests, and HerdrPaneScriptTests (10) tests the CLI. LateFailedReportForwarderUnitTests stays with the receipt class that it completes.

StandingBootDocumentationTests stays in Antiphon.Tests, because the CARD-2082 roster names it there. It pins eleven methods of the moved standing boot classes. It cannot bind them with nameof any more, so it reads their names in the source files, and a renamed method fails that test.

C1518_RealChildAndOtherClocksRemainBounded is the only case that starts a process. It carries the process limiter, and the hook checks it. C1518_CheckAttentionAndStallAgree asks git once whether its folder is a repository, and no other case reaches git. The discovery hook defaults to one test at a time, because a supervisor tick sweeps every always-on agent of its database and ten classes are NotInParallel for that reason. Two Slow classes move with their slow-tests-allowlist entries.

The checkpoint tool redirects 100 plan rows that name the supervision classes and 14 that name the Herdr ones. CARD-0590 gets companions for CP-27, CP-29, CP-31, CP-32 and CP-33, and Herdr companions for CP-34 and CP-35. Two half-minute estimates kept the tool from importing the CARD-0510 plan, so they are whole minutes now. Four rows counted three migration cases of StandingRestartEscalationTests that no longer exist, and their floors are the real counts now. No class of the Merge fixed subset moves, and no CARD-2082 entry that the assembly census checks names one of these classes, so the census does not list this project. Verify discovery parity in both projects, the guards, the retained users of the two harnesses and one full run.

### Step 5at — dispatch concurrency

Antiphon.Server.DispatchConcurrency.Tests covers the limits on how many tasks run at once: the CARD-0505 policy with its settings, wire format, create admission, dispatcher claim and pipeline projection, the older 409 at create time, and the desktop memory floor that holds a new local worker. The nine classes have 88 cases: 14 unit and 74 integration. None of their behaviour changed at origin/master after 2026-12-16.

DispatchConcurrencyMigrationTests (3) stays, because its CARD-2082 entry is a split and the audit checks the retained half in the assembly that the roster names. DispatchConcurrencyScriptTests (6) tests the CLI with the script helpers. The dispatch hold classes (63 cases) and the host budget parts inside them seed warm agents with ModelAvailabilityDispatcherTests, which seventeen retained dispatcher files use too, so they go with the dispatcher. MutationAdmissionTests, TaskCeilingHoldTests and the capacity admission classes only read these limits. C2639DesktopDiskFloorTests and TaskLaunchTokenBoundaryTests keep using DispatchConcurrencyTestHost, which is in Support since step 5ar.

The admission, dispatch and pipeline classes create tasks in a scratch repository or walk siblings, so git can run under them. The pipeline class had the git limiter, the other two get it now, and the hook checks the three. The discovery hook defaults to one test at a time, because those classes run one at a time under the advisory lock key anyway. The project joins the friend lists of the server and Support only, and it does not need the runner.

The checkpoint tool redirects 24 plan rows that name these classes. CP-28 of CARD-0590, CP-7 of CARD-0659, CP-3 of CARD-1289 and CP-10 of CARD-0856 get one companion each. The test-server example in the testing guide names a class that stays in Antiphon.Tests. No class of the Merge fixed subset moves, and the census does not list this project. Verify discovery parity, the guards and one full run.

### After step 5at — Map of what Antiphon.Tests still holds

Counted at f66f275fbb: 1,326 classes with 12,295 methods and about 18,200 cases, of which about 2,700 cases in 76 classes are estimates, because their data sources run code. Seconds are the sum of the last recorded class costs. Only 464 classes have one, and the top 50 of them hold 28% of the time. Changes are commits and changed classes over the last 14 days. Rows are the plan rows that a move would have to edit by hand at most.

| Area | Classes | Methods | Cases | Seconds | Changes | Rows |
|---|---:|---:|---:|---:|---:|---:|
| Server2 and Docker scripts | 59 | 1142 | 1621 | 6580 | 21/12 | 247 |
| Nightly and rc release scripts | 136 | 1301 | 1405 | 4080 | 83/31 | 99 |
| Desktop stack scripts | 47 | 537 | 776 | 548 | 21/11 | 60 |
| Operator CLI | 26 | 237 | 311 | 142 | 12/5 | 37 |
| Delegate CLI | 13 | 122 | 160 | 218 | 2/2 | 15 |
| Test infrastructure | 73 | 473 | 655 | 787 | 23/12 | 224 |
| Repository guards | 59 | 282 | 370 | 50 | 39/23 | 431 |
| Repository mirrors | 3 | 30 | 30 | - | 0/0 | 21 |
| Dispatcher | 71 | 711 | 1509 | 8859 | 21/8 | 99 |
| Landing | 67 | 643 | 1334 | 16227 | 22/15 | 88 |
| Session runtime | 67 | 642 | 910 | 1378 | 27/15 | 85 |
| Grok, Codex and Claude | 83 | 419 | 779 | 1660 | 23/17 | 96 |
| Worktree cleanup | 52 | 491 | 709 | 5519 | 13/8 | 120 |
| Task reply and settlement | 30 | 481 | 702 | 1447 | 25/4 | 56 |
| Runner and phone home | 63 | 548 | 656 | 2750 | 33/17 | 89 |
| Land graph and land verification | 17 | 296 | 514 | 3436 | 11/5 | 15 |
| Channels and distillation | 29 | 301 | 501 | 2879 | 6/2 | 26 |
| Task create and list | 40 | 393 | 478 | 708 | 11/13 | 47 |
| Review evidence | 46 | 304 | 427 | 2410 | 37/15 | 55 |
| Standing sessions and specialists | 39 | 243 | 409 | 738 | 22/9 | 38 |
| Parking and task ceilings | 26 | 222 | 396 | 4513 | 6/4 | 39 |
| Platform and hosting | 43 | 328 | 388 | 91 | 21/10 | 59 |
| Session queue | 34 | 293 | 352 | 746 | 17/11 | 54 |
| Instructions and bundles | 15 | 241 | 334 | 190 | 13/6 | 48 |
| Task commit and worktree | 16 | 178 | 321 | 1529 | 8/3 | 22 |
| Retention and disk | 18 | 197 | 318 | 98 | 13/7 | 47 |
| Card files | 25 | 159 | 304 | 733 | 3/2 | 16 |
| Post-land mutation | 12 | 204 | 279 | 5582 | 1/1 | 20 |
| Desktop legacy release | 5 | 87 | 220 | - | 7/3 | 12 |
| Workspace slots | 17 | 132 | 193 | - | 66/9 | 19 |
| Capacity and quota | 14 | 120 | 178 | 284 | 7/2 | 41 |
| Cards and boards | 23 | 147 | 158 | 217 | 7/3 | 51 |
| Ref-only cleanup | 18 | 104 | 145 | - | 6/2 | 10 |
| Task checks | 10 | 115 | 123 | - | 7/5 | 11 |
| Expectations | 23 | 117 | 120 | 582 | 2/2 | 22 |
| Boot watch | 7 | 55 | 111 | 296 | 8/3 | 13 |

The next six steps, in this order:

1. Antiphon.Server.CardFiles.Tests (304 cases).
2. Antiphon.Server.Expectations.Tests (111).
3. Antiphon.ServerStack.Tests (about 1,220), without a reference to the server. A shared project for the script helpers comes first.
4. Antiphon.Desktop.Tests (33 classes, 578).
5. Antiphon.OperatorCli.Tests (32 classes, 329).
6. Antiphon.Server.PostLandMutation.Tests (245).

Standing sessions (263), parking (315) and the desktop legacy release follow.

Two knots hold large areas together. PostLandMutationWorld is a top-level type inside PostLandMutationCustodyTests.cs, and six areas reach it through PostLandWorldSnapshot, LandingHarnessSnapshot, SettledRemovalHarness, DesktopLegacyWorld and RefOnlyDispatchFixture. RunnerSettlementSyncTests.SyncWorld is a nested type that the settlement, slice return, mirror publication and lease classes share. Each needs its own move into Support before the areas behind it can leave.

These stay for good: ProcessSpawnLimitTests, BuildOutputNestingTests, TestClassificationPolicyTests and the classes that the CARD-2082 roster splits, because they read this assembly. C1729LayeringGuardTests and most of the guards that use server types stay too, while guards that only read files can go to Antiphon.Tests.Invariants. SmokeTests, ProgramStartupConcurrencyTests, ProductionRunnerIsolationTests and the composition tests stay with the whole host. DelegationDispatchRecoveryBoundaryTests, AgentTaskReplyIntegrationTests and AgentTaskServiceIntegrationTests come last, if they move at all. Workspace slots, the nightly and rc scripts and review evidence wait until they change less often.

### Step 5au — card files and private notes

Antiphon.Server.CardFiles.Tests covers the files that the server writes for cards: the export policy, the board lookup and its repair, the privacy boundary, repository ownership, ignore rules, git failures, the sync service and its endpoint, private notes, and the grill API that writes requirements back to a card. The 25 classes have 304 cases: 25 unit and 279 integration. Three commits touched two of them in the last two weeks.

CardFileBootstrapCheckTests and CardGrillCommandTests stay, because they test commands with the script helpers. CardEstimateTests (cards) stays too and uses the web host of the sync endpoint tests, so CardFileSyncEndpointWebAppFactory gets a file of its own in Support.Web. InMemoryCardTaskFileStore moves with the only classes that use it. CardFilePrivacyWorld and CardFileTestRepository were in Support already.

Sixteen classes run git in their own repositories and carry the git limiter. CardFilePrivacyGitTests and CardFilePrivacyPathTests also create junctions through cmd and carry the process limiter. The hook checks all eighteen. The five web classes and CardFileSyncAdmissionTests start no process: their projects have no repository on disk, and the admission class answers git from a probe. The discovery hook defaults to four tests at a time: two runs took 819 and 814 seconds, against 1241 and 1066 at one. Most classes have a database schema of their own, and the web classes, which share one, are NotInParallel. CardFileGitFailureAcceptanceTests moves with its slow-tests-allowlist entry.

The project joins the friend lists of the server, Server.Core, Server.Persistence and three Support projects. The mutation control script finds the test project of each class now, and it builds into the default output.

The checkpoint tool redirects 26 plan rows that name these classes. CP-23 and CP-34 of CARD-0590 and the repeated CP-2 of CARD-1421 get one companion each. The CARD-0700 plan builds this project directly and the tool can import it now. CP-9 of CARD-1729 names CardTaskFilePostgresTests, which held half of its cases since a class was divided, and CP-13 and CP-15 of CARD-1850 use the real count of the class that is left. The Standing wildcard of CARD-0981 also selected supervision and boot classes that left in earlier steps, so its two rows get companions for them. No class of the Merge fixed subset moves, and the census does not list this project. Verify discovery parity, the guards, the junction cases on Windows, CardEstimateTests and one full run.

This project could safely skip a server edit that touches only the pty and session runtime, the runner client, landing or channels. It must run for the card and card file services, projects and boards, GitWorkspaceService and Infrastructure/Git, the grill with its review pages, the inbox and asks, the database model and Program.cs.

### Step 5av — the expectation watchdog

Antiphon.Server.Expectations.Tests covers the CARD-0650 watchdog: the pipeline and debt conditions, episodes and the ledger, scheduling, the snapshot and its observation adapter, the nudge that is typed to the caller with its receipt and response, the operator page, the status page and the release of a hold over HTTP. The 22 classes have 111 cases: 29 unit and 82 integration. The last behaviour change is from 2026-12-17.

ExpectationWatchdogJobTests (9) stays, because its CARD-2082 entry is a split and the audit checks the retained half in the assembly that the roster names. ExpectationWatchdogJobInvariantTests stays with it. The two in-memory stores of the response and the ledger move with the only classes that use them. ExpectationDeliveryFixture and ExpectationTestWorld were in Support already, and Antiphon.LiveClaude.Tests keeps compiling them from there.

No class starts a process or reaches git. The observation adapter reads a child journal through a controlled git that records commands, and the status and release tests host the API in process. So the project has no process limiter, and the hook states why. The discovery hook defaults to one test at a time, because the watchdog reads every directive of its database and the delivery classes share the MessageQueue key. No class carries a slow-tests-allowlist entry. The project joins the friend lists of the server, Server.Persistence and Support.

The impact table selects ExpectationDebtTests for land notification changes. The pinned filter of ImpactedClassesSelectorTests therefore has a row for this project, and the Antiphon.Tests row loses the class.

The checkpoint tool redirects 31 plan rows that name these classes. The first CARD-0650 plan builds this project directly, with companions for CP-2 and CP-13. Its estimates are whole minutes and its red rows have their own builds now, so the tool can import it. Its operator rows, and those of the continuation plan, name the unit and PostgreSQL classes that were divided from the original ones. CP-3 of CARD-0684 gets a companion, and the superseded table of CARD-1362 names this project. No class of the Merge fixed subset moves, and the census does not list this project. Verify discovery parity, the guards, ImpactedClassesSelectorTests and one full run.

This project could safely skip a server edit that touches only landing, worktrees, workflows, projects, trackers, instructions or the review engine. It must run for the expectation and dispatcher services, the session queue and pty delivery, the transcript, tasks, cards, channels, the database model and Program.cs.

### Step 5aw — the server2 stack, without the server

Antiphon.ServerStack.Tests covers what runs on the server2 host: the runner images and their entrypoints, the compose files, the rolling deploy and restart scripts, the ssh bridge, volume recycling and content retirement, and the image and phone-home checks. It references no server project, so a server edit does not build it. The 37 moved classes have 1,120 cases. With three cases of the Linux policy witness, which every assembly with native Linux markers compiles, and eight new checks the project has 1,131: 1,108 unit and 23 integration.

The step has three commits. The first moves the script kit (the nightly fakes, NightlyFixture and DelegateScriptRunner) into Antiphon.Tests.Support.Scripts, which Antiphon.Tests, Antiphon.Tests.Scripts and Antiphon.Tests.Tui reference instead of compiling the files. The 92 files that used DelegateScriptRunner only for the repository root read DockerStackDocuments.RepoRoot in Support.Core. The second gives CP-44 of the CARD-1192, CARD-1207 and CARD-1208 plans one group for each alternative. The row still selects its 19 cases, and the checkpoint tool can import the three plans. The third is the split.

The worlds that two projects drive the scripts with move to Support.Scripts as well, and Antiphon.Tests.Scripts no longer links them. C1008HostFixture and C1008WrapperFixture leave RollingVolumeRecycleScriptTests, CodexImageWorld leaves VerifyCodexImageCommandTests, and the live bridge check leaves RetiredTempContainerScriptTests, because retained classes use them. The rules of the script-model lane become ScriptModelLaneRules, so that ScriptModelSpawnLaneTests and ServerStackScriptLaneTests hold the classes of their own assembly to the same rules.

These classes stay in Antiphon.Tests:

- The six that the CARD-2082 roster splits (128 cases).
- DockerDeliveryObservationTests (30), because its fixture project references the server, and the other classes that use server or agent types.
- HostJqPrerequisiteScriptTests, JqRunnerImageContractTests, GrokSha256PinTests, CodexRootExecContractTests and GitMinimumVersionGuardTests (71). The C1210 audit starts its own assembly again with exactly these classes and ChannelOutboundStorageTests, which needs the server.

ServerStackProjectDependencyTests walks the project references and reads the dependency file of the built assembly, and fails when either leads to Antiphon.Server or an Antiphon.Server library. RemoteScriptContractTests compared the script with two constants of the session runner; it reads them from the runner source now, so the project does not build the runner either. The scripts, compose files and Dockerfiles are read from the checkout, the commands run in process from Antiphon.Nightly, and no class needs a helper program or a build.

No class touches the database. The children are bash, node, git, ssh and scp shims, and Docker in three Slow classes. ServerStackScriptLaneTests walks every test method and fails when one reaches a process start without a limiter, so there is no list to maintain. Seed_script_merges_onboarding_and_trust_and_keeps_credentials started node without a limiter and carries the process limiter now. The project sets no parallel cap: the strict lane is one wide, the script-model lane has its own measured width, and the other cases read text.

On Windows the Linux-only cases skip: eight whole classes, among them the three Docker ones, and 69 methods of RemoteScriptContractTests, RollingVolumeRecycleScriptTests, RetiredTempContainerScriptTests, VolumeRetirementApplyGateTests and VolumeRetirementWrapperTests. The other shell models run in WSL there and skip without it. The two C1050 audits run on Windows only. The script-model lane is one wide on Windows and two to six on Linux. The cases that need PowerShell or jq in the Linux shell skip when it is missing. The Linux-only rc exclusions, the frozen witness keys and the baseline classes answer under the new suite server-stack.

The recorded 4,591 seconds of RemoteScriptContractTests are an estimate, not a measurement: the cost table gives it the basis pace, which is 499 cases times 9.2 seconds.

The checkpoint tool redirects 561 plan rows that name these classes. Seventeen plans needed edits by hand, mostly because their tables have old shapes: rows that select only moved classes build this project, and mixed rows get companions. Four of those plans can be imported now. No class of the Merge fixed subset moves, but the remote-scripts row of the impact table does, so the Merge subset runs its five methods here. The assembly census lists this project, because a historical row of CARD-1610 records the cases of C1008PlatformContractTests, and its edits select the census too. The CARD-2082 roster defers 137 methods of these classes, so their entries name this project as the ordinary owner and the roster check lists it. Verify discovery parity on both systems, the guards, the C1050 and C1210 audits on Windows, the Linux policy witnesses, and one full run on Linux and on Windows.

This project could safely skip every server edit, and a runner edit other than PhoneHomeConnectionService.cs, PhoneHomeSettings.cs and RunnerWorkspaceService.cs, whose text it reads. It must run for the scripts, docker, the compose files, the documents of the stack, and the libraries that Antiphon.Nightly and the checkpoint tool build on.

### Step 5ax — the desktop commands, without the server

Antiphon.Desktop.Tests covers the commands that run the desktop: AppHost start, restart, watchdog and autostart, the dev stack, the local and gateway deploys, the hot-slot root, the runner restart, the client checks, logs, status, and the PostgreSQL probes. It references no server project, so a server edit does not build it. The 28 moved classes have 489 cases. With four new checks the project has 493: 445 unit and 48 integration.

The step has three commits. The first moves AppHostWorld, OperatorToolWorld, RecordingOperatorHttp, RunnerRestartWorld, QualificationTestWorld, NightlyPlanCases and LoopbackHttpStub into Antiphon.Tests.Support.Scripts, and Antiphon.Tests.Scripts no longer links them. Three helpers leave the test class that held them, because classes of two projects use them: PhoneHomeStartStage, RecordingTasks and QualificationEtaHost. ServerFreeProjectRules is the one dependency check of all server-free projects. HostReachRules finds the test classes that name a production type or factory of Antiphon.Nightly. The second commit moves ClaudeTokenRefreshOptInTests and RefreshGithubTokenScriptTests (14 cases) into Antiphon.ServerStack.Tests: they test the tokens of the server2 stack, and the census already lists that project for the historical row that records RefreshGithubTokenScriptTests. The third commit is the split.

These classes of the group stay in Antiphon.Tests:

- PostgresSnapshotTests, PostgresSnapshotJobTests and RegisterPostgresSnapshotTests (57), which the CARD-2082 roster splits.
- MeasureSessionStateCacheScriptTests (19), because one method runs its SQL on a cloned test database.
- AwayDigestSendTests, C1744G1DesktopWinComposeTests, DirectRepoCommandHostsTests and C1744G3PhoneHomeSupervisionTests (50), which use server or runner types.
- BuildSlotScriptTests, PwshPrivateCacheTests and AntiphonCliLauncherTests, which test the build slot, the checkpoint shell and the CLI launchers, and OperatorTokenFileTests, which tests the credential reader. The first two have Linux-only cases and the last a Windows-only case with an rc exclusion.
- RepoCommandExecutorTests and RepoCommandsFileTests, which test Antiphon.RepoCommands, and LongPathsCheckoutScriptTests, which tests the nightly and release checkouts over their fakes.
- RegisteredCallerScriptTests and StatusSnapshotScriptTests, which move with the operator CLI.

No class can reach the live stack. 19 classes run their command over fakes only: AppHostWorld answers the ports, processes, Docker, the Task Scheduler, HTTP and process starts, RunnerRestartWorld is the runner restart platform, and the others use a recording launcher and transport or a mock file system. The ports 17202 to 17205 occur as text there. Nine classes name a production type, and DesktopIsolationTests lists each with its reason. A new class that names one fails until it is listed. The check does not see a production default that a command chooses when a test leaves a seam out. Reading the commands of the moved classes for that found one, the server request of the runner restart's kill gate, which every test of the gate replaces.

- AppHostWatchdogStateObserverScriptTests creates one real scheduled task on Windows. Its name has a fresh GUID, its start is in 2099, it never runs, and the test deletes it. The live tasks are never named.
- RunnerRestartOsTests runs the production restart platform in a temporary root. It contacts loopback stubs on free ports, and the process listing, the tree stop and the task start are recorded. On Windows it reads the identity and the listener of the test process.
- AppHostWorktreeGuardTests and DesktopSlotProvisionGitTests run git in fixture repositories under a temporary root. DesktopWinAclOsTests changes the rules of one temporary file on Windows.
- AmServiceDeployReadinessTests runs the verification script under a local sh. The script's gateway address is replaced with a loopback listener on a free port, and docker is a shim. It also runs the local tar on the sources of this checkout.
- CodexTestResidueTests reads a fixture database with python. Its Codex home is temporary, and the deletes are recorded.
- AgentContextCheckTests and HangfireDashboardCommandTests take the output writers of the production host. The transport and the browser of the second are fakes.

No class starts a container or opens a database: PgQpsTests, PostgresJitWindowTests and DeployLocalTests answer docker and psql from fakes. The assembly runs the libgit2 configuration hook that Antiphon.Tests runs. It does not run ProductionRunnerGuard, whose settings only a booted server reads, and nothing here boots one. No class sets an environment variable of the test process or depends on the working directory: the commands get the test's own variables, and the paths come from the repository root.

CodexTestResidueTests started python without a limiter and carries the process limiter now. DesktopIsolationTests walks every test method for a process start without a limiter. The project sets no parallel cap, because the strict lane is one wide, the git lane keeps its measured width, and the other cases stay in process. On Linux the Task Scheduler cases, the ACL case and one argument of the hung response case skip, as before.

The checkpoint tool redirects 31 plan rows that name these classes. CP-1 of the superseded CARD-0504 table and CP-11 of CARD-2140 build this project now. No class of the Merge fixed subset moves, but the CARD-2082 roster defers 13 methods of the Desktop classes and two of the classes that moved to Antiphon.ServerStack.Tests. Their entries name the new owners, and the census lists this project, so an edit here selects the census. Verify discovery parity on both systems, the guards, and one full run on Linux and on Windows.

This project could safely skip every server and runner edit. It must run for Antiphon.Nightly and the libraries it builds on, Antiphon.Scripts, the messaging service's Dockerfile and sources, docs/logs.md, AGENTS.md, OperatorEndpoints.cs and PgStatStatementsSnapshot.sql, whose text it reads, and the project references of the runner.

### Step 5ay — the operator and delegate command line, without the server

Antiphon.OperatorCli.Tests covers the command line that operators and agents use: cards, delegates, projects, routing pins, complexity chains, schedules, dispatch limits, workspace slots, capabilities, GitHub sync, and the status snapshot. It references no server project, so a server edit does not build it. The 37 moved classes have 416 cases. With four new checks the project has 420: 15 unit and 405 integration.

The step has two commits. The first moves the command runners (BoardCommandRun, CardCommandRun, DelegateCommandRun), ScriptedApi, DelegateCreateStubApi and LandApiStub into Antiphon.Tests.Support.Scripts, because classes of three projects use them, and Antiphon.Tests.Scripts no longer links them. StatusSnapshotRun leaves StatusSnapshotScriptTests for the same reason. The second is the split.

CardFileBootstrapCheckTests and CardGrillCommandTests, which step 5au left behind, belong here: the first runs the probe of the bootstrap check and the second the card grill command, and neither needs the server. The first runs one GET against a loopback stub, with its files in memory.

DelegateScriptKindTests is divided. One of its 48 cases compares the kinds of the command with the list of the server, so it stays in Antiphon.Tests as DelegateKindAllowlistTests. These classes stay there whole:

- DelegateScriptInterruptSwitchTests and DelegateScriptRunnerSwitchTests (6), because a historical checkpoint row records their cases. The census builds this project for the CARD-2082 roster, so they can follow when that row is listed here.
- DelegateScriptWorktreeBaseTests, HerdrPaneScriptTests, ReviewEngineScriptsTests, SpecialistRoutingScriptTests and RegisteredCallerScriptTests, which use server types or a database.

ServerStack, Desktop and this project check their dependencies with the one rule in ServerFreeProjectRules. OperatorCliIsolationTests runs it, lists the five classes that name a production type with the reason of each, and walks every test method for a process start without a limiter. No class can reach the live server: the commands talk to a recording transport, to ScriptedApi, or over HTTP to a loopback stub on a free port, and the address 127.0.0.1:17202 is only the text that the recording transport sees. The environment of a command is the test's own. CapabilityScriptTests runs the published command with its own token file and store, and OrchestratorInvestigationHookSuiteTests runs node on the hook tests. StatusSnapshotScriptTests runs git in a scratch repository. These three have the process limiter.

No class touches the database, and the project sets no parallel cap. The two Linux exclusions for the Windows credential store (CARD-1811 and CARD-1814) answer under the new suite operator-cli, and the digest of the legacy exclusions in NativeLinuxPolicyWitness changes with them. The impact row of the credential store matches the new paths. On Linux the six credential store cases skip, as before.

The checkpoint tool redirects 56 plan rows that name these classes. Thirteen plans with tables of other shapes needed edits by hand. No class of the Merge fixed subset moves, but the CARD-2082 roster defers eight methods of these classes. Their entries name the new owner, and the census lists this project, so an edit here selects the census. Verify discovery parity on both systems, the guards, the Linux policy witnesses, ImpactedClassesSelectorTests, RcCoverageAdmissionTests, and one full run on Linux and on Windows.

This project could safely skip every server and runner edit except server/Bundles/stage-mutation.md, whose text it reads, and Antiphon.SessionRunner.Contracts. It must run for Antiphon.Nightly and the libraries it builds on, Antiphon.Scripts, scripts/hooks and test-execution-policy.json.

### Step 5az — mutation tasks and post-land mutation

Antiphon.Server.PostLandMutation.Tests covers the Mutation stage and the work after a land: admission, dispatch and pipeline of mutation tasks, their worktree, custody and cleanup, the delivery of the land and completion notes, and the card moves that follow. The 11 moved classes have 252 cases. With one new check the project has 253.

The step has three commits. The first moves PostLandMutationWorld out of PostLandMutationCustodyTests.cs into its own file, because four retained classes use it as well. This project and Antiphon.Tests both compile the file, with PostLandWorldSnapshot and the two runner clients it needs. The second moves CardWorkTransitionWorld out of CardWorkTransitionServiceTests, which PostLandMutationWorkflowTests uses, and the exit of an owned worker child out of TestWorkerModes into OwnedWorkerExit in Antiphon.Tests.Support. The third is the split.

PostLandMutationAdmissionTests (27) stays in Antiphon.Tests, because the CARD-2082 roster splits it.

Two delivery cases kill a child at a crash cut. The child is this assembly, started again with a marker, so PostLandMutationDeliveryWorker moves with them and the assembly hook runs it before the shared store opens. The marker leaves TestWorkerModes, so A_worker_child_exits_before_the_shared_store_warmup in Antiphon.Tests has one argument less, and PostLandMutationDeliveryWorkerTests has the same check for the new assembly.

The children are git, this assembly, and on Windows the pty host with the custody test child or cmd.exe. Five classes have the process limiter and PostLandMutationDeliveryTests the wider git limiter; the assembly hook checks both. PostLandMutationWorkflowTests sweeps a whole database and stays NotInParallel. The project runs one test at a time. Two runs at four took 597 and 559 seconds and two at one took 686 and 629. The gain is small and the longest crash case took 58 seconds instead of 38, so the cap stays at one. The four cases with a real custody host need Windows and skip on Linux, as before.

The server, Antiphon.Server.Persistence, Antiphon.Server.GitOperations, the session runner and its Herdr library name the project as a friend, as do three of the support projects. The impact selector test lists PostLandMutationDeliveryTests under this project. The checkpoint tool redirects 11 plan rows that name these classes. Five plans needed edits by hand: the CARD-0590 table gets three companions, and the rows of the flaky test plan, CARD-0889, CARD-1360 and CARD-1464 build this project. No class of the Merge fixed subset moves, and the census does not list this project. Verify discovery parity on both systems, the guards, ImpactedClassesSelectorTests, TestDbFixtureLazyInitializationTests, TestDbFixtureLifecycleTests, and one full run on Linux and on Windows.

This project could safely skip a server edit that touches only review, channels, trackers, projects, orchestrators, routing settings or agent instructions. It must run for landing, verification custody and cleanup, worktrees, the dispatcher and task services, card transitions, the session queue and note delivery, the runner client contracts, the database model and Program.cs.

### Step 5ba — standing sessions and specialist seats

Antiphon.Server.StandingSessions.Tests covers the sessions of standing agents: selection, switch, ownership, queue switch, recovery and readiness after a resume, the start and stop of an agent, the attach of a Herdr pane, and the specialist seats with their routing, publication and qualification. The 33 moved classes have 348 cases. One case of SpecialistRoutingScriptTests needs no server and goes to Antiphon.OperatorCli.Tests as SpecialistRoutingUsageTests, because the CARD-2082 roster names it and the assembly census already lists that project.

The step has two commits. The first moves helpers that retained classes also use out of their test classes. The temporary root and its cleanup leave AgentControlServiceIntegrationTests for AgentControlServiceFixture. SystemPromptLaunchWorld leaves AgentSystemPromptLaunchTests, and ShortPoll leaves SpecialistTaskRunnerDeadlineTests; both are in Antiphon.Tests.Support now. The second commit is the split.

Six classes of the group stay in Antiphon.Tests. SpecialistRoleContractTests (2) scans the server sources, and the CARD-2082 roster defers one of its methods there. The other five are Herdr classes (49 cases). HerdrAlwaysOnChannelParityTests starts fake provider programs under ptys, HerdrLaunchReadRefusalTests uses a Grok rules fixture, and HerdrRunnerObservationTests tests registration through phone home. HerdrPlacementPreflightTests and HerdrPlacementSettingsTests (15) no longer need another test class and could join Antiphon.Server.Herdr.Tests.

Two classes are named SpecialistToolPolicyTests. The one in the namespace Antiphon.Tests.Application moves, and the live one in Antiphon.Tests.Agents stays. The rc profile excludes the name in the suite antiphon, which left out the five local cases as well. They run in the rc profile now, under the new suite.

The project references the session runner, because AgentAttachHerdrTests runs its runtime in process against a fake Herdr server, and Antiphon.Tests.Support.Scripts for the command line of the specialist routing. AgentTaskStandingAgentDispatchTests started git without a limiter; it carries the process limiter now, and the assembly hook checks it. Most classes sweep every agent of their database and are NotInParallel, so the project runs one test at a time. The three cases of AgentStartRecoveryTests that need cmd.exe skip on Linux, as before.

The server, Core, Persistence, the runner contracts, the session runner and its Herdr library name the project as a friend. The impact selector test expects StandingSessionSwitchConcurrencyTests under this project. The checkpoint tool redirects 82 plan rows that name these classes, and five plans needed edits by hand. The two Standing wildcard rows of CARD-0981 get a companion for this project. No class of the Merge fixed subset moves, and the census does not list this project. Verify discovery parity on both systems, the guards, ImpactedClassesSelectorTests, and one full run on Linux and on Windows.

This project could safely skip a server edit that touches only landing, worktrees, projects, trackers, the review engine or notifications. It must run for the agent and session services, supervision, the session queue and its delivery, the dispatcher, the model and routing settings, channels, the runner clients, the database model and Program.cs.

### Step 5bb — blocked task parking and task ceilings

Antiphon.Server.TaskParking.Tests covers a Blocked task that is parked and comes back: its publication, runner release, sync recovery, reclaim, resume, reply admission and delivery. It also covers the ceilings and deadlines of a task, the sweep that fails an overdue one, and the supervision receipts. The 25 moved classes have 372 cases.

The step has three commits. The first moves SyncWorld and its git stand-ins out of RunnerSettlementSyncTests into RunnerSyncKit, because 12 other files use them. The second gives a file of its own to the park publication world, to the default runner kit, and to C544DeliveryFault. Both projects compile these files. The third commit is the split.

Two classes stay in Antiphon.Tests. The CARD-2082 roster defers a method of BlockedTaskParkStateTests (2) there. BlockedReplyReportRetentionTests (25) stays because its RunnerSettlementWorld needs the ref-only dispatch fixture, the remote workspace preparer and the desktop legacy world, which belong to the settlement tests.

The project references the session runner, because the seat fixture hosts its routes in process. Ten classes carry the process limiter, and the assembly hook checks all ten. AgentTaskOverdueDeadlineTests is new among them: it started git without a limiter. The parking classes share the MessageQueue key and the sweeps read every task of their database, so the project runs one test at a time. No moved class has a platform gate.

The recorded cost of the parking classes, with BlockedTaskParkStateTests, is 4,338 seconds. The numbers are measured, but in two runs of late October, before the parking worlds were made cheaper on 26 November. The BlockedTaskParkReclaimTests number is scaled up from 15 finished cases of 38. Take new numbers after the first nightly run of this suite.

The server, Core, GitOperations, Persistence, GitInProcess, and the session runner with its abstractions and its Codex library name the project as a friend. TaskSupervisionReceiptTests leaves the limiter roster of Antiphon.Tests for the hook of this assembly. The impact selector test lists BlockedTaskParkDeliveryTests under this project. The checkpoint tool redirects 167 plan rows that name these classes. Four plans needed edits by hand: CARD-0590, CARD-0691, CARD-0701 and CARD-1065. No class of the Merge fixed subset moves, and the census does not list this project. Verify discovery parity on both systems, the guards, ImpactedClassesSelectorTests, ProcessSpawnLimitTests, and one full run on Linux and on Windows.

This project could safely skip a server edit that touches only review, channels, trackers, projects, orchestrators or notifications. It must run for the dispatcher and task services, the runner seats and their release, workspaces and git, the session queue and its delivery, the session runner and its contracts, the database model and Program.cs.

### Step 5bc — the desktop legacy worktree release

Antiphon.Server.DesktopLegacyRelease.Tests covers the policy that releases old desktop worktrees: which tree qualifies, what the server checks again before each removal, the switch that stops a release late, and the native Windows cases of locks, long paths and junctions. The five moved classes have 224 cases. With the three cases of the Linux policy witness the project has 227.

The step has two commits. The first moves the binding of a ref-only task out of C0824RefOnlyCleanupTests into RefOnlyTaskBinding. It also gives the copy of a frozen tree and database its own part of PostLandWorldSnapshot, because LandingHarnessSnapshot needs that part and not the post-land world. The second commit is the split.

C0824DesktopLegacyReleaseSettingsTests (35) stays in Antiphon.Tests, because the CARD-2082 roster defers two of its methods there. DesktopLegacyWorld stays there too, since five retained classes and the build output prune world use it, and this project compiles the file.

Every case except the five unit ones builds a repository with git and a database. The native cases also start powershell.exe and cmd.exe. The native class has the process limiter, the policy, switch and reported release classes have the wider git limiter, and the assembly hook checks all four. The project runs four tests at a time. Two runs at four took 1350 and 1395 seconds and two at one took 2814 and 2771, with the same results. No class is NotInParallel, and each world has a repository and a database of its own.

All eight native cases need Windows and skip on Linux. Status_that_cannot_read_a_posix_directory_holds_it runs on Linux only. Its rc exclusion answers under the new suite server-desktop-legacy-release, so the project compiles the Linux policy witness, and RcCoverageAdmissionTests maps the new path. The witness is a repository invariant, so each Merge runs it here too, and MergeHighRadiusSubsetTests lists this project as an owner. The digest of the legacy exclusions does not change.

The server, Antiphon.Server.GitOperations and three of the support projects name the project as a friend. The checkpoint tool redirects 19 plan rows that name these classes. Three CARD-1718 and CARD-0824 plans selected the classes with one wildcard, so they name the four classes now. No class of the Merge fixed subset moves, and the census does not list this project. Verify discovery parity on both systems, the guards, the Linux policy witnesses, RcCoverageAdmissionTests, and one full run on Linux and on Windows. The Windows run is the one that covers the native cases.

This project could safely skip a server edit that touches only review, channels, trackers, projects, orchestrators, routing, notifications or agent instructions. It must run for worktree cleanup and retention, landing and its evidence, the workspace settings, git operations, the phone-home runner clients, the database model and Program.cs.

### Step 5bd — the tests of the test kit, without the server

Antiphon.TestHarness.Tests covers the kit that the other test projects are built with: owned fixture processes and the descendant leak scope, load timeouts, progress-aware waits and the scaled clock, directory links, the loopback listener, the timing recorder with its supervisor, twin and trace summary, the build stamp of outer rows, the Linux roster validator and the operating system witness check. The 15 moved classes have 92 cases. With four isolation cases the project has 96. Three commits touched them in the two weeks before batch 4, one of which raised a few signal timeouts.

The project references no server project. The kit is in Antiphon.Tests.Support.Core and Antiphon.Tests.Support.Scripts, and Antiphon.TestTiming.Probe runs from its own output folder. A helper commit comes first. It moves ServerFreeProjectRules into Support.Core and lets it name the project that its walk must reach.

These classes stay in Antiphon.Tests:

- ScriptHarnessLinuxOwnershipTests and FileUseCaptureTests, because their Linux-only cases have rc exclusions and frozen keys in the Linux policy witness. The rest of the ScriptHarness family and PosixHarnessToolTests stay with the first, and FileUseWindowsTests with the second.
- TestPhaseSummaryTests, TestDurationTripwireTests, SlowTestTripwireTests, TestAppHostPathTests and TestTimingOperationLabelTests, because the CARD-2082 roster defers methods of theirs in this assembly.
- The PlatformTaxonomy classes, because the derived impact index and a recorded selection case name them in this assembly, and PtyBackendEnvGuardTests, which reads this assembly's own hook.
- DirectoryLinkFixtureWindowsTests, because its junction case fails on Linux instead of skipping, and every other case of this project runs on both systems.
- The secrets case of TestTimingRecorderTests, as TestTimingRecorderRedactionTests, because it checks the journal with the redactor of the server, which only Antiphon.Tests installs.
- PairedOverheadStatisticsTests, TestTimingChokePointTests, ClassTeardownTrackerTests, GitTreeTemplateTests and EvidenceGitFixtureTests, which need the server, a database or the evidence fixture.

Seven classes start or own child processes and carry a limiter: six the process limiter and OsWitnessCheckTests the git limiter. TestHarnessIsolationTests walks every test method for a process start without a limiter and lists the three uses of a production type of Antiphon.Nightly with their reasons. The project runs one test at a time. No class has a platform gate.

Support.Core, Support.Scripts and Antiphon.SessionRunner.Contracts name the project as a friend. The checkpoint tool redirects 16 plan rows that name these classes. Five plans needed edits by hand: CARD-0590, the flaky test plan, CARD-1061 and the two timing plans of CARD-1514, whose class lists get one pair of parentheses per class. No class of the Merge fixed subset moves, and the census does not list this project. Verify discovery parity on both systems, the guards, and one full run on Linux and on Windows.

This project could safely skip every server and runner edit except Antiphon.SessionRunner.Contracts. It must run for the kit itself, tests/Shared, Antiphon.Nightly, the checkpoint tool and scripts/lib/nightly-class-costs.json.

### Step 5be — the repository analyzer tests, without the server

Antiphon.Analyzers.Tests holds the unit tests of src/Antiphon.Analyzers: the layer map, the Git probe, Codex, Herdr and workspace admission boundaries, the EF query rule, the PostgreSQL connection policy, the cancellation of hosted pumps, the build-slot clock, the cleanup of Git fixtures, the two session-runner boundaries, the specialist role, the delegation harness, E2E artifact paths, Windows shell guards, raw source needles and timing labels. The 17 moved classes have 173 cases. With two isolation cases the project has 175. The folder is only days old and still gains rules, so it is not a quiet area. It moves now because the classes are self-contained and the project is the smallest build in the tree: the analyzers, Support.Core and three packages.

The tests compile small sources in memory. PostgresConnectionPolicyAnalyzerTests compiles its fixtures against every assembly of the test host, so the project references the Npgsql provider of EF Core for it. The other classes use the shared framework only. AnalyzerIsolationTests checks that no reference leads to the server. The project does not reference Antiphon.Nightly either.

TestLaneCategoryGuardTests, C1729LayeringGuardTests, RepositoryAnalyzerTableGuardTests and EfLambdaClockGuardTests stay in Antiphon.Tests. They check the rules' tables against the repository or run the lane rule themselves, so Antiphon.Tests keeps its reference to the analyzers as a library. The layer map and its allow list stay in tests/Antiphon.Tests/Layering, where RcBoundary reads them.

The live-lane fingerprint names four of these files as fixture strings outside its inputs, and LiveLaneFingerprintTests names their new paths. RepositoryAnalyzerWiringGuardTests lets the new folder spell out diagnostic ids. No class starts a process, and the project runs one test at a time.

Only Support.Core names the project as a friend. No plan row names these classes. Verify discovery parity on both systems, the guards, LiveLaneFingerprintTests, RepositoryAnalyzerWiringGuardTests, and one full run on Linux and on Windows.

This project could safely skip every edit outside src/Antiphon.Analyzers, tests/Antiphon.Tests/Layering, Support.Core and tests/Shared.

### Step 5bf — checks on running tasks

Antiphon.Server.TaskChecks.Tests covers the check that the server makes on a running task: the schedule with its backoff, rounding and elapsed times, the sweep, the interpreter seat and its remap, the note to the caller, the liveness rules and the escalation of a stalled task. The 10 classes have 126 cases: 24 unit and 102 integration. In the two weeks before batch 4 the classes themselves had two wide refactors and the correction receipts of CARD-0682 in the sweep.

A helper commit comes first. It takes the three CheckSchedule classes and BootWedgeContractTests out of DelegationUnitTests.cs into files of their own, and moves the three assertions of the boot-stall tests into BootStallAssertions for the next step. EscalateClockHistoricalFixture stays in Antiphon.Tests, because two retained classes use it, and this project compiles the file.

CheckNoteDeliveryHandoffTests stays, because it belongs to the session queue. The check bundles and the diagnosis specialists already have projects of their own.

The tasks work in temporary folders that are no repositories, and no class starts a process, so the project has no process limiter. The interpreter, remap, schedule and sweep classes are NotInParallel, because they read every open task of their database. The project runs one test at a time. No class has a platform gate.

The server and two of the support projects name the project as a friend. The checkpoint tool redirects 21 plan rows that name these classes. CP-23 and CP-28 of CARD-0590 get a companion each, and CP-2 of CARD-0856 builds this project. No class of the Merge fixed subset moves, and the census does not list this project. Verify discovery parity on both systems, the guards, and one full run on Linux and on Windows.

This project could safely skip a server edit that touches only review, channels, trackers, projects, orchestrators or notifications. It must run for the check and escalation services, the task services and the dispatcher, the specialist seats, the session queue and its delivery, transcripts, the database model and Program.cs.

### Step 5bg — the boot watch

Antiphon.Server.BootWatch.Tests covers the time between a launch and the first answer of a model: the liveness probe, the reply watchdog of standing sessions, the boot-stall detection of delegated tasks, the relaunch of a wedged boot and its contract. The seven classes have 112 cases: 2 unit and 110 integration, against PostgreSQL. Their pure policies are in Antiphon.Server.Boot.Tests, which needs no database and stays fast for that reason. The classes themselves had three commits in the two weeks before batch 4.

BootStallWorld stays in Antiphon.Tests, because the dispatch recovery tests use it, and this project compiles the file, as the task parking project does. It also compiles BootStallAssertions, FakeSessionRunnerClient, QueryBudget and the load limits.

Three documentation tests in Antiphon.Tests pin sentences to tests of this project. They pinned them with nameof. BootWatchPin reads the source file instead and fails when the test is gone, as the pins on the supervision project do.

No class starts a process or reaches git. BootStallDetectionTests keeps its limiter of four. BootReplyWatchdogTests is NotInParallel, because the sweep reads every session of its database. The project runs one test at a time. The recorded cost is 296 seconds, of which BootStallDetectionTests has 247 at a width of four. Two runs at four took 54 and 42 seconds and two at one took 58 and 54, so the cap stays at one. No class has a platform gate.

The server, Core, Persistence and two of the support projects name the project as a friend. The checkpoint tool redirects 57 plan rows that name these classes. CP-23 and CP-29 of CARD-0590 and CP-9 and CP-12 of CARD-0262 get a companion each, and CP-28 of CARD-1153 and CP-6 of CARD-1362 build this project. No class of the Merge fixed subset moves, and the census does not list this project. Verify discovery parity on both systems, the guards, the three documentation tests, and one full run on Linux and on Windows.

This project could safely skip a server edit that touches only review, channels, trackers, projects, routing or notifications. It must run for the boot policies and watchdogs, the dispatcher and its recovery, supervision and launch, the runner client, transcripts, the database model and Program.cs.

### Step 5bh — capacity admission, model holds and quota refusals

Antiphon.Server.CapacityAdmission.Tests covers what stops a task before or at its launch and what brings it back: the admission lifecycle and its lock order, retained waits, held models and their escalation, quota refusals, the reroute of a walled task, retries of admission class 53, the recovery policy for API errors and outages, and the notes to the caller. The 14 classes have 178 cases: 25 unit and 153 integration. In the two weeks before batch 5 no other class had more than two commits, but ApiErrorRecoveryPolicyTests had five on 2026-12-25 for CARD-0373. It moves too, because it is a unit class that needs one linked store and nothing else.

A helper commit comes first. CapacityDispatcherFixture holds the dispatcher with recovery switched on, which was in CapacityRecoveryTaskTests. WarmAgentDispatchFixture holds the warm agent, the pinned task and the plain dispatcher, which were in ModelAvailabilityDispatcherTests. Both are in Antiphon.Tests.Support, because four classes that stay in Antiphon.Tests use them: CodexStartupDeliveryTests, DispatchHoldVisibilityTests, HostBudgetAdmissionTests and OutputDistillationDispatchTests.

WallRerouteFixture stays where the routing and standing session projects compile it. The supervision harness, the session state and transcript fixtures, the base guard provider and the fake runner client stay in Antiphon.Tests and this project compiles the files.

Antiphon.Server.CapacityRecovery.Tests has the waits themselves: registration, grants, delivery and sweeps. The two projects stay apart, because that one is quiet and this one follows the dispatcher.

Two cases of CapacityAdmissionLifecycleTests run git in a repository of their own and carry the git limiter. The assembly hook checks both. No class starts another process. Seven classes are NotInParallel, and the project runs one test at a time. No class has a platform gate.

The server and two of the support projects name the project as a friend. The checkpoint tool redirects 46 plan rows that name these classes. CP-29, CP-31 and CP-33 of CARD-0590, CP-5 of CARD-0959 and CP-15 of CARD-1029 get a companion each. No class of the Merge fixed subset moves, and the census does not list this project. Verify discovery parity on both systems, the guards, the four retained classes, and one full run on Linux and on Windows.

This project could safely skip a server edit that touches only review, channels, trackers, projects, orchestrators or notifications. It must run for the dispatcher and its admission, capacity recovery, model availability and routing, the runner refusals, supervision, transcripts, the session queue, the database model and Program.cs.

### Step 5bi — more cards and boards

Eighteen card and board classes with 136 cases join Antiphon.Server.Cards.Tests, which has 371 cases now. They cover the closed card sweep, card threads, estimates and spawn arguments, board defaults, the Kanban schema, home tasks, schedules that fire a card or a command, the plan catalog, feature status, the GitHub monitor and the sends of the away digest: 55 unit and 81 integration cases. The project keeps its suite, so no policy, catalog or fixture list changes. It compiles two more files, AgentControlServiceFixture and FakeSessionRunnerClient, for the class of the spawn arguments.

CardThreadServiceTests and PlanCatalogServiceTests start git in repositories of their own and had no limiter. That kept the first one out of step 5af. Both carry the process limiter now, and the assembly hook checks them with the two classes it already named.

Four classes stay in Antiphon.Tests:

- CardWorkTransitionServiceTests (13 cases). The class had four commits for CARD-2667 on 2026-12-22, and it follows the review publication work.
- CardVerificationPolicyTests (4). It needs C544World, the world of the review evidence tests.
- CardWorkflowRunFactoryTests (1). The fixed producer pack of CARD-1281 names it beside a review evidence class.
- CardPlatformTests (3). It shares a file and a runner fixture with TaskPlatformPersistenceTests.

The cleanup allowance of PlanCatalogServiceTests moves with its path. No friend entry is new. The checkpoint tool redirects 16 plan rows that name these classes. CP-29, CP-32, CP-33 and CP-35 of CARD-0590 and both CP-1 rows of CARD-1017 get a companion or extend the one they have, and CP-8 and CP-9 of CARD-0738 build this project. No class has a platform gate. Verify discovery parity on both systems, the guards, and one full run of the project on Linux and on Windows.

### Step 5bj — instruction bundles and delegate briefs

Antiphon.Server.InstructionBundles.Tests covers the text that an agent or a delegate starts with: the shipped bundles and their fragments, stamps and source manifest, the bundles attached to an agent, the reply style, the bundle on a delegate's command line, the brief and its report rules, the recovery of a lost brief, the refocus brief, the deny hook and the role policy endpoint. The 14 classes have 326 cases: 212 unit and 114 integration. DelegateBundleLaunchTests had five commits in the two weeks before batch 5 and InstructionBundleTests three, the last ones on 2026-12-25. The others had none or one.

A helper commit comes first. It takes DelegationReportFormatterTests and DelegationDenyHookPolicyTests out of DelegationUnitTests.cs, and it moves the two expected texts that dispatch recovery and Grok tests also compare with into C1213Expected and DelegateBriefText in Antiphon.Tests.Support.

RolePolicyToolBundleDispatchTests (8 cases) stays with PreDispatchFailureDeliveryTests. The two share a dispatcher world and test how a refusal before the dispatch reaches the caller. The pinned instructions, presets and policy refresh are in Antiphon.Server.AgentInstructions.Tests since step 5ah.

The CARD-2082 roster defers 32 methods of AgentReplyStyleTests, InstructionBundleTests and InstructionFragmentTests, so their entries name this project as the ordinary owner. The assembly census lists the project for that reason, and an edit here selects the census. The census builds one more server test project than before.

SourceBundleManifestTests runs git in a repository of its own and carries the git limiter, which the assembly hook checks. No class starts another process, and the project runs one test at a time. Eight cases need Windows and skip on Linux with a plain skip: seven of DelegateLaunchArgvIntegrityTests, which parse a command line with shell32, and one of DelegationReportFormatterTests. The impact index knows the first class as one with an operating system gate, by its name.

The project references Antiphon.Tests.Support.Scripts, because two classes find the checkout root with DelegateScriptRunner. The server, Antiphon.Agents.Pty and three of the support projects name the project as a friend. The checkpoint tool redirects 111 plan rows that name these classes. Twelve plans needed edits by hand: CARD-0262, CARD-0507, CARD-0585, CARD-0589, CARD-0590, CARD-0615, CARD-0723, CARD-1011, CARD-1153, CARD-1213, CARD-1281 and CARD-2583. The investigation of CARD-0981 needed one too. CP-10 of CARD-1213 named DelegationUnitTests, which is a file and never was a class, so it names DelegationReportFormatterTests now. No class of the Merge fixed subset moves. Verify discovery parity on both systems, the guards, the assembly census, DerivedImpactIndexTests, the classes left in DelegationUnitTests.cs, and one full run on Linux and on Windows. The Windows run is the one that covers the eight gated cases.

This project could safely skip a server edit that touches only review, trackers, projects, landing or notifications. It must run for server/Bundles, the bundle, brief and report services, agent and session launch, the dispatcher, role policy, the database model and Program.cs.

### Group 1 — everything that needs no server

From here on the split goes in five large groups. This one takes the classes of Antiphon.Tests that need no server: nightly with rc and release, the land graph, the desktop scripts, the guards that only read files, the rest of the test kit and the server2 stack. 201 classes with 1,969 methods and about 2,331 cases move into seven projects. One is new, Antiphon.Tests.Release, and none of the seven references Antiphon.Server.

| New project | Classes | Methods | Cases |
|---|---:|---:|---:|
| Antiphon.Tests.Release (new) | 79 | 759 | 848 |
| Antiphon.Tests.Scripts | 75 | 919 | 998 |
| Antiphon.ServerStack.Tests | 13 | 159 | 191 |
| Antiphon.TestHarness.Tests | 18 | 121 | 142 |
| Antiphon.Desktop.Tests | 3 | 57 | 57 |
| Antiphon.Tests.Invariants | 11 | 32 | 56 |
| Antiphon.OperatorCli.Tests | 2 | 6 | 6 |

Four helper commits come first. The roster audit of CARD-2082 can read a split method whose two halves moved together: an entry can name the project of the extracted half in `ownerProject`. A half that compiles in no project or in two is an error, as before, and the roster test covers both. The script harness, the git and nightly fixtures and the checkout readers go to Antiphon.Tests.Support.Core and Antiphon.Tests.Support.Scripts.

The seam between Antiphon.Tests.Scripts and Antiphon.Tests.Release:

- The master nightly runs a suite without declared chunks as one launch of at most 60 minutes. The classes that were in Antiphon.Tests.Scripts before and the ones of this group are about 2,860 cases together, which leaves no reserve. So the releases, the release candidates with their qualification, the evidence history and the land graph have a project of their own, and the nightly, the lanes, the selection and the desktop scripts stay.
- The land graph goes with the release, because ScriptProjectDependencyTests (CARD-2153) keeps the land graph auditor out of the build of Antiphon.Tests.Scripts, and ReleaseImpactEvaluationTests uses the same evaluation tests.
- ReleaseGatePlatformTests, ReleaseGatePolicyTests and ReleaseGateE2EEvidenceTests check the nightly policy and share its helpers, and QualificationHeartbeatTests compares with the nightly goldens. They stay in Antiphon.Tests.Scripts.
- Neither project references the other. The nightly run worlds, the stopped seeds, the candidate remote and the smaller helpers both use are in Antiphon.Tests.Support.Scripts.
- 11 classes with 224 cases were in Antiphon.Tests.Scripts already and move to Antiphon.Tests.Release in a commit of their own: QualificationInvariantPreflightTests, QualificationRefusalLinesTests, QualificationRestartTests, RcFailureHistoryTests, RcHistoricalAdmissionTests, RcInputManifestTests, RcProjectSelectionTests, RcTagBackingTests, ReleaseGateLibraryTests, ReleaseImpactProjectTests, ReleaseImpactRelationTests.

What decides the run time:

- The serial chain of each project is ProcessSpawnLimit, one test at a time. The class prices give it about 950 recorded seconds in Antiphon.Tests.Release and 820 in Antiphon.Tests.Scripts. The classes without a price add about 1,920 and 2,520 seconds of the one whole run before the cut. That run was on a laptop with other load on it, so these two numbers are too high.
- Thirteen classes of Antiphon.Tests.Release whose only children are git, in repositories the case owns, carry GitProcessSpawnLimit: the five evidence guard classes, the release tag allocator and its fixture, the change-aware release and the five release gate classes. That lane runs two to four tests at a time, beside the strict one, and holds about 2,770 recorded seconds, plus 980 measured ones of the classes without a price. Measured alone on that laptop, the five evidence classes take 200 seconds four at a time and 416 one at a time. Two helpers that made a junction with cmd.exe make it in process. TestSelectionTests and TestSelectionDependencyTests stay on the strict lane, because one case checks an answer kept in a cache that the other class fills.
- 199 of the 241 classes have no recorded cost, and most recorded seconds are Windows rc measurements from October, from before these cases stopped starting pwsh. The first timed run on the reference host has to give the prices.
- Five classes run alone in their assembly: NightlyNativeOwnershipTests in Antiphon.Tests.Scripts and the four RcManifest classes in Antiphon.Tests.Release. So do some single cases of AstraFixesBTests, NightlyCoreGoldenTests, RcHistoricalEvidenceTests and DesktopAppHostProcessLifetimeTests.
- Neither project has a parallel cap, as Antiphon.Tests has none.
- For rc and Impact runs the planner packs each suite into launches of about 15 minutes by class cost.

These classes need no server and stay:

- ProcessSpawnLimitTests, BuildOutputNestingTests, TestClassificationPolicyTests, ScriptModelSpawnLaneTests, NativeLinuxPolicyWitnessMutationTests and PtyBackendEnvGuardTests check this assembly itself. PlanCheckpointClassSelectionGuardTests names the second of them and LandDeliveryWaitRoutingTests as types.
- SlowTestTripwireTests, SlowTestRegistryMergeTests, TestLaneCategoryGuardTests, MechanicalPcContractTests, TaskPlatformGuidanceTests and C1729LayeringGuardTests. The guard count rule of CARD-1827 names a subset of Antiphon.Tests by these classes and pins its size. RunnerDefaultGuidanceTests shares a file with the platform guidance.
- TestTimingOperationLabelTests is in the fixed Merge row of this project, and C2368CheckpointSlotLayoutTests in the companion rows that Impact admission reads for this project.
- HostJqPrerequisiteScriptTests, JqRunnerImageContractTests, GrokSha256PinTests, GitMinimumVersionGuardTests, CodexRootExecContractTests and WindowsUnitPlatformAdmissionTests, with their invariant halves. The CARD-1210 audit starts this assembly again with a fixed filter over these classes and ChannelOutboundStorageTests, which needs the server.
- LiveLaneFingerprintTests and its invariant half, because they read the live lane inputs, the server among them, and LiveLaneExecutableInvariantTests, whose other half needs the server.
- DirectoryLinkFixtureWindowsTests, because its junction case fails on Linux instead of skipping. TestTimingRecorderRedactionTests, because only this assembly installs the redactor of the server. DockerDeliveryObservationTests, because its fixture project references the server. EfLambdaClockGuardTests, because it needs EF Core.
- The free classes of the areas in groups 2 to 5. They move with their area.

The rc exclusions of the moved classes name the new suites, with the same reasons, and the Linux policy witness runs in Antiphon.TestHarness.Tests too. The assembly census lists Antiphon.Tests.Release, Antiphon.Tests.Scripts and Antiphon.TestHarness.Tests, because the CARD-2082 roster defers 119 methods there. The Merge preflight runs DerivedImpactIndexInvariantTests in Antiphon.Tests.Invariants, still seven cases in two rows. The census pair of ReleaseGatePlatformTests is a row of Antiphon.Tests.Scripts in the fixed Merge subset.

The checkpoint tool redirects the plan rows that name these classes. About 100 rows in some 30 finished plans keep the old project name, because the tool already refuses their tables for other reasons.

The table names every moved class, for repairs while a release run still reports the old project:

| Class | Old project | New project |
|---|---|---|
| Antiphon.Tests.Application.LandAuditToolResolverTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Application.LandGraphAuditCleanupTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Application.LandGraphCanaryToleranceTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Application.LandGraphCommandTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Application.LandGraphEvaluationTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Application.LandGraphLandRefreshTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Infrastructure.C1307CancellationTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Infrastructure.C1307ToolRemovalTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Infrastructure.CheckpointPerEntryRefusalReasonTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Infrastructure.FileUseCaptureTests | Antiphon.Tests | Antiphon.TestHarness.Tests |
| Antiphon.Tests.Infrastructure.FileUseWindowsTests | Antiphon.Tests | Antiphon.TestHarness.Tests |
| Antiphon.Tests.Invariants.AwayDigestSendInvariantTests | Antiphon.Tests | Antiphon.Tests.Invariants |
| Antiphon.Tests.Invariants.C1514LandingSplitBudgetTests | Antiphon.Tests | Antiphon.Tests.Invariants |
| Antiphon.Tests.Invariants.DerivedImpactIndexInvariantTests | Antiphon.Tests | Antiphon.Tests.Invariants |
| Antiphon.Tests.Invariants.ExpectedDurationSyncTests | Antiphon.Tests | Antiphon.Tests.Invariants |
| Antiphon.Tests.Invariants.GrokRunnerImageContractTests | Antiphon.Tests | Antiphon.Tests.Invariants |
| Antiphon.Tests.Invariants.IncrementalSelectionSoundnessInvariantTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Invariants.LiveLaneGateScanInvariantTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Invariants.LiveLaneInventoryInvariantTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Invariants.PostgresSnapshotInvariantTests | Antiphon.Tests | Antiphon.Tests.Invariants |
| Antiphon.Tests.Invariants.RcCoverageAdmissionTests | Antiphon.Tests | Antiphon.Tests.Invariants |
| Antiphon.Tests.Invariants.RcRosterRepairTests | Antiphon.Tests | Antiphon.Tests.Invariants |
| Antiphon.Tests.Invariants.RegisterPostgresSnapshotInvariantTests | Antiphon.Tests | Antiphon.Tests.Invariants |
| Antiphon.Tests.Invariants.RepositoryAnalyzerTableGuardTests | Antiphon.Tests | Antiphon.Tests.Invariants |
| Antiphon.Tests.Invariants.RetiredTempContainerHostInvariantTests | Antiphon.Tests | Antiphon.ServerStack.Tests |
| Antiphon.Tests.Invariants.RollingProductionMountInvariantTests | Antiphon.Tests | Antiphon.ServerStack.Tests |
| Antiphon.Tests.Invariants.Server2PostgresComposeInvariantTests | Antiphon.Tests | Antiphon.ServerStack.Tests |
| Antiphon.Tests.Invariants.VolumeRetirementPublicationInvariantTests | Antiphon.Tests | Antiphon.ServerStack.Tests |
| Antiphon.Tests.PlatformTaxonomyClassFilterTests | Antiphon.Tests | Antiphon.TestHarness.Tests |
| Antiphon.Tests.PlatformTaxonomyDerivationTests | Antiphon.Tests | Antiphon.TestHarness.Tests |
| Antiphon.Tests.PlatformTaxonomyFilterTests | Antiphon.Tests | Antiphon.TestHarness.Tests |
| Antiphon.Tests.RepoCommands.RepoCommandExecutorTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.RepoCommands.RepoCommandsFileTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.AfterMergeReportTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.AstraFixesBTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.BuildSlotScriptTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.C0824BranchDeletionRecycleAuditTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.C1364BoundLandWaitProofTests | Antiphon.Tests | Antiphon.ServerStack.Tests |
| Antiphon.Tests.Scripts.C1609PublicationRaceTests | Antiphon.Tests | Antiphon.ServerStack.Tests |
| Antiphon.Tests.Scripts.C1733AllocatorFixtureTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.C1744G3PhoneHomeSupervisionTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.C2607ImpactReleaseTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.C599SnapshotTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.CacheFixtureCompletionTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.ChangeAwareReleaseTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ClassCostMeasurementTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.DelegateScriptInterruptSwitchTests | Antiphon.Tests | Antiphon.OperatorCli.Tests |
| Antiphon.Tests.Scripts.DelegateScriptRunnerSwitchTests | Antiphon.Tests | Antiphon.OperatorCli.Tests |
| Antiphon.Tests.Scripts.DerivedImpactIndexTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.EvidenceApprovedFixtureGuardTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.EvidenceDeletionGuardTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.EvidenceDiffGuardTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.EvidenceGitFixtureTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.EvidenceSupplementalDeletionGuardTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.FileIdentityOpenTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.FileStatTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.ImpactIndexRegenerationTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.ImpactedClassesCensusTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.ImpactedClassesSelectorTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.IncrementalSelectionSoundnessTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.LinuxOnlyCensusLexerTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.LiveLaneAttestationTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.LiveLaneInventoryTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.LiveLaneOutcomeTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.LiveLaneReceiptTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.LiveLaneRunnerTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.LongPathsCheckoutScriptTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.MechanicalPcRehearsalTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.MergeHighRadiusSubsetTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.MergeSubsetPlanTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.NativeLinuxPolicyExecutionTests | Antiphon.Tests | Antiphon.TestHarness.Tests |
| Antiphon.Tests.Scripts.Nightly.AntiphonCliLauncherTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.BuildSlotLauncherTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.CheckpointLauncherTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.CheckpointToolCommandTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.ClientInstallReuseTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.LiveLaneCensusTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.LiveLaneDiscoveryTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.LiveLaneGateScanTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.NightlyArgsTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.NightlyChunkRunnerTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.NightlyClientInstallTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.NightlyHealthTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.NightlyLockFormatTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.NightlyReportTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.NightlyRunTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.NightlyTestHelpersTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.NightlyTestsParityTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.NightlyTestsPlanTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.NightlyTestsRunTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.Nightly.ToolchainFloorTwinTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.NightlyCoreGoldenTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.NightlyDiscoveryParserTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.NightlyExecutionDiagnosticTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.NightlyNativeOwnershipTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.NightlyPolicyTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.NightlyPrerequisiteTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.NightlyProbeSupervisorTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.NightlyScriptsTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.NightlySummaryWitnessTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.NightlyVerificationContractTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.OrchestrationWatcherTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.PosixHarnessToolTests | Antiphon.Tests | Antiphon.TestHarness.Tests |
| Antiphon.Tests.Scripts.PostLandEarlyWarningTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.PostgresSnapshotJobTests | Antiphon.Tests | Antiphon.Desktop.Tests |
| Antiphon.Tests.Scripts.PostgresSnapshotTests | Antiphon.Tests | Antiphon.Desktop.Tests |
| Antiphon.Tests.Scripts.PwshPrivateCacheTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.QualificationCheckoutSourceTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.QualificationEtaTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.QualificationGraphTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.QualificationHeartbeatTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.QualificationHistoryTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.QualificationStopTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.QualificationSupervisorTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.QualificationTimingCaptureTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.QualificationTimingTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcBoundaryChunkIdTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcBoundaryPackTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcChunkInputDigestTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcCounterRefTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcDirtyLaunchOrderTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcDirtyOrderCSharpTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcExpectedSkipHistoryTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcFailedFirstExecutionTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcFailedFirstPlannerTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcForcedFullTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcFullTimingContractTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcFullWatchdogHarnessTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcFullWatchdogTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcHistoricalEvidenceTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcImpactSelectedClassTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcImpactSelectionTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcIncrementalLedgerTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcIncrementalShadowTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcInputOwnersMapTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcLedgerDurationTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcLedgerStatusTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcPortWrapperCasingTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcQualificationStatusTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcReleaseBaselineTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcRunEvidenceTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcShadowDirtyDifferentialTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcShadowSampleCSharpTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RcStoppedRunSeedTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RegisterPostgresSnapshotTests | Antiphon.Tests | Antiphon.Desktop.Tests |
| Antiphon.Tests.Scripts.ReleaseAuthorityTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleaseCandidateGitTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleaseCandidateTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleaseCutTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleaseGateAuthorityContractTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleaseGateE2EEvidenceTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.ReleaseGateFollowupTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleaseGatePlatformTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.ReleaseGatePolicyTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.ReleaseGatePublicationAuthorityTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleaseGateRegistrationTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleaseGateRunTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleaseGateStatusTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleaseImpactEnvelopeTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleaseImpactEvaluationTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleaseImpactRuntimeTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleaseImpactScriptTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleasePromoteTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleasePublishTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleaseSelectionAttemptTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleaseSelectionHopSeedTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleaseStatusTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.ReleaseTagAllocatorTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.RetiredTempContainerHostTests | Antiphon.Tests | Antiphon.ServerStack.Tests |
| Antiphon.Tests.Scripts.RollingProductionMountTests | Antiphon.Tests | Antiphon.ServerStack.Tests |
| Antiphon.Tests.Scripts.RunCheckpointRepeatScriptTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.RunCheckpointSourceScriptTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.RunnerLinuxCompilerPolicyTests | Antiphon.Tests | Antiphon.ServerStack.Tests |
| Antiphon.Tests.Scripts.ScriptHarnessLinuxOwnershipTests | Antiphon.Tests | Antiphon.TestHarness.Tests |
| Antiphon.Tests.Scripts.ScriptHarnessProcessContractTests | Antiphon.Tests | Antiphon.TestHarness.Tests |
| Antiphon.Tests.Scripts.ScriptHarnessProcessTests | Antiphon.Tests | Antiphon.TestHarness.Tests |
| Antiphon.Tests.Scripts.ScriptHarnessWindowsOwnershipTests | Antiphon.Tests | Antiphon.TestHarness.Tests |
| Antiphon.Tests.Scripts.Server2PostgresComposeTests | Antiphon.Tests | Antiphon.ServerStack.Tests |
| Antiphon.Tests.Scripts.Server2PostgresDeployTests | Antiphon.Tests | Antiphon.ServerStack.Tests |
| Antiphon.Tests.Scripts.ServerRepositoryMirrorsTests | Antiphon.Tests | Antiphon.ServerStack.Tests |
| Antiphon.Tests.Scripts.StageValueReportTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.TestSelectionCatalogTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.TestSelectionDependencyTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.TestSelectionExecutionTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.TestSelectionTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.ToolchainFloorWarningTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.UnrunClassWarningTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.Scripts.VolumeRetirementPublicationTests | Antiphon.Tests | Antiphon.ServerStack.Tests |
| Antiphon.Tests.Scripts.WatchQualTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.TestHelpers.CheckoutWarmupTests | Antiphon.Tests | Antiphon.Tests.Invariants |
| Antiphon.Tests.TestHelpers.CustomBuildOutputRefusalTests | Antiphon.Tests | Antiphon.TestHarness.Tests |
| Antiphon.Tests.TestHelpers.RcManifestIntegrationTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.TestHelpers.RcManifestJournalTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.TestHelpers.RcManifestRecoveryTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.TestHelpers.RcManifestScaleTests | Antiphon.Tests | Antiphon.Tests.Release |
| Antiphon.Tests.TestHelpers.TestAppHostPathTests | Antiphon.Tests | Antiphon.TestHarness.Tests |
| Antiphon.Tests.TestHelpers.TestDurationTripwireTests | Antiphon.Tests | Antiphon.TestHarness.Tests |
| Antiphon.Tests.TestHelpers.TestHelperOutputTests | Antiphon.Tests | Antiphon.TestHarness.Tests |
| Antiphon.Tests.TestHelpers.TestHelperRecordBuildTests | Antiphon.Tests | Antiphon.TestHarness.Tests |
| Antiphon.Tests.TestHelpers.TestPhaseSummaryTests | Antiphon.Tests | Antiphon.TestHarness.Tests |
| Antiphon.Tests.TestHelpers.WarmBuildReuseTests | Antiphon.Tests | Antiphon.TestHarness.Tests |

### Group 2 — Landing, worktree cleanup and task commits

134 classes with 1,491 methods and about 2,829 cases leave Antiphon.Tests, into nine existing projects and two new ones, Antiphon.Server.LandPublication.Tests (suite server-landpublication) and Antiphon.Server.TaskCommits.Tests (suite server-task-commits). Nothing of this is built or run yet.

| New project | Classes | Methods | Cases | What it takes |
|---|---:|---:|---:|---|
| Antiphon.Server.LandProtocol.Tests | 27 | 359 | 764 | the controlled protocol cases, approvals and requests, source freshness, and the server part of land verification |
| Antiphon.Server.WorktreeCleanup.Tests | 40 | 448 | 711 | guarded removal, retirement, card worktrees and mirrors, residue, repository maintenance, leases and children, branch deletion |
| Antiphon.Server.TaskCommits.Tests | 20 | 238 | 494 | new: gated commits, commit on settle, recovery obligations, stored reports, delegate worktrees, the merge branch and the generated artifacts of a land |
| Antiphon.Server.LandPublication.Tests | 15 | 169 | 326 | new: the publication itself, claims on an active source, adoption, stage outcomes, crash recovery of a land, repair sources and start refs |
| Antiphon.Server.Git.Tests | 14 | 137 | 280 | landing git, source identity, ignored nested repositories, recovery checkout, owned git processes; none of them names a type of Antiphon.Server |
| Antiphon.Server.LandCleanup.Tests | 7 | 44 | 104 | nested and bare repositories, retry after a refusal, ref retention, abandoned landings |
| Antiphon.Server.LandDelivery.Tests | 5 | 31 | 61 | refusals and failure notes, receipt replay |
| Antiphon.Server.PostLandMutation.Tests | 3 | 33 | 33 | admission, verification cleanup |
| Antiphon.Server.DesktopLegacyRelease.Tests | 1 | 24 | 30 | reflog salvage |
| Antiphon.Server.ReceiptScan.Tests | 1 | 5 | 23 | the scan destination |
| Antiphon.Tests.Scripts | 1 | 3 | 3 | the residue command |

The first new project is needed: no existing land project can take the publication classes and stay below an hour in the master nightly. The second one keeps the task commits and the worktree cleanup from rebuilding for each other.

**The lane change comes first**, in a commit of its own. Sixteen classes held the one-wide process limiter although they start only git in repositories they own; they carry GitProcessSpawnLimit now. Three of them made a junction with a child process, which DirectoryLink makes in process. The proposal counted seventeen. LandVerificationLeaseWindowTests is not one of them, because its window harness starts pwsh, so it stays strict. Without the change the publication chain alone is 9,016 recorded seconds, 150 minutes, and the worktree chain 3,512.

**Then the helper commits.** No helper is copied.

- To Antiphon.Tests.Support: the landing and removal worlds that are copied per case (FixtureWorldCopy is the copying half of PostLandWorldSnapshot), DesktopLegacyWorld, WorkspaceAdmissionWaitProbe, RepairSourceWorld with its two controlled git services, TurnSeeding, QueuedReceiptAssertions, LandRefusalDeliveryHarness, RemoteOnlyMovement, CompletedCardCleanupFixture, the report workspaces and FakeSessionRunnerClient. Fourteen projects drop their link to the last one. Its one use of the session runner assembly became the three format names of the contract.
- Nested in a test class before, now files of their own: GuardedRemovalHarness, WorktreeLandKit, LandApprovalSeeds, PublishedBranchDeletionKit, InMemoryTaskWorktreeRetirementStore and TemporaryDirectory. RetirementScratch stays in Antiphon.Tests and is compiled by link, like OwnedTempRoot, which has assembly hooks.
- Crash workers belong to the assembly that starts them. CrashWorkerProcess takes the assembly and its list of workers. Antiphon.Tests keeps two workers, for the Codex startup and the check compaction. The race, removal and protocol workers of a land are in LandPublication, the journal and retirement workers in WorktreeCleanup, and WorkerModeTests in both checks that a worker child exits before the shared store opens and that the list is complete.

**What changed for the projects that existed.** WorktreeCleanup and ReceiptScan get a database, and both run at most four tests at a time. WorktreeCleanup also uses the web kit and the script kit. Git, LandProtocol and WorktreeCleanup run a helper program from its own output folder. Git compiles the Linux policy witness, and TaskCommits does too. The assembly census builds and lists Git, LandProtocol and WorktreeCleanup, because five historical checkpoint rows recorded cases of classes that moved there. The gate check of CARD-1210 reads the sources of TaskCommits, where two of its rostered gates are. The fixed Merge subset has two more rows, for ReceiptScanDestinationIntegrationTests and AgentTaskLandNotificationRecoveryTests in their new projects, with the same classes and floors as before; the row of Antiphon.Tests keeps 11 cases.

**What decides the run time.** Seconds are recorded costs, most of them from October, and no price changed. The chain is the work under the one-wide process limiter after the lane change. The last column divides by the parallel cap or takes the chain, whichever is longer. LandCleanup is the one large project measured since: one run took 23 minutes, and its eleven repriced classes took half of what was recorded.

| Project | Moved seconds | With today's classes | Chain | Cap | At most, minutes |
|---|---:|---:|---:|---:|---:|
| Antiphon.Server.LandPublication.Tests | 10,643 | 10,643 | 2,345 | 4 | 44 |
| Antiphon.Server.TaskCommits.Tests | 1,158 | 1,158 | 733 | 4 | 12 |
| Antiphon.Server.LandProtocol.Tests | 4,920 | 10,858 | 2,720 | 4 | 45 |
| Antiphon.Server.LandCleanup.Tests | 1,843 | 8,474 | 163 | 4 | 35 |
| Antiphon.Server.LandDelivery.Tests | 122 | 2,066 | 504 | 1 | 34 |
| Antiphon.Server.WorktreeCleanup.Tests | 5,440 | 5,440 | 774 | 4 | 23 |
| Antiphon.Server.Git.Tests | 983 | 1,103 | 3 | none | 5 |
| Antiphon.Server.PostLandMutation.Tests | 631 | 5,742 | 3,391 | 1 | 96 |

- PostLandMutation is above an hour only on paper. One whole run took 11 minutes on the laptop, and its old rows still say 85.
- Two prices of October have to be measured first. LandNonCodeSkipTests has 2,088 seconds for 42 cases, and it has 130 cases now. AgentTaskLandCheckpointWorkerTests has 1,560 seconds for two cases, the undivided price of an older class. They are most of the chains of LandProtocol and LandPublication.
- The rest of the chains are real child processes.

**These stay**, with 196 cases in 19 classes, besides the 17 classes of the ref-only cleanup (85 cases) and the 16 of the workspace slots (193):

- Decided during the move. ServerGitProcessTests, C0824DesktopLegacyReleaseSettingsTests, CardWorktreeCleanupRecoveryTests and LandingProtocolHarnessTests have a method that the CARD-2082 roster defers, so the assembly census has to load their project. Three of the four projects are loaded now, for the reason below; only the desktop one is not. These three classes can follow later at no cost. WorktreeNoFollowDeleteTests and WorktreeLockDiagnosticsWindowsTests are named as types by checks that belong to this assembly. WorktreeListParsingTests shares a file with WorkspaceInfoTests.
- LandNonCodeSkipInvariantTests. Moving it would add an owner to the invariant part of every Merge. It keeps the one method it used from its other half.
- AgentTaskLandContractEndpointTests and the two C0747 endpoint classes boot the whole host. They go with group 5.
- Five InterimVerification classes and LandEvidenceWarningDeliveryTests use C544World, the world of the review evidence. They go with group 5.
- DelegateBranchDeliveryTests and SourceLandingCapabilityDeferTests use the fixtures of the dispatch base guard and go with group 4. TerminalTaskResidueTests goes with the replies.
- The ref-only cleanup and the workspace slots waited for the helper commits of group 3 and went with 3a. RunnerSyncKit, RemoteWorkspacePreparerFixture and RunnerSettlementWorld belong to the runner settlement, and 6, 6 and 5 files outside use them. C0824PublishedBranchDeletionTests needs none of them and moved.

MatrixChildReceiptTests came along with TaskCommits, because it uses the web host of AgentTaskCommitEndpointTests. DelegationWorkspaceBoundaryTests has a file of its own now; the other nine classes of DelegationUnitTests.cs stay.

The checkpoint tool redirects the plan rows that name these classes. Rows in tables that the tool already refuses keep the old project name.

The projects do not depend on each other, so a landing can stop after any of the move commits. The table names every moved class, for repairs while a release run still reports the old project:

| Class | Old project | New project |
|---|---|---|
| Antiphon.Tests.Application.AbandonedLandingReconcilerTests | Antiphon.Tests | Antiphon.Server.LandCleanup.Tests |
| Antiphon.Tests.Application.AgentReportStoreBudgetTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.AgentReportStoreLoadTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.AgentReportStoreTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.AgentTaskCommitEndpointTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.AgentTaskLandActiveSourceClaimTests | Antiphon.Tests | Antiphon.Server.LandPublication.Tests |
| Antiphon.Tests.Application.AgentTaskLandAdoptionTests | Antiphon.Tests | Antiphon.Server.LandPublication.Tests |
| Antiphon.Tests.Application.AgentTaskLandApprovalRequestTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.AgentTaskLandBareRepositoryCleanupTests | Antiphon.Tests | Antiphon.Server.LandCleanup.Tests |
| Antiphon.Tests.Application.AgentTaskLandBoundaryControlledTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.AgentTaskLandCheckpointWorkerTests | Antiphon.Tests | Antiphon.Server.LandPublication.Tests |
| Antiphon.Tests.Application.AgentTaskLandNestedRepositoryCleanupTests | Antiphon.Tests | Antiphon.Server.LandCleanup.Tests |
| Antiphon.Tests.Application.AgentTaskLandNotificationRecoveryTests | Antiphon.Tests | Antiphon.Server.LandPublication.Tests |
| Antiphon.Tests.Application.AgentTaskLandPublicationTests | Antiphon.Tests | Antiphon.Server.LandPublication.Tests |
| Antiphon.Tests.Application.AgentTaskLandRecoveryTests | Antiphon.Tests | Antiphon.Server.LandPublication.Tests |
| Antiphon.Tests.Application.AgentTaskLandRefusedRetryTests | Antiphon.Tests | Antiphon.Server.LandCleanup.Tests |
| Antiphon.Tests.Application.AgentTaskLandRequestTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.AgentTaskLandStageOutcomeTests | Antiphon.Tests | Antiphon.Server.LandPublication.Tests |
| Antiphon.Tests.Application.AgentTaskLandTargetRaceFakeTests | Antiphon.Tests | Antiphon.Server.LandPublication.Tests |
| Antiphon.Tests.Application.AgentTaskLandingStateTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.AgentTaskLocalMergeSafetyTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.C0747LandReceiptReplayTests | Antiphon.Tests | Antiphon.Server.LandDelivery.Tests |
| Antiphon.Tests.Application.C0824PublishedBranchDeletionTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.C1708ReflogSalvageTests | Antiphon.Tests | Antiphon.Server.DesktopLegacyRelease.Tests |
| Antiphon.Tests.Application.C1818RepositoryMaintenanceStatusTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.C2696BuildOutputPruneNativeTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.C2696BuildOutputPruneTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.CardDoneWorktreeCleanupTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.CardWorktreeCleanupExecutorUnitTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.CardWorktreeCleanupServiceUnitTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.CardWorktreeMirrorBindingTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.CardWorktreeMirrorCleanupTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.CardWorktreeMirrorReceiptUnitTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.CommitOnSettlePolicyResolverTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.CommitOnSettlePolicyTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.CommitRecoveryObligationsLoaderTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.CommitRecoveryObligationsTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.CommitRecoveryObligationsUnitTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.DelegationWorkspaceBoundaryTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.DelegationWorktreeServiceUnitTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.DelegationWorktreeTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.GatedCommitServiceTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.LandApprovalUnitTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.LandCompletionFactsUnitTests | Antiphon.Tests | Antiphon.Server.LandDelivery.Tests |
| Antiphon.Tests.Application.LandConflictFileSummaryTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.LandConflictResolverSpawnTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.LandDispatchHandoffTests | Antiphon.Tests | Antiphon.Server.LandPublication.Tests |
| Antiphon.Tests.Application.LandFailureDiagnosticTests | Antiphon.Tests | Antiphon.Server.LandDelivery.Tests |
| Antiphon.Tests.Application.LandFailureDiagnosticUnitTests | Antiphon.Tests | Antiphon.Server.LandDelivery.Tests |
| Antiphon.Tests.Application.LandGeneratedArtifactTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.LandMergeBranchWitnessTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.LandMergeWriterTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.LandNonCodeSkipTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.LandRecoveryWitnessUnitTests | Antiphon.Tests | Antiphon.Server.LandCleanup.Tests |
| Antiphon.Tests.Application.LandRefRetentionTests | Antiphon.Tests | Antiphon.Server.LandCleanup.Tests |
| Antiphon.Tests.Application.LandRefusalDeliveryWitnessTests | Antiphon.Tests | Antiphon.Server.LandDelivery.Tests |
| Antiphon.Tests.Application.LandReplacementApprovalTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.LandRequestWriteDiagnosticTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.LandRestartReplayTests | Antiphon.Tests | Antiphon.Server.LandPublication.Tests |
| Antiphon.Tests.Application.LandSourceIdentityTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Application.LandVerificationBuildSlotTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.LandVerificationFailureTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.LandVerificationLeaseWindowTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.LandVerifyFolderReleaseTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.LandWarmArtifactsTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.LandingProtocolGuardTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.LandingProtocolGuardUnitTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.LandingTransactionTests | Antiphon.Tests | Antiphon.Server.LandCleanup.Tests |
| Antiphon.Tests.Application.MatrixChildReceiptTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.Application.MergeHelperOutcomeUnitTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.PostLandMutationAdmissionTests | Antiphon.Tests | Antiphon.Server.PostLandMutation.Tests |
| Antiphon.Tests.Application.PublishedBranchDeletionDependentsUnitTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.PublishedBranchDeletionServiceUnitTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.ReceiptScanDestinationIntegrationTests | Antiphon.Tests | Antiphon.Server.ReceiptScan.Tests |
| Antiphon.Tests.Application.RepairSourceDispatchTests | Antiphon.Tests | Antiphon.Server.LandPublication.Tests |
| Antiphon.Tests.Application.RepairSourceLandRefusalTests | Antiphon.Tests | Antiphon.Server.LandPublication.Tests |
| Antiphon.Tests.Application.RepairSourceRecoveryLandingTests | Antiphon.Tests | Antiphon.Server.LandPublication.Tests |
| Antiphon.Tests.Application.RepairSourceSettlementTests | Antiphon.Tests | Antiphon.Server.LandPublication.Tests |
| Antiphon.Tests.Application.RepositoryGitMaintenanceTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.RepositoryLeaseWaitersWiringTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.RepositoryMaintenanceTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.SettlementSyncDebtLandingTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.SourceLandingAdmissionTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.StartRefAvailabilityTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Application.StartRefRepairAdoptionTests | Antiphon.Tests | Antiphon.Server.LandPublication.Tests |
| Antiphon.Tests.Application.TaskWorktreeRetirementPolicyTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.TaskWorktreeRetirementTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.UnclaimedWorktreeCreationTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.VerificationCleanupPostgresTests | Antiphon.Tests | Antiphon.Server.PostLandMutation.Tests |
| Antiphon.Tests.Application.VerificationCleanupServiceTests | Antiphon.Tests | Antiphon.Server.PostLandMutation.Tests |
| Antiphon.Tests.Application.WorktreeCleanupJournalTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.WorktreeHealthServiceTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.WorktreeHealthServiceUnitTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.WorktreeLandingCleanupRetryTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.WorktreeResidueCandidateRowTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.WorktreeResidueEndpointTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.WorktreeResiduePublicationLaneTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.WorktreeResidueRecoveryTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.WorktreeResidueRegistrationTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.WorktreeResidueScriptTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Application.WorktreeResidueSweepTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.WorktreeResidueSweepUnitTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.WorktreeRetirementCrashWorkerModelTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.WorktreeRetirementRaceTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Infrastructure.CompletedCardWorktreeRemovalTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Infrastructure.LandRecoveryCheckoutTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.LandRecoveryIgnoredNestedRepositoryTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.LandRecoveryIgnoredObstructionTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.LandVerificationWindowNativeTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Infrastructure.LandVerificationWindowTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Infrastructure.LandingGitBatchingTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Infrastructure.LandingGitProfileTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.LandingGitTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.LandingRegistrationFreshnessTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.LandingRemovalPolicyControlTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Infrastructure.LandingSourceFreshnessTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.Infrastructure.LinuxOwnedGitProcessTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.OwnedProcessTreeTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.RepositoryChildAdmissionTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Infrastructure.RepositoryChildJournalInspectorTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Infrastructure.RepositoryChildRecoveryTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Infrastructure.RepositoryFenceObserverTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.RepositoryLeaseWindowsBoundaryTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.RepositoryMutationLeaseDescribeTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.RepositoryMutationLeaseOwnerTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Infrastructure.RepositoryMutationLeaseTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Infrastructure.SettledWorktreeRemovalTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Infrastructure.StartRefGitDirectoryCleanupTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.WorktreeGuardedCleanupTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Infrastructure.WorktreeManagerStartRefLocalOnlyTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.WorktreeRemovalAuthorityTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Migrations.CommitOnSettleModelTests | Antiphon.Tests | Antiphon.Server.TaskCommits.Tests |
| Antiphon.Tests.TestHelpers.ControlledLandingGitTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |
| Antiphon.Tests.TestHelpers.ControlledLandingRemovalReadTests | Antiphon.Tests | Antiphon.Server.LandProtocol.Tests |

### Group 3a — Runners, the ref-only cleanup and the workspace slots

105 classes with 794 methods and about 987 cases leave Antiphon.Tests, into two existing projects and a new one, Antiphon.Server.RunnerSettlement.Tests (suite server-runner-settlement). Nothing of this is built or run yet.

| New project | Classes | Methods | Cases | What it takes |
|---|---:|---:|---:|---|
| Antiphon.Server.RunnerSettlement.Tests | 51 | 442 | 592 | new: the sync of runner worktrees, settlement and its debt, the preparation of a remote workspace, rolling runners, 16 classes of the ref-only cleanup, the 16 of the workspace slots |
| Antiphon.Server.RunnerCapacity.Tests | 32 | 193 | 204 | the default runner, task platforms, runner alarms, retirement, credential probes |
| Antiphon.Server.PhoneHome.Tests | 22 | 159 | 191 | launch transport, restart resume, spills, several runners, exit evidence, the read poll |

**More than the proposal had.** It counted 69 classes with 704 cases. The ref-only cleanup (17 classes, 85 cases) and the workspace slots (16, 193) use the same fixtures and need no further project, and they make the batch about 40% larger, not twice as large. C0824BranchRefsDeliveryTests is the one ref-only class that goes to PhoneHome, because its recipient is the world of PhoneHomeMirrorJoinTests. OutboundConversionPublicCreateTests and CardPlatformTests share a file with classes that move to RunnerCapacity and go with them.

**The lane change comes first**, in a commit of its own. Eight classes held the one-wide process limiter although they start only git in repositories they own; they carry GitProcessSpawnLimit now: PendingSettlementDeliveryTests, RunnerCompletionProgressTests and the ref-only classes Boundary, Debt, Deliverable, Identity, Read and Receipt. C0824RefOnlyLandingTests starts only git too but stays strict: beside other git classes its slowest case takes 41 s instead of 21 s on a laptop, with a limit of 60 s. The other eight ref-only classes with the limiter stay strict as well.

**Then the helper commits.** No helper is copied. To Antiphon.Tests.Support go RunnerSyncKit, RemoteWorkspacePreparerFixture, RefOnlyDispatchFixture, RunnerSettlementWorld, RefOnlyWorkspaceTestSetup, DefaultRunnerKit, RollingRunnerSettings, InMemoryRunnerDefaultSettingsStore, AgentControlServiceFixture, AgentSupervisionHarness, InMemoryWatchdogStore, C544World with its delivery rig and fault, BlockedTaskParkFixture, DispatchBaseGuardFixture, InternalDecisionFixtures and DecisionQuestionTestService.

**Fixtures that start the session runner in process** cannot go there, because Support does not reference it. Each belongs to one test project now and the others compile it by link: Card1619ConsumerFixture and Card1619NativeExitFixture to PhoneHome, RunnerSeatReleaseFixture and BlockedTaskParkReleaseFixture to TaskParking, CompletedCardMirrorFixture to RunnerSettlement. C0824SlotTransportWorld stays in Antiphon.Tests, because C1677RetentionServerTests uses it there.

**What changed besides.**

- RunnerSettlement and PhoneHome compile the Linux policy witness, because five classes of each have a platform exclusion. The witness is a repository invariant, so every Merge builds these two projects as well.
- RefOnlyDispatchFixture shares one seed repository and one phone-home host per run. The hook of RunnerSettlement disposes them, and that of Antiphon.Tests still does it for its own users.
- The assembly census builds and lists RunnerCapacity, for the historical checkpoint rows of the default runner. The roster check of CARD-2082 reads PhoneHome and RunnerSettlement too. PhoneHomeCompletedCardTransportInvariantTests moved with its other half, so that both stay in one project.
- C0824TransportLimiterTests is in both projects. The half that checks the slot rigs went with them, the half for the retention rig stays. No other method changed its class and none is lost.
- The plan of CARD-1037 builds RunnerCapacity and Antiphon.Tests in two rows now, because its classes are in both.

**What decides the run time.** Seconds are recorded costs and no price changed. Only 38 of the 105 classes have one. The chain is the work under the one-wide process limiter after the lane change.

| Project | Moved seconds | With today's classes | Chain | Cap | At most, minutes |
|---|---:|---:|---:|---:|---:|
| Antiphon.Server.RunnerSettlement.Tests (new) | 1,723 | 1,723 | 97 | 4 | 12, without the 43 classes that have no price |
| Antiphon.Server.RunnerCapacity.Tests | 803 | 1,401 | 18 | 4 | 6 |
| Antiphon.Server.PhoneHome.Tests | 334 | 877 | 31 | none | 5 |

- In RunnerSettlement only 8 of 51 classes have a price. None of the ref-only cleanup and the workspace slots has one, and none of the thirteen classes that hold the strict limiter as a class; the 97 seconds of the chain are PhoneHomeRollingRunnerTests alone. The first timed run has to say how long that chain is.
- 1,418 of its seconds are on the git lane, two to four at a time. The number above takes two.

**What stays.** SettlementSyncDebtSchemaTests, because the CARD-2082 roster defers it and the assembly census would have to load one more project. The 19 classes of group 2 that wait for another group are unchanged.

The table names every moved class, for repairs while a release run still reports the old project:

| Class | Old project | New project |
|---|---|---|
| Antiphon.Tests.Api.C2531HeldSyncDebtTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824BranchRefsDeliveryTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.C0824RefOnlyBoundaryTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824RefOnlyCleanupTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824RefOnlyConsumerTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824RefOnlyContinuationTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824RefOnlyDebtTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824RefOnlyDeliverableTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824RefOnlyGateTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824RefOnlyIdentityTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824RefOnlyLandingTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824RefOnlyNativeTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824RefOnlyPreparationTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824RefOnlyProducerLifecycleTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824RefOnlyProvisionTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824RefOnlyReadTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824RefOnlyReceiptTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824RefOnlySyncTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824TransportGitTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824WindowsSlotAdmissionTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824WindowsSlotCheckoutTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824WorkspaceSlotRoleGateTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824WorkspaceSlotRoleSettingsTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C0824WorkspaceSlotServerTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C1656RecordReleaseHardeningTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C1960QuarantineReleaseRouteTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C1964RecoveryPumpStallTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.C2140DesktopWorkspaceSlotRouteTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C2440WorkspacePoolVisibilityTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C2531CheckoutDebtEpisodeTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C2546WorkspaceSlotObservationTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C2549TerminalLeaseReleaseTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C2682PendingSlotReleaseTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.Card1619ExitConsumerTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.Card1619ExitPersistenceTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.Card1619ExitPolicyTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.Card1619StopAttributionTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.Card1761RunnerReadPollTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.CardPlatformTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.ClaudeCredentialProbeDispatcherTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.CodexPhoneHomeCreateTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.CodexPhoneHomeProjectionTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.DefaultRunnerCreateTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.DefaultRunnerEligibilityTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.DefaultRunnerPinTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.DefaultRunnerRerouteTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.DurableRunnerSpillReceiptTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.GrokCredentialProbeDispatcherTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.MultiRunnerDirectoryTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.MultiRunnerProjectionTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.MultiRunnerRecoveryTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.NativeWindowsRunnerProjectionTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.OutboundConversionPublicCreateTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.PendingSettlementDeliveryTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.PhoneHomeCompletedCardTransportTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.PhoneHomeLaunchTransportTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.PhoneHomeMirrorJoinTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.PhoneHomeRestartResumeTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.PhoneHomeRollingRunnerTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.RemoteCompletionSpillTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.RemoteExecutableLaunchTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.RemotePoolFollowUpAdmissionTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RemoteSpillCourierUnitTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.RemoteWorkspacePreparationUnitTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.RemoteWorkspacePreparerTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.RemoteWorkspaceReadinessTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.RemoteWorkspaceReadinessUnitTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.RemoteWorkspaceServiceUnitTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.RemoteWorktreeMirrorTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.RunnerAlarmCoordinatorTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RunnerAlarmCoordinatorUnitTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RunnerAlarmDeliveryTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RunnerAlarmHostedServiceTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RunnerAlarmNotifierTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RunnerAlarmWiringTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RunnerCatalogueTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RunnerCompletionProgressTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.RunnerDefaultMigrationTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RunnerDefaultPlacementTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RunnerDefaultSettingsTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RunnerDefaultSettingsUnitTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RunnerDefaultsWireTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RunnerGrokCredentialProbeDispatcherTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RunnerRetireJobTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RunnerRetireJobUnitTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RunnerRetireServiceUnitTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RunnerSettlementSyncTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.RunnerStateAlarmExclusionTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.RunnerStateServiceUnitTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |
| Antiphon.Tests.Application.RunnerSyncLeaseFairnessTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.RunnerTaskSettlementTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.RunnerWorktreeRetentionServiceUnitTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.SettlementSyncDebtPolicyTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.SettlementSyncRecoveryTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.SettlementSyncRecoveryUnitTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.SharedWriterLeaseProjectionTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.TaskPlatformDispatchTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.TaskPlatformPersistenceTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.TaskPlatformPlacementTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.TaskPlatformWireTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.WindowsGrokRoutingPolicyTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.WorkspaceAdmissionContentionTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.WorkspaceSlotReleaseEligibilityTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.WorkspaceUseAdmissionUnitTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Invariants.PhoneHomeCompletedCardTransportInvariantTests | Antiphon.Tests | Antiphon.Server.PhoneHome.Tests |


### Group 3b — Sessions and providers

158 classes with 1,281 methods and about 1,985 cases leave Antiphon.Tests, into seven existing projects and a new one, Antiphon.Server.Sessions.Tests (suite server-sessions). Nothing of this is built or run yet.

| New project | Classes | Methods | Cases | What it takes |
|---|---:|---:|---:|---|
| Antiphon.Server.Sessions.Tests | 80 | 732 | 1,164 | new: launch, runtime activity, session state and its projection, transcripts, reconciliation, runtime actions, the rules file for Grok sessions |
| Antiphon.Tests.Tui | 32 | 182 | 278 | screens and adapters of Grok, Codex and Claude, input ceilings, the deliveries through a real pty |
| Antiphon.Server.SessionQueue.Tests | 24 | 205 | 250 | watchdogs, notes, parked messages |
| Antiphon.Server.Hosting.Tests | 9 | 28 | 29 | database rate and metrics, compiled queries, the operator shutdown |
| Antiphon.Server.Routing.Tests | 6 | 89 | 204 | model aliases and ladders, the dispatch of Grok and Codex delegates |
| Antiphon.Server.Herdr.Tests | 5 | 35 | 49 | placement, observation, channel parity |
| Antiphon.Server.RemoteControl.Tests | 1 | 9 | 9 | recovery through a real pty |
| Antiphon.Server.StandingSessions.Tests | 1 | 1 | 2 | the specialist role contract |

**One project for the sessions, not two.** The limit for a cut was about 1,200 cases or a strict lane of 30 minutes. Sessions has 1,164 cases and 585 recorded seconds in the strict lane. It is close to the first limit. If it grows, the natural cut is the rules file for Grok sessions with the pty queue tests.

**Against the proposal.** GrokRulesMidTurnReachTests (10 cases) came to master after the base of this stack and moved to Sessions at the rebase. WindowsDeliveryFixtureWitnessTests goes along to Tui, because it checks only fixtures of the classes that move there.

**No lane change.** Every class that moved keeps its limiter, its NotInParallel keys and its platform markers. The classes in the strict lane start a pty host, a fake agent, a worker, a web host or a scratch repository.

**The helper commits.** No helper is copied.

- Nested in a test class before, now files of their own: GrokDelegateWorld with its recording client and API relay, DelegateLaunchSpecKit, ClaudeEffortRunner, GrokStartupFixture, OwnedPtyWitness and AgentTaskApiHost. PtyInlineCeilingTests, SubagentNotificationTests, TranscriptLocalCommandEchoTests, CompletionHeaderOverlapTests and DelegationRetryEventKindTests shared a file with classes of another area.
- To Antiphon.Tests.Support: TranscriptHotPathFixture, SessionStateTestFixture, QueryBudget, Card0714Transcript, ConfirmedTranscript, LocalRunnerDirectory, NativePtyDiagnostics, TranscriptCommandCapture, EscalateClockHistoricalFixture, GrokRulesLaunchReadRefusalFixture, DelegateLaunchSpecKit and ScriptedClaudeInputGuard.
- Compiled by link, because the live classes that stay use them too or because they start the session runner in process: DirectSessionRunnerClient, TestOwnedPtyHost, RemoteControlPtyLane, SessionQueueTranscriptPump, UnownedLaunches, GrokDelegateWorld, ClaudeEffortRunner, OwnedPtyWitness, C1011GrokQualification, ParallelWorlds and the two Grok frame fixtures, which stay beside their data files. AbsenceCertificateShape stays linked, because Antiphon.Server.Boot.Tests does not reference Support, and ScriptedCodexRunnerClient belongs to Sessions and is linked by Tui and Antiphon.Agents.Codex.Tests for the same reason.

**What changed besides.**

- Sessions, Herdr and RemoteControl start a pty host now. On Linux its executable comes from OwnedPtyHost.targets, which they import. PhoneHome and RunnerSettlement have needed it since group 3a, for Card1619NativeExitFixture; a commit of its own adds it there.
- The assembly census reads Herdr, for the CARD-2082 row of HerdrPlacementSettingsTests, and Sessions, for the one of the live runner limiter check.
- The Codex startup worker belongs to Sessions, with its own list of workers and WorkerModeTests. Antiphon.Tests keeps one worker, for the check compaction. ProcessSpawnLimitTests.Live_runner_send_input_method_carries_the_limiter is in WorkerModeTests of Sessions, with its class. No other method changed its class and none is lost.
- Three checks of Antiphon.Tests read the source of a moved class instead of its type: the boot-stall and the absence-evidence documentation tests and C2068_Windows_rc_selects_native_session_launchers, which looks at suite tui now.
- The mirror check of the resilience project finds StaleWorkingTranscriptWatchdogTests in Sessions, and so does its selection set.
- Sessions does not compile the Linux policy witness, because none of its classes has a Linux-only exclusion. A Merge still builds two more projects, Sessions and Herdr, because the assembly census reads them.

**What decides the run time.** Seconds are recorded costs and no price changed. 62 of the 158 classes have one. The chain is the work under the one-wide process limiter. The last column divides by the cap or takes the chain, whichever is longer, and leaves out the classes without a price.

| Project | Moved seconds | With today's classes | Chain | Cap | At most, minutes | Without a price |
|---|---:|---:|---:|---:|---:|---:|
| Antiphon.Server.Sessions.Tests (new) | 1,685 | 1,685 | 585 | 4 | 10 | 44 of 80 |
| Antiphon.Tests.Tui | 1,426 | 1,448 | 1,377 | none | 23 | 19 of 32 |
| Antiphon.Server.SessionQueue.Tests | 386 | 856 | 6 | none | 5 | 17 of 24 |
| Antiphon.Server.Routing.Tests | 0 | 837 | 0 | 1 | 14 | 6 of 6 |
| Antiphon.Server.StandingSessions.Tests | 4 | 771 | 35 | 1 | 13 | 0 of 1 |
| Antiphon.Server.Herdr.Tests | 99 | 177 | 144 | 1 | 3 | 3 of 5 |
| Antiphon.Server.RemoteControl.Tests | 58 | 122 | 58 | 1 | 2 | 0 of 1 |
| Antiphon.Server.Hosting.Tests | 13 | 13 | 0 | none | 1 | 7 of 9 |

- CodexCliObservationTests and CodexCliObservationGapTests are 968 seconds of the chain of Tui. They run one at a time under two keys.
- The strict lane of Sessions holds three classes without a price: CodexStartupDeliveryTests (62 cases), AgentSessionServiceIntegrationTests (25) and SessionRuntimeActionLogVolumeTests (2). Routing runs one test at a time and gets 204 cases without a price.
- AgentTaskDeliveryWatchdogTests runs alone in its assembly for 227 seconds.
- SessionStatePinQueryTests and TranscriptHotPathQueryTests read the statistics of the database server. Check them with the cap of four.

The classes without a price:

- Sessions: AgentSessionLaunchComposerUnitTests, AgentSessionLaunchQueueUnitTests, AgentSessionRuntimeBoundedReadTests, AgentSessionServiceIntegrationTests, CodexStartupDeliveryTests, GrokRulesChannelTests, GrokRulesCompositionTests, GrokRulesInitializationTests, GrokRulesLiveEvidenceTests, GrokRulesMidTurnReachTests, GrokRulesPrepareLaunchReadRefusalTests, GrokRulesQueueBarrierTests, GrokRulesReplayMatrixTests, GrokRulesResumeMigrationTests, LaunchHandoffDeadlineTests, LocalCommandRecordTests, PromptSpanOutcomeReadTests, PromptSpanOutcomeTests, RestartFailureClassificationTests, RunnerGrokAdapterReadRefusalTests, RuntimeActionClaimQueryTests, SessionHealthServiceUnitTests, SessionOwnerLookupUnitTests, SessionReAdoptionStateTests, SessionReconciliationExitEvidenceTests, SessionReconciliationPolicyTests, SessionReconciliationServiceTests, SessionRunnerCatalogueUnitTests, SessionRunnerHttpGrokRulesReadRefusalTests, SessionRuntimeActionDiscoveryTests, SessionRuntimeActionLogVolumeTests, SessionStatePinQueryTests, SessionStateSnapshotCompactionTests, SessionTranscriptRedactionTests, SessionTranscriptSummaryAppendCostTests, SessionTranscriptSummaryAppendTests, SessionTranscriptTraceServiceUnitTests, StaleWorkingTranscriptRecoveryUnitTests, StaleWorkingTranscriptWatchdogTests, SubagentNotificationTests, TranscriptLocalCommandEchoTests, TranscriptPromptSpanTests, TranscriptPromptSpanUnitTests, WorkingTranscriptRecoveryTests.
- Tui: Card1277PtyHostFixtureTests, DialogDeliveryAdmissionTests, GrokComposerScreenTests, GrokDeliveryShapeTests, GrokFreshWorktreeQualificationTests, GrokLinuxStartupReadinessTests, GrokNativeSessionResumeTests, GrokQuestionPopupTests, GrokStartupReadiness1092Tests, GrokStartupReadinessTests, GrokStartupSizeTests, PtyDeliveryCeilingsTests, PtyInlineCeilingTests, RunnerGrokAdapterReadyTests, RunnerGrokAdapterSignInPromptTests, SessionRunnerAbsenceEvidenceClientTests, TypedBodySpillTests, UnixDelegateLaunchArgvTests, WindowsDeliveryFixtureWitnessTests.
- SessionQueue: C2719CallerNoteCollectTests, C2719CallerNoteRouteTests, CallerWakePolicyTests, CompletionHeaderOverlapTests, CompletionNoteWorkQueueTests, DeliveryUnverifiedDiagnosticTests, DeliveryWatchdogConditionalFailTests, LegacyCheckNotePublicationUnitTests, LinkedUnattemptedQueueWakeTests, ParkedMessageSweepServiceTests, ParkedMessageSweepUnitTests, PendingNoteWithholdTests, QueuedInputWatchdogTests, QueuedInputWatchdogUnitTests, ReadyGateFailureNoticeDeliveryTests, SessionDeliveryProfileUnitTests, TurnEndGapRestartDeliveryTests.
- Routing: ClaudeEffortByRoleDispatchTests, CodexDelegateDispatchTests, CodexGpt63AstraTests, GrokDelegateDispatchTests, ModelAliasTests, ModelLevelAliasDisplayTests.
- Hosting: DbRateAvailabilityTests, DbRateEndpointTests, DbRateSamplerWiringTests, EfCompiledQueryCacheTests, EfProductionClockQueryTests, OperatorShutdownCoordinatorTests, OperatorShutdownCoordinatorUnitTests.
- Herdr: HerdrLaunchReadRefusalTests, HerdrPlacementPreflightTests, HerdrRunnerObservationTests.

**What stays, and why.** 30 classes with 166 cases.

- 21 live canaries with 89 cases: CallerWakeTests, Card0168InteractiveProbeTests, ClaudeAdapterIntegrationTests, ClaudeEffortPromptCanaryTests, ClaudeHerdrRealCliStubProxyCanaryTests, ClaudeRealCliStubProxyCanaryTests, CodexBootPointerCanaryTests, CodexProviderEndpointProjectionTests, FakeLlmApiSelfTests, GrokRealCliStubProxyCanaryTests, GrokRulesAutoCompactionCalibrationTests, GrokRulesCompactionAcceptanceTests, GrokRulesDispatchAcceptanceTests, GrokRulesHerdrAcceptanceTests, GrokRulesLiveMappedDispatchTests, GrokRulesNativeReadWireTests, GrokSizeCaptureTests, ProviderEndpointSentinelCanaryTests, RunnerGrokAdapterReadyTestsPty, SlashCommandMenuReconciliationTests and SpecialistToolPolicyTests. The live lane catalogue, its rc exclusions, the gate scanner and the plan rows of the live lanes name Antiphon.Tests for them. They can follow as one commit that moves the catalogue too.
- DelegateWatchDeliveryTests, 4 cases. It runs the delegate command in process and is the only queue class that needs Antiphon.Nightly; with that reference every edit there would rebuild and select the queue tests. Antiphon.OperatorCli.Tests owns the other delegate command tests but has no server and no database. SessionQueue links its API host, AgentTaskApiHost.
- CheckCompactionCrashTests and CheckNoteDeliveryHandoffTests, 39 cases. TestDbFixtureLazyInitializationTests starts the worker of the first one, and Antiphon.Tests must keep one worker for its own checks.
- Six classes with 34 cases that the CARD-2082 roster defers: LaunchModelArgumentAppenderTests, GrokLinuxBlockingPromptTests, UnixDeliveryCeilingTests, CodexGpt62LadderTests, SettlementSyncDebtSchemaTests and DbRateSamplerTests. The assembly census would have to load more projects for them.

The table names every moved class, for repairs while a release run still reports the old project:

| Class | Old project | New project |
|---|---|---|
| Antiphon.Tests.Agents.Card1277PtyHostFixtureTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Agents.ClaudeAdapterEffortPromptTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Agents.DirectSessionRunnerClientDisposalTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Agents.GrokFreshWorktreeQualificationTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Agents.GrokLinuxStartupReadinessTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Agents.GrokStartupReadiness1092Tests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Agents.GrokStartupReadinessTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Agents.GrokStartupSizeTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Agents.RunnerClaudeAdapterEffortPromptTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Agents.RunnerGrokAdapterReadyTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Agents.RunnerGrokAdapterSignInPromptTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Agents.RunnerGrokAdapterTrustPromptTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Agents.SessionRunnerAbsenceEvidenceClientTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Agents.SessionRunnerRuntimeTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Api.C2719CallerNoteRouteTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Api.OperatorShutdownEndpointTests | Antiphon.Tests | Antiphon.Server.Hosting.Tests |
| Antiphon.Tests.Application.AgentSessionBackendTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.AgentSessionCancelledTurnTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.AgentSessionInterruptedLaunchResumeTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.AgentSessionLaunchComposerUnitTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.AgentSessionLaunchFailureTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.AgentSessionLaunchQueueOwnershipTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.AgentSessionLaunchQueueUnitTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.AgentSessionRuntimeActivityTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.AgentSessionRuntimeBoundedReadTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.AgentSessionRuntimeTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.AgentSessionServiceIntegrationTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.AgentSystemPromptLaunchTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.AgentTaskDeliveryWatchdogTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.C2719CallerNoteCollectTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.CallerWakePolicyTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.ClaudeDialogDeliveryTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Application.ClaudeEffortByRoleDispatchTests | Antiphon.Tests | Antiphon.Server.Routing.Tests |
| Antiphon.Tests.Application.Codex.CodexCliObservationGapTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Application.Codex.CodexCliObservationTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Application.CodexDelegateDispatchTests | Antiphon.Tests | Antiphon.Server.Routing.Tests |
| Antiphon.Tests.Application.CodexGpt63AstraTests | Antiphon.Tests | Antiphon.Server.Routing.Tests |
| Antiphon.Tests.Application.CodexStartupDeliveryTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.CompletionHeaderOverlapTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.CompletionNoteDurableSweepTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.CompletionNoteWorkQueueTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.DbRateEndpointTests | Antiphon.Tests | Antiphon.Server.Hosting.Tests |
| Antiphon.Tests.Application.DelegationBriefCeilingPtyTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Application.DeliveryUnverifiedDiagnosticTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.DeliveryWatchdogConditionalFailTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.DialogDeliveryAdmissionTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Application.EfCompiledQueryCacheTests | Antiphon.Tests | Antiphon.Server.Hosting.Tests |
| Antiphon.Tests.Application.EfProductionClockQueryTests | Antiphon.Tests | Antiphon.Server.Hosting.Tests |
| Antiphon.Tests.Application.GrokComposerScreenTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Application.GrokDelegateDispatchTests | Antiphon.Tests | Antiphon.Server.Routing.Tests |
| Antiphon.Tests.Application.GrokDelegateEndToEndTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Application.GrokDeliveryShapeTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Application.GrokNativeSessionResumeTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Application.GrokQuestionPopupTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Application.GrokRulesChannelTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.GrokRulesCompactionRecoveryTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.GrokRulesCompactionTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.GrokRulesCompositionTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.GrokRulesFailureTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.GrokRulesInitializationTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.GrokRulesLaunchRefusalTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.GrokRulesLiveEvidenceTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.GrokRulesMidTurnReachTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.GrokRulesPrepareLaunchReadRefusalTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.GrokRulesQueueBarrierTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.GrokRulesReadyOrderingTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.GrokRulesReceiptTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.GrokRulesReplayMatrixTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.GrokRulesResumeMigrationTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.GrokRulesTransactionTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.GrokSignInRuntimeTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Application.GrokStartupReadyOrderingTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Application.HerdrAlwaysOnChannelParityTests | Antiphon.Tests | Antiphon.Server.Herdr.Tests |
| Antiphon.Tests.Application.HerdrLaunchReadRefusalTests | Antiphon.Tests | Antiphon.Server.Herdr.Tests |
| Antiphon.Tests.Application.HerdrPlacementPreflightTests | Antiphon.Tests | Antiphon.Server.Herdr.Tests |
| Antiphon.Tests.Application.HerdrPlacementSettingsTests | Antiphon.Tests | Antiphon.Server.Herdr.Tests |
| Antiphon.Tests.Application.HerdrRunnerObservationTests | Antiphon.Tests | Antiphon.Server.Herdr.Tests |
| Antiphon.Tests.Application.LaunchHandoffDeadlineTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.LegacyCheckNotePublicationTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.LegacyCheckNotePublicationUnitTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.LinkedUnattemptedQueueWakeTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.LocalCommandRecordTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.ModelAliasTests | Antiphon.Tests | Antiphon.Server.Routing.Tests |
| Antiphon.Tests.Application.ModelLevelAliasDisplayTests | Antiphon.Tests | Antiphon.Server.Routing.Tests |
| Antiphon.Tests.Application.OperatorShutdownCoordinatorTests | Antiphon.Tests | Antiphon.Server.Hosting.Tests |
| Antiphon.Tests.Application.OperatorShutdownCoordinatorUnitTests | Antiphon.Tests | Antiphon.Server.Hosting.Tests |
| Antiphon.Tests.Application.ParkedMessageSweepServiceTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.ParkedMessageSweepUnitTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.PendingNoteWithholdTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.PolledCompletionNoteShrinkTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.PromptSpanOutcomeReadTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.PromptSpanOutcomeTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.PtyDeliveryCeilingsTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Application.PtyInlineCeilingTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Application.QueuedInputWatchdogTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.QueuedInputWatchdogUnitTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.ReadyGateFailureNoticeDeliveryTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.RemoteControlRecoveryPtyIntegrationTests | Antiphon.Tests | Antiphon.Server.RemoteControl.Tests |
| Antiphon.Tests.Application.RestartFailureClassificationTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.RunnerClaudeFinalLaunchArgvTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.RunnerCodexCliEvidenceTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Application.RunnerGrokAdapterReadRefusalTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.RuntimeActionClaimQueryTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionContextUsagePersistenceTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionDeliveryProfileUnitTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.SessionFinishedDuplicateTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.SessionGenerationDeliveryOverlapTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.SessionGenerationExitTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionHealthServiceUnitTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionHealthTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionMessageQueueGrokPtyIntegrationTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionMessageQueuePtyIntegrationTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionOwnerLookupUnitTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionQueueReceiptPlumbingTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionReAdoptionStateTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionReconciliationExitEvidenceTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionReconciliationPolicyTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionReconciliationServiceTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionRunnerCatalogueUnitTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionRunnerEventPumpTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionRunnerHttpGrokRulesReadRefusalTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionRunnerStreamReadinessTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionRuntimeActionDeferralTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionRuntimeActionDiscoveryTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionRuntimeActionLogVolumeTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionRuntimeActionRecoveryTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionRuntimeActionRoutingTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionRuntimeActionTemporaryBlockTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionRuntimeActionTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionStateCacheReadTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionStateCommitTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionStatePinQueryTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionStateProjectionTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionStateSnapshotCompactionTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionStateWarmupTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionTerminationSourcePersistenceTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionTranscriptRedactionTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionTranscriptSummaryAppendCostTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionTranscriptSummaryAppendTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SessionTranscriptTraceServiceUnitTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SpecialistRoleContractTests | Antiphon.Tests | Antiphon.Server.StandingSessions.Tests |
| Antiphon.Tests.Application.StaleWorkingTranscriptRecoveryUnitTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.StaleWorkingTranscriptWatchdogTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.SubagentNotificationTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.TranscriptHotPathQueryTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.TranscriptLocalCommandEchoTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.TranscriptPromptSpanTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.TranscriptPromptSpanUnitTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.TranscriptWorkingStateQueryTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Application.TurnEndGapReproductionTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.TurnEndGapRestartDeliveryTests | Antiphon.Tests | Antiphon.Server.SessionQueue.Tests |
| Antiphon.Tests.Application.TypedBodySpillTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Application.UnixDelegateLaunchArgvTests | Antiphon.Tests | Antiphon.Tests.Tui |
| Antiphon.Tests.Application.WorkingTranscriptRecoveryTests | Antiphon.Tests | Antiphon.Server.Sessions.Tests |
| Antiphon.Tests.Infrastructure.DbCommandMetricsTests | Antiphon.Tests | Antiphon.Server.Hosting.Tests |
| Antiphon.Tests.Infrastructure.DbRateAvailabilityTests | Antiphon.Tests | Antiphon.Server.Hosting.Tests |
| Antiphon.Tests.Infrastructure.DbRateSamplerWiringTests | Antiphon.Tests | Antiphon.Server.Hosting.Tests |
| Antiphon.Tests.TestHelpers.WindowsDeliveryFixtureWitnessTests | Antiphon.Tests | Antiphon.Tests.Tui |


### Group 5a — Review evidence, verification rounds and interim verification

34 classes with 393 cases leave Antiphon.Tests, all into a new project, Antiphon.Server.ReviewEvidence.Tests (suite server-review-evidence). Built on 2026-12-29: 393 cases, two whole runs green in 17 minutes each on a laptop. It is the first batch of groups 4 and 5, because it is the calmest: two commits in seven days for 2,696 recorded seconds.

**What moves.** The evidence of a review and its delivery, consistency, settlement, rebinding, recovery and correction; the verification rounds; the source approval of the checkpoints; the review loop and the reply dispatcher of a card review; and from the landing the interim verification with its warning note, because it uses the same world.

**The helper commit.** CorrectionWorld with two scenarios was part of AdvisoryChangePolicyTests, and the pipeline speed tests run the same scenarios. It starts the checkpoint tool, so it is compiled by link in both projects. AssertReceivedOnceAsync was a member of VerificationRoundDeliveryTests and is CompletionReceiptAssertions in Antiphon.Tests.Support now, with C1281ProducerPackFixture. ReviewRecoveryWorld goes with the project.

**No lane change.** Every limiter, key, marker and category is as before.

**What decides the run time.** 1,443 of the 2,696 seconds are in the strict lane and 1,359 hold the key "MessageQueue", mostly the same classes. That is 24 minutes on paper. 15 classes have no price, two of them in the strict lane: C2441ReviewRebindAfterLeaseBusyTests (14 cases) and LandEvidenceWarningDeliveryTests (7). At the price of their neighbours, about eleven seconds a case, they bring it to 28. CARD-2819 has already put VerificationRoundDeliveryTests on the git lane on master and made 74 cases of its 21, which takes 257 seconds out of both lanes. ReviewEvidenceRecoveryTests, ReviewEvidenceConsistencyTests, ReviewEvidenceDeliveryTests, C2441ReviewRebindAfterLeaseBusyTests and LandEvidenceWarningDeliveryTests use the same worlds, so the same change is open for them. ReviewEvidenceResettlementTests is not one of them, because it starts a shell.

Without a price: AgentReviewCheckpointServiceUnitTests, C2441ReviewRebindAfterLeaseBusyTests, C2441UnboundReviewAttentionTests, C2526ReviewSubjectTests, CardReviewServiceUnitTests, InterimVerificationAdmissionUnitTests, InterimVerificationReadinessTests, LandEvidenceWarningDeliveryTests, ReviewEvidenceParserTests, ReviewEvidenceRecoveryUnitTests, ReviewReplyDispatcherPostgresTests, ReviewThreadServiceUnitTests, VerificationExecutionUnitTests, VerificationRoundBriefTests, VerificationRoundInstructionTests.

**What stays of the area.** The parts of the review engine that boot the whole host or talk to a code host go to Antiphon.Server.ReviewWeb.Tests with batch 5b, the two live classes with the canaries, and ReviewGateAskIdentityDeliveryTests with the outbound transport, because it needs a broker.

| Class | Old project | New project |
|---|---|---|
| Antiphon.Tests.Application.AdvisoryChangePolicyTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.AgentReviewCheckpointServiceUnitTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.AgentTaskReviewEvidenceTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.C2441ReviewRebindAfterLeaseBusyTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.C2441UnboundReviewAttentionTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.C2526ReviewSubjectTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.CardReviewServiceIntegrationTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.CardReviewServiceUnitTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.CheckpointSourceApprovalTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.InterimVerificationAdmissionUnitTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.InterimVerificationLandGitTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.InterimVerificationLandGuardTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.InterimVerificationPolicyTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.InterimVerificationReadinessTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.LandEvidenceWarningDeliveryTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.ReviewEvidenceConsistencyTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.ReviewEvidenceDeliveryTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.ReviewEvidenceParserTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.ReviewEvidenceRebindingTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.ReviewEvidenceRecoveryEndpointTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.ReviewEvidenceRecoveryTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.ReviewEvidenceRecoveryUnitTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.ReviewEvidenceResettlementTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.ReviewEvidenceSettlementTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.ReviewLoopTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.ReviewReplyDispatcherPostgresTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.ReviewReplyDispatcherTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.ReviewThreadServiceUnitTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.VerificationExecutionUnitTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.VerificationRoundBriefTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.VerificationRoundDeliveryTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.VerificationRoundDispatchTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.VerificationRoundInstructionTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |
| Antiphon.Tests.Application.VerificationRoundSettlementTests | Antiphon.Tests | Antiphon.Server.ReviewEvidence.Tests |


### Group 4a — The base of a dispatched worktree

25 classes with 224 methods and 516 cases leave Antiphon.Tests, most of them into a new project, Antiphon.Server.DispatchBase.Tests (suite server-dispatch-base). Nothing of this is built or run yet.

| New project | Classes | Methods | Cases | Seconds | What it takes |
|---|---:|---:|---:|---:|---|
| Antiphon.Server.DispatchBase.Tests | 22 | 210 | 485 | 2,917 | new: how the dispatcher selects, checks and reports the base of a worktree, with the kept siblings, the sync debt, the start refs and the preparation of the checkout |
| Antiphon.Server.LandCleanup.Tests | 1 | 6 | 21 | 948 | AgentTaskWorktreeLockOutcomeTests |
| Antiphon.Server.RunnerSettlement.Tests | 1 | 5 | 7 | 371 | DelegateBranchDeliveryTests |
| Antiphon.Server.PostLandMutation.Tests | 1 | 3 | 3 | no price | SourceLandingCapabilityDeferTests |

**Against the cut.** The cut had 28 classes for one project.

- AgentTaskWorktreeLockOutcomeTests checks what the caller of a land receives when the cleanup meets a locked worktree. LandCleanup has its removal harness and only 163 seconds in the strict lane.
- DelegateBranchDeliveryTests needs a phone-home host, a session runner and the kits of the runner sync. RunnerSettlement compiles all of them already.
- SourceLandingCapabilityDeferTests builds PostLandMutationWorld, which PostLandMutation compiles.
- SiblingToolReportBoundaryTests is about tool calls beside a report. All its cases use the harness of AgentTaskReplyIntegrationTests, so it goes with the replies, batch 4f.
- PreDispatchFailureDeliveryTests is built on the harness of RolePolicyToolBundleDispatchTests. Both test a refusal before the claim and go together with batch 4c.
- DispatchPreparationTests came to master after the cut and is about the same checkout, so it moves here.

**What stays for a reference.** WorktreeDefaultCallerTests, 8 cases: one of them starts the nightly launcher and needs the built Antiphon.Scripts. DelegateScriptWorktreeBaseTests, 4 cases: it runs the delegate command in process and needs Antiphon.Nightly. Each would be the only class of the new project with that need, and every edit in the scripts would then build and select the dispatch base tests.

**The lane commit.** DispatchBaseNotificationTests and WorktreeBaseSelectionTests start only git in repositories they own and take GitProcessSpawnLimit. The times are the slowest passing cases in the test runs kept on the laptop, on the process lane.

| Class | Slowest case | Its limit | Lane now |
|---|---:|---:|---|
| DispatchBaseNotificationTests | 31.7 s | 180 s | git |
| WorktreeBaseSelectionTests | 31.4 s | none | git |
| AgentTaskWorktreeContinuityTests | 91.8 s | 180 s | process, because the case is above half its limit |
| DispatcherSiblingInspectionSchedulingTests | 23.4 s | 48 s | process, because it measures how fast 32 inspections drain |
| AgentTaskWorktreeLockOutcomeTests | 205 s | 60 s for one wait | process |

C508_IntentScanIsolation(query) of the first class took 90.4 s of 120 s until 4fc41a0f7f removed a wait of 90 s. There is no later time for it on record. The 23.4 seconds are the Windows maximum that the test names itself.

So the strict lane of DispatchBase has 859 seconds, about 14 minutes, and the one of LandCleanup 1,111.

**The helper commits.** The card, the kept sibling and its pending land were members of AgentTaskDispatchBaseGuardTests and are DispatchBaseSeed in Antiphon.Tests.Support now. DispatchSiblingSeed, SiblingInspectionFixture, FakeRepositoryLease and SiblingInspectionDispatch move there too. RecordingGitRepository goes with the project.

**What the project references.** Antiphon.SessionRunner, for one case: C1213_RemoteSourceLandingKeepsLegacyIdentity runs the runner's own workspace service. That case is excluded on Windows, and the exclusion moves to the new suite.

Without a price: AgentTaskWorktreeBaseResolverUnitTests, CardSiblingInspectionQueueUnitTests, CardSiblingInspectionServiceUnitTests, CardSiblingInventoryUnitTests, DispatchBaseWarningIntentUnitTests, DispatchPreparationTests, SiblingInspectionResultsTests, SiblingWarningReducerTests, SourceLandingCapabilityDeferTests.

| Class | Old project | New project |
|---|---|---|
| Antiphon.Tests.Application.AgentTaskDispatchBaseGuardTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.AgentTaskWorktreeBaseCreateTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.AgentTaskWorktreeBaseResolverTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.AgentTaskWorktreeBaseResolverUnitTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.AgentTaskWorktreeBaseSyncDebtTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.AgentTaskWorktreeContinuityTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.AgentTaskWorktreeLockOutcomeTests | Antiphon.Tests | Antiphon.Server.LandCleanup.Tests |
| Antiphon.Tests.Application.CardSiblingInspectionQueueUnitTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.CardSiblingInspectionServiceUnitTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.CardSiblingInventoryUnitTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.DelegateBranchDeliveryTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.DispatchBaseInspectionDiagnosticsTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.DispatchBaseNotificationTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.DispatchBaseWarningIntentUnitTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.DispatchPreparationTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.DispatchSiblingInspectionTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.DispatcherRemotePrepStarvationTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.DispatcherSiblingInspectionSchedulingTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.SiblingInspectionResultsTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.SiblingWarningReducerTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.SourceLandingCapabilityDeferTests | Antiphon.Tests | Antiphon.Server.PostLandMutation.Tests |
| Antiphon.Tests.Application.WorktreeBaseSelectionTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.WorktreeDefaultAdmissionTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.WorktreeDefaultContinuationTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |
| Antiphon.Tests.Application.WorktreeStartRefDispatchTests | Antiphon.Tests | Antiphon.Server.DispatchBase.Tests |


### Group 4c — The dispatch pipeline, holds, admission and handoffs

25 classes with 190 methods and 298 cases leave Antiphon.Tests. Nothing of this is built or run yet.

| New project | Classes | Methods | Cases | Seconds | What it takes |
|---|---:|---:|---:|---:|---|
| Antiphon.Server.DispatchPipeline.Tests | 20 | 164 | 226 | 1,284 | new, suite server-dispatch-pipeline: the pipeline status and its settings, holds, admission and sweeps, the refusals before a claim, the cancellation, the handoff to the next stage |
| Antiphon.Server.Routing.Tests | 4 | 21 | 67 | 52 | placement when every runner is taken, the runner binding, the alias of a dispatched model |
| Antiphon.Server.PostLandMutation.Tests | 1 | 5 | 5 | 28 | DispatcherLeaseSpanTests, because one case builds PostLandMutationWorld |

**Against the cut.** Three classes stay, and four come along.

- PipelineSpeedIntegrationTests stays, 49 cases. Its correction cases start the checkpoint tool, and it would be the only class of the new project that needs it. ReviewEvidence has that reference, but the class runs alone for 403 seconds, and with it that project would pass 30 minutes in one lane.
- DispatchHoldLedgerTests stays, 45 cases. It finds the repository through DelegateScriptRunner, which brings Antiphon.Nightly. It also has a row in the CARD-2082 roster.
- DispatchConcurrencyMigrationTests stays, 3 cases. The CARD-2082 roster has a row for it, and for this class alone the assembly census, and with it every Merge, would build the new project.
- PreDispatchFailureDeliveryTests and RolePolicyToolBundleDispatchTests come from batches 4a and 4d. The first is built on the harness of the second.
- CompletionWarningDeliveryTests comes from batch 4f, because PipelineHandoffPilotTests runs one of its tests.
- DispatchCancellationTests came to master after the cut.

**The helper commit.** PilotHost was nested in PipelineHandoffPilotTests, and the pipeline speed tests called three test methods of that class. They are PilotHost and PipelineHandoffScenarios now. Both files stay in Antiphon.Tests and the new project compiles them by link, because Antiphon.Tests.Support has no test host and Antiphon.Tests.Support.Web does not see C544World. DispatcherAdmissionFixture and LeaseSpanRecorder go with their only users.

**No lane change.** Every limiter, key, marker and category is as before. The cut counted 1,369 seconds as one wide, and that was wrong: the 730 seconds of AgentTaskPipelineStatusTests have a limit of four. AgentTaskPipelineEndpointTests is in the same file and runs alone, for 12 seconds. With the strict lane, 429 seconds, that makes 441 seconds one wide, and PreDispatchFailureDeliveryTests (14 cases) without a price.

Without a price: AgentTaskPipelineStatusServiceUnitTests, DispatchCancellationTests, DispatchHoldAttributionTests, DispatchModelAliasUnitTests, DispatcherLockedQueueTests, DispatcherSweepLifetimeRegistrationTests, DispatcherSweepLifetimeTests, KeepSixProjectionTests, KeepSixValidationTests, LeaseTurnScenarioTests, OrchestratorDispatchBudgetTests, PipelineHandoffObservationTests, PreDispatchFailureDeliveryTests, RoutingBindingCacheTests, RoutingSessionRunnerClientForwardingTests.

| Class | Old project | New project |
|---|---|---|
| Antiphon.Tests.Application.AgentTaskPipelineEndpointTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.AgentTaskPipelineStatusServiceUnitTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.AgentTaskPipelineStatusTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.CompletionWarningDeliveryTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.DispatchCancellationTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.DispatchHoldAttributionTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.DispatchHoldVisibilityTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.DispatchModelAliasUnitTests | Antiphon.Tests | Antiphon.Server.Routing.Tests |
| Antiphon.Tests.Application.DispatcherAdmissionSchedulingTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.DispatcherLeaseSpanTests | Antiphon.Tests | Antiphon.Server.PostLandMutation.Tests |
| Antiphon.Tests.Application.DispatcherLockedQueueTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.DispatcherSweepLifetimeRegistrationTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.DispatcherSweepLifetimeTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.EffectiveSettingsPipelineTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.KeepSixProjectionTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.KeepSixValidationTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.LeaseTurnScenarioTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.OrchestratorDispatchBudgetTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.PipelineHandoffObservationTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.PipelineHandoffPilotTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.PreDispatchFailureDeliveryTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.RolePolicyToolBundleDispatchTests | Antiphon.Tests | Antiphon.Server.DispatchPipeline.Tests |
| Antiphon.Tests.Application.RoutingExhaustedPlacementTests | Antiphon.Tests | Antiphon.Server.Routing.Tests |
| Antiphon.Tests.Infrastructure.RoutingBindingCacheTests | Antiphon.Tests | Antiphon.Server.Routing.Tests |
| Antiphon.Tests.Infrastructure.RoutingSessionRunnerClientForwardingTests | Antiphon.Tests | Antiphon.Server.Routing.Tests |


### Group 5c — Operator commands and the docker stack, held against the server

16 classes with 169 methods and 192 cases leave Antiphon.Tests. Nothing of this is built or run yet.

| New project | Classes | Methods | Cases | Seconds | What it takes |
|---|---:|---:|---:|---:|---|
| Antiphon.Server.StackContracts.Tests | 12 | 150 | 173 | 91 | new, suite server-stack-contracts: the commands of Antiphon.Nightly and the docker stack fixture, each held against the server's own types |
| Antiphon.Server.ApiKeys.Tests | 1 | 9 | 9 | 3 | OperatorTokenFileTests, a credential of the server |
| Antiphon.Server.RunnerCapacity.Tests | 1 | 1 | 1 | no price | DirectRepoCommandHostsTests, a scheduled command on the direct runner |
| Antiphon.Tests.Scripts | 2 | 9 | 9 | no price | LiveLaneFingerprintTests and its CARD-2082 half |

**Against the cut.** The cut sent 24 classes to Antiphon.Desktop.Tests, Antiphon.OperatorCli.Tests, Antiphon.Tests.Scripts and Antiphon.ServerStack.Tests. Those four reference no server, and that is why they build quickly. Nearly all of the 24 test a script or a stack file together with a type of the server, so they would have brought it in. One project that has both sides takes them instead. It also takes three classes that had to stay in groups 3b and 4a, because each alone would have brought a tool library into its project: DelegateWatchDeliveryTests, WorktreeDefaultCallerTests and DelegateScriptWorktreeBaseTests.

**What stays in Antiphon.Tests, 12 of the 24.**

- Deferred by the CARD-2082 roster: DockerStackContractTests (132 cases), ServerImagePushCredentialTests (34), SourceRevisionStampContractTests (18), LiveLaneIsolationTests (11), HerdrPaneScriptTests (10), RcBridgeProbePlatformTests (7), ReleaseGateActivationTests (7), RegisteredCallerScriptTests (5) and C1744G1DesktopWinComposeTests (3). If they move, the assembly census has to build their new project with every Merge. Six of them fit StackContracts (all but SourceRevisionStampContractTests, LiveLaneIsolationTests and ReleaseGateActivationTests), so one more census project would free 191 cases at once.
- LiveLaneEvidenceTests and LiveLaneExecutableTests compile files of the live Claude tests and of the pty tests. They go with the canaries.
- C2368CheckpointSlotLayoutTests, 3 cases, is in the live lane catalogue and is one of the companions that an rc cut always runs. Both name it with its assembly.

**The helper commit.** The names of the variables of ReviewLiveGitHubTests are ReviewLiveGitHubGate in Antiphon.Tests.Support.Core now, because ReviewEngineScriptsTests compares the command with them. It checks in the source of the live test that the test still reads them. AgentTaskApiHost is in Antiphon.Server.SessionQueue.Tests now and StackContracts compiles it by link.

**What changes in the build of Antiphon.Tests.** It no longer references the docker stack fixture.

**No lane change.** The strict lane of StackContracts has 20 recorded seconds and three classes without a price: CheckpointValidatorCommandTests (11 cases), DelegateWatchDeliveryTests (4) and PostgresRollingStartupTests (1 case, with a limit of 120 seconds). At ten seconds a case that is less than ten minutes.

Without a price: AppHostWatchdogStateDocumentContractTests, AwayDigestSendTests, CheckpointValidatorCommandTests, DelegateWatchDeliveryTests, DirectRepoCommandHostsTests, DockerDeliveryBarrierTests, DockerDeliveryDatabaseTests, DockerDeliveryObservationTests, LiveLaneFingerprintInvariantTests, LiveLaneFingerprintTests, PostgresRollingStartupTests, ReviewEngineScriptsTests.

| Class | Old project | New project |
|---|---|---|
| Antiphon.Tests.Api.DelegateWatchDeliveryTests | Antiphon.Tests | Antiphon.Server.StackContracts.Tests |
| Antiphon.Tests.Application.DelegateScriptWorktreeBaseTests | Antiphon.Tests | Antiphon.Server.StackContracts.Tests |
| Antiphon.Tests.Application.DirectRepoCommandHostsTests | Antiphon.Tests | Antiphon.Server.RunnerCapacity.Tests |
| Antiphon.Tests.Application.WorktreeDefaultCallerTests | Antiphon.Tests | Antiphon.Server.StackContracts.Tests |
| Antiphon.Tests.Infrastructure.CheckpointValidatorCommandTests | Antiphon.Tests | Antiphon.Server.StackContracts.Tests |
| Antiphon.Tests.Infrastructure.DockerDeliveryBarrierTests | Antiphon.Tests | Antiphon.Server.StackContracts.Tests |
| Antiphon.Tests.Infrastructure.DockerDeliveryDatabaseTests | Antiphon.Tests | Antiphon.Server.StackContracts.Tests |
| Antiphon.Tests.Infrastructure.DockerDeliveryObservationTests | Antiphon.Tests | Antiphon.Server.StackContracts.Tests |
| Antiphon.Tests.Infrastructure.OperatorTokenFileTests | Antiphon.Tests | Antiphon.Server.ApiKeys.Tests |
| Antiphon.Tests.Infrastructure.PostgresRollingStartupTests | Antiphon.Tests | Antiphon.Server.StackContracts.Tests |
| Antiphon.Tests.Invariants.LiveLaneFingerprintInvariantTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.AppHostWatchdogStateDocumentContractTests | Antiphon.Tests | Antiphon.Server.StackContracts.Tests |
| Antiphon.Tests.Scripts.AwayDigestSendTests | Antiphon.Tests | Antiphon.Server.StackContracts.Tests |
| Antiphon.Tests.Scripts.LiveLaneFingerprintTests | Antiphon.Tests | Antiphon.Tests.Scripts |
| Antiphon.Tests.Scripts.MeasureSessionStateCacheScriptTests | Antiphon.Tests | Antiphon.Server.StackContracts.Tests |
| Antiphon.Tests.Scripts.ReviewEngineScriptsTests | Antiphon.Tests | Antiphon.Server.StackContracts.Tests |


### Group 4b — Channels, distillation and the outbound transport

28 classes with 288 methods and 482 cases leave Antiphon.Tests, into three existing projects. Nothing of this is built or run yet.

| New project | Classes | Methods | Cases | Seconds | What it takes |
|---|---:|---:|---:|---:|---|
| Antiphon.Server.Channels.Tests | 11 | 179 | 217 | 200 | the bridge, batching, prompt correlation, follow-ups, reply durability and late confirmation, reply attachments |
| Antiphon.Server.OutboundDelivery.Tests | 12 | 67 | 141 | 2,338 | delivery, recovery after a killed process, the unified path, crash and transport through a real broker, the compiled probe model, the ask of a review gate |
| Antiphon.Server.Distillation.Tests | 5 | 42 | 124 | 330 | delivery of a distilled report, its races, cleanup, dispatch and producer |

**The longest lane of each project.** All three projects run one test at a time (MaximumParallelTests 1), so the longest lane is the whole project.

| Project | By recorded price | On the laptop |
|---|---:|---:|
| Antiphon.Server.OutboundDelivery.Tests | 2,417 s | about 15 minutes |
| Antiphon.Server.Distillation.Tests | 330 s and 7 serial classes without a price | about 10 minutes |
| Antiphon.Server.Channels.Tests | 230 s and 5 serial classes without a price | about 7 minutes |

The laptop value of OutboundDelivery adds up logged runs: transport 183 s, crash 272, recovery 154, delivery 29, the unified path 27 and the probe model 31, all from 2026-12-25, about 40 s for the small classes, and 100 s for the whole project before this batch. The recorded prices are older. They are from an rc run of October, before the outbound tests were made faster in November: then the transport class took 1,277 s and the crash class 837. The other two values are partly an estimate, because OutputDistillationDeliveryTests (328 s recorded) and the classes without a price have no laptop run on record.

**Against the cut.** The cut had a fourth project, Antiphon.Server.OutboundTransport.Tests, to keep each lane under 30 minutes by the recorded prices. By the laptop times it is not needed. Its three classes share the broker, the fake Slack server and the harness with the other outbound tests, so they go to OutboundDelivery. If the laptop times do not hold, ChannelOutboundUnifiedTransportTests is the class to take out again.

**The helper commit.** Four helpers came out of two classes that stay.

- SettlementRaceKit: the harness, the stopper and the seeds of AgentTaskSettlementRaceTests.
- AgentTaskReplyScopeFactory and AgentTaskReplySeeds: the scope factory and the seeds of AgentTaskReplyIntegrationTests. That class keeps its members under the same names and passes them the database and the worktree folder of the running case, so only two of its other files change.
- OutboundConversionScenarios: two scenarios that the outbound tests ran out of the same class.

**What the projects need now.** Channels references the session runner, because three classes read native transcripts through its normalizers. OutboundDelivery references the gateway and the Slack adapter, builds the outbound probe and fakegrok as helper programs, and builds the pty host for one recovery case. SharedRedpandaBroker and UnifiedOutboundTransport stay in Antiphon.Tests and are compiled by link, because AlertRoutingTests and C2639DesktopDiskFloorTests use them.

**What stays of the area.** ChannelOutboundStorageTests, because the CARD-1210 audit runs it in this assembly, and the repository rule ChannelOutboundContractTests.

**No lane change.** Every limiter, key, marker and category is as before.

Without a price: ChannelMachineTurnTextTests, ChannelOutboundDeliveryPumpPolicyTests, ChannelOutboundDeliveryTests, ChannelOutboundDispatchIntegrationTests, ChannelOutboundEvidenceAccountingTests, ChannelOutboundProbeModelTests, ChannelPromptCorrelationTests, ChannelPromptCorrelationUnitTests, ChannelReplyAttachmentReaderTests, ChannelReplyDispatcherUnitTests, OutputDistillationApplyRaceTests, OutputDistillationCleanupTests, OutputDistillationProducerTests, ProbeModelComparisonTests, ReviewGateAskIdentityDeliveryTests.

| Class | Old project | New project |
|---|---|---|
| Antiphon.Tests.Application.ChannelBatchingTests | Antiphon.Tests | Antiphon.Server.Channels.Tests |
| Antiphon.Tests.Application.ChannelBridgeTests | Antiphon.Tests | Antiphon.Server.Channels.Tests |
| Antiphon.Tests.Application.ChannelFollowUpAttachmentTests | Antiphon.Tests | Antiphon.Server.Channels.Tests |
| Antiphon.Tests.Application.ChannelMachineTurnTextTests | Antiphon.Tests | Antiphon.Server.Channels.Tests |
| Antiphon.Tests.Application.ChannelOutboundComposedTransportTests | Antiphon.Tests | Antiphon.Server.OutboundDelivery.Tests |
| Antiphon.Tests.Application.ChannelOutboundDeliveryPumpPolicyTests | Antiphon.Tests | Antiphon.Server.OutboundDelivery.Tests |
| Antiphon.Tests.Application.ChannelOutboundDeliveryTests | Antiphon.Tests | Antiphon.Server.OutboundDelivery.Tests |
| Antiphon.Tests.Application.ChannelOutboundDispatchIntegrationTests | Antiphon.Tests | Antiphon.Server.OutboundDelivery.Tests |
| Antiphon.Tests.Application.ChannelOutboundEvidenceAccountingTests | Antiphon.Tests | Antiphon.Server.OutboundDelivery.Tests |
| Antiphon.Tests.Application.ChannelOutboundProbeModelTests | Antiphon.Tests | Antiphon.Server.OutboundDelivery.Tests |
| Antiphon.Tests.Application.ChannelOutboundRecoveryTests | Antiphon.Tests | Antiphon.Server.OutboundDelivery.Tests |
| Antiphon.Tests.Application.ChannelOutboundUnifiedCrashTests | Antiphon.Tests | Antiphon.Server.OutboundDelivery.Tests |
| Antiphon.Tests.Application.ChannelOutboundUnifiedPathTests | Antiphon.Tests | Antiphon.Server.OutboundDelivery.Tests |
| Antiphon.Tests.Application.ChannelOutboundUnifiedTransportTests | Antiphon.Tests | Antiphon.Server.OutboundDelivery.Tests |
| Antiphon.Tests.Application.ChannelPromptCorrelationTests | Antiphon.Tests | Antiphon.Server.Channels.Tests |
| Antiphon.Tests.Application.ChannelPromptCorrelationUnitTests | Antiphon.Tests | Antiphon.Server.Channels.Tests |
| Antiphon.Tests.Application.ChannelReplyAttachmentReaderTests | Antiphon.Tests | Antiphon.Server.Channels.Tests |
| Antiphon.Tests.Application.ChannelReplyAttachmentReaderWindowsTests | Antiphon.Tests | Antiphon.Server.Channels.Tests |
| Antiphon.Tests.Application.ChannelReplyDispatcherUnitTests | Antiphon.Tests | Antiphon.Server.Channels.Tests |
| Antiphon.Tests.Application.ChannelReplyDurabilityTests | Antiphon.Tests | Antiphon.Server.Channels.Tests |
| Antiphon.Tests.Application.ChannelReplyLateConfirmDispatchTests | Antiphon.Tests | Antiphon.Server.Channels.Tests |
| Antiphon.Tests.Application.OutputDistillationApplyRaceTests | Antiphon.Tests | Antiphon.Server.Distillation.Tests |
| Antiphon.Tests.Application.OutputDistillationCleanupTests | Antiphon.Tests | Antiphon.Server.Distillation.Tests |
| Antiphon.Tests.Application.OutputDistillationDeliveryTests | Antiphon.Tests | Antiphon.Server.Distillation.Tests |
| Antiphon.Tests.Application.OutputDistillationDispatchTests | Antiphon.Tests | Antiphon.Server.Distillation.Tests |
| Antiphon.Tests.Application.OutputDistillationProducerTests | Antiphon.Tests | Antiphon.Server.Distillation.Tests |
| Antiphon.Tests.Application.ProbeModelComparisonTests | Antiphon.Tests | Antiphon.Server.OutboundDelivery.Tests |
| Antiphon.Tests.Review.ReviewGateAskIdentityDeliveryTests | Antiphon.Tests | Antiphon.Server.OutboundDelivery.Tests |


### Group 4d — Create, list, price and retry delegated tasks

42 classes with 411 methods and 552 cases leave Antiphon.Tests. Nothing of this is built or run yet.

| New project | Classes | Methods | Cases | Seconds | What it takes |
|---|---:|---:|---:|---:|---|
| Antiphon.Server.TaskCreate.Tests | 39 | 405 | 546 | 521 | new, suite server-task-create: the task service from the request to the row, the caller, the card and the project of a task, the lists, capabilities, pricing, the default complexity, named and pinned agents, the retry of a living session |
| Antiphon.Server.StackContracts.Tests | 2 | 4 | 4 | no price | the roles and kinds of the delegate command against the enums of the server |
| Antiphon.Server.InstructionBundles.Tests | 1 | 2 | 2 | no price | DelegationCapabilityContractTests, which reads the shipped board API bundle |

**The longest lane of TaskCreate** is the chain of cases that run one at a time: the key AgentQueue with 172 cases, then 105 cases of four classes that run alone. By price it has 32 seconds, but the large classes in it have none. On the laptop the logged runs of the key add up to between one and four minutes, depending on the load. For the four classes that run alone no run is on record. They start eleven hosts; at ten seconds a start and two seconds a case, which is an assumption, they take five to six minutes. So the lane should stay near 10 minutes and below 15. The other cases run four at a time and have 470 recorded seconds.

**A real Program host** is started by five classes of TaskCreate and one of StackContracts:

| Class | Cases | Host | Lane |
|---|---:|---|---|
| AgentTaskRetryLivingSessionTests | 76 | one for the class, with a runner directory of its own | alone |
| AgentTaskScopedListEndpointTests | 13 | one shared by the readers, one more for each case that writes | alone |
| AgentTaskListEndpointTests | 11 | one for the class | alone |
| AgentTaskAssignmentEndpointTests | 6 | one for the class | beside others |
| DiagnosisEndpointTests | 5 | the shared one of the session | alone |
| AgentTaskRoleBindingTests (StackContracts) | 3 | the shared one of the session | alone |

**Against the cut.** The cut had 43 classes for the new project.

- AgentTaskRoleBindingTests and DelegateKindAllowlistTests compare the choices of the delegate command with the server and need Antiphon.Nightly. StackContracts has both sides since group 5c.
- DelegationCapabilityContractTests has a case that the CARD-2082 roster defers. InstructionBundles is in the assembly census already and has the reference it needs, so nothing new is built there.
- AgentTaskGetPollMetricsTests stays, 11 cases. The roster defers three of its methods, and no project of the census is about the task API.

**No class came along from an earlier batch.** The text search over the other 286 classes finds one that names something of this area: AgentTaskPoolTests reads the route of the current assignment, and it belongs to the dispatcher. SettlementLockOrderTests and HerdrQueueReplyTests, new on master since the cut, belong to the settlement and to the session queue.

**Two helper commits.** The route of the current assignment is AgentTaskRoutes in Antiphon.Tests.Support. DelegationCostTests and DelegationKindPricingTests have files of their own; the four other classes of DelegationUnitTests.cs stay.

**What the project references.** Antiphon.FakeLlmApi, a small library without references of its own, because two Codex launch classes send its incident text. No session runner, no tool library, no helper program.

**No lane change.** Every limiter, key, marker and category is as before. AgentTaskScopeOverlapCreateTests is the only class with a limiter, the one for git.

Without a price: AgentTaskAgentKindTests, AgentTaskAssignmentEndpointTests, AgentTaskCardBinderUnitTests, AgentTaskEventDetailCutTests, AgentTaskListEndpointTests, AgentTaskRetryLivingSessionTests, AgentTaskRoleBindingTests, AgentTaskScopedListEndpointTests, AgentTaskScopedListTests, AgentTaskServiceIntegrationTests, AgentTaskSubtreeRollupTests, ColumnTextTests, DelegateKindAllowlistTests, DelegationCapabilityContractTests, DelegationCapabilityServiceUnitTests, DelegationCostBackfillTests, DelegationCostTests, DelegationKindPricingTests, DiagnosisEndpointTests, MatrixDefaultAppliesTests, NamedCodexAgentLaunchTests, TaskProviderWaitReaderUnitTests, TaskSessionOwnershipTests.

| Class | Old project | New project |
|---|---|---|
| Antiphon.Tests.Application.AgentTaskAgentKindTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskAssignmentEndpointTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskAutoTitleTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskCallerResolutionTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskCancelReasonTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskCardBinderUnitTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskCardBindingTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskDetailBlockedContextTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskEffectiveModelChipTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskEventDetailCutTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskListEndpointTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskListStatusFilterTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskProjectScopeTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskRetryLivingSessionTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskReuseEnqueueTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskRoleBindingTests | Antiphon.Tests | Antiphon.Server.StackContracts.Tests |
| Antiphon.Tests.Application.AgentTaskScopeOverlapCreateTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskScopedListEndpointTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskScopedListTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskServiceIntegrationTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.AgentTaskSubtreeRollupTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.ColumnTextTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.DelegateKindAllowlistTests | Antiphon.Tests | Antiphon.Server.StackContracts.Tests |
| Antiphon.Tests.Application.DelegationCapabilityContractTests | Antiphon.Tests | Antiphon.Server.InstructionBundles.Tests |
| Antiphon.Tests.Application.DelegationCapabilityServiceUnitTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.DelegationCapabilityTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.DelegationCostBackfillTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.DelegationCostTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.DelegationKindPricingTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.DelegationRetryEventKindTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.DiagnosisEndpointTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.MatrixDefaultAppliesTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.MatrixDefaultComplexityCreateTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.MatrixDefaultComplexityRoutingTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.NamedCodexAgentLaunchTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.PinnedAgentKindTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.PinnedCodexProfileDispatchLaunchTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.PinnedProfileLaunchSpecTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.RequiredSingleCandidateRefusalTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.TaskLaunchTokenBoundaryTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.TaskProviderWaitReaderUnitTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |
| Antiphon.Tests.Application.TaskSessionOwnershipTests | Antiphon.Tests | Antiphon.Server.TaskCreate.Tests |


### Clean-up of the project file of Antiphon.Tests

No class moves. Read on ad0e42c871 on 2026-12-30: for each entry, the compiled files that name one of its types, followed from the test classes and the hooks. Nothing of this is built or run yet.

| Kind | What goes | Where it is used |
|---|---|---|
| Helper programs | OwnedChild, CustodyTestChild, ScriptHarnessHost, HostLoad.Probe, Checkpoints.LifecycleHost, Checkpoints.FilterHost, Checkpoints.RepeatHost, Checkpoints.GitFixture, DerivedImpactIndex, LandGraphAudit | in the projects whose tests start them |
| Libraries | LandGraphAudit.Core, CliLauncher | Antiphon.Tests.Release, Antiphon.Tests.Scripts |
| Packages | OpenTelemetry.Exporter.InMemory, OpenTelemetry.Exporter.OpenTelemetryProtocol, System.Security.Cryptography.ProtectedData | Resilience, Support.Core, OperatorCli |
| Helper files | 16 linked files, and 17 files of this project that only other projects compile | their files stay where they are |

**The rows of BuildOutputNestingTests.** Six of the eleven programs go. The row of a program goes with it if a test starts that program on Windows and on Linux in a project that builds it.

| Program | Test that starts it on both systems |
|---|---|
| CustodyTestChild | LandingGitTests (C1076) in Antiphon.Server.Git.Tests |
| ScriptHarnessHost | NightlyHostTests in Antiphon.Tests.Scripts |
| HostLoad.Probe | C1514HostLoadHistoryTests in Antiphon.Server.HostLoad.Tests |
| Checkpoints.FilterHost | TestSelectionExecutionTests in Antiphon.Tests.Scripts |
| LandGraphAudit | LandGraphEvaluationTests in Antiphon.Tests.Release |
| OwnedChild | none on Linux. Its row is a test of NightlyNativeOwnershipTests in Antiphon.Tests.Scripts now |

**The 29 mirror cases stay.** TimeoutAuditTests (7), WriteBehindFileSystemTests (10) and ReadThroughFileSystemTests (12) are compiled here from the test projects of their libraries. Those three projects are child projects in the execution policy: no suite runs them, and Antiphon.Tests is the place where the cases run in a nightly or an rc. So the libraries TimeoutAudit, IO.WriteBehind and IO.ReadThrough stay referenced too.

**Files that looked doubtful.** ExpectedDurationAttribute and ExpectedDurationRoster are used by ExpectedDurationSyncTests, which is in Antiphon.Tests.Invariants and reads its own assembly. PlatformTaxonomy stays compiled, as in the other test projects, so that a class here can carry its attributes. Its embedded copy had no reader and goes.

Card1151Pending, Card1156Pending and DatabaseCollection have no user at all. They stay for now, because the first two throw a skip and are counted by the skip ceilings.

### Group 5b, first part — The last users of the gateway and the chat adapters

5 classes with 20 methods and 28 cases leave Antiphon.Tests. Nothing of this is built or run yet.

| New project | Classes | Cases | What it takes |
|---|---:|---:|---|
| Antiphon.Server.OutboundDelivery.Tests | 3 | 23 | AlertRoutingTests, AlertRoutingUnitTests and C2639DesktopDiskFloorTests: an alert goes through a real broker and the gateway to the fake Slack server |
| Antiphon.Server.ReviewWeb.Tests | 2 | 5 | who is asked about a review gate, and how the Teams adapter shows it |

**Why these five.** Antiphon.Tests no longer references Messaging.Gateway, Messaging.Slack, Messaging.Teams, NightlyWatchdog and Testcontainers.Redpanda, and it no longer builds the outbound probe. The cut had sent the three alert classes to Antiphon.Server.HostLoad.Tests. That project would have needed all of it.

**The helper commit.** The scripted HTTP handler of C545World is RecordingHttpHandler in Antiphon.Tests.Support.Core, and the runner of WorkspaceDiskAlertIntakeTests is DiskAlertPollRunner in Antiphon.Tests.Support. C545World goes to Antiphon.Tests.Scripts, SharedRedpandaBroker and UnifiedOutboundTransport to OutboundDelivery. Each has one user project now.

**The lane.** OutboundDelivery runs one test at a time. It took 11 minutes on the laptop on 2026-12-29, and the three classes add about half a minute. No limiter, key, marker or category changes.

None of the five has a price.

| Class | Old project | New project |
|---|---|---|
| Antiphon.Tests.Application.AlertRoutingTests | Antiphon.Tests | Antiphon.Server.OutboundDelivery.Tests |
| Antiphon.Tests.Application.AlertRoutingUnitTests | Antiphon.Tests | Antiphon.Server.OutboundDelivery.Tests |
| Antiphon.Tests.Application.C2639DesktopDiskFloorTests | Antiphon.Tests | Antiphon.Server.OutboundDelivery.Tests |
| Antiphon.Tests.Review.ReviewGateAskIdentityTests | Antiphon.Tests | Antiphon.Server.ReviewWeb.Tests |
| Antiphon.Tests.Review.ReviewGateAskRecipientTests | Antiphon.Tests | Antiphon.Server.ReviewWeb.Tests |

### Group 5b, second part — Worktrees, git and the host clean-up

26 classes with 229 methods and 375 cases leave Antiphon.Tests: the 24 of the inventory of 2026-12-30, and two checks that name one of them as a type. Nothing of this is built or run yet.

| New project | Classes | Methods | Cases | Seconds | What it takes |
|---|---:|---:|---:|---:|---|
| Antiphon.Server.WorktreeCleanup.Tests | 15 | 107 | 163 | 278 | what needs the server: the temp sweep, worktree roots and listings, card clean-up recovery, retirement leases, scratch checkouts, the host clean-up jobs |
| Antiphon.Server.Git.Tests | 8 | 58 | 84 | 11 | what needs no server: the server git process, index locks, ignore previews, the no-follow delete, lock diagnostics, the child lock |
| Antiphon.Server.RunnerSettlement.Tests | 2 | 55 | 119 | no price | C1677RetentionServerTests, and the half of C0824TransportLimiterTests that checks it |
| Antiphon.HostCleanup.Tests | 1 | 9 | 9 | no price | HostCleanupCheckpointReceiptTests |

The assembly census builds all four projects already, so the four classes with a row in the CARD-2082 roster can go.

**Against the first assignment.** Antiphon.Server.Git.Tests may not reference the server, and ServerGitAssemblyTests checks that. So GitWorkspaceRepositoryProbeTests, RepoToplevelFidelityTests and WorkspaceInfoGitIntegrationTests are in WorktreeCleanup. Five classes of the host clean-up need the server or its core, and most of them a database, so they are there too.

**C1677RetentionServerTests** first went to WorktreeCleanup. RunnerSettlement has the unit tests of the same service, the slot transport world and the workspace rig lane, so nothing has to be linked there, and the class shares its lane with C0824WorkspaceSlotServerTests again.

**C0824TransportLimiterTests is one class again.** Group 3a had split it. The four method rows for the retention rig joined the other five, and the check of the lanes, which was in both halves, runs once for both classes. That is one case less. The class has only the category Unit, as the half in RunnerSettlement had. With RepositoryInvariant every Merge batch would build that project too.

**A check that came along.** NativeWindowsFixtureGateTests creates a WorktreeLockDiagnosticsWindowsTests. ExpectedPlatformSkipRosterInvariantTests stays and names WorktreeNoFollowDeleteTests as text.

**Shared files.** The slot transport world and the workspace rig lane belong to Antiphon.Server.RunnerSettlement.Tests now, and nothing links them any more. WorktreeLockChild belongs to the git project, and Antiphon.Tests.Tui links it. WorktreeCleanup becomes a friend of Antiphon.SessionRunner.Abstractions.

**A Merge batch has one row more.** HostCleanupCheckpointReceiptTests is one of its fixed classes. The row builds a small project without a server.

**The selection set of the git project** listed 14 covering tests that had stayed in Antiphon.Tests. They are in the project itself now, so the set has no members of its own.

**The longest lane.** WorktreeCleanup took 15 minutes 22 seconds for 887 cases on the laptop, four tests at a time. The new classes add 278 recorded seconds plus 10 classes without a price; an estimate for the whole is 17 to 19 minutes. RunnerSettlement took 14 to 16 minutes for 670 cases, and an estimate with the 114 new ones is 16 to 19. Git took 3 minutes and stays below 5. Apart from the category above, no limiter, key, marker or category changes.

Without a price: C0824TransportLimiterTests, C1677RetentionServerTests, C1677TempSweepServerTests, C2244WorktreeRootResolutionTests, GitIgnorePreviewTests, GitWorkspaceRepositoryProbeTests, HostCleanupCheckpointReceiptTests, HostCleanupReceiptTests, HostCleanupWorktreeInventoryTests, NativeWindowsFixtureGateTests, RepoToplevelFidelityTests, RepositoryChildLockTests, RetirementLeaseTests, ScratchCheckoutTests, ServerGitProcessTests, WorktreeListParsingTests, WorktreeLockDiagnosticsWindowsTests, WorktreeNoFollowDeleteTests, WorktreeNoFollowDeleteUnixTests, WorktreeTreeListingTests.

| Class | Old project | New project |
|---|---|---|
| Antiphon.Tests.Application.C1677RetentionServerTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests |
| Antiphon.Tests.Application.C1677TempSweepServerTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.C2244WorktreeRootResolutionTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.CardWorktreeCleanupRecoveryTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.GitIgnorePreviewTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Application.GitIndexLockPathTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Application.GitWorkspaceRepositoryProbeTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.HostCleanupMaintenanceTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.HostCleanupOrchestrationTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.HostCleanupReceiptTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.HostCleanupReportTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.HostCleanupWorktreeInventoryTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.RepoToplevelFidelityTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.RetirementLeaseTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.WorkspaceInfoGitIntegrationTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Application.WorktreeListParsingTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Infrastructure.HostCleanupCheckpointReceiptTests | Antiphon.Tests | Antiphon.HostCleanup.Tests |
| Antiphon.Tests.Infrastructure.RepositoryChildLockTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.ScratchCheckoutTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Infrastructure.ServerGitProcessTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.WorktreeLockDiagnosticsWindowsTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.WorktreeNoFollowDeleteTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.WorktreeNoFollowDeleteUnixTests | Antiphon.Tests | Antiphon.Server.Git.Tests |
| Antiphon.Tests.Infrastructure.WorktreeTreeListingTests | Antiphon.Tests | Antiphon.Server.WorktreeCleanup.Tests |
| Antiphon.Tests.Invariants.C0824TransportLimiterTests | Antiphon.Tests | Antiphon.Server.RunnerSettlement.Tests, as Antiphon.Tests.Application.C0824TransportLimiterTests |
| Antiphon.Tests.Invariants.NativeWindowsFixtureGateTests | Antiphon.Tests | Antiphon.Server.Git.Tests |

### Group 4f — Replies and settlement

34 classes with 579 methods and 856 cases leave Antiphon.Tests for the new project Antiphon.Server.TaskReply.Tests, suite `server-task-reply`: what a delegate's reply does to its task. Turn ends, questions and answers, input and refinement, reports, settlement races, the completion note, and the recovery of all that after a restart. Nothing of this is built or run yet.

**Against the cut.** SiblingToolReportBoundaryTests and SettlementLockOrderTests join the 31 classes of the cut that were left, and so does TaskCompletionRestartTests, which came with CARD-2865. DelegationQuestionDetectionTests shared a file with three classes that stay, so the first commit gives it a file of its own.

**The nested harness comes along.** ClosingReportNudgeLifecycleTests, SiblingToolReportBoundaryTests, TaskCompletionRestartTests and TerminalTaskResidueTests use the workspace, the scope factory and the seeds inside AgentTaskReplyIntegrationTests. The members that group 4b left there as forwarders stay: they pass the database of the running case, and about 700 calls use them.

**The project has a crash worker.** TaskCompletionRestartTests starts its own assembly again. So the project has its own TestWorkerModes, WorkerModeTests with two cases, and an assembly hook that runs a requested worker before the database opens. Antiphon.Tests keeps the worker of the check compaction. The parent of the crash worker waits for a ready file and stops the child, and the two `WorkerModeTests` read an exit code from a child that never starts a test session. Neither passes a report option.

**Class teardowns.** No class has an After(Class), so ClassTeardownTrackerHooks is not compiled here. The assembly hook disposes the database through WebTestAssemblyBootstrap, as every other project does.

**Shared files.** DecisionTempWorkspace, RecordingInterruptRunner and InMemoryDecisionQuestionFixture belong to the project. PickupFixture, GrokScreens, OverdueSweepHarness, InMemoryTaskReportTurnStore, WallRerouteFixture and the two process limiters are compiled by link, because other projects use them too.

**The longest lane.** The whole run of Antiphon.Tests on the laptop on 2026-12-30 adds up to 2,351 seconds for AgentTaskReplyIntegrationTests, which runs up to four wide on the git lane: about 10 minutes. The strict lane has BlockedReplyReportRetentionTests with 173 seconds, ContinuationSettlementTests with 157 and the six crash cases. All cases with a time add up to 53 minutes, four wide, and the classes that run alone come after them. An estimate for the whole project is 16 to 20 minutes. No limiter, key, marker or category changes.

Without a price: AgentTaskDeadSessionReconciliationTests, AgentTaskDecisionQuestionApiTests, AgentTaskDecisionQuestionTests, AgentTaskDecisionQuestionUnitTests, AgentTaskInputServiceUnitTests, AgentTaskMidTurnRefineTests, AgentTaskSettlementRaceTests, CardTaskSettlementUnitTests, ClosingReportNudgeLifecycleTests, DelegateBindRefusalRecoveryTests, DelegateBindRefusalRecoveryUnitTests, DelegationQuestionDetectionTests, InternalDecisionPolicyTests, PublishedCardCompletionUnitTests, SettlementLockOrderTests, SiblingToolReportBoundaryTests, TaskCompletionRestartTests, TaskReportFloorIndexTests, TaskReportTurnSelectorTests, TaskReportTurnSelectorUnitTests, TerminalTaskResidueTests.

| Class | Old project | New project |
|---|---|---|
| Antiphon.Tests.Application.AgentTaskAnswerTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.AgentTaskCatchUpSettlementTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.AgentTaskDeadSessionReconciliationTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.AgentTaskDecisionQuestionApiTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.AgentTaskDecisionQuestionIntegrationTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.AgentTaskDecisionQuestionTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.AgentTaskDecisionQuestionUnitTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.AgentTaskInputFallbackTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.AgentTaskInputServiceUnitTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.AgentTaskInputSpillTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.AgentTaskInternalDecisionLifecycleTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.AgentTaskMidTurnRefineTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.AgentTaskRefineTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.AgentTaskReplyIntegrationTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.AgentTaskReplyOverlayTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.AgentTaskSettlementRaceTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.BlockedReplyReportRetentionTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.CardTaskSettlementTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.CardTaskSettlementUnitTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.ClosingReportNudgeLifecycleTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.ContinuationSettlementTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.DelegateBindRefusalRecoveryTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.DelegateBindRefusalRecoveryUnitTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.DelegationQuestionDetectionTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.InternalDecisionPolicyTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.PublishedCardCompletionTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.PublishedCardCompletionUnitTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.SettlementLockOrderTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.SiblingToolReportBoundaryTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.TaskCompletionRestartTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.TaskReportFloorIndexTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.TaskReportTurnSelectorTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.TaskReportTurnSelectorUnitTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |
| Antiphon.Tests.Application.TerminalTaskResidueTests | Antiphon.Tests | Antiphon.Server.TaskReply.Tests |

### What stays in Antiphon.Tests — the decision of 2026-12-30

Batch 4f is the last one that leaves. The other batches of the cut stay. The numbers are from the inventory on 21b20ccbd1: 652 of the 1,099 code commits of three days selected a class of Antiphon.Tests.

| What stays | Classes | Cases | Why |
|---|---:|---:|---|
| 4e, the recovery boundary and the dispatcher core | 23 | 853 | Without them 622 of the 652 commits still select Antiphon.Tests, because the same edits select the reply classes and the documentation rules. The boundary class has a roster row, so the census, and with it every Merge, would build one more project |
| The rest of 5b | 74 | 754 | Cheap tests for 15 projects, and no reference of Antiphon.Tests goes with them. 12 of the classes have a roster row for a project that the census does not build |
| The live canaries | 23 | 87 | Nearly all are skipped in normal runs, and only two commits selected nothing else. The live lane catalogue and its input pin name them with this assembly |

What is tied to this assembly, the repository rules and the tests of the test kit stay as described in the next section.

Three things would change the decision: a wish to isolate the recovery boundary, which had 34 commits in three days; one more project in the census for another reason; or other work on the live lane catalogue.

### Groups 4 and 5 — the cut and the order

Read on 90d314836b and on master 31f53d8078 of 2026-12-28. The commits are those of seven days on master that touched a test file of the area; the first number leaves out the split itself, generated files and commits that touch more than 30 test files.

| Group | Area | Classes | Cases | Seconds | Without a price | Commits | All commits |
|---|---|---:|---:|---:|---:|---:|---:|
| 4 | Dispatcher | 71 | 1,715 | 8,856 | 39 | 56 | 66 |
| 4 | Reply and settlement | 30 | 719 | 1,447 | 17 | 40 | 45 |
| 4 | Task create and list | 44 | 584 | 708 | 25 | 20 | 28 |
| 4 | Channels and distillation | 28 | 514 | 2,868 | 15 | 19 | 24 |
| 4 | Parking, delegate command | 3 | 31 | 221 | 0 | 0 | 1 |
| 5 | Review evidence and review engine | 46 | 427 | 2,410 | 30 | 7 | 12 |
| 5 | Platform and hosting | 48 | 475 | 91 | 41 | 39 | 42 |
| 5 | Retention, disk and host | 18 | 318 | 98 | 14 | 10 | 14 |
| 5 | Test infrastructure | 37 | 384 | 637 | 27 | 20 | 36 |
| 5 | Repository guards | 40 | 300 | 1 | 39 | 18 | 64 |
| 5 | Server2, desktop, nightly and operator scripts | 29 | 482 | 101 | 24 | 14 | 20 |
| 5 | Cards, expectations, instructions | 5 | 35 | 46 | 3 | 5 | 6 |
| 2 | The 19 classes that wait since group 2 | 19 | 196 | 928 | 13 | 7 | 11 |
| 3 | What stayed of group 3 | 29 | 162 | 113 | 26 | 3 | 7 |

Five linked mirror classes have no file here and are not in the table.

**The order: calm areas first, the busiest last.**

| Order | Batch | What it takes | Classes | Cases | Seconds | Without a price | Commits |
|---|---|---|---:|---:|---:|---:|---:|
| 1 | 5a | Review evidence, verification rounds, interim verification. Prepared on refactor/split-group5a-review-evidence | 34 | 338 | 2,696 | 15 | 2 |
| 2 | 4a | The base of a dispatched worktree: selection, siblings, notifications. Prepared on refactor/split-group4a-dispatch-base | 25 | 516 | 4,236 | 9 | 6 |
| 3 | 4c | Pipeline status and handoff, holds, admission, sweeps. Prepared on refactor/split-group4c-dispatch-pipeline | 25 | 298 | 1,364 | 15 | 9 |
| 4 | 5c | Operator commands and the docker stack against the server, as far as the CARD-2082 roster lets them go. Prepared on refactor/split-group5c-scripts | 16 | 192 | 94 | 12 | 14 |
| 5 | 4b | Channels, distillation and the outbound transport. Prepared on refactor/split-group4b-channels | 28 | 482 | 2,868 | 15 | 19 |
| 6 | 4d | Task create, list, capability, pricing. Prepared on refactor/split-group4d-task-create | 42 | 552 | 521 | 23 | 20 |
| 7 | 5b | The last users of the gateway and the chat adapters. Prepared on refactor/split-group5b-freeing | 5 | 28 | - | 5 | - |
| 8 | 5b | Worktrees, git and the host clean-up. Prepared on refactor/split-group5b-worktrees | 26 | 375 | 289 | 20 | 10 |
| 9 | 4f | Replies and settlement, after CARD-2865. Prepared on refactor/split-group4f-task-reply | 34 | 856 | 1,389 | 21 | 40 |
| stays | 4e | The dispatcher core and the recovery boundary | 23 | 847 | 3,605 | 17 | 48 |
| stays | live | The live canaries | 23 | 92 | 7 | 22 | 1 |
| stays | 5b | The other classes of hosting, retention, disk and the small areas | 74 | 754 | - | - | - |

The replies and the dispatcher were changed 40 and 48 times in the last week. They need a short freeze. Batches after 5a should wait until the builds of groups 2 and 3 have shown what the text checks miss.

**The cut by seconds.** With the lane change below, no project of the cut has more than about 24 recorded minutes in a lane that is one wide: the strict process lane, a shared key or a test that runs alone. The largest class of all, DelegationDispatchRecoveryBoundaryTests with 567 cases and 3,505 seconds, has a limit of four and gets a project of its own, because 39 of the 48 commits of its batch are in it.

| Batch | Project | Classes | Cases | Seconds | One wide, seconds | Without a price (strict) |
|---|---|---:|---:|---:|---:|---:|
| 4a | Antiphon.Server.DispatchBase.Tests (new) | 22 | 485 | 2,917 | 1,262, after the lane change 859 | 8 (0) |
| 4a | Three existing projects, one class each | 3 | 31 | 1,319 | 1,319 | 1 (1) |
| 4b | Antiphon.Server.OutboundDelivery.Tests | 12 | 141 | 2,338 | 2,338, on the laptop about 800 | 7 (3) |
| 4b | Antiphon.Server.Channels.Tests | 11 | 217 | 200 | 194 | 5 (0) |
| 4b | Antiphon.Server.Distillation.Tests | 5 | 124 | 330 | 330 | 3 (2) |
| 4c | Antiphon.Server.DispatchPipeline.Tests (new) | 20 | 226 | 1,284 | 441 | 12 (1) |
| 4c | Antiphon.Server.Routing.Tests | 4 | 67 | 52 | 52 | 3 (0) |
| 4c | Antiphon.Server.PostLandMutation.Tests | 1 | 5 | 28 | 28 | 0 (0) |
| 4d | Antiphon.Server.TaskCreate.Tests (new) | 39 | 546 | 521 | 50, on the laptop below 900 | 20 (0) |
| 4d | Two existing projects | 3 | 6 | - | - | 3 (0) |
| 4e | Antiphon.Server.DispatchRecovery.Tests (new) | 1 | 567 | 3,505 | 0 | 0 (0) |
| 4e | Antiphon.Server.Dispatcher.Tests (new) | 22 | 280 | 100 | 17 | 17 (0) |
| 4f | Antiphon.Server.TaskReply.Tests (new) | 32 | 747 | 1,622 | 1,402 | 18 (1) |
| 5c | Antiphon.Server.StackContracts.Tests (new) | 12 | 173 | 91 | 20 | 9 (3) |
| 5a | Antiphon.Server.ReviewEvidence.Tests (new) | 34 | 338 | 2,696 | 1,443 | 15 (2) |

**The one lane change** is in batch 4a. Five classes start only git in scratch repositories they own. The preparation changed the lane of two of them; the other three have a case too close to its limit or measure a speed, and one of those three went to a project with a free strict lane. The section of group 4a has the times.

**What needs the assembly census.** DelegationDispatchRecoveryBoundaryTests, PipelineSpeedIntegrationTests, DispatchHoldLedgerTests and 29 other classes of the batches have a method that the CARD-2082 roster defers. The census has to load their new project, or they stay.

**What has to stay in Antiphon.Tests, and why.** 25 classes with 422 cases are tied to this assembly:

- 7 classes (208 cases) check this assembly itself, its lanes, its categories, its allowlist and its teardown: ClassTeardownTrackerTests, ProcessSpawnLimitTests, ScriptModelSpawnLaneTests, SlowTestRegistryMergeTests, SlowTestTripwireTests, TestClassificationPolicyTests, TestLaneCategoryGuardTests.
- 8 classes (99 cases) start this assembly again as a child or a worker: CheckCompactionCrashTests, CheckCompactionFixtureTests, CheckCompactionWorkerLifetimeTests, CheckNoteDeliveryHandoffTests, TestDbFixtureLazyInitializationInvariantTests, TestDbFixtureLazyInitializationTests, TestDbFixtureLifecycleTests, TestDbRuntimeWarmupTests. The database fixture checks need one worker, and that is the check compaction.
- 10 classes (115 cases) are run again by the CARD-1210 audit, which starts this assembly with a fixed filter: ChannelOutboundStorageTests, CodexRootExecContractInvariantTests, CodexRootExecContractTests, GitMinimumVersionGuardTests, GrokSha256PinTests, HostJqPrerequisiteScriptTests, JqRunnerImageContractInvariantTests, JqRunnerImageContractTests, WindowsUnitPlatformAdmissionInvariantTests, WindowsUnitPlatformAdmissionTests. They could follow if the audit could start another assembly.

36 more (246 cases) can go but gain nothing. They are repository rules, and most of them need a server type or name a type of this assembly. Antiphon.Tests.Invariants references no server and stays quick that way, so Antiphon.Tests is the right home for them: AreaMapContractTests, BootStallDocumentationTests, BuildOutputNestingTests, C1729LayeringGuardTests, ChannelOutboundContractTests, CheckpointManifestDocumentationTests, D2AdvisoryDocumentationTests, EfLambdaClockGuardTests, ExpectationWatchdogJobInvariantTests, ExpectedPlatformSkipRosterInvariantTests, ExpectedPlatformSkipRosterTests, InstructionFileStampInvariantTests, LandDeliveryWaitRoutingTests, LandNonCodeSkipInvariantTests, LiveLaneExecutableInvariantTests, LiveLaneFingerprintInvariantTests, LiveLaneIsolationInvariantTests, MechanicalPcContractTests, NativeLinuxPolicyWitnessMutationTests, OrchestratorBundleOwnershipTests, PhoneHomeCompletedCardTransportInvariantTests, PlanCheckpointClassSelectionGuardTests, PostLandMutationContractTests, PostLandRetrospectiveContractTests, ProductionRunnerGuardTests, ProductionRunnerIsolationTests, ProviderEndpointDocumentationTests, RunnerBranchContractDocumentationTests, RunnerDefaultGuidanceTests, ScopedVerificationInstructionTests, SequentialOverrideWordingTests, SessionRunnerAbsenceEvidenceDocumentationTests, SiblingInspectionDeadlineWitnessTests, SmokeTests, StandingBootDocumentationTests, TaskPlatformGuidanceTests.

24 classes (164 cases) are tests of the test kit that need the database or the server: C2622OutputWriterTests, DelegationTestServicesTests, DirectoryLinkFixtureWindowsTests, EntityScalarSnapshotConsumerGuardTests, EntityScalarSnapshotTests, GitTreeTemplateTests, InMemoryTransactionsTests, LandingFixtureGitInProcessTests, LiveFixtureTextTests, LoadTimeoutBoundWitnessTests, LocalStoreTests, OwnedTempLeakTests, PairedOverheadStatisticsTests, PtyBackendEnvGuardTests, QueueTestClockGuardTests, ReportBudgetWorkspacePortabilityTests, TestDbBakedImageLifecycleTests, TestDbClonePoolTests, TestDbFixtureSchemaCacheLifecycleTests, TestMigrationFingerprintTests, TestSchemaSnapshotTests, TestTimingChokePointTests, TestTimingOperationLabelTests, TestTimingRecorderRedactionTests. They could become a project of their own at the end.

So Antiphon.Tests could shrink to about 63 classes with 678 cases, and to 25 with 422 if the rules moved too. The decision of 2026-12-30 above stops earlier.

### After group 4f — Map of what Antiphon.Tests still holds

222 classes with about 1,739 methods and 2,884 cases, without the classes of the folder Checkpoints. Every row is a new count, so the rows add up. A class counts with the larger of two numbers, the source text and an earlier discovery, because a data source can run code. Seconds are the sum of the last recorded class costs, and only a third of the classes have one. Heat counts the commits since 2026-12-12, without the split commits and without commits that touch more than 30 files: quiet is below 8, warm below 20, hot from 20.

| Area | Classes | Methods | Cases | Seconds | Heat |
|---|---:|---:|---:|---:|---|
| Dispatcher | 26 | 377 | 950 | 4,043 | hot |
| Test infrastructure | 37 | 250 | 387 | 637 | hot |
| Platform and hosting | 40 | 311 | 380 | 68 | hot |
| Repository guards | 36 | 214 | 285 | 1 | hot |
| Server2 and Docker scripts | 9 | 191 | 262 | 20 | quiet |
| Review evidence | 15 | 59 | 138 | - | warm |
| Retention and disk | 7 | 74 | 121 | 9 | warm |
| Grok, Codex and Claude | 22 | 73 | 75 | 7 | hot |
| Session queue | 3 | 43 | 49 | 102 | hot |
| Landing | 4 | 22 | 37 | 94 | warm |
| Desktop legacy release | 1 | 8 | 35 | - | quiet |
| Channels and distillation | 1 | 21 | 33 | - | quiet |
| Nightly, rc and release | 5 | 26 | 29 | 8 | warm |
| Standing sessions and specialists | 1 | 4 | 28 | - | warm |
| Cards and boards | 3 | 18 | 18 | 30 | quiet |
| Task create and list | 1 | 11 | 11 | - | hot |
| Operator CLI | 1 | 3 | 10 | 19 | quiet |
| Session runtime | 2 | 9 | 9 | - | hot |
| Expectations | 1 | 8 | 9 | - | quiet |
| Desktop scripts | 2 | 8 | 8 | - | quiet |
| No area yet | 3 | 6 | 7 | - |  |
| Parking and task ceilings | 1 | 2 | 2 | 26 | quiet |
| Runner and phone home | 1 | 1 | 1 | 4 | hot |

The cut of groups 4 and 5, their order and what stays for good are in the section above.
