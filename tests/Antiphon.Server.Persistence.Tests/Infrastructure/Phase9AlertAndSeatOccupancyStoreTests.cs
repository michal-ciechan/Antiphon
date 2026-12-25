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
public sealed class Phase9AlertAndSeatOccupancyStoreTests
{
    [Test]
    public async Task Alert_store_advances_only_the_current_queued_admission_and_persists_bounded_fields()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
        var taskId = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = taskId, RootTaskId = taskId, Title = "Queued", Goal = "Test admission",
            Role = AgentTaskRole.Code, Status = AgentTaskStatus.Queued, CreatedAt = now,
        };
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();

        var store = new AlertStore(db);
        var unit = new EfUnitOfWork(db);
        var entry = new AdmissionQueueEntry(taskId, task.ConcurrencyToken, "test", Guid.NewGuid(), now, 1);
        var alert = new Alert
        {
            Id = Guid.NewGuid(), Severity = AlertSeverity.Warning, CreatedAt = now,
            Source = new string('s', Alert.SourceMaxLength),
            Title = new string('t', Alert.TitleMaxLength),
            Detail = new string('d', Alert.DetailMaxLength),
            DedupKey = new string('k', Alert.DedupKeyMaxLength),
        };
        await using (var tx = await unit.BeginAsync(default))
        {
            (await store.TryAdvanceAdmissionAsync(entry with { Revision = Guid.NewGuid() }, default)).ShouldBe(0);
            (await store.TryAdvanceAdmissionAsync(entry, default)).ShouldBe(1);
            (await store.TryAdvanceAdmissionAsync(entry, default)).ShouldBe(0);
            (await store.IsQueuedRevisionAsync(taskId, entry.Revision, default)).ShouldBeTrue();
            store.Add(alert);
            await unit.SaveAsync(default);
            await tx.CommitAsync(default);
        }

        await using var verify = new AppDbContext(options);
        (await verify.AgentTaskAdmissionAlerts.SingleAsync()).EntryId.ShouldBe(entry.Id);
        var saved = await verify.Alerts.SingleAsync();
        saved.Source.ShouldBe(alert.Source);
        saved.Title.ShouldBe(alert.Title);
        saved.Detail.ShouldBe(alert.Detail);
        saved.DedupKey.ShouldBe(alert.DedupKey);
    }

    [Test]
    public async Task Seat_occupancy_store_reads_only_live_sessions_and_stages_the_sample()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
        var live = Session("runner-a", SessionStatus.Running);
        db.AgentSessions.AddRange(live, Session("runner-b", SessionStatus.Running),
            Session("runner-a", SessionStatus.Stopped));
        await db.SaveChangesAsync();

        var store = new SeatOccupancyStore(db);
        (await store.ListLiveSessionsAsync("runner-a", default)).Single()
            .ShouldBe(new SeatDesktopSession(live.Id, now));
        (await store.LoadDesktopAsync([live.Id], default))[live.Id].Live.ShouldBeTrue();
        var sample = new HostOccupancySample
        {
            Id = Guid.NewGuid(), HostId = "runner-a", SampledAt = now, InventoryState = "listed", Sessions = 1,
        };
        store.AddSample(sample);

        await using var verify = new AppDbContext(options);
        (await verify.HostOccupancySamples.AnyAsync()).ShouldBeFalse();
        await new EfUnitOfWork(db).SaveAsync(default);
        (await verify.HostOccupancySamples.SingleAsync()).Id.ShouldBe(sample.Id);

        AgentSession Session(string runnerId, SessionStatus status) => new()
        {
            Id = Guid.NewGuid(), DefinitionName = "test", AgentKind = AgentKind.Codex,
            Status = status, Cwd = "/test", RunnerId = runnerId, RunnerStoreId = Guid.NewGuid(),
            RunnerCwd = "/test", Cols = 80, Rows = 24,
            CreatedAt = now, StartedAt = now, LastSeenAt = now,
        };
    }
}
