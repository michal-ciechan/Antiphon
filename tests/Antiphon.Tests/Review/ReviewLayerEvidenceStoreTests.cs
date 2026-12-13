using System.Data.Common;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Shouldly;
using TUnit.Core;
using static Antiphon.Server.Domain.Entities.ReviewLayerEvidenceState;

namespace Antiphon.Tests.Review;

[Category("Integration")]
public sealed class ReviewLayerEvidenceStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task C2338_Concurrent_claims_admit_one_owner(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var firstDb = Open(schema.ConnectionString);
        await using var secondDb = Open(schema.ConnectionString);
        var first = new ReviewLayerEvidenceStore(firstDb);
        var second = new ReviewLayerEvidenceStore(secondDb);
        var row = Proposal();
        var owned = await Task.WhenAll(first.TryCreateAsync(row, ct), second.TryCreateAsync(row with { Id = Guid.NewGuid() }, ct));
        owned.Count(success => success).ShouldBe(1);
        (await firstDb.ReviewLayerEvidence.CountAsync(ct)).ShouldBe(1);

        await using (var sourceLock = await first.TryLockSourceAsync(row.SourceName, ct))
        {
            sourceLock.ShouldNotBeNull();
            (await second.TryLockSourceAsync(row.SourceName, ct)).ShouldBeNull();
        }
        await using var nextLock = await second.TryLockSourceAsync(row.SourceName, ct);
        nextLock.ShouldNotBeNull();
    }

    [Test]
    public async Task C2338_Stale_claim_version_cannot_acquire_an_effect(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var firstDb = Open(schema.ConnectionString);
        await using var secondDb = Open(schema.ConnectionString);
        var first = new ReviewLayerEvidenceStore(firstDb);
        var second = new ReviewLayerEvidenceStore(secondDb);
        var row = Proposal(state: Scored);
        (await first.TryCreateAsync(row, ct)).ShouldBeTrue();
        var stale = (await second.FindAsync(row.Id, ct)).ShouldNotBeNull();
        (await first.TryUpdateAsync(row, row with { Version = 1, CommentBody = "prepared body" }, ct)).ShouldBeTrue();
        (await second.TryUpdateAsync(stale, stale with { Version = 1, State = Commenting }, ct)).ShouldBeFalse();
        var current = (await second.FindAsync(row.Id, ct)).ShouldNotBeNull();
        (current.State, current.Version, current.CommentBody).ShouldBe((Scored, 1L, "prepared body"));
    }

    [Test]
    public async Task C2338_Audit_and_completion_rollback_together(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var cutDb = Open(schema.ConnectionString, new FailAfterAuditWrite());
        var store = new ReviewLayerEvidenceStore(cutDb);
        var row = Proposal(state: MergeConfirmed);
        (await store.TryCreateAsync(row, ct)).ShouldBeTrue();
        var current = row with { MergeSha = new string('d', 40), Version = 1 };
        (await store.TryUpdateAsync(row, current, ct)).ShouldBeTrue();
        var completion = current with { State = Completed, Version = 2 };
        var audit = new ReviewSourcePinEvent
        {
            Id = row.Id, SourceName = row.SourceName, ConfigSha = row.ConfigSha, FromSha = row.FromSha, ToSha = row.ToSha,
            Action = ReviewSourcePins.Accepted, Actor = "antiphon:agent-remerge", At = Now,
        };

        await Should.ThrowAsync<InvalidOperationException>(() => store.TryCompleteAsync(current, completion, audit, ct));
        await using var readDb = Open(schema.ConnectionString);
        var recovered = new ReviewLayerEvidenceStore(readDb);
        (await readDb.ReviewSourcePinEvents.CountAsync(ct)).ShouldBe(0);
        (await recovered.FindAsync(row.Id, ct)).ShouldBe(current);

        (await recovered.TryCompleteAsync(current, completion, audit, ct)).ShouldBeTrue();
        (await recovered.TryCompleteAsync(current, completion, audit, ct)).ShouldBeFalse();
        (await readDb.ReviewSourcePinEvents.AsNoTracking().SingleAsync(ct)).Id.ShouldBe(row.Id);
        (await recovered.FindAsync(row.Id, ct)).ShouldBe(completion);
    }

    [Test]
    public async Task C2338_Recovery_pages_only_the_bounded_eligible_batch(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var commands = new EvidenceQueryCount();
        await using var db = Open(schema.ConnectionString, commands);
        var store = new ReviewLayerEvidenceStore(db);
        var eligible = Enumerable.Range(1, IReviewLayerEvidenceStore.BatchSize + 1)
            .Select(i => Proposal(i, Running)).ToArray();
        db.ReviewLayerEvidence.AddRange(eligible);
        db.ReviewLayerEvidence.AddRange(Proposal(0, Held), Proposal(-1, Completed));
        await db.SaveChangesAsync(ct);
        commands.Reads = 0;

        var first = await store.ReadBatchAsync(ct);
        first.Select(row => row.Id).ShouldBe(eligible.SkipLast(1).Select(row => row.Id));
        foreach (var row in first)
            (await store.TryUpdateAsync(row, row with { Version = row.Version + 1, LastPolledAt = Now.AddMinutes(1) }, ct)).ShouldBeTrue();

        (await store.ReadBatchAsync(ct)).First().Id.ShouldBe(eligible[^1].Id);
        commands.Reads.ShouldBe(2);
    }

    private static AppDbContext Open(string connection, params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection, options => options.SetPostgresVersion(16, 0))
            .AddInterceptors(interceptors).Options);

    private static ReviewLayerEvidenceRecord Proposal(int index = 0, ReviewLayerEvidenceState state = Starting) => new()
    {
        Id = Guid.NewGuid(), ProposalKey = $"proposal-{index}", SourceIdentity = "source-key", SourceName = "layer-team-acme-from-org",
        ConfigSha = new string('a', 40), FromSha = new string('a', 40), ToSha = new string('b', 40), Suite = "golden",
        OriginalGate = "auto-approved", Draft = "{}", State = state, CreatedAt = Now, LastPolledAt = Now.AddSeconds(index),
    };

    private sealed class FailAfterAuditWrite : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<ReviewSourcePinEvent>().Any())
                throw new InvalidOperationException("cut after audit insert");
            return base.SavedChangesAsync(eventData, result, ct);
        }
    }

    private sealed class EvidenceQueryCount : DbCommandInterceptor
    {
        public int Reads { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            Reads++;
            return base.ReaderExecutingAsync(command, eventData, result, ct);
        }
    }
}
