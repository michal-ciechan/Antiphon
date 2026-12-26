# CARD-2760 Full release groups with passes and skips

Reuse the Full ledger's exact discovery and pinned Windows reason check for both exit shapes. A completed exit-0 group needs executions. Exit 8 still needs only listed skips. Reconcile skip-bearing TRX counters with the rows and ledger, keep ownership and duplicate checks, and show accepted skips separately in Full notes. Leave live-context policy and Impact behavior alone.

## Performance budget

Use CARD-1963's Linux cold build sample of 341 seconds and 1.3 to 4 seconds for similar new cases. Allow 6 minutes for a cold build, 30 seconds of host startup and teardown per row and 22 minutes for the final selection excluding slot admission. These estimates are provisional pending the two CARD-2760 runs, with no measured p95 or timeout changes. Capture phase times, per-case TRX and build provenance under .antiphon/checkpoints. The new integration cases use a fixed clock, one two-case TRX and one pinned Git fixture across Full variants, and the existing shared Impact history with a private restart. Expect about 20 Git calls for Full including setup and publication (up to 60 Windows processes, about 36 seconds at 0.6 seconds per process). Impact uses the existing fake clients. Keep the assembly's process limiter.

For review D-1 allow another 3 minutes for CP-6. One private two-commit selection repository serves five archive cases. Budget about 45 Git calls including setup, receipt creation and attempt selection, up to 135 Windows processes or 81 seconds in the conservative model. Reuse the native Antiphon.Tests build and keep the existing process limiter. Collect the red and green samples with the same provisional budgets.

## Verification design

- V-1 exercises Full publication with a mixed Windows class and checks release notes and exit-8 counts. The Full gate always targets Windows regardless of host.
- V-2 carries a skip-only group from the stopped pin through Impact credit and publication preview, with no dispatch for it. Changing the original trace must invalidate carry.
- R-1 checks named refusals for unlisted skips, wrong reason, newer roster, wrong platform, substituted discovery, unsupported outcomes, counters and a failure in another chunk.
- R-2 covers the CARD-1963 release classes, affected selectors, impact index and guards. The parallel invariant row covers discovery, classification and cross-repository policy for every invariant class in Antiphon.Tests. Its membership follows the repository's open-ended invariant census. Regenerate the index through its tool and check the final diff selection.

- V-3 checks the D-1 archive reader with all passes, a mixed group and a skip-only group. R-1 also checks named refusals for a method or reason listed only by the later candidate. Include the ChangeAware caller of the shared receipt fixture.

Run CP-1 on the original committed tests first and CP-6 on the D-1 regression tests first. Run all rows on the fix, sharing one Antiphon.Tests build. No PC rows.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | tests/Antiphon.Tests | changed | `/*/*/(ReleaseGateAuthorityContractTests*)\|(C2607ImpactReleaseTests*)/*` | V-1, V-2, R-1 | all listed, 0 failed after fix | 10 | 6 |
| CP-2 | S1 | CP-1 | invariants | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 300 | 6 |
| CP-3 | S1 | CP-1 | release | `/*/*/(ReleaseAuthorityTests*)\|(ReleaseGatePublicationAuthorityTests*)\|(ReleaseGatePlatformTests*)\|(ReleaseGateRunTests*)\|(ReleaseGatePolicyTests*)\|(ReleaseGateE2EEvidenceTests*)\|(ReleasePublishTests*)\|(ReleasePromoteTests*)\|(ExpectedPlatformSkipRosterTests*)\|(RcRunEvidenceTests*)/*` | R-2 | all listed, 0 failed | 40 | 4 |
| CP-4 | S1 | CP-1 | affected | `/*/*/(DerivedImpactIndexTests*)\|(RcImpactSelectionTests*)\|(QualificationSupervisorTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)/*` | R-2 | all listed, 0 failed | 100 | 4 |
| CP-5 | S1 | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/(TestFixtureCleanupGuardTests*)\|(TestProjectSolutionMembershipTests*)/*` | R-2 | all listed, 0 failed | 4 | 2 |
| CP-6 | S1 | CP-1 | baseline | `/*/*/(ReleaseSelectionAttemptTests*)\|(ChangeAwareReleaseTests*)/*` | V-3, R-1, R-2 | all listed, 0 failed after fix | 7 | 3 |
