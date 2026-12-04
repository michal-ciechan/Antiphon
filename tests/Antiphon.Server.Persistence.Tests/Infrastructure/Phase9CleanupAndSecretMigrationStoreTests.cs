using System.Data;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CleanupAndSecretMigrationStoreTests
{
    [Test]
    public async Task Cleanup_store_pages_candidates_and_keeps_the_daily_winner()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var store = new HostCleanupStore(db);
        var unitOfWork = new EfUnitOfWork(db);
        var at = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var boardId = Guid.NewGuid();
        HostCleanupRun NewRun() => new()
        {
            Id = Guid.NewGuid(), BoardId = boardId, StorageId = "test-storage", Daily = true,
            LocalDate = DateOnly.FromDateTime(at), PlannedAt = at,
            AttemptLimit = 1, ByteLimit = 1, InvalidationPending = true,
        };
        var winner = NewRun();
        winner.Candidates.AddRange([
            new HostCleanupCandidate { Id = Guid.NewGuid(), Ordinal = 1, CanonicalPath = "/virtual/second" },
            new HostCleanupCandidate { Id = Guid.NewGuid(), Ordinal = 0, CanonicalPath = "/virtual/first" },
        ]);
        store.Add(winner);
        await unitOfWork.SaveAsync(default);

        store.Add(NewRun());
        (await unitOfWork.TrySaveAsync(default)).ShouldBeOfType<SaveOutcome.DuplicateKey>();
        unitOfWork.Discard();

        (await store.FindForBoardAsync(boardId, winner.Id, default)).ShouldNotBeNull();
        (await store.FindForBoardAsync(Guid.NewGuid(), winner.Id, default)).ShouldBeNull();
        (await store.ListPendingIdsAsync(default)).ShouldBe([winner.Id]);
        var (count, rows) = await store.ReadCandidatesAsync(winner.Id, 1, 1, default);
        count.ShouldBe(2);
        rows.Single().CanonicalPath.ShouldBe("/virtual/second");
    }

    [Test]
    public async Task Secret_migration_store_writes_rollback_together_at_serializable_isolation()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var store = new AgentTuiSecretMigrationStore(db);
        var unitOfWork = new EfUnitOfWork(db);
        var profile = new AgentTuiProfile
        {
            Id = Guid.NewGuid(), Kind = AgentKind.ClaudeCode, DisplayName = "Migration witness",
        };
        db.AgentTuiProfiles.Add(profile);
        await unitOfWork.SaveAsync(default);
        var original = new AgentTuiProfileRevision
        {
            Id = Guid.NewGuid(), ProfileId = profile.Id, RevisionNumber = 1,
            AuthenticationMode = AgentTuiAuthenticationMode.ManagedEnvironment,
        };
        store.AddRevision(original);
        profile.ActiveRevisionId = original.Id;
        db.AgentTuiSecrets.Add(new AgentTuiSecret { ProfileId = profile.Id, Name = "MIGRATION_STORE_KEY" });
        await unitOfWork.SaveAsync(default);
        unitOfWork.Discard();

        (await store.ListManagedProfileIdsAsync(default)).ShouldContain(profile.Id);
        await using (var tx = await unitOfWork.BeginAsync(default, IsolationLevel.Serializable, joinExisting: false))
        {
            db.Database.CurrentTransaction!.GetDbTransaction().IsolationLevel.ShouldBe(IsolationLevel.Serializable);
            var tracked = await store.LoadProfileAsync(profile.Id, default);
            tracked.ActiveRevision!.Id.ShouldBe(original.Id);
            tracked.Secrets.Single().Name.ShouldBe("MIGRATION_STORE_KEY");
            var replacement = new AgentTuiProfileRevision
            {
                Id = Guid.NewGuid(), ProfileId = profile.Id, RevisionNumber = 2,
                AuthenticationMode = AgentTuiAuthenticationMode.WrapperManaged,
            };
            store.AddRevision(replacement);
            tracked.ActiveRevisionId = replacement.Id;
            store.RemoveSecrets(tracked.Secrets);
            store.AddKey(new ApiKey { Id = Guid.NewGuid(), Name = "MIGRATION_STORE_KEY" });
            await unitOfWork.SaveAsync(default);
            (await store.GlobalKeyExistsAsync("MIGRATION_STORE_KEY", default)).ShouldBeTrue();
            await tx.RollbackAsync(default);
        }

        unitOfWork.Discard();
        (await store.GlobalKeyExistsAsync("MIGRATION_STORE_KEY", default)).ShouldBeFalse();
        var restored = await store.LoadProfileAsync(profile.Id, default);
        restored.ActiveRevisionId.ShouldBe(original.Id);
        restored.Secrets.Count.ShouldBe(1);
    }
}
