using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9HerdrLabelFollowStoreTests
{
    [Test]
    public async Task Follow_write_requires_the_current_edit_token_and_commits_the_label_with_its_watermark()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = DateTime.UtcNow.Date;
        var agentId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var token = Guid.NewGuid();
        var pointer = sessionId.ToString();
        db.AddRange(
            new Agent
            {
                Id = agentId, Name = "Follow store", Slug = "follow-store", PersistentSessionId = pointer,
                SessionBackend = SessionBackend.Herdr, HerdrTabLabel = "Old", HerdrPlacementEditToken = token,
                CreatedAt = now, UpdatedAt = now,
            },
            new AgentSession
            {
                Id = sessionId, StandingAgentId = agentId, SessionBackend = SessionBackend.Herdr,
                Status = SessionStatus.Running, StartedAt = now, CreatedAt = now, LastSeenAt = now,
            });
        await db.SaveChangesAsync();

        var store = new HerdrLabelFollowStore(db);
        (await store.ListCandidatesAsync(default)).ShouldContain(agentId);
        await using (var transaction = await new EfUnitOfWork(db).BeginAsync(default, joinExisting: false))
        {
            var locked = await store.LockPlacementAsync(agentId, default);
            locked.ShouldNotBeNull();
            (await store.TryFollowAsync(agentId, pointer, Guid.NewGuid(), sessionId, now, 2, "New", null, now, default)).ShouldBe(0);
            (await store.TryFollowAsync(agentId, pointer, token, sessionId, now, 2, "New", null, now, default)).ShouldBe(1);
            await transaction.CommitAsync(default);
        }

        var saved = await db.Agents.AsNoTracking().SingleAsync(row => row.Id == agentId);
        saved.HerdrTabLabel.ShouldBe("New");
        saved.HerdrLabelFollowSessionId.ShouldBe(sessionId);
        saved.HerdrLabelFollowSequence.ShouldBe(2L);
    }
}
