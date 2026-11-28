using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[NotInParallel]
public sealed class ChannelOutboundMigrationTests
{
    [Test]
    public async Task Direct_publication_migration_exempts_only_completed_history_and_guards_rollback()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { ConnectionString = schema.ConnectionString });
        const string route = "telegram:migration-fixture";
        var completed = await h.SeedChannelCorrelationAsync("completed", route);
        var pending = await h.SeedChannelCorrelationAsync("pending", route);
        await using var db = h.CreateObserverContext();
        var migrations = db.Database.GetMigrations().ToArray();
        var position = Array.FindIndex(migrations, id => id.EndsWith("_PersistDirectReplyPublications", StringComparison.Ordinal));
        position.ShouldBeGreaterThan(0);
        var predecessor = migrations[position - 1];
        var directMigration = migrations[position];
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(predecessor);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE "SessionQueuedMessages"
            SET "ChannelReplySettledAt" = CURRENT_TIMESTAMP - INTERVAL '1 hour',
                "DirectReplyThroughSequence" = 12,
                "DirectReplyPendingThroughSequence" = CASE WHEN "Id" = {pending} THEN 13 END
            WHERE "Id" IN ({completed}, {pending})
            """);
        await migrator.MigrateAsync(directMigration);

        var observed = await db.SessionQueuedMessages.Where(q => q.Id == completed)
            .Select(q => new { q.ChannelReplySettledAt, q.DirectReplyPublishedAt }).SingleAsync();
        observed.DirectReplyPublishedAt.ShouldNotBeNull().ShouldBeGreaterThan(observed.ChannelReplySettledAt!.Value);
        (await db.SessionQueuedMessages.Where(q => q.Id == pending)
            .Select(q => q.DirectReplyPublishedAt).SingleAsync()).ShouldBeNull();
        var publishedRefusal = await Should.ThrowAsync<PostgresException>(() => migrator.MigrateAsync(predecessor));
        publishedRefusal.MessageText.ShouldContain("direct publication evidence");

        await db.SessionQueuedMessages.Where(q => q.Id == completed)
            .ExecuteUpdateAsync(s => s.SetProperty(q => q.DirectReplyPublishedAt, (DateTime?)null));
        await db.SessionQueuedMessages.Where(q => q.Id == pending)
            .ExecuteUpdateAsync(s => s.SetProperty(q => q.DirectReplyPendingPublicationJson, "{}"));
        var pendingRefusal = await Should.ThrowAsync<PostgresException>(() => migrator.MigrateAsync(predecessor));
        pendingRefusal.MessageText.ShouldContain("direct publication evidence");
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain(directMigration);
        await db.SessionQueuedMessages.Where(q => q.Id == pending)
            .ExecuteUpdateAsync(s => s.SetProperty(q => q.DirectReplyPendingPublicationJson, (string?)null));
        await migrator.MigrateAsync(predecessor);
        (await db.Database.GetAppliedMigrationsAsync()).ShouldNotContain(directMigration);
        await migrator.MigrateAsync(directMigration);
    }

    [Test]
    public async Task Upgrade_preserves_history_and_defaults()
    {
        await using var schema = await MigrationTestDatabase.CreateReversibleTipAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        await using var seed = MigrationTestDatabase.CreateReversibleTipSeedContext(schema);
        var taskId = Guid.NewGuid();
        var channelId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        seed.AgentTasks.Add(new AgentTask
        {
            Id = taskId, RootTaskId = taskId, Title = "legacy", Goal = "original goal",
            WorkingDirectory = Path.GetTempPath(), CreatedAt = now,
            Result = "historical report", Status = AgentTaskStatus.Succeeded,
        });
        await seed.SaveChangesAsync();

        var migrations = (await db.Database.GetAppliedMigrationsAsync()).ToArray();
        var position = Array.FindIndex(migrations,
            m => m.EndsWith("_AddChannelOutboundProfile", StringComparison.Ordinal));
        position.ShouldBeGreaterThan(0);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(migrations[position - 1]);
        var external = "legacy-" + channelId.ToString("N");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "ChatChannels" ("Id", "Provider", "ExternalId", "Kind", "Enabled",
                "MessageCount", "CreatedAt", "UpdatedAt", "ReplyHandle")
            VALUES ({channelId}, 'slack', {external}, 0, true, 0, {now}, {now}, 'old-thread')
            """);
        await migrator.MigrateAsync();
        db.ChangeTracker.Clear();

        var channel = await db.ChatChannels.SingleAsync(c => c.Id == channelId);
        channel.ExternalId.ShouldBe(external);
        channel.ReplyHandle.ShouldBe("old-thread");
        channel.OutboundAgentProfile.ShouldBeNull();
        var legacyTask = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        legacyTask.Result.ShouldBe("historical report");
        legacyTask.OutboundDeliveryId.ShouldBeNull();
        (await db.ChannelOutboundDeliveries.CountAsync()).ShouldBe(0);

        var deliveryId = Guid.NewGuid();
        db.ChannelOutboundDeliveries.Add(new ChannelOutboundDelivery
        {
            Id = deliveryId, SourceKey = new string('a', 64), ChannelId = channelId,
            ProjectId = Guid.NewGuid(), InboundAgentId = Guid.NewGuid(),
            SourceSessionId = Guid.NewGuid(), SendKind = "main", ProfileName = "profile",
            ConverterAgentId = Guid.NewGuid(), PromptRevision = new string('b', 64),
            PromptText = "prompt", Trigger = "EveryAgentReply", InputPath = "frozen.json",
            InputSha256 = new string('c', 64), CreatedAt = now, DeadlineAt = now.AddMinutes(2),
        });
        await db.SaveChangesAsync();
        legacyTask.OutboundDeliveryId = deliveryId;
        await db.SaveChangesAsync();

        await using (var duplicate = new AppDbContext(options))
        {
            duplicate.ChannelOutboundDeliveries.Add(new ChannelOutboundDelivery
            {
                Id = Guid.NewGuid(), SourceKey = new string('a', 64), ChannelId = channelId,
                ProjectId = Guid.NewGuid(), InboundAgentId = Guid.NewGuid(),
                SourceSessionId = Guid.NewGuid(), SendKind = "main", ProfileName = "profile",
                ConverterAgentId = Guid.NewGuid(), PromptRevision = new string('b', 64),
                PromptText = "prompt", Trigger = "EveryAgentReply", InputPath = "other.json",
                InputSha256 = new string('c', 64), CreatedAt = now, DeadlineAt = now.AddMinutes(2),
            });
            await Should.ThrowAsync<DbUpdateException>(() => duplicate.SaveChangesAsync());
        }
        await using (var duplicateTask = new AppDbContext(options))
        {
            duplicateTask.AgentTasks.Add(new AgentTask
            {
                Id = Guid.NewGuid(), RootTaskId = Guid.NewGuid(), Title = "other", Goal = "other",
                WorkingDirectory = Path.GetTempPath(), CreatedAt = now,
                OutboundDeliveryId = deliveryId,
            });
            await Should.ThrowAsync<DbUpdateException>(() => duplicateTask.SaveChangesAsync());
        }
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId))
            .OutboundDeliveryId.ShouldBe(deliveryId);
    }
}
