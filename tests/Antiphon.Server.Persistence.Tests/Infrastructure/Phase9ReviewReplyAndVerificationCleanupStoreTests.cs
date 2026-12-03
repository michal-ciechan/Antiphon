using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9ReviewReplyAndVerificationCleanupStoreTests
{
    [Test]
    public async Task Review_reply_store_reads_the_closed_turn_and_stages_its_comment()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, now);
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = "fixture review", Slug = "fixture-review", WorkingDirectory = "repo",
            Status = AgentStatus.Running, CreatedAt = now, UpdatedAt = now,
        };
        var thread = new ReviewThread
        {
            Id = Guid.NewGuid(), AgentId = agent.Id, Path = "review.md",
            CreatedAt = now, UpdatedAt = now, Status = ReviewThreadStatus.AwaitingAgent,
        };
        db.AddRange(agent, session, thread);
        db.TranscriptEntries.AddRange(Entry(1, TranscriptKinds.UserPrompt, "review this"),
            Entry(2, TranscriptKinds.TurnEnd), Entry(3, TranscriptKinds.AssistantText, "review answer"),
            Entry(4, TranscriptKinds.QueuedUserPrompt, "next turn"),
            Entry(5, TranscriptKinds.AssistantText, "not part of this reply"));
        await db.SaveChangesAsync();

        var store = new ReviewReplyStore(db);
        (await store.FindLatestBoundaryAsync(session.Id, default)).ShouldBe(2L);
        (await store.FindActionBoundaryAsync(session.Id, 3, default)).ShouldBe(2L);
        var prompt = (await store.FindOwningPromptAsync(session.Id, 2, default)).ShouldNotBeNull();
        prompt.Text.ShouldBe("review this");
        (await store.ReadAssistantTextAsync(session.Id, prompt.Sequence, default))
            .ShouldHaveSingleItem().Text.ShouldBe("review answer");

        var tracked = (await store.FindThreadAsync(thread.Id, default)).ShouldNotBeNull();
        tracked.Status = ReviewThreadStatus.AwaitingHuman;
        store.AddComment(new ReviewComment
        {
            Id = Guid.NewGuid(), ThreadId = thread.Id, Author = ReviewCommentAuthor.Agent,
            Body = "review answer", CreatedAt = now,
        });
        await using var observer = new AppDbContext(options);
        (await observer.ReviewComments.AnyAsync()).ShouldBeFalse();
        await new EfUnitOfWork(db).SaveAsync(default);
        (await observer.ReviewComments.SingleAsync()).ThreadId.ShouldBe(thread.Id);
        (await observer.ReviewThreads.SingleAsync()).Status.ShouldBe(ReviewThreadStatus.AwaitingHuman);

        TranscriptEntry Entry(long sequence, string kind, string? body = null) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = sequence,
            Kind = kind, Text = body, CreatedAt = now,
        };
    }

    [Test]
    public async Task Verification_cleanup_store_reloads_tracked_rows_and_filters_executions_by_task()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = new DateTime(2026, 12, 2, 12, 0, 0, DateTimeKind.Utc);
        var task = Phase9Rows.Task(now, role: AgentTaskRole.Mutation);
        var source = Phase9Rows.Landing(task.Id, LandPhase.Complete, now);
        var execution = new VerificationExecution
        {
            Id = Guid.NewGuid(), TaskId = task.Id, SourceLandingOperationId = source.Id,
            SessionId = Guid.NewGuid(), AcceptedStartedAt = now, CreatedAt = now, BindingJson = "{}",
        };
        db.AddRange(task, source, execution);
        await db.SaveChangesAsync();
        await using (var other = new AppDbContext(options))
        {
            await other.AgentTasks.Where(t => t.Id == task.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(t => t.VerificationCleanupResidue, "committed elsewhere"));
            await other.VerificationExecutions.Where(e => e.Id == execution.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(e => e.CustodyReason, "committed elsewhere"));
        }

        var unit = new EfUnitOfWork(db);
        var locks = new EfRowLocks(db);
        var store = new VerificationCleanupStore(db);
        await using var tx = await unit.BeginAsync(default);
        (await locks.LockAsync<AgentTask>(task.Id, default)).ShouldBeTrue();
        (await store.ReloadTaskAsync(task.Id, default)).ShouldBeSameAs(task);
        task.VerificationCleanupResidue.ShouldBe("committed elsewhere");
        (await store.ListExecutionIdsAsync(task.Id, default)).ShouldBe([execution.Id]);
        (await store.FindExecutionAsync(Guid.NewGuid(), execution.Id, default)).ShouldBeNull();
        (await locks.LockAsync<VerificationExecution>(execution.Id, default)).ShouldBeTrue();
        (await store.ReloadExecutionAsync(execution.Id, default)).ShouldBeSameAs(execution);
        execution.CustodyReason.ShouldBe("committed elsewhere");
        await tx.CommitAsync(default);
    }
}
