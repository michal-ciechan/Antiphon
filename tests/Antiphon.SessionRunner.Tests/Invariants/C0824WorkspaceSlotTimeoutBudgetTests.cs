using System.Reflection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests.Invariants;

[Category("Unit")]
[Category("RepositoryInvariant")]
public sealed class C0824WorkspaceSlotTimeoutBudgetTests
{
    // CARD-1722: ten complete Linux class runs (190/190 passed), 2026-11-05,
    // source 388ff482046a62f813a251208bfeabe7c21808ea, host dfcc116be984.
    // Each row records case, median seconds and empirical nearest-rank p95 seconds
    // (rounded up to milliseconds). n=10 makes p95=max; provisional for Windows.
    // Full min/median/p95/max table and retained TRX provenance: task-871c4033 report.
    // All cases create real Git repositories. The commissioned 60s floor covers
    // saturated Windows process startup (b19a9880 Leased timed out at 10.13s).
    // Collect the same class in the next CARD-1722 Windows rc run to refine it.
    [Test]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_BranchCheckedOutInAnotherSlotRefused), "single", 0.234, 0.682)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_ConcurrentLeasesNeverShareSlot), "single", 0.692, 1.516)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_CrashAtEachPhaseRecoversNeverDirty), "Leased", 0.599, 3.315)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_CrashAtEachPhaseRecoversNeverDirty), "Leasing", 0.531, 1.454)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_CrashAtEachPhaseRecoversNeverDirty), "Releasing", 0.419, 0.644)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_DirtQuarantinesPreservesBytesAndRehomes), "single", 0.361, 1.822)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_LeasedSlotNeverResetByForeignRelease), "single", 0.207, 0.774)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_LeaseQuarantinesFreeSlotWithHolder), "single", 0.518, 1.49)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_LeaseReverifiesFreeInvariant), "single", 0.737, 2.051)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_LeaseThroughDispatcherFrame), "single", 0.266, 0.862)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_LeaseWaitsForTheDispatcherMutationLock), "single", 2.354, 2.659)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_PublishResolvesSlotByLedger), "single", 0.386, 2.876)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_ReleaseOfLeasingSlotRefused), "single", 0.393, 0.577)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_RemoveAsyncRefusesSlotManaged), "ws-01-d2", 0.152, 1.258)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_RemoveAsyncRefusesSlotManaged), "ws-01", 0.146, 0.256)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_RestartKeepsLeasedSlotForTheServersRelease), "single", 0.307, 0.836)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_StaleGenerationReleaseRefused), "single", 0.582, 1.535)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_UnpushedReflogOnlyCommitQuarantines), "single", 0.325, 1.17)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C0824_UnpushedTipQuarantines), "single", 0.29, 0.879)]
    // CARD-2140 S1 CP-1 on Windows at 91ea4c131c5b7169f168807875182e812e32f46c.
    // One provisional sample for the direct transport case, measured at 5.0737044s in TRX.
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Direct_routes_gate_and_replay_bound_lease), "single", 5.074, 5.074)]
    // CARD-2140 round 1 native witness row at e55e93bbfdc84e361b80f6b99c6914207a8ad72c.
    // One provisional Windows sample per case. Keep the existing 60s Git floor.
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Direct_routes_require_credentials_before_custody), "single", 0.591, 0.591)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Task_cap_serializes_the_last_admission), "single", 1.643, 1.643)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Released_attempt_fences_older_admission_after_reopen), "single", 3.052, 3.052)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Cold_reset_refuses_missing_or_stale_lease_coordinates), "True", 5.719, 5.719)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Cold_reset_refuses_missing_or_stale_lease_coordinates), "False", 2.353, 2.353)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Quarantine_disposition_proves_the_directory_generation), "single", 2.110, 2.110)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Store_custody_refuses_foreign_mode_or_overlapping_roots), "direct", 2.071, 2.071)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Store_custody_refuses_foreign_mode_or_overlapping_roots), "phone-home", 1.163, 1.163)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Store_custody_refuses_foreign_mode_or_overlapping_roots), "equal", 0.586, 0.586)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Store_custody_refuses_foreign_mode_or_overlapping_roots), "ancestor", 0.563, 0.563)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Store_custody_refuses_foreign_mode_or_overlapping_roots), "descendant", 0.584, 0.584)]
    // Round 2 at ee7f74e2842c502a175cd0b6600fe91fec5fffd4, one provisional Windows TRX sample per case.
    // The earlier phone-home intent/reply witness took 2.399s and expected the now-removed direct behavior.
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Phone_home_cold_reset_keeps_legacy_duplicate_reply), "single", 1.506, 1.506)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Phone_home_bootstraps_first_slot_without_header), "single", 0.970, 0.970)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Transport_credentials_require_native_owner_privacy), "single", 0.011, 0.011)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Direct_reset_replays_only_completed_outcomes), "fence", 1.725, 1.725)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Direct_reset_replays_only_completed_outcomes), "next-admission", 2.442, 2.442)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Direct_reset_replays_only_completed_outcomes), "startup", 2.097, 2.097)]
    // CARD-2140 S3b-2 ledger view (moved here by 5978094c19) at cd1ec3649846ded7e1cf43336e6139274169c1d9,
    // three Linux samples on loaded server2 (0.113s, 0.314s, 0.240s in TRX), n=3 makes p95=max. Keep the 60s Git floor.
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2140_Ledger_view_names_reset_and_quarantine_coordinates), "single", 0.240, 0.314)]
    // CARD-2689 CP-2 round-2 repair, one provisional Linux sample per case on loaded server2,
    // rounded up to milliseconds. Keep the 60s Git floor pending CARD-1722 Windows rc data.
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_FailedHistoryReadKeepsLeaseUntilRetry), "HEAD", 0.546, 0.546)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_FailedHistoryReadKeepsLeaseUntilRetry), "could not start", 0.671, 0.671)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_FailedHistoryReadKeepsLeaseUntilRetry), "origin refresh", 0.852, 0.852)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_FailedHistoryReadKeepsLeaseUntilRetry), "published tip", 0.577, 0.577)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_FailedHistoryReadKeepsLeaseUntilRetry), "rev-list", 0.478, 0.478)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_FailedHistoryReadKeepsLeaseUntilRetry), "task branch", 0.607, 0.607)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_HolderAndHistoryDeferralsKeepSeparateBudgets), "history first", 0.297, 0.297)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_HolderAndHistoryDeferralsKeepSeparateBudgets), "holders first", 0.226, 0.226)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_MalformedPrimaryReflogCannotPassAsEmpty), "single", 0.319, 0.319)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_NonRegularPrimaryReflogHoldsRelease), "single", 0.141, 0.141)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_PublishedHistoryReleases), "absent branch", 0.409, 0.409)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_PublishedHistoryReleases), "empty", 0.472, 0.472)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_PublishedHistoryReleases), "missing", 0.388, 0.388)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_PublishedHistoryReleases), "present", 1.438, 1.438)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_PublishedHistorySourceReleases), "ORIG_HEAD", 0.215, 0.215)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_PublishedHistorySourceReleases), "bisect ref", 0.205, 0.205)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_PublishedHistorySourceReleases), "task branch reflog", 0.182, 0.182)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_PublishedHistorySourceReleases), "worktree ref", 0.220, 0.220)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_PublishedHistorySourceReleases), "worktree reflog", 0.239, 0.239)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_PushedDispositionKeepsUnprovenHistory), "malformed log", 0.213, 0.213)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_PushedDispositionKeepsUnprovenHistory), "reset source", 0.195, 0.195)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_ReleaseKeepsHistoryOnlyCleanupWouldDelete), "ORIG_HEAD", 0.166, 0.166)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_ReleaseKeepsHistoryOnlyCleanupWouldDelete), "bisect ref", 0.165, 0.165)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_ReleaseKeepsHistoryOnlyCleanupWouldDelete), "task branch reflog", 0.171, 0.171)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_ReleaseKeepsHistoryOnlyCleanupWouldDelete), "worktree ref", 0.446, 0.446)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_ReleaseKeepsHistoryOnlyCleanupWouldDelete), "worktree reflog", 0.170, 0.170)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_ReleaseProvesPublicationFromFreshOrigin), "deleted", 1.135, 1.135)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_ReleaseProvesPublicationFromFreshOrigin), "published", 0.182, 0.182)]
    // CARD-2689 round-3 repair at e753af5836bea913a9b32a1a1a67761b78d38757, one provisional Linux class-run
    // sample per case on loaded server2, rounded up to milliseconds. Keep the 60s Git floor.
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_DirectRetryRecoversThrownReset), "single", 0.489, 0.489)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_LargeHistoryStaysOffTheCommandLine), "single", 0.745, 0.745)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_PushedDispositionRefusesBrokenIdentity), "single", 0.121, 0.121)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_RemovedDispositionKeepsUnprovenHistory), "unpublished", 0.185, 0.185)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_RemovedDispositionKeepsUnprovenHistory), "unreadable", 0.197, 0.197)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_RemovedDispositionKeepsUnprovenHistory), "broken identity", 0.209, 0.209)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2689_RemovedDispositionKeepsUnprovenHistory), "published", 0.232, 0.232)]
    // CARD-2690 round-2 repair at 050ba2a122567cd06e40667bb92a3f459331602f (the release case now also runs AcceptLoss),
    // two Linux samples per case on loaded server2 (targeted run and class run): median is their mean, p95 the larger,
    // rounded up. The stash case is unchanged from c14b93bc8b. Keep the 60s Git floor.
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2690_ReleaseKeepsUnpublishedAutostash), "rebase", 1.032, 1.126)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2690_ReleaseKeepsUnpublishedAutostash), "merge", 0.229, 0.232)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2690_ReleaseKeepsUnpublishedAutostash), "published rebase", 0.293, 0.315)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2690_ReleaseKeepsUnpublishedAutostash), "apply rebase", 0.860, 1.469)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2690_SlotStashSurvivesRelease), "single", 0.235, 0.361)]
    // CARD-2690 round-2 D-2 repair at 591618fa1c61337091e53253afdb0841d63b0371, same two-sample rule.
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2690_AcceptLossRefusesUnsavedAutostash), "unreadable", 0.201, 0.230)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2690_AcceptLossRefusesUnsavedAutostash), "show fails", 0.518, 0.794)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2690_AcceptLossRefusesUnsavedAutostash), "log fails", 0.792, 1.376)]
    // CARD-2744 at 5a22d9fc9ea2d475a716821d62f5648e749d0c0b, one provisional Linux class-run sample per case on
    // loaded server2, rounded up to milliseconds. Keep the 60s Git floor.
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2744_PushedClosesAGoneDirectoryOnlyOnPublishedHistory), "published", 0.407, 0.407)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2744_PushedClosesAGoneDirectoryOnlyOnPublishedHistory), "unpublished reflog", 0.522, 0.522)]
    [Arguments(nameof(C0824WorkspaceSlotCustodyTests.C2744_PushedClosesAGoneDirectoryOnlyOnPublishedHistory), "no registration", 0.289, 0.289)]
    public void C0824_BudgetCoversMeasuredCase(string methodName, string caseName,
        double medianSeconds, double p95Seconds)
    {
        var type = typeof(C0824WorkspaceSlotCustodyTests);
        var method = type.GetMethod(methodName).ShouldNotBeNull();
        var timeout = (method.GetCustomAttribute<TimeoutAttribute>()
            ?? type.GetCustomAttribute<TimeoutAttribute>()).ShouldNotBeNull().Timeout;
        var label = methodName + "(" + caseName + ")";

        medianSeconds.ShouldBeGreaterThan(0);
        p95Seconds.ShouldBeGreaterThanOrEqualTo(medianSeconds);
        timeout.TotalSeconds.ShouldBeGreaterThanOrEqualTo(1.5 * medianSeconds,
            label + " must retain measured median headroom");
        timeout.TotalSeconds.ShouldBeGreaterThanOrEqualTo(Math.Max(60, 2 * p95Seconds),
            label + " requires max(60s Git floor, 2x recorded p95)");
    }

    [Test]
    public void C0824_BudgetTableCoversEveryCustodyCase()
    {
        var recorded = typeof(C0824WorkspaceSlotTimeoutBudgetTests)
            .GetMethod(nameof(C0824_BudgetCoversMeasuredCase))!
            .GetCustomAttributes<ArgumentsAttribute>()
            .Select(row => row.Values[0] + "(" + row.Values[1] + ")")
            .OrderBy(name => name, StringComparer.Ordinal).ToArray();
        var actual = typeof(C0824WorkspaceSlotCustodyTests).GetMethods()
            .Where(method => method.IsDefined(typeof(TestAttribute)))
            .SelectMany(method =>
            {
                var rows = method.GetCustomAttributes<ArgumentsAttribute>().ToArray();
                return rows.Length == 0
                    ? [method.Name + "(single)"]
                    : rows.Select(row => method.Name + "(" + row.Values.Single() + ")");
            })
            .OrderBy(name => name, StringComparer.Ordinal).ToArray();

        recorded.ShouldBe(actual, "every custody argument case needs its own measured budget row");
        recorded.Distinct(StringComparer.Ordinal).Count().ShouldBe(recorded.Length);
    }
}
