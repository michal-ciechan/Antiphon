using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Migrations.Tests;

[Category("Integration")]
[MigrationTarget(Target, needsPredecessor: true)]
public sealed class ReviewLayerEvidenceMigrationTests
{
    private const string Target = "20261212133628_AddReviewLayerEvidence";
    private static readonly DateTime At = new(2026, 12, 12, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task C2338_Up_preserves_predecessor_data_and_adds_the_constraints(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var runId = await SeedPredecessorAsync(db, ct);
        var previous = await OldRowsAsync(db, runId, ct);
        var catalog = await WholeMigrationHistoryTests.CatalogAsync(db, ct);
        catalog.ShouldNotContain("table:ReviewLayerEvidence");

        await db.Database.MigrateAsync(Target, ct);
        var expanded = await WholeMigrationHistoryTests.CatalogAsync(db, ct);
        expanded.ShouldContain("table:ReviewLayerEvidence");
        catalog.Except(expanded, StringComparer.Ordinal).ShouldBeEmpty("the upgrade preserves every predecessor catalog entry");
        expanded.Except(catalog, StringComparer.Ordinal).Where(entry =>
            !entry.Contains(":ReviewLayerEvidence", StringComparison.Ordinal) &&
            !(entry.StartsWith("index-definition:", StringComparison.Ordinal) &&
                entry.Contains(" ON public.\"ReviewLayerEvidence\" ", StringComparison.Ordinal)))
            .ShouldBeEmpty("the upgrade adds only the evidence table and its catalog entries");
        (await OldRowsAsync(db, runId, ct)).ShouldBe(previous);

        var evidence = Evidence();
        db.ReviewLayerEvidence.Add(evidence);
        await db.SaveChangesAsync(ct);
        db.ReviewLayerEvidence.Add(evidence with { Id = Guid.NewGuid() });
        var duplicate = await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync(ct));
        var postgres = duplicate.InnerException.ShouldBeOfType<PostgresException>();
        (postgres.SqlState, postgres.ConstraintName).ShouldBe((PostgresErrorCodes.UniqueViolation, "IX_ReviewLayerEvidence_ProposalKey"));
        db.ChangeTracker.Clear();

        db.ReviewLayerEvidence.Add(evidence with { Id = Guid.NewGuid(), ProposalKey = "invalid-version", Version = -1 });
        var invalidVersion = await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync(ct));
        invalidVersion.InnerException.ShouldBeOfType<PostgresException>().ConstraintName.ShouldBe("CK_ReviewLayerEvidence_Version");
        (await db.ReviewLayerEvidence.AsNoTracking().SingleAsync(ct)).ShouldBe(evidence);
    }

    [Test]
    public async Task C2338_Empty_down_and_reapply_preserve_the_predecessor(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var runId = await SeedPredecessorAsync(db, ct);
        var previous = await OldRowsAsync(db, runId, ct);
        var predecessor = (await db.Database.GetAppliedMigrationsAsync(ct)).Last();
        var oldHistory = await WholeMigrationHistoryTests.LedgerAsync(db, ct);
        var oldCatalog = await WholeMigrationHistoryTests.CatalogAsync(db, ct);

        await db.Database.MigrateAsync(Target, ct);
        var newCatalog = await WholeMigrationHistoryTests.CatalogAsync(db, ct);
        var newHistory = await WholeMigrationHistoryTests.LedgerAsync(db, ct);
        await db.Database.MigrateAsync(predecessor, ct);
        (await WholeMigrationHistoryTests.CatalogAsync(db, ct)).ShouldBe(oldCatalog);
        (await WholeMigrationHistoryTests.LedgerAsync(db, ct)).ShouldBe(oldHistory);
        (await OldRowsAsync(db, runId, ct)).ShouldBe(previous);

        await db.Database.MigrateAsync(Target, ct);
        (await WholeMigrationHistoryTests.LedgerAsync(db, ct)).ShouldBe(newHistory);
        (await WholeMigrationHistoryTests.CatalogAsync(db, ct)).ShouldBe(newCatalog);
        (await OldRowsAsync(db, runId, ct)).ShouldBe(previous);
        (await db.ReviewLayerEvidence.CountAsync(ct)).ShouldBe(0);
    }

    [Test]
    public async Task C2338_Populated_down_refuses_before_any_change(CancellationToken ct)
    {
        await using var schema = await MigrationDatabase.ClonePredecessorAsync(Target, ct);
        await using var db = MigrationDatabase.Open(schema.ConnectionString);
        var runId = await SeedPredecessorAsync(db, ct);
        var predecessor = (await db.Database.GetAppliedMigrationsAsync(ct)).Last();
        await db.Database.MigrateAsync(Target, ct);
        var evidence = Evidence();
        db.ReviewLayerEvidence.Add(evidence);
        await db.SaveChangesAsync(ct);
        var catalog = await WholeMigrationHistoryTests.CatalogAsync(db, ct);
        var history = await WholeMigrationHistoryTests.LedgerAsync(db, ct);
        var oldRows = await OldRowsAsync(db, runId, ct);

        var failure = await Should.ThrowAsync<Exception>(() => db.Database.MigrateAsync(predecessor, ct));
        var refusal = failure.GetBaseException().ShouldBeOfType<PostgresException>();
        refusal.SqlState.ShouldBe("55000");
        refusal.MessageText.ShouldContain("ReviewLayerEvidence still contains evidence");
        await using var read = MigrationDatabase.Open(schema.ConnectionString);
        (await WholeMigrationHistoryTests.CatalogAsync(read, ct)).ShouldBe(catalog);
        (await WholeMigrationHistoryTests.LedgerAsync(read, ct)).ShouldBe(history);
        (await read.ReviewLayerEvidence.AsNoTracking().SingleAsync(ct)).ShouldBe(evidence);
        (await OldRowsAsync(read, runId, ct)).ShouldBe(oldRows);
    }

    private static ReviewLayerEvidenceRecord Evidence() => new()
    {
        Id = Guid.NewGuid(), ProposalKey = new string('a', 64), SourceIdentity = new string('b', 64),
        SourceName = "layer-team-acme-payments-from-org", ConfigSha = new string('1', 40), FromSha = new string('1', 40),
        ToSha = new string('2', 40), Suite = "golden", OriginalGate = "auto-approved", Draft = "{}",
        State = ReviewLayerEvidenceState.Running, Version = 2, CreatedAt = At, LastPolledAt = At,
        HeadSha = new string('3', 40), PullRequestNumber = 17, BaselineEvalId = "baseline", CandidateEvalId = "candidate",
    };

    private static async Task<Guid> SeedPredecessorAsync(AppDbContext db, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var subject = new ReviewSubject
        {
            Id = Guid.NewGuid(), Host = ReviewHost.GitHub, Repo = "acme/payments", Title = "Predecessor PR", PrNumber = 17,
            BaseRef = "main", HeadRef = "change", BaseSha = new string('a', 40), HeadSha = new string('b', 40), CreatedAt = At,
        };
        // Plain INSERTs: the predecessor lacks the columns later migrations add to these tables.
        await MigrationDatabase.InsertAsync(db, ct,
            subject,
            new ReviewRun
            {
                Id = id, SubjectId = subject.Id, DryRun = true, Status = ReviewRunStatus.Closed,
                EvalId = "prior1234567", EvalSuite = "golden", EvalCase = "lease", EvalVariant = "candidate", EvalRepeat = 1,
                StartedAt = At, UpdatedAt = At,
            },
            new ReviewSourcePinEvent
            {
                Id = id, SourceName = "prior-watched-source", ConfigSha = subject.BaseSha, FromSha = subject.BaseSha, ToSha = subject.HeadSha,
                Action = "Accepted", Actor = "ops", At = At, ChangedPaths = ["policy.yaml"],
            },
            new ReviewOutboxEvent
            {
                Id = id, RunId = id, Type = "review.run.closed", OccurredAt = At, Data = """{"prior":true}""",
            });
        return id;
    }

    private static Task<List<string>> OldRowsAsync(AppDbContext db, Guid run, CancellationToken ct) =>
        db.Database.SqlQuery<string>($"""
            SELECT 'run:' || to_jsonb(r)::text AS "Value" FROM "ReviewRuns" r WHERE r."Id" = {run}
            UNION ALL
            SELECT 'subject:' || to_jsonb(s)::text FROM "ReviewSubjects" s
                JOIN "ReviewRuns" r ON r."SubjectId" = s."Id" WHERE r."Id" = {run}
            UNION ALL
            SELECT 'pin:' || to_jsonb(p)::text FROM "ReviewSourcePinEvents" p WHERE p."Id" = {run}
            UNION ALL
            SELECT 'outbox:' || to_jsonb(o)::text FROM "ReviewOutboxEvents" o WHERE o."RunId" = {run}
            ORDER BY "Value"
            """).ToListAsync(ct);
}
