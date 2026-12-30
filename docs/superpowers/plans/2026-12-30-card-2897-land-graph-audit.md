# CARD-2897 land graph audit performance

Baseline `d2ea61e2fa17f295ebccdc20acc4e2ad26930370`.

Repair base `4db2552b61b1b24bb22e17c99c2aea83c265fa0f`. Review 29b42891 accepted the cold and warm measurements. Keep them for V-4. CP-12 delays timer delivery past completion. The first two phases finish exactly at budget and the last finishes late. CP-3 also holds the real evaluator at pass 2 until killed and uses its own published record for cleanup. Run the incremental analyzer-enabled solution build for R-3, including the Release project.

The baseline approves only after the source evaluation, an independently writable sibling copy and the canary evaluation agree. The source pass must observe absent and present reads, evaluated item paths, includes and imports, and the real solution and ProjectReference closure. The canary must establish the same graph after removing README.md, replacing and adding documentation, and omitting ignored output. A separate MSBuild evaluation with its own filesystem context is required. Within one audit the source and SDK are stable. External writes into the audited inputs or owned scratch directory during the audit are unsupported.

## Performance budget

Measure cold and warm source-tree data on the same runner using the same read-only Check command. Keep per-project MSBuild, policy and snapshot timings plus phase timings and wall time. The cold sample uses file-specific cache advice on tracked files. It leaves shared SDK and package caches alone. Samples are provisional. Native desktop elapsed time is an open measurement. Keep the existing pass, copy and process ceilings.

The new clock and cleanup cases use private in-process fixtures with zero Git, dotnet or shell launches. The Linux timeout CLI fixture still takes a held child and its existing repo seed. The two-project probe fixture adds one real evaluator invocation to check project attribution. Each pass claims a project/global-property request once and evaluates up to six requests concurrently. The Release audit class has a bounded roster but no bound on discovery across the audited project graph. The policy and invariant classes scan the workspace without a fixed file-count bound. Rows select these named invariants because they cover graph independence, fixture and run policy, and source-to-test selection. The complete Unit lane is nightly/rc work. Serial rows admit one slot at a time and share one build per project per group. Row times below are provisional existing selection costs, including the first build. Build and slot times are recorded separately.

## Verification design

- V-1. Fake time gives each phase its full remaining independent budget. A held or overdue pass fails with its phase and measured elapsed, and yields no approval.
- V-2. The evaluator, command, timeout supervisor and landing refresh propagate one time-specific verdict while retaining nonzero exits and publication stops.
- V-3. Copy deletion handles read-only files and retains the ownership and link guards. The normal and timeout paths use the actual canary and recorded root respectively.
- V-4. The source/canary checks still cover docs, ignored items, links, import and glob policy and mapped solution/reference globals. Measure both full-tree Check samples against the original budgets and verify the graph records.
- R-1. Run the named audit callers and affected test classes in their owning assemblies and inspect fresh TRX.
- R-2. Run fixture cleanup, impact index, classification, mechanical contract, platform guidance and layering guards.
- R-3. Inspect the committed diff, impacted classes, OS witnesses and checkpoint receipts. Run evidence-diff over the full baseline, merge-tree against fetched master, and one analyzer-on build of Antiphon.Tests.Release.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---|---|---|---|
| CP-1 | red | tests/Antiphon.Tests.Release | clock-red | `/*/*/LandGraphEvaluationTests/(PerPassClocksApproveWhenEachPassUsesItsWholeBudget*)\|(PhaseTimeoutStatesElapsedAndBudget*)\|(C2897_RecordedCleanupRemovesReadOnlyFiles*)` | V-1, V-3 | Three executions. Old timeout wording fails. Native Windows deletion is also expected to fail. | 3 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-2 | red | CP-1 | command-red | `/*/*/LandGraphCommandTests/TheLandRefreshHopCapturesTheToolAndBoundsIt` | V-2 | One assertion failure | 1 | 1 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-3 | final | tests/Antiphon.Tests.Release | evaluation | `/*/*/LandGraphEvaluationTests/*` | V-1, V-2, V-3, V-4, R-1 | Named class passes, rostered OS skips permitted | 80 | 9 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-4 | final | CP-3 | audit-callers | `/*/*/(LandGraphCommandTests*)\|(LandGraphLandRefreshTests*)\|(LandAuditToolResolverTests*)\|(LandGraphAuditCleanupTests*)/*` | V-2, V-3, R-1 | All named classes execute and pass | 4 | 3 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-5 | final | tests/Antiphon.Tests.Invariants | repository-invariants | `/*/*/(LandGraphAuditProjectInstanceTests*)\|(TestFixtureCleanupGuardTests*)\|(DerivedImpactIndexInvariantTests*)\|(RepositoryAnalyzerTableGuardTests*)/*` | R-1, R-2 | All named classes execute and pass | 4 | 3 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-6 | final | tests/Antiphon.Tests.Scripts | script-invariants | `/*/*/(ScriptProjectDependencyTests*)\|(DerivedImpactIndexTests*)\|(ImpactedClassesSelectorTests*)\|(NightlyScriptsTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-1, R-2 | All named classes execute and pass | 6 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-7 | final | tests/Antiphon.Tests | policy-and-layering | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-2 | All named classes execute and pass | 8 | 10 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-8 | final | CP-3 | graph-and-qualification | `/*/*/(LandGraphCanaryToleranceTests*)\|(ReleaseImpactEvaluationTests*)\|(QualificationInvariantPreflightTests*)/*` | V-4, R-1 | All named classes execute and pass | 3 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-9 | final | tests/Antiphon.Server.LandProtocol.Tests | landing-precheck | `/*/*/LandNonCodeSkipTests/*` | R-1 | Named class passes, rostered OS skips permitted | 1 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-10 | final | tests/Antiphon.Analyzers.Tests | fixture-analyzer | `/*/*/TestFixtureCleanupAnalyzerTests/*` | R-2 | Named class passes | 1 | 1 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-11 | final | CP-7 | lane-guard | `/*/*/TestLaneCategoryGuardTests/*` | R-2 | All lane cases pass | 1 | 1 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-12 | repair-red | tests/Antiphon.Tests.Release | late-callback | `/*/*/LandGraphEvaluationTests/C2897_LateTimerCannotApproveOverduePass` | V-1 | One overdue approval before repair | 1 | 1 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-13 | final | tests/Antiphon.Server.WorktreeCleanup.Tests | custody-impact | `/*/*/(RepositoryChildAdmissionTests*)\|(RepositoryChildRecoveryTests*)\|(WorktreeResidueRecoveryTests*)/*` | R-1 | All three custody helper consumers pass | 3 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-14 | supervisor-red | tests/Antiphon.Tests.Release | late-output | `/*/*/LandGraphEvaluationTests/C2897_SupervisorTimeoutDiscardsLateApproval` | V-2 | Late success leaks into a timed-out gate before repair | 1 | 1 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-15 | final | CP-5 | platform-marker | `/*/*/PlatformSkipGuardTests/*` | R-2 | Raw skip counts reflect the native Windows gate in CP-4 | 1 | 1 | true | TUNIT_DISABLE_JSON_REPORT=true |

## Mutation handoff

The [unbound controls](../mutations/2026-12-30-card-2897-land-graph-audit.md) remain pending for SourceLanding Mutation.
