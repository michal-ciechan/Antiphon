using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9TerminalTaskResidueStoreTests
{
    [Test]
    public async Task Wait_notes_are_the_tasks_own_untyped_pending_rows_under_its_key_and_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = DateTime.UnixEpoch.AddDays(1);
        var parent = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        var other = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        db.AgentSessions.AddRange(parent, other);
        var taskId = Guid.NewGuid();
        var key = $"task-wait:{taskId:N}";
        var match = Note(parent.Id, key, taskId);
        var attempted = Note(parent.Id, key, taskId);
        attempted.DeliveryAttempts = 1;
        var delivered = Note(parent.Id, key, taskId);
        delivered.Status = QueuedMessageStatus.Sent;
        var otherTask = Note(parent.Id, key, Guid.NewGuid());
        var otherKey = Note(parent.Id, $"task-wait:{Guid.NewGuid():N}", taskId);
        var otherSession = Note(other.Id, key, taskId);
        db.SessionQueuedMessages.AddRange(match, attempted, delivered, otherTask, otherKey, otherSession);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var ids = await new TerminalTaskResidueStore(db).ListUntypedWaitNotesAsync(parent.Id, key, taskId, default);

        ids.ShouldBe([match.Id]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static SessionQueuedMessage Note(Guid sessionId, string key, Guid sourceTaskId) => new()
    {
        Id = Guid.NewGuid(),
        AgentSessionId = sessionId,
        Body = "[task waiting]",
        ConversationKey = key,
        SourceTaskId = sourceTaskId,
        Origin = QueuedMessageOrigin.Delegation,
        Status = QueuedMessageStatus.Pending,
    };
}
