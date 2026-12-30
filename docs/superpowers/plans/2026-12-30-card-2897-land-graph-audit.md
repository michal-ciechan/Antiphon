# CARD-2897 land graph audit performance

Baseline `d2ea61e2fa17f295ebccdc20acc4e2ad26930370`.

The baseline approves only after the source evaluation, an independently writable sibling copy and the canary evaluation agree. The source pass must observe absent and present reads, evaluated item paths, includes and imports, and the real solution and ProjectReference closure. The canary must establish the same graph after removing README.md, replacing and adding documentation, and omitting ignored output. A separate MSBuild evaluation with its own filesystem context is required. Within one audit the source and SDK are stable. External writes into the audited inputs or owned scratch directory during the audit are unsupported.

## Performance budget

Measure cold and warm source-tree data on the same runner using the same read-only Check command. Keep per-project MSBuild, policy and snapshot timings plus phase timings and wall time. The cold sample uses file-specific cache advice on tracked files. It leaves shared SDK and package caches alone. Samples are provisional. Native desktop elapsed time is an open measurement. Keep the existing pass, copy and process ceilings.

The new clock and cleanup cases use private in-process fixtures with zero Git, dotnet or shell launches. The Linux timeout CLI fixture still takes a held child and its existing repo seed. The Release audit class has a bounded roster but no bound on discovery across the audited project graph. The policy and invariant classes scan the workspace without a fixed file-count bound. Rows select these named invariants because they cover graph independence, fixture and run policy, and source-to-test selection. The complete Unit lane is nightly/rc work. Serial rows admit one slot at a time and share one build per project per group. Row times below are provisional existing selection costs, including the first build. Build and slot times are recorded separately.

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
| CP-5 | final | tests/Antiphon.Tests.Invariants | repository-invariants | `/*/*/(LandGraphAuditProjectInstanceTests*)\|(TestFixtureCleanupGuardTests*)\|(DerivedImpactIndexInvariantTests*)/*` | R-1, R-2 | All named classes execute and pass | 3 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-6 | final | tests/Antiphon.Tests.Scripts | script-invariants | `/*/*/(ScriptProjectDependencyTests*)\|(DerivedImpactIndexTests*)\|(ImpactedClassesSelectorTests*)\|(NightlyScriptsTests*)/*` | R-1, R-2 | All named classes execute and pass | 4 | 5 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-7 | final | tests/Antiphon.Tests | policy-and-layering | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-2 | All named classes execute and pass | 8 | 10 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-8 | final | CP-3 | graph-and-qualification | `/*/*/(LandGraphSdkRemovalPolicyTests*)\|(LandGraphCanaryToleranceTests*)\|(ReleaseImpactEvaluationTests*)\|(QualificationInvariantPreflightTests*)/*` | V-4, R-1 | All named classes execute and pass | 4 | 2 | true | TUNIT_DISABLE_JSON_REPORT=true |

## Mutation handoff

These single-method variants remain pending for SourceLanding Mutation on a bound source pack. Restore after each red and confirm the identical method goes green.

| Variant | Production change | Exact method | Required red |
|---|---|---|---|
| PC-1a | Give pass 2 only the time pass 1 left unused. | `/*/*/LandGraphEvaluationTests/PerPassClocksApproveWhenEachPassUsesItsWholeBudget` | A clean pass 2 cannot complete with no time left. |
| PC-2a | Restore the legacy evaluation failure wording for an elapsed phase. | `/*/*/LandGraphEvaluationTests/PhaseTimeoutStatesElapsedAndBudget` | The timeout verdict is missing. |
| PC-3a | Fall back to a plain recursive directory delete on a recorded canary. | `/*/*/LandGraphEvaluationTests/C2897_RecordedCleanupRemovesReadOnlyFiles` | The read-only copy remains on native Windows. |
| PC-4a | Restore the wrapper's refusal wording for a timed-out audit child. | `/*/*/LandGraphCommandTests/TheLandRefreshHopCapturesTheToolAndBoundsIt` | The wrapper misclassifies the timeout. |
