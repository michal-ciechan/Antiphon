using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[Category("Slow")]
[NotInParallel]
public sealed class ChannelOutboundDurabilitySchemaTests
{
    [Test]
    public async Task C519_Database_rejects_duplicate_roots()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var channel = NewChannel(DateTime.UtcNow);
        var otherChannel = NewChannel(DateTime.UtcNow);
        db.ChatChannels.AddRange(channel, otherChannel);
        var sessionId = Guid.NewGuid();
        var root = NewDelivery(channel.Id, sessionId, 10, ChannelOutboundDeliveryState.Captured);
        db.ChannelOutboundDeliveries.Add(root);
        await db.SaveChangesAsync();
        var duplicate = NewDelivery(channel.Id, sessionId, 10, ChannelOutboundDeliveryState.Captured);
        duplicate.SendKind = "machine"; // Main/machine precedence shares the same identity.
        duplicate.LastTextSequence = 50;
        await RejectInsertAsync(schema, duplicate, "IX_ChannelOutboundDeliveries_RootIdentity");
        db.ChannelOutboundDeliveries.AddRange(
            NewDelivery(otherChannel.Id, sessionId, 10, ChannelOutboundDeliveryState.Captured),
            NewDelivery(channel.Id, sessionId, 11, ChannelOutboundDeliveryState.Captured),
            NewDelivery(channel.Id, Guid.NewGuid(), 10, ChannelOutboundDeliveryState.Captured),
            NewDelivery(channel.Id, sessionId, 10, ChannelOutboundDeliveryState.Ready, capture: null),
            NewDelivery(channel.Id, sessionId, 10, ChannelOutboundDeliveryState.Ready, capture: null));
        await db.SaveChangesAsync();
        (await db.ChannelOutboundDeliveries.CountAsync()).ShouldBe(6);
        // The original exact-source constraint remains independent of root uniqueness.
        var sameSource = NewDelivery(otherChannel.Id, Guid.NewGuid(), 20, ChannelOutboundDeliveryState.Ready, capture: null);
        sameSource.SourceKey = root.SourceKey;
        await RejectInsertAsync(schema, sameSource, "IX_ChannelOutboundDeliveries_SourceKey");
    }

    [Test]
    public async Task C519_Database_rejects_duplicate_tail_starts()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var channel = NewChannel(DateTime.UtcNow);
        db.ChatChannels.Add(channel);
        var root = NewDelivery(channel.Id, Guid.NewGuid(), 10, ChannelOutboundDeliveryState.Captured);
        var otherRoot = NewDelivery(channel.Id, root.SourceSessionId, 20, ChannelOutboundDeliveryState.Captured);
        db.ChannelOutboundDeliveries.AddRange(root, otherRoot);
        await db.SaveChangesAsync();
        var tail = NewTail(root, 30, 35);
        db.ChannelOutboundDeliveries.Add(tail);
        await db.SaveChangesAsync();
        await RejectInsertAsync(schema, NewTail(root, 30, 40), "IX_ChannelOutboundDeliveries_TailStart");
        db.ChannelOutboundDeliveries.AddRange(NewTail(root, 36, 40), NewTail(otherRoot, 30, 40));
        await db.SaveChangesAsync();
        (await db.ChannelOutboundDeliveries.CountAsync(d => d.RootDeliveryId != null)).ShouldBe(3);
    }

    [Test]
    public async Task C519_Database_preserves_root_references()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = CreateContext(schema);
        var channel = NewChannel(DateTime.UtcNow);
        db.ChatChannels.Add(channel);
        var root = NewDelivery(channel.Id, Guid.NewGuid(), 10, ChannelOutboundDeliveryState.Captured);
        db.ChannelOutboundDeliveries.Add(root);
        await db.SaveChangesAsync();
        var tail = NewTail(root, 30, 35);
        db.ChannelOutboundDeliveries.Add(tail);
        await db.SaveChangesAsync();
        // Direct SQL bypasses EF's client-side relationship fixup/delete behavior.
        var error = await Should.ThrowAsync<PostgresException>(() => db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM \"ChannelOutboundDeliveries\" WHERE \"Id\" = {root.Id}"));
        error.SqlState.ShouldBe(PostgresErrorCodes.ForeignKeyViolation);
        error.ConstraintName.ShouldBe("FK_ChannelOutboundDeliveries_ChannelOutboundDeliveries_RootDel~");
        (await db.ChannelOutboundDeliveries.AsNoTracking().AnyAsync(d => d.Id == root.Id)).ShouldBeTrue();
        (await db.ChannelOutboundDeliveries.AsNoTracking().SingleAsync(d => d.Id == tail.Id)).RootDeliveryId.ShouldBe(root.Id);
        await db.ChannelOutboundDeliveries.Where(d => d.Id == tail.Id).ExecuteDeleteAsync();
        (await db.ChannelOutboundDeliveries.Where(d => d.Id == root.Id).ExecuteDeleteAsync()).ShouldBe(1);
    }

    private static AppDbContext CreateContext(IsolatedTestSchema schema) =>
        new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

    private static ChatChannel NewChannel(DateTime now) => new()
    {
        Id = Guid.NewGuid(), Provider = "slack", ExternalId = Guid.NewGuid().ToString("N"),
        CreatedAt = now, UpdatedAt = now,
    };

    private static ChannelOutboundDelivery NewDelivery(Guid channelId, Guid sessionId, long prompt,
        ChannelOutboundDeliveryState state, string? capture = "{\"version\":1}") => new()
    {
        Id = Guid.NewGuid(), SourceKey = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
        ChannelId = channelId, ProjectId = Guid.NewGuid(), InboundAgentId = Guid.NewGuid(),
        SourceSessionId = sessionId, PromptSequence = prompt, FirstTextSequence = prompt + 1,
        LastTextSequence = prompt + 2, SendKind = "main", CaptureJson = capture, State = state,
        CreatedAt = DateTime.UtcNow, DeadlineAt = DateTime.UtcNow.AddMinutes(2),
    };

    private static ChannelOutboundDelivery NewTail(ChannelOutboundDelivery root, long first, long last)
    {
        var tail = NewDelivery(root.ChannelId, root.SourceSessionId, root.PromptSequence,
            ChannelOutboundDeliveryState.Captured);
        tail.RootDeliveryId = root.Id;
        tail.SendKind = "trailing";
        tail.FirstTextSequence = first;
        tail.LastTextSequence = last;
        return tail;
    }

    private static async Task RejectInsertAsync(IsolatedTestSchema schema,
        ChannelOutboundDelivery delivery, string constraint)
    {
        await using var db = CreateContext(schema);
        db.ChannelOutboundDeliveries.Add(delivery);
        var error = await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync());
        var postgres = error.InnerException.ShouldBeOfType<PostgresException>();
        postgres.SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
        postgres.ConstraintName.ShouldBe(constraint);
    }
}
