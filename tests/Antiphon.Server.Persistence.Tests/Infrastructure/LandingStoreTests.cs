using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class LandingStoreTests
{
    [Test]
    public async Task Source_store_reads_identity_and_finds_only_an_open_task_for_the_landing()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = DateTime.UtcNow;
        var (board, sourceCard) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var companionCard = await Phase9Rows.AddCardAsync(db, board, "CARD-0002");
        var source = Phase9Rows.Task(now, cardId: sourceCard);
        var landing = Phase9Rows.Landing(source.Id, LandPhase.PushStarted, now);
        var closed = Phase9Rows.Task(now, status: AgentTaskStatus.Canceled);
        closed.SourceLandingOperationId = landing.Id;
        db.AddRange(source, landing, closed);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new SourceLandingAdmissionStore(db);
        (await store.FindLandingAsync(landing.Id, default))!.TaskId.ShouldBe(source.Id);
        (await store.FindSourceTaskAsync(source.Id, default))!.CardId.ShouldBe(sourceCard);
        (await store.ReadBoardIdsAsync(companionCard, sourceCard, default)).ShouldBe([board, board]);
        (await store.ReadBoardIdsAsync(sourceCard, sourceCard, default)).ShouldBe([board]);
        (await store.FindOpenTaskIdAsync(landing.Id, default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var open = Phase9Rows.Task(now, status: AgentTaskStatus.Blocked);
        open.SourceLandingOperationId = landing.Id;
        db.Add(open);
        await db.SaveChangesAsync();
        (await store.FindOpenTaskIdAsync(landing.Id, default)).ShouldBe(open.Id);
        (await store.FindOpenTaskIdAsync(Guid.NewGuid(), default)).ShouldBeNull();
    }

    [Test]
    public async Task Abandoned_store_filters_candidates_and_stages_the_landing_and_warning_in_one_unit()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var cutoff = new DateTime(2026, 10, 15, 0, 0, 0, DateTimeKind.Utc);
        var task = Phase9Rows.Task(cutoff.AddDays(-4));
        var request = new AgentTaskLandRequest
        {
            Id = Guid.NewGuid(), TaskId = task.Id, State = LandRequestState.Queued, IsPending = true,
            RequestedAt = cutoff, LastEvaluatedAt = cutoff, LastProgressAt = cutoff,
            ExpectedSourceSha = new string('a', 40),
        };
        task.CurrentLandRequestId = request.Id;
        var older = Phase9Rows.Landing(task.Id, LandPhase.Verified, cutoff.AddDays(-2));
        var other = Phase9Rows.Task(cutoff.AddDays(-4));
        var newer = Phase9Rows.Landing(other.Id, LandPhase.PushStarted, cutoff.AddDays(-1));
        var recentTask = Phase9Rows.Task(cutoff);
        var recent = Phase9Rows.Landing(recentTask.Id, LandPhase.Verified, cutoff);
        db.AddRange(task, request, older, other, newer, recentTask, recent);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new AbandonedLandingStore(db);
        (await store.ListCandidatesAsync(cutoff, [LandPhase.Verified, LandPhase.PushStarted], default))
            .ShouldBe([older.Id, newer.Id]);
        (await store.FindTaskIdAsync(older.Id, default)).ShouldBe(task.Id);
        (await store.ReadTaskAsync(task.Id, default)).ShouldBe(new AbandonedLandingTask(task.Status, request.Id));
        (await store.HasPendingRequestAsync(task.Id, default)).ShouldBeTrue();
        (await store.HasPendingRequestAsync(other.Id, default)).ShouldBeFalse();
        (await store.ReadRequestStateAsync(request.Id, default)).ShouldBe(LandRequestState.Queued);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var tracked = (await store.LoadTrackedAsync(older.Id, default))!;
        tracked.LastReason = "landing_abandoned:source_changed";
        store.AddWarning(new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, LandingOperationId = older.Id,
            Type = AgentTaskEventType.Warning, Detail = tracked.LastReason, At = cutoff,
        });
        await new EfUnitOfWork(db).SaveAsync(default);
        db.ChangeTracker.Clear();

        (await db.AgentTaskLandings.AsNoTracking().SingleAsync(o => o.Id == older.Id)).LastReason.ShouldBe(tracked.LastReason);
        (await db.AgentTaskEvents.AsNoTracking().SingleAsync()).LandingOperationId.ShouldBe(older.Id);
    }
}
