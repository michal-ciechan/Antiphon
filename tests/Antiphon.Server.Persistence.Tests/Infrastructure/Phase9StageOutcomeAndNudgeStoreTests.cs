using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9StageOutcomeAndNudgeStoreTests
{
    [Test]
    public async Task Finding_and_audit_share_the_caller_transaction_and_successors_apply_outside_filters()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var task = Phase9Rows.Task(now);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        var first = MakeOutcome(StageOutcomeKind.Clean, now.AddMinutes(-10));
        db.StageOutcomes.Add(first);
        await db.SaveChangesAsync();

        var store = new StageOutcomeStore(db);
        var work = new EfUnitOfWork(db);
        await using var tx = await work.BeginAsync(default, joinExisting: false);
        var successor = MakeOutcome(StageOutcomeKind.Found, now);
        successor.SupersedesId = first.Id;
        var audit = new AgentTaskEvent
        {
            Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.FindingRecorded, At = now,
        };
        store.AddFinding(successor, audit);
        await work.SaveAsync(default);

        await using var observer = new AppDbContext(options);
        var observed = new StageOutcomeStore(observer);
        (await observed.FindPredecessorAsync(task.Id, OrchestrationStage.Review, default))
            .ShouldNotBeNull().Id.ShouldBe(first.Id);
        (await observer.AgentTaskEvents.AnyAsync(e => e.Id == audit.Id)).ShouldBeFalse();

        await tx.CommitAsync(default);
        (await observed.FindPredecessorAsync(task.Id, OrchestrationStage.Review, default))
            .ShouldNotBeNull().Id.ShouldBe(successor.Id);
        (await observed.ListAsync(null, now.AddMinutes(-1), OrchestrationStage.Review, null, true, default))
            .ShouldBeEmpty();
        (await observer.AgentTaskEvents.AnyAsync(e => e.Id == audit.Id)).ShouldBeTrue();

        StageOutcome MakeOutcome(StageOutcomeKind outcome, DateTime at) => new()
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, Outcome = outcome,
            Source = StageOutcomeSource.Orchestrator, StageTaskId = task.Id, RecordedAt = at,
        };
    }

    [Test]
    public async Task Nudge_config_digest_observes_the_current_operator_address()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var now = DateTime.UtcNow;
        var channel = new ChatChannel
        {
            Id = Guid.NewGuid(), Provider = "telegram", ExternalId = "original", CreatedAt = now, UpdatedAt = now,
        };
        db.ChatChannels.Add(channel);
        await db.SaveChangesAsync();
        var directive = new ExpectationDirectiveSettings { Id = "phase9", OperatorChannelId = channel.Id };
        var timing = new ExpectationTimingSettings();
        var store = new ExpectationNudgeDeliveryStore(db);
        (await store.ResolveConfigDigestAsync(directive, timing, default))
            .ShouldBe(ExpectationDirectiveDigest.Compute(directive, timing, "telegram\u001foriginal"));

        await using var writer = new AppDbContext(options);
        await writer.ChatChannels.Where(c => c.Id == channel.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.ExternalId, "moved"));
        (await store.ResolveConfigDigestAsync(directive, timing, default))
            .ShouldBe(ExpectationDirectiveDigest.Compute(directive, timing, "telegram\u001fmoved"));
    }

    [Test]
    public async Task Nudge_refusal_and_audit_roll_back_together_and_only_the_observed_state_can_change()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-0001");
        var now = DateTime.UtcNow;
        var comment = new CardComment
        {
            Id = Guid.NewGuid(), CardId = cardId, Body = "original", Author = "watchdog", CreatedAt = now,
        };
        var nudge = new ExpectationNudge
        {
            Id = Guid.NewGuid(), DirectiveId = "phase9", Ordinal = 1, Body = "prompt",
            BodyDigest = new string('a', 64), AuditCommentId = comment.Id, CreatedAt = now,
            AttemptState = ExpectationAttemptState.Attempting, AttemptStartedAt = now, AnswerDueAt = now.AddMinutes(5),
        };
        db.AddRange(comment, nudge);
        await db.SaveChangesAsync();

        var store = new ExpectationNudgeDeliveryStore(db);
        var work = new EfUnitOfWork(db);
        await using (var tx = await work.BeginAsync(default, joinExisting: false))
        {
            (await store.SetDebtOutcomeAsync(nudge.Id, ExpectationAttemptState.None, ExpectationAttemptState.Refused,
                now, default)).ShouldBe(0);
            (await store.SetDebtOutcomeAsync(nudge.Id, ExpectationAttemptState.Attempting, ExpectationAttemptState.Refused,
                now, default)).ShouldBe(1);
            await store.AddAuditAsync(nudge.Id, "refusal", "watchdog", now, default);
            await work.SaveAsync(default);

            var changed = (await store.FindNudgeAsync(nudge.Id, default)).ShouldNotBeNull();
            changed.AttemptState.ShouldBe(ExpectationAttemptState.Refused);
            changed.AttemptStartedAt.ShouldBeNull();
            changed.AnswerDueAt.ShouldBeNull();
            changed.OperatorOutboxState.ShouldBe(ExpectationOperatorOutboxState.Due);
            changed.OperatorNextAttemptAt.ShouldNotBeNull().ShouldBe(now, TimeSpan.FromMilliseconds(1));
            await tx.RollbackAsync(default);
        }

        await using var observer = new AppDbContext(options);
        (await new ExpectationNudgeDeliveryStore(observer).FindNudgeAsync(nudge.Id, default))
            .ShouldNotBeNull().AttemptState.ShouldBe(ExpectationAttemptState.Attempting);
        (await observer.CardComments.CountAsync(c => c.CardId == cardId)).ShouldBe(1);
    }
}
