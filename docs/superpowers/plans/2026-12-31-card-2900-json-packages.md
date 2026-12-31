# CARD-2900 JSON and MessagePack verification

Three package versions live in Directory.Build.props. Hangfire's floor belongs on Server.
System.Text.Json flows from the MCP, AI and A2A libraries to their consumers.
Only AppHost and Tests.Scripts need the 2.x MessagePack fix. Keep Aspire at 9.3.0,
the independent 3.x review codec and the existing target frameworks.

## Verification

- V-1 compares the assets of all 194 projects after an online transitive audit
  before and after the pins. Run a separate evaluation of Windows package conditions
  on Linux. Count advisories and versions by package, project and runtime root.
  Reject feed errors and missing assets. Keep the ordinary audit settings unchanged.
- V-2 uses CP-1 on both sides of the change. First capture the PostgreSQL job
  invocation and argument columns with Hangfire.Core 1.8.25 and Json.NET 11.0.1.
  The revised CP-1 replays those values in a fresh database and requires the entire
  writer output to equal them in PostgreSQL. Both versions must run the same stored
  values through Hangfire. That equality makes the old reader's result applicable to
  new writes without adding the vulnerable library to the upgraded graph.
  Check the two production types, the retirement update, cancellation tokens,
  UTC date, enum and nullable argument. Only the loaded version guard should
  fail before the pin. CP-2 covers re-opening storage and job type rewrites.
- V-3 covers persisted checkpoint evidence, HTTP snapshots, JSON contracts for the
  runner and its clients, A2A, MCP, integrations, and the independent review codec.
  TUnit already selects System.Text.Json 10.0.16. Use V-1 and V-4 to verify version
  resolution outside the test hosts.
- V-4 requires one analyzer-enabled solution build and one framework-dependent
  Release linux-x64 publish each of Server and SessionRunner in their default
  folders. Read their DLL file versions and dependency manifests.
- V-5 uses land-graph-land-refresh with the task base for the changed definition,
  including its final check, and regenerate-derived-impact-index for the index.
- R-1 covers every admitted RepositoryInvariant row. The main invariant row also
  runs TestClassificationGuardTests, NativeLinuxPolicyWitnessTests,
  TestLaneCategoryGuardTests, MechanicalPcContractTests, TaskPlatformGuidanceTests
  and C1729LayeringGuardTests. CP-4 completes the nine-class guard batch.
- R-2 uses impacted-classes on the full task range. Count overlapping cases once.
  Native Windows execution is separate. No OS-selected runtime behavior or
  database schema changes. Zero designed positive controls.

## Performance budget

One shared PostgreSQL template per test host, one clone for CP-1. Three writes,
three replays and one drained runner exercise the two directions. No new worker,
per-case CLI, polling or sleep. The old reader took about five seconds in the case,
plus shared setup. The retained fixture uses a fixed clock. Hangfire storage is
process-wide so its case runs alone. See the CARD-2900 R11 entry in the performance
standards. Source readers and compiled assembly censuses in the invariant namespaces
cannot be bounded by a package name. Allow 20–30 minutes for those projects and
the contract rows, plus time for the diff-selected rows and broker admission.
Import the table, set slotWaitMinutes to 19, and run serially by project with
TUNIT_DISABLE_JSON_REPORT=true and committed HEAD. Keep native output. Share one
build across the project's rows. Inspect TRX for expanded cases and any native skips.
The solution audit, publishes, analyzer build, graph and index are separate manual
checks, each under a host slot. Leave the whole Unit lane to qualification.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | Baseline and Final | tests/Antiphon.Tests | storage | `/*/*/HangfireJsonCompatibilityTests/*` | V-2, R-2 | Legacy version red then both green | 2 | 8 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-2 | Final | tests/Antiphon.Tests | storage | `/*/*/HangfirePostgreSqlStorageTests/Recurring_job_*` | V-2 | Selected cases pass | 2 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-3 | Final | tests/Antiphon.Tests | receipts | `/*/*/PipelineSpeedCorrectionTests/*` | V-3 | Selected cases pass | 1 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-4 | Final | tests/Antiphon.Tests | guards | `/*/*/(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)/*` | R-1 | Selected cases pass | 3 | 8 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-5 | Final | tests/Antiphon.Agents.Codex.Tests | codex | `/*/*/(CodexA2AEndpointTests*)\|(CodexExecUnitTests*)\|(CodexTranscriptNormalizerTests*)/*` | V-3 | Selected cases pass | 3 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-6 | Final | tests/Antiphon.E2E | http | `/*/*/ContractSnapshotTests/*` | V-3 | Selected cases pass | 1 | 12 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-7 | Final | tests/Antiphon.Review.Extensions.Mcp.Tests | mcp | `/*/*/McpReviewExtensionBackendTests/*` | V-3 | Selected cases pass | 1 | 4 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-8 | Final | tests/Antiphon.Review.Events.MessagePack.Tests | codec | `/*/*/ReviewEventWireTests/*` | V-3 | Selected cases pass | 1 | 4 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-9 | Final | tests/Antiphon.Server.Integrations.Tests | integrations | `/*/*/(CachingChatClientTests*)\|(GitHubIssuesTrackerWriteTests*)\|(MasterCiRunReaderTests*)/*` | V-3 | Selected cases pass | 3 | 5 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-10 | Final | tests/Antiphon.Server.Runners.Tests | client | `/*/*/(RunnerReadJsonClientTests*)\|(SessionRunnerGenerationWireTests*)\|(SessionRunnerHttpClientHerdrWireTests*)/*` | V-3 | Selected cases pass | 3 | 5 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-11 | Final | tests/Antiphon.Server.Core.Tests | types | `/*/*/(PipelineStagesJsonTests*)\|(AttentionKindWireTests*)/*` | V-3 | Selected cases pass | 2 | 4 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-12 | Final | tests/Antiphon.SessionRunner.Tests | runner | `/*/*/(ClaudeA2AEndpointTests*)\|(ClaudeA2AUnitTests*)\|(GrokA2AEndpointTests*)\|(GrokA2AUnitTests*)\|(RunnerReadJsonTests*)/*` | V-3 | Selected cases pass | 5 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-13 | Final | tests/Antiphon.SessionRunner.Tests | runner | `/*/*/(BlockedParkWireTests*)\|(C1514HostLoadWireTests*)\|(C1514HostLoadAuthorityTests*)\|(C1514HostLoadSpoolTests*)\|(RunnerAbsenceEvidenceContractTests*)\|(WorkspaceSourceVerificationWireTests*)\|(CompletedCardWorkspaceContractTests*)\|(RunnerPlatformContractTests*)/*` | V-3 | Selected cases pass | 8 | 7 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-14 | Final | tests/Antiphon.Server.ReviewEvidence.Tests | receipts | `/*/*/CheckpointSourceApprovalTests/*` | V-3 | Selected cases pass | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-15 | Final | tests/Antiphon.Server.RunnerCapacity.Tests | runner | `/*/*/(RunnerDefaultsWireTests*)\|(TaskPlatformWireTests*)/*` | V-3 | Selected cases pass | 2 | 5 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-16 | Final | tests/Antiphon.SessionRunner.Tests | settings | `/*/*/(CodexSubscriptionUsageProbeTests*)\|(RunnerSettingOverridesTests*)/*` | V-3 | Selected cases pass | 2 | 5 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-20 | Final | tests/Antiphon.Server.LandProtocol.Tests | impact | `/*/*/LandNonCodeSkipTests/*` | R-2 | Selected cases pass | 1 | 8 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-21 | Final | tests/Antiphon.Server.LandPublication.Tests | impact | `/*/*/(AgentTaskLandPublicationTests*)\|(LandIndexCustodyTests*)/*` | R-2 | Selected cases pass | 2 | 8 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-22 | Final | tests/Antiphon.Server.TaskCommits.Tests | impact | `/*/*/(LandConflictResolverSpawnTests*)\|(LandGeneratedArtifactTests*)/*` | R-2 | Selected cases pass | 2 | 8 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-23 | Final | tests/Antiphon.Server.TaskReply.Tests | impact | `/*/*/(AgentTaskReplyIntegrationTests*)\|(SiblingToolReportBoundaryTests*)/*` | R-2 | Selected cases pass | 2 | 8 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-24 | Final | tests/Antiphon.ServerStack.Tests | impact | `/*/*/ServerDockerInputsTests/*` | R-2 | Selected cases pass | 1 | 8 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-25 | Final | tests/Antiphon.Tests.Release | impact | `/*/*/(C2607ImpactReleaseTests*)\|(IncrementalSelectionSoundnessTests*)\|(LandGraphEvaluationTests*)\|(LandGraphLandRefreshTests*)\|(QualificationRestartTests*)\|(RcImpactSelectionTests*)\|(RcInputManifestTests*)\|(RcInputOwnersMapTests*)\|(RcProjectSelectionTests*)\|(ReleaseImageProofTests*)\|(ReleaseImpactEnvelopeTests*)\|(ReleaseImpactEvaluationTests*)\|(ReleasePublishTests*)/*` | R-2 | Selected cases pass | 13 | 14 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-26 | Final | tests/Antiphon.Tests.Scripts | impact | `/*/*/(DerivedImpactIndexTests*)\|(ImpactedClassesCensusTests*)\|(ImpactedClassesSelectorTests*)\|(RebaseOntoTests*)\|(SolutionImpactTests*)/*` | R-2 | Selected cases pass | 5 | 14 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-30 | Final | tests/Antiphon.Agents.Pty.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-31 | Final | tests/Antiphon.E2E | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-32 | Final | tests/Antiphon.GitInProcess.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-33 | Final | tests/Antiphon.MarkdownPdf.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-34 | Final | tests/Antiphon.Messaging.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-35 | Final | tests/Antiphon.PtyHost.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-36 | Final | tests/Antiphon.Resilience.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-37 | Final | tests/Antiphon.Server.DesktopLegacyRelease.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-38 | Final | tests/Antiphon.Server.Git.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-39 | Final | tests/Antiphon.Server.PhoneHome.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-40 | Final | tests/Antiphon.Server.RunnerSettlement.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-41 | Final | tests/Antiphon.Server.TaskCommits.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-42 | Final | tests/Antiphon.Server.WorktreeCleanup.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-43 | Final | tests/Antiphon.ServerStack.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-44 | Final | tests/Antiphon.SessionRunner.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-45 | Final | tests/Antiphon.TestHarness.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 6 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-46 | Final | tests/Antiphon.Tests.AssemblyCensus | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 12 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-47 | Final | tests/Antiphon.Tests.Invariants | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 12 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-48 | Final | tests/Antiphon.Tests.Release | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 12 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-49 | Final | tests/Antiphon.Tests.Scripts | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 12 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-50 | Final | tests/Antiphon.Tests.Tui | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 12 | TUNIT_DISABLE_JSON_REPORT=true |
| CP-51 | Final | tests/Antiphon.Tests | invariants | `/*/*.Invariants/*/*` | R-1, R-2 | Admitted invariants | 1 | 12 | TUNIT_DISABLE_JSON_REPORT=true |
