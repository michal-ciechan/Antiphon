# CARD-1963 release skip verification

## Performance budget

Run the release and invariant rows in parallel on one warm Antiphon.Tests build. Allow 6 minutes for a cold build and about 30 seconds per host for startup and teardown. The first Linux build took 341 seconds and the three new cases took 1.3 to 4 seconds each on their first run. This sample gives no p95. Keep the existing timeouts. Allow 22 minutes overall excluding slot waits. Retain phases and TRX under .antiphon/checkpoints. Share the Impact history across isolated candidates and use one local Full repository for all variants.

## Verification design

- V-1 checks that the Full gate admits a nonempty exit-8 group with an exact Windows roster match at the candidate commit. Skips add no executions or passes.
- V-2 checks first-cut and restarted Impact credit and publication preview with the same TRX shape.
- R-1 checks named refusals for empty groups, invalid exits, mismatched identity, platform, trace and counts. Keep existing coverage and evidence obligations.
- R-2 checks the generated impact index, affected classes, cleanup, policy, mechanical contracts, platform guidance and layering. The full parallel invariant row covers repository-wide discovery and selection across all Antiphon.Tests invariant classes.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | tests/Antiphon.Tests | release | `/*/*/(ReleaseAuthorityTests*)\|(ReleaseGateAuthorityContractTests*)\|(ReleaseGatePublicationAuthorityTests*)\|(ReleaseGatePlatformTests*)\|(ReleaseGateRunTests*)\|(ReleaseGatePolicyTests*)\|(ReleaseGateE2EEvidenceTests*)\|(ReleasePublishTests*)\|(ReleasePromoteTests*)\|(C2607ImpactReleaseTests*)\|(ExpectedPlatformSkipRosterTests*)\|(RcRunEvidenceTests*)/*` | V-1, V-2, R-1 | all listed, 0 failed | 80 | 10 |
| CP-2 | S1 | CP-1 | invariants | `/*/*.Invariants/*/*` | R-2 | all listed, 0 failed | 300 | 6 |
| CP-3 | S1 | CP-1 | affected | `/*/*/(DerivedImpactIndexTests*)\|(RcImpactSelectionTests*)\|(QualificationSupervisorTests*)\|(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)\|(TestClassificationPolicyTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)/*` | R-2 | all listed, 0 failed | 100 | 4 |
| CP-4 | S1 | tests/Antiphon.Tests.Invariants | cleanup | `/*/*/(TestFixtureCleanupGuardTests*)\|(TestProjectSolutionMembershipTests*)/*` | R-2 | all listed, 0 failed | 4 | 2 |
