using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="AgentTaskDispatcherPartialsStore"/> (the dispatcher's partial files) and
/// <see cref="AgentTaskCeilingDecisionStore"/> (the reply service's ceiling decision), against PostgreSQL.
/// </summary>
[Category("Integration")]
public sealed class Phase9AgentTaskDispatcherPartialsStoreTests
{
    private static readonly DateTime At = new(2026, 12, 13, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Provider_wait_candidates_warm_pool_and_boot_stall_ownership_keep_their_filters_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var later = Phase9Rows.Task(At.AddMinutes(2), session.Id, status: AgentTaskStatus.Working);
        later.AgentKind = AgentKind.ClaudeCode;
        var earlier = Phase9Rows.Task(At.AddMinutes(1), session.Id, status: AgentTaskStatus.Dispatched);
        earlier.AgentKind = AgentKind.ClaudeCode;
        var grok = Phase9Rows.Task(At, session.Id, status: AgentTaskStatus.Working);
        grok.AgentKind = AgentKind.Grok;
        var done = Phase9Rows.Task(At, session.Id, status: AgentTaskStatus.Succeeded);
        done.AgentKind = AgentKind.ClaudeCode;
        var warm = Pool("warm", earlier);
        var aliased = Pool("aliased", earlier);
        var otherLevel = Pool("other-level", earlier);
        otherLevel.ModelLevel = AgentModelLevel.High;
        var aliasTask = Phase9Rows.Task(At, status: AgentTaskStatus.Succeeded);
        aliasTask.AgentId = aliased.Id;
        aliasTask.RequestedModelAlias = "opus";
        db.AddRange(session, warm, aliased, otherLevel);
        db.AgentTasks.AddRange(later, earlier, grok, done, aliasTask);
        var marker = $"[task {earlier.Id:D}]";
        db.SessionQueuedMessages.AddRange(
            Message(session.Id, 2, $"second {marker}", QueuedMessageStatus.Sent, At.AddMinutes(2)),
            Message(session.Id, 1, $"first {marker}", QueuedMessageStatus.Pending, At.AddMinutes(2)),
            Message(session.Id, 0, $"before dispatch {marker}", QueuedMessageStatus.Sent, At));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgentTaskDispatcherPartialsStore(db);

        (await store.ProviderWaitCandidatesAsync(default)).ShouldBe([
            new AgentTaskProviderWaitRow { Id = earlier.Id, AgentSessionId = session.Id },
            new AgentTaskProviderWaitRow { Id = later.Id, AgentSessionId = session.Id }]);
        (await store.WarmPoolCandidatesAsync(earlier, default)).Select(a => a.Id).ShouldBe([warm.Id]);
        (await store.PinnedAgentAsync(aliased.Id, default))!.Name.ShouldBe("aliased");
        (await store.PinnedAgentAsync(Guid.NewGuid(), default)).ShouldBeNull();

        var owned = await store.BootStallOwnershipAsync(session.Id, At.AddMinutes(1), marker, default);
        owned.ShouldBe(new BootStallOwnershipRow { Status = SessionStatus.Running, EndedAt = null, Brief = QueuedMessageStatus.Pending });
        (await store.BootStallOwnershipAsync(session.Id, null, marker, default))!.Brief.ShouldBe(QueuedMessageStatus.Sent);
        (await store.BootStallOwnershipAsync(session.Id, null, "[task none]", default))!.Brief.ShouldBeNull();
        (await store.BootStallOwnershipAsync(Guid.NewGuid(), null, marker, default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [Test]
    public async Task The_dispatch_population_leaves_out_only_tasks_the_policy_does_not_count()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var tasks = new List<AgentTask>();
        foreach (var status in Enum.GetValues<AgentTaskStatus>())
            foreach (var role in Enum.GetValues<AgentTaskRole>())
            {
                var task = Phase9Rows.Task(At.AddSeconds(tasks.Count), status: status);
                task.Role = role;
                tasks.Add(task);
            }
        db.AgentTasks.AddRange(tasks);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var population = await AgentTaskDispatcherStore.ReadDispatchPopulationAsync(db, default);

        population.Select(row => row.Status).Distinct().Order().ShouldBe(
            new[] { AgentTaskStatus.Queued, AgentTaskStatus.Dispatched, AgentTaskStatus.Working }.Order());
        var all = DispatchConcurrencyPolicy.Count(tasks.Select(t => new TaskPopulationRow(
            t.Id, t.ProjectId, t.Role, t.Status, t.CreatedAt, t.CapacityWaitRetained, t.Title)), null);
        var counted = DispatchConcurrencyPolicy.Count(population, null);
        counted.OpenRows.ShouldBe(all.OpenRows);
        counted.ParallelRows.ShouldBe(all.ParallelRows);
        counted.QueuedRows.ShouldBe(all.QueuedRows);
        counted.Roles.ShouldBe(all.Roles);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    [Test]
    public async Task The_admission_retry_upsert_spends_attempts_once_due_and_the_skip_locked_read_sees_the_revision()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var task = Phase9Rows.Task(At, status: AgentTaskStatus.Queued);
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        var revision = task.ConcurrencyToken;
        db.ChangeTracker.Clear();
        var store = new AgentTaskDispatcherPartialsStore(db);

        Task Fault(DateTime now) => store.UpsertAdmissionRetryAsync(task.Id, revision, 1, now, now.AddSeconds(5), null,
            null, null, null, true, "reason", "exhausted", 5, 3, default);
        await Fault(At);
        await Fault(At.AddSeconds(1));
        var stored = await store.AdmissionRetryAsync(task.Id, revision, default);
        (stored!.Attempts, stored.TerminalReason).ShouldBe((1, null), "a retry that is not due spends nothing");
        await Fault(At.AddSeconds(6));
        await Fault(At.AddSeconds(30));
        stored = await store.AdmissionRetryAsync(task.Id, revision, default);
        (stored!.Attempts, stored.TerminalReason).ShouldBe((3, "exhausted"));
        (await store.AdmissionRetryAsync(task.Id, Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        await using (var tx = await store.BeginTransactionAsync(default))
        {
            tx.Owned.ShouldBeTrue();
            (await store.IsQueuedRevisionUnlockedAsync(task.Id, revision, default)).ShouldBeTrue();
            (await store.IsQueuedRevisionUnlockedAsync(task.Id, Guid.NewGuid(), default)).ShouldBeFalse();
            await using var other = new AppDbContext(options);
            var otherStore = new AgentTaskDispatcherPartialsStore(other);
            await using var otherTx = await otherStore.BeginTransactionAsync(default);
            (await otherStore.IsQueuedRevisionUnlockedAsync(task.Id, revision, default)).ShouldBeFalse("the row is locked");
            await tx.CommitAsync(default);
        }
    }

    [Test]
    public async Task A_fenced_save_reports_a_conflict_and_clears_the_tracker_and_the_ceiling_reads_keep_their_filters()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var db = new AppDbContext(options);
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "C20");
        var parent = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var task = Phase9Rows.Task(At, parent.Id, cardId, AgentTaskRole.Review, AgentTaskStatus.Working);
        var earlierReview = Phase9Rows.Task(At, cardId: cardId, role: AgentTaskRole.Review);
        db.AgentSessions.Add(parent);
        db.AgentTasks.AddRange(task, earlierReview);
        db.TranscriptEntries.AddRange(Entry(parent.Id, 3), Entry(parent.Id, 7));
        var older = Outcome(cardId, earlierReview.Id, StageOutcomeKind.Clean, At.AddMinutes(-5));
        var newer = Outcome(cardId, earlierReview.Id, StageOutcomeKind.Found, At.AddMinutes(-1));
        var own = Outcome(cardId, task.Id, StageOutcomeKind.Found, At);
        db.StageOutcomes.AddRange(older, newer, own);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgentTaskDispatcherPartialsStore(db);

        (await store.PriorReviewOutcomeAsync(cardId, task, default))!.Id.ShouldBe(newer.Id);
        (await store.TranscriptFloorAsync(parent, default)).ShouldBe(7);
        (await store.ParentSessionAsync(parent.Id, default))!.Id.ShouldBe(parent.Id);
        (await store.CeilingSessionAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var tracked = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
        await using (var other = new AppDbContext(options))
        {
            var row = await other.AgentTasks.SingleAsync(t => t.Id == task.Id);
            row.ConcurrencyToken = Guid.NewGuid();
            await other.SaveChangesAsync();
        }

        tracked.Goal = "changed";
        tracked.ConcurrencyToken = Guid.NewGuid();
        (await store.TrySaveFencedAsync(task.Id, task.Attempt, parent.Id, At, default)).ShouldBeFalse();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        tracked = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
        await store.ReloadAsync(tracked, default);
        tracked.Goal = "changed";
        tracked.ConcurrencyToken = Guid.NewGuid();
        store.AddTaskEvent(new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = task.Id, Type = AgentTaskEventType.Held, At = At });
        (await store.TrySaveFencedAsync(task.Id, task.Attempt, parent.Id, At, default)).ShouldBeTrue();
        db.ChangeTracker.Clear();
        (await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == task.Id)).Goal.ShouldBe("changed");
    }

    [Test]
    public async Task The_ceiling_decision_store_reads_the_running_generation_and_the_family()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var ended = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        ended.EndedAt = At.AddMinutes(1);
        var root = Phase9Rows.Task(At, session.Id, status: AgentTaskStatus.Working);
        var child = Phase9Rows.Task(At);
        child.RootTaskId = root.Id;
        var stranger = Phase9Rows.Task(At);
        db.AgentSessions.AddRange(session, ended);
        db.AgentTasks.AddRange(root, child, stranger);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgentTaskCeilingDecisionStore(db);

        (await store.RunningGenerationExistsAsync(session.Id, At, default)).ShouldBeTrue();
        (await store.RunningGenerationExistsAsync(session.Id, At.AddSeconds(1), default)).ShouldBeFalse();
        (await store.RunningGenerationExistsAsync(ended.Id, At, default)).ShouldBeFalse();
        (await store.FamilyAsync(root, default)).Select(t => t.Id).ShouldBe([root.Id, child.Id], ignoreOrder: true);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var tracked = (await store.TrackedTaskAsync(root.Id, default)).ShouldNotBeNull();
        (await store.TrackedTaskAsync(Guid.NewGuid(), default)).ShouldBeNull();
        tracked.Goal = "decided";
        tracked.ConcurrencyToken = Guid.NewGuid();
        store.AddTaskEvent(new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = root.Id, Type = AgentTaskEventType.Warning, At = At });
        (await store.TrySaveFencedAsync(root.Id, root.Attempt, session.Id, At, default)).ShouldBeTrue();
        await store.ReloadAsync(tracked, default);
        tracked.Goal.ShouldBe("decided");
    }

    private static Agent Pool(string name, AgentTask like) => new()
    {
        Id = Guid.NewGuid(), Name = name, Slug = name, WorkingDirectory = Path.GetTempPath(), Details = "phase9",
        Status = AgentStatus.Idle, ModelLevel = like.ModelLevel, Kind = like.AgentKind, IsPoolDelegate = true,
        PoolIdleSince = At, PoolProjectId = like.ProjectId, RunnerId = like.RunnerId, CreatedAt = At, UpdatedAt = At,
    };

    private static SessionQueuedMessage Message(Guid sessionId, long sequence, string body, QueuedMessageStatus status, DateTime at) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Body = body, Status = status,
        Origin = QueuedMessageOrigin.Delegation, CreatedAt = at,
    };

    private static TranscriptEntry Entry(Guid sessionId, long sequence) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Kind = Antiphon.SessionRunner.Contracts.TranscriptKinds.UserPrompt, CreatedAt = At,
    };

    private static StageOutcome Outcome(Guid cardId, Guid stageTaskId, StageOutcomeKind kind, DateTime at) => new()
    {
        Id = Guid.NewGuid(), CardId = cardId, Stage = OrchestrationStage.Review, Outcome = kind,
        Source = StageOutcomeSource.Orchestrator, StageTaskId = stageTaskId, RecordedAt = at,
    };
}
