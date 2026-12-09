using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AgentTaskLandSourceStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Landing_reads_are_tracked_and_scoped_to_the_task_and_request_reads_are_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var owner = Phase9Rows.Task(Now, status: AgentTaskStatus.Working);
        var other = Phase9Rows.Task(Now, status: AgentTaskStatus.Succeeded);
        var landing = Phase9Rows.Landing(owner.Id, LandPhase.Verified, Now);
        var foreign = Phase9Rows.Landing(other.Id, LandPhase.Verified, Now);
        var request = Request(owner.Id, pending: true);
        var old = Request(owner.Id, pending: false);
        var otherPending = Request(other.Id, pending: true);
        db.AddRange(owner, other, landing, foreign, request, old, otherPending);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgentTaskLandSourceStore(db);

        (await store.FindResolvedLandingAsync(landing.Id, owner, default)).ShouldNotBeNull().Id.ShouldBe(landing.Id);
        (await store.FindResolvedLandingAsync(foreign.Id, owner, default)).ShouldBeNull();
        (await store.FindPredecessorLandingAsync(landing.Id, owner, default)).ShouldNotBeNull();
        (await store.FindPredecessorLandingAsync(foreign.Id, owner, default)).ShouldBeNull();
        var previous = await store.GetPreviousLandingAsync(foreign.Id, default);
        db.Entry(previous).State.ShouldBe(EntityState.Unchanged);
        db.ChangeTracker.Entries<AgentTaskLanding>().Count().ShouldBe(2);
        await Should.ThrowAsync<InvalidOperationException>(() => store.GetPreviousLandingAsync(Guid.NewGuid(), default));
        db.ChangeTracker.Clear();

        (await store.FindRecoverySourceAsync(other.Id, default)).ShouldNotBeNull().Id.ShouldBe(other.Id);
        (await store.SourceHasPendingRequestAsync(other, default)).ShouldBeTrue();
        (await store.SourceHasPendingRequestAsync(Phase9Rows.Task(Now), default)).ShouldBeFalse();
        (await store.FindSupersededRequestAsync(old.Id, default)).ShouldNotBeNull().IsPending.ShouldBeFalse();
        (await store.FindCommittedRequestAsync(request, default)).ShouldNotBeNull().Id.ShouldBe(request.Id);
        (await store.FindRequestOwnerAsync(request, default)).ShouldNotBeNull().Id.ShouldBe(owner.Id);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var tracked = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == request.Id);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "AgentTaskLandRequests" SET "IsPending" = false WHERE "Id" = {request.Id}""");
        await store.ReloadAsync(tracked, default);
        tracked.IsPending.ShouldBeFalse();
    }

    private static AgentTaskLandRequest Request(Guid taskId, bool pending) => new()
    {
        Id = Guid.NewGuid(), TaskId = taskId, State = pending ? LandRequestState.Queued : LandRequestState.Completed,
        IsPending = pending, RequestedAt = Now, LastEvaluatedAt = Now, LastProgressAt = Now,
    };
}
