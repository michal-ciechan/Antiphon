using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ExpectationAndPinStoreTests
{
    [Test]
    public async Task Ledger_locks_only_open_episodes_matching_the_directive_and_digest()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var store = new ExpectationLedgerStore(db);
        var unitOfWork = new EfUnitOfWork(db);
        var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var digest = new string('a', 64);
        var otherDigest = new string('b', 64);
        ExpectationEpisode Episode(string directive, string configDigest, string subject, bool resolved = false) => new()
        {
            Id = Guid.NewGuid(), DirectiveId = directive, ConfigDigest = configDigest,
            SubjectKey = subject, Kind = ExpectationEpisodeKind.StalledPipeline,
            FirstObservedAt = now, LastObservedAt = now, ResolvedAt = resolved ? now : null,
        };

        var match = Episode("watch", digest, "match");
        var differentDigest = Episode("watch", otherDigest, "other-digest");
        var differentDirective = Episode("other-watch", digest, "other-directive");
        var closed = Episode("watch", digest, "closed", resolved: true);
        foreach (var row in new[] { match, differentDigest, differentDirective, closed })
            store.Add(row);
        await unitOfWork.SaveAsync(default);
        unitOfWork.Discard();

        await using var tx = await unitOfWork.BeginAsync(default, joinExisting: false);
        var rows = await store.LockOpenEpisodesForDigestAsync("watch", digest, default);
        rows.Select(row => row.Id).ShouldBe([match.Id]);

        await using var other = new AppDbContext(options);
        foreach (var row in new[] { differentDigest, differentDirective, closed })
            await other.Database.ExecuteSqlInterpolatedAsync(
                $"""SELECT "Id" FROM "ExpectationEpisodes" WHERE "Id" = {row.Id} FOR UPDATE NOWAIT""");

        var blocked = await Should.ThrowAsync<PostgresException>(() => other.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT "Id" FROM "ExpectationEpisodes" WHERE "Id" = {match.Id} FOR UPDATE NOWAIT"""));
        blocked.SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);

        rows.Single().LastObservedAt = now.AddMinutes(1);
        await unitOfWork.SaveAsync(default);
        await tx.RollbackAsync(default);
        (await other.ExpectationEpisodes.AsNoTracking().SingleAsync(row => row.Id == match.Id))
            .LastObservedAt.ShouldBe(now);
    }

    [Test]
    public async Task Pin_store_can_reload_state_tracked_before_a_competing_commit()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var store = new AgentPinnedInstructionStore(db);
        var unitOfWork = new EfUnitOfWork(db);
        var now = new DateTime(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
        var agent = new Agent { Id = Guid.NewGuid(), Name = "pin-store", Slug = "pin-store" };
        db.Agents.Add(agent);
        var state = new AgentPinnedInstructionState
        {
            AgentId = agent.Id, Revision = 1, ConcurrencyToken = Guid.NewGuid(),
            FirstUsedAt = now, UpdatedAt = now,
        };
        store.Add(state);
        await unitOfWork.SaveAsync(default);

        await using (var other = new AppDbContext(options))
        {
            var competing = await other.AgentPinnedInstructionStates.SingleAsync(row => row.AgentId == agent.Id);
            competing.Revision = 2;
            competing.ConcurrencyToken = Guid.NewGuid();
            await other.SaveChangesAsync();
        }

        await using var tx = await unitOfWork.BeginAsync(default, joinExisting: false);
        var locked = await store.LockStateAsync(agent.Id, default);
        locked.ShouldBeSameAs(state);
        state.Revision.ShouldBe(1);
        await store.ReloadStateAsync(state, default);
        state.Revision.ShouldBe(2);
        state.Revision = 3;
        state.ConcurrencyToken = Guid.NewGuid();
        await unitOfWork.SaveAsync(default);
        await tx.CommitAsync(default);

        await using var reader = new AppDbContext(options);
        var persisted = await new AgentPinnedInstructionStore(reader).ReadStateAsync(agent.Id, default);
        persisted.ShouldNotBeNull().Revision.ShouldBe(3);
    }
}
