using Antiphon.Messaging.Service;
using Antiphon.Postgres;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using Shouldly;
using Testcontainers.PostgreSql;
using TUnit.Core;

namespace Antiphon.Messaging.Tests.Service;

[Category("Integration")]
[Category("Slow")]
public sealed class InboxConversationMigrationTests
{
    [Test]
    public async Task Startup_migrates_with_multiplexing_enabled_for_runtime()
    {
        // A fresh database makes this exercise the startup migration path on an empty schema.
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await TestTrace.SpanAsync("messaging.postgres.start", () => postgres.StartAsync());
        var source = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString())
        {
            Pooling = true,
            Multiplexing = true
        };
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Messaging"] = source.ConnectionString
        }).Build();
        var services = new ServiceCollection();
        services.AddMessagingDatabase(configuration);
        await using var provider = services.BuildServiceProvider();

        await using (var startupScope = provider.CreateAsyncScope())
        {
            var database = startupScope.ServiceProvider.GetRequiredService<MessagingDbContext>().Database;
            var policy = startupScope.ServiceProvider.GetRequiredService<IOptions<PostgresConnectionSettings>>().Value;
            await PostgresConnection.ConfigureMigrationsAsync(database, "Messaging startup migrations", policy, NullLogger.Instance);
            var migration = new NpgsqlConnectionStringBuilder(database.GetDbConnection().ConnectionString);
            migration.Pooling.ShouldBeFalse();
            migration.Multiplexing.ShouldBeFalse();
            await TestTrace.SpanAsync("messaging.postgres.migrate", () => database.MigrateAsync());
            (await database.GetAppliedMigrationsAsync()).ShouldBe(database.GetMigrations());
        }

        await using var runtimeScope = provider.CreateAsyncScope();
        var runtime = runtimeScope.ServiceProvider.GetRequiredService<MessagingDbContext>();
        var connection = new NpgsqlConnectionStringBuilder(runtime.Database.GetDbConnection().ConnectionString);
        connection.Pooling.ShouldBeTrue();
        connection.Multiplexing.ShouldBeTrue();
        (await runtime.Inbox.AnyAsync()).ShouldBeFalse();
    }

    [Test]
    public async Task Upgrade_preserves_legacy_data_and_enforces_conversation_scoped_identity()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var db = new MessagingDbContextFactory().CreateDbContext([]);
        // EF's database update --connection replaces the context's string after factory creation.
        var target = new NpgsqlConnectionStringBuilder(postgres.GetConnectionString())
        {
            ApplicationName = "card2118-messaging-override",
            KeepAlive = 1,
            TcpKeepAlive = false,
            Options = "-c lock_timeout=1s -c idle_in_transaction_session_timeout=1s"
        };
        db.Database.SetConnectionString(target.ConnectionString);
        var migrator = db.GetService<IMigrator>();
        const string previous = "20260830190000_AddInboxLagMetadata";
        migrator.Migrate(previous);
        await db.Database.OpenConnectionAsync();
        try
        {
            var actual = new NpgsqlConnectionStringBuilder(db.Database.GetDbConnection().ConnectionString);
            actual.KeepAlive.ShouldBe(0);
            actual.TcpKeepAlive.ShouldBeTrue();
            actual.TcpKeepAliveTime.ShouldBe(30);
            actual.TcpKeepAliveInterval.ShouldBe(5);
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = """
                SELECT current_setting('application_name') = 'card2118-messaging-override',
                       current_setting('idle_in_transaction_session_timeout')::interval = interval '10 minutes',
                       current_setting('lock_timeout')::interval = interval '0'
                """;
            await using var reader = await command.ExecuteReaderAsync();
            (await reader.ReadAsync()).ShouldBeTrue();
            reader.GetBoolean(0).ShouldBeTrue("the EF override is the migration target");
            reader.GetBoolean(1).ShouldBeTrue("the override keeps the migration idle timeout");
            reader.GetBoolean(2).ShouldBeTrue("migration lock wait uses the command budget");
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
        var id = Guid.NewGuid();
        db.Inbox.Add(new InboxMessage
        {
            Id = id, Channel = "telegram", ChannelMessageId = "1068", ConversationId = "chat-1",
            Text = "existing message", EnvelopeJson = "{\"original\":true}", ReplyHandle = "chat-1",
            ReceivedAt = DateTimeOffset.UnixEpoch, Topic = "channels.inbound", Partition = 0, Offset = 10,
            AcknowledgedAt = DateTimeOffset.UnixEpoch.AddMinutes(1), AckAttemptCount = 2,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await db.Database.MigrateAsync();

        var row = await db.Inbox.AsNoTracking().SingleAsync();
        row.Id.ShouldBe(id);
        row.Text.ShouldBe("existing message");
        row.EnvelopeJson.ShouldBe("{\"original\":true}");
        row.Offset.ShouldBe(10);
        row.AcknowledgedAt.ShouldBe(DateTimeOffset.UnixEpoch.AddMinutes(1));
        row.AckAttemptCount.ShouldBe(2);

        db.Inbox.Add(NewRow("chat-2"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        db.Inbox.Add(NewRow("chat-2"));
        var duplicate = await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync());
        var pg = duplicate.InnerException.ShouldBeOfType<PostgresException>();
        pg.SqlState.ShouldBe("23505");
        pg.ConstraintName.ShouldBe("IX_Inbox_Channel_ConversationId_ChannelMessageId");
        db.ChangeTracker.Clear();

        // Rollback cannot represent the two legitimate chats: refuse without deleting either.
        var rollback = await Should.ThrowAsync<PostgresException>(() => migrator.MigrateAsync(previous));
        rollback.SqlState.ShouldBe("23505");
        (await db.Inbox.CountAsync()).ShouldBe(2);
        await db.Database.MigrateAsync();
        (await db.Inbox.CountAsync()).ShouldBe(2);

        // Once the operator has independently resolved the collision, rollback and re-upgrade work.
        await db.Inbox.Where(x => x.ConversationId == "chat-2").ExecuteDeleteAsync();
        await migrator.MigrateAsync(previous);
        await db.Database.MigrateAsync();
        (await db.Inbox.AsNoTracking().SingleAsync()).Id.ShouldBe(id);
    }

    private static InboxMessage NewRow(string chat) => new()
    {
        Id = Guid.NewGuid(), Channel = "telegram", ChannelMessageId = "1068", ConversationId = chat,
        ReceivedAt = DateTimeOffset.UnixEpoch, ReplyHandle = chat, EnvelopeJson = "{}",
    };
}
