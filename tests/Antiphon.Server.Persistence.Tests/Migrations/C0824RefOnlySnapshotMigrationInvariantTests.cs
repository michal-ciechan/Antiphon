using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

// CARD-2082 follow-up: a migration and model check, not a repository invariant. Its outcome depends only on
// server/Migrations, server/Infrastructure/Data and server/Domain, so the persistence-model-checks row of
// tests/impacted-classes.json selects it when those paths change instead of the Merge running it on every diff.
[Category("Integration")]
[NotInParallel(nameof(C0824RefOnlySnapshotMigrationInvariantTests))]
[Timeout(HistoricalBaselineBudgetMilliseconds)]
public sealed class C0824RefOnlySnapshotMigrationInvariantTests
{
    private const int HistoricalBaselineBudgetMilliseconds = 70_000;
    private const string Previous = "20261105121558_Card0824RefOnlyDesktopCleanup";
    private const string Debt = "20261106005946_AddRefOnlySettlementDebtWorkspaceSnapshot";
    private const string Park = "20261106032116_AddRefOnlyParkWorkspaceSnapshot";
    private const string Telemetry = "20261107034430_HostLoadTelemetryS1";
    private const string Membership = "20261107040142_HostLoadSnapshotMembership";
    private const string Catchup = "20261107104114_HostLoadRetentionCatchup";
    private const string PromptStamp = "20261108121426_Card1773TranscriptPromptStampIndex";
    private const string ShadowCohort = "20261110213738_Card1294ShadowCohort";
    private const string Summary = "20261114063858_AddSessionTranscriptSummaries";
    private const string LandFailure = "20261119045705_AddLandVerificationFailure";
    private const string ModelAlias = "20261120091515_AddRequestedModelAlias";
    private const string ReviewEngine = "20261122173647_AddReviewEngine";
    private const string CallerReportReceipt = "20261125151517_AddCallerReportSettlementReceipt";
    private const string FutureMigration = "29991231235959_C2074FutureMigration";

    [Test]
    public void Migration_chain_is_linear_and_snapshot_matches_the_final_model()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=metadata_only").Options);
        // Read declared IDs before EF projects them into a dictionary keyed by ID.
        AssertChain([.. LegacyMigrationChain.LegacyIds]);
        db.Database.HasPendingModelChanges().ShouldBeFalse("final-model-matches-generated-snapshot");
    }

    /// <summary>
    /// CARD-2074 witness. A migration added after this card's window must not break the pin.
    /// </summary>
    [Test]
    public void C2074_Chain_pin_accepts_a_newer_migration()
    {
        AssertChain([.. LegacyMigrationChain.LegacyIds, FutureMigration]);
    }

    [Test, Arguments(FutureMigration), Arguments("29991231235958_C2078EarlierFutureMigration")]
    public void C2078_Chain_pin_rejects_invalid_later_migrations(string second)
    {
        string[] temporaryChain = [.. LegacyMigrationChain.LegacyIds, FutureMigration, second];
        var error = Should.Throw<ShouldAssertException>(() => AssertChain(temporaryChain));
        error.Message.ShouldContain("later-migrations-are-linear");
    }

    private static void AssertChain(string[] chain)
    {
        string[] window = [Debt, Park, Telemetry, Membership, Catchup, PromptStamp, ShadowCohort, Summary, LandFailure, ModelAlias, ReviewEngine, CallerReportReceipt];
        var start = Array.IndexOf(chain, Debt);
        start.ShouldBeGreaterThan(0, "the debt migration follows its predecessor");
        chain[start - 1].ShouldBe(Previous, "linear-after-master-with-original-ids");
        chain.Skip(start).Take(window.Length).ShouldBe(window, "linear-after-master-with-original-ids");
        // Strict ordinal increase from the window's last ID rejects duplicates and reversals.
        var later = chain.Skip(start + window.Length).ToArray();
        later.Prepend(CallerReportReceipt).Zip(later)
            .ShouldAllBe(pair => string.CompareOrdinal(pair.First, pair.Second) < 0, "later-migrations-are-linear");
    }
}
