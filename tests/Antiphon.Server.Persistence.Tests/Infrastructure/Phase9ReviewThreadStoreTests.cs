using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ReviewThreadStoreTests
{
    [Test]
    public async Task Thread_reads_filter_order_include_comments_and_track_only_the_finds()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = new DateTime(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        var stopped = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, at);
        db.AgentSessions.AddRange(session, stopped);
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = "review-phase9", Slug = "review-phase9", WorkingDirectory = Path.GetTempPath(),
            Details = "phase9", Status = AgentStatus.Running, ModelLevel = AgentModelLevel.Frontier, IsPoolDelegate = true,
            PersistentSessionId = session.Id.ToString("D"), CreatedAt = at, UpdatedAt = at,
        };
        db.Agents.Add(agent);
        ReviewThread Thread(string path, DateTime updated) => new()
        {
            Id = Guid.NewGuid(), AgentId = agent.Id, Path = path, Line = 1, CreatedAt = at, UpdatedAt = updated,
            Comments = [new ReviewComment { Id = Guid.NewGuid(), Author = ReviewCommentAuthor.Human, Body = path, CreatedAt = at }],
        };
        var older = Thread("a.cs", at);
        var newer = Thread("b.cs", at.AddMinutes(1));
        var store = new ReviewThreadStore(db);
        store.AddThread(older);
        store.AddThread(newer);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var all = await store.ListThreadsAsync(agent.Id, null, default);
        all.Select(t => t.Id).ShouldBe([newer.Id, older.Id]);
        all.ShouldAllBe(t => t.Comments.Count == 1);
        (await store.ListThreadsAsync(agent.Id, "a.cs", default)).Select(t => t.Id).ShouldBe([older.Id]);
        (await store.ListThreadsAsync(Guid.NewGuid(), null, default)).ShouldBeEmpty();
        (await store.ReadThreadAsync(older.Id, default))!.Comments.ShouldHaveSingleItem().Body.ShouldBe("a.cs");
        (await store.ReadAgentAsync(agent.Id, default))!.PersistentSessionId.ShouldBe(session.Id.ToString("D"));
        (await store.ReadAgentAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.IsSessionRunningAsync(session.Id, default)).ShouldBeTrue();
        (await store.IsSessionRunningAsync(stopped.Id, default)).ShouldBeFalse();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var tracked = await store.FindThreadWithCommentsAsync(older.Id, default);
        tracked!.Comments.Count.ShouldBe(1);
        db.Entry(tracked).State.ShouldBe(EntityState.Unchanged);
        var plain = await store.FindThreadAsync(newer.Id, default);
        db.Entry(plain!).State.ShouldBe(EntityState.Unchanged);

        await db.ReviewThreads.Where(t => t.Id == older.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, ReviewThreadStatus.Resolved));
        await store.ReloadAsync(tracked, default);
        tracked.Status.ShouldBe(ReviewThreadStatus.Resolved);
    }
}
