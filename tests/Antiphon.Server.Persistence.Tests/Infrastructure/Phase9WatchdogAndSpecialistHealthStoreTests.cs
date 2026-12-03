using Antiphon.Server.Application.Interfaces;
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
public sealed class Phase9WatchdogAndSpecialistHealthStoreTests
{
    [Test]
    public async Task Watchdog_reads_only_open_matching_episodes_and_the_two_latest_ordinals()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var now = DateTime.UtcNow.Date;
        var open = Episode("open", "current", null);
        db.ExpectationEpisodes.AddRange(open, Episode("cleared", "current", now), Episode("old-config", "previous", null));
        var comment = new CardComment
        {
            Id = Guid.NewGuid(), CardId = cardId, Body = "original", Author = "watchdog", CreatedAt = now,
        };
        db.CardComments.Add(comment);
        var first = Nudge(1, now);
        var second = Nudge(2, now.AddMinutes(1));
        var third = Nudge(3, now.AddSeconds(30));
        db.ExpectationNudges.AddRange(first, second, third);
        db.ExpectationWatchStates.Add(new()
        {
            Id = Guid.NewGuid(), DirectiveId = "phase9", ConfigDigest = "current", LastSuccessfulScanAt = now, UpdatedAt = now,
        });
        await db.SaveChangesAsync();
        var store = new ExpectationWatchdogStore(db);

        (await store.ReadOpenEpisodesAsync("phase9", "current", ["open", "cleared", "old-config"], default))
            .ShouldBe([new WatchdogOpenEpisode(open.Id, "open", now)]);
        (await store.ReadRecentNudgesAsync("phase9", default)).Select(n => n.Id).ShouldBe([third.Id, second.Id]);
        var cursors = await store.ReadScanCursorsAsync(["phase9", "missing"], default);
        cursors.Count.ShouldBe(1);
        cursors["phase9"].ShouldBe(now);

        ExpectationEpisode Episode(string subject, string digest, DateTime? resolved) => new()
        {
            Id = Guid.NewGuid(), DirectiveId = "phase9", ConfigDigest = digest, SubjectKey = subject,
            FirstObservedAt = now, LastObservedAt = now, ResolvedAt = resolved,
        };

        ExpectationNudge Nudge(int ordinal, DateTime created) => new()
        {
            Id = Guid.NewGuid(), DirectiveId = "phase9", ConfigDigest = "current", Ordinal = ordinal, Body = "prompt",
            BodyDigest = new string('a', 64), AuditCommentId = comment.Id, CreatedAt = created,
        };
    }

    [Test]
    public async Task Specialist_health_writes_share_the_owner_lock_transaction()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = DateTime.UtcNow.Date;
        var owner = new Agent { Id = Guid.NewGuid(), Name = "check owner", AlwaysOn = true, StandingSpecialistRole = AgentTaskRole.Check };
        owner.StandingSpecialistOwnerId = owner.Id;
        db.Agents.Add(owner);
        await db.SaveChangesAsync();
        var store = new StandingSpecialistHealthStore(db);
        var work = new EfUnitOfWork(db);

        (await store.ListOwnerIdsAsync(default)).ShouldBe([owner.Id]);
        await using var tx = await work.BeginAsync(default, joinExisting: false);
        (await new EfRowLocks(db).LockAsync<Agent>(owner.Id, default)).ShouldBeTrue();
        (await store.ReadOwnerAsync(owner.Id, default))!.AlwaysOn.ShouldBeTrue();
        store.AddHealth(new StandingSpecialistHealth
        {
            AgentId = owner.Id, Status = StandingSpecialistHealthStatus.Unavailable, UnavailableSince = now, UpdatedAt = now,
        });
        await work.SaveAsync(default);

        await using var observer = new AppDbContext(options);
        var blocked = await Should.ThrowAsync<PostgresException>(() => observer.Database.ExecuteSqlInterpolatedAsync(
            $"""SELECT "Id" FROM "Agents" WHERE "Id" = {owner.Id} FOR UPDATE NOWAIT"""));
        blocked.SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
        (await new StandingSpecialistHealthStore(observer).LoadHealthAsync(owner.Id, default)).ShouldBeNull();

        await tx.CommitAsync(default);
        (await new StandingSpecialistHealthStore(observer).LoadHealthAsync(owner.Id, default))!
            .Status.ShouldBe(StandingSpecialistHealthStatus.Unavailable);
    }
}
