using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class WorkerArchivePoolTests
{
    private static readonly DateTime Now = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Both_warm_queries_and_janitor_skip_archived_but_keep_marked_workers(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (archived, _) = await WarmAgentDispatchFixture.SeedWarmAgentAsync(schema.ConnectionString, ".", Now);
        var (marked, _) = await WarmAgentDispatchFixture.SeedWarmAgentAsync(schema.ConnectionString, ".", Now);
        await ArchiveAsync(db, archived, ct);
        await db.Agents.Where(a => a.Id == marked).ExecuteUpdateAsync(u => u.SetProperty(a => a.WorkerArchiveMarkedAt, Now), ct);
        var store = Phase9DispatcherStore.Create(db);
        var partials = new AgentTaskDispatcherPartialsStore(db);
        var task = new AgentTask { ModelLevel = AgentModelLevel.Medium, AgentKind = AgentKind.ClaudeCode };

        (await store.ListWarmPoolAgentsAsync(task.ModelLevel, null, task.AgentKind, null, ct)).ShouldHaveSingleItem().Id.ShouldBe(marked);
        (await partials.WarmPoolCandidatesAsync(task, ct)).ShouldHaveSingleItem().Id.ShouldBe(marked);
        (await partials.PinnedAgentAsync(archived, ct)).ShouldBeNull();
        (await store.ListRetirablePoolAgentsAsync(ct)).ShouldHaveSingleItem().Id.ShouldBe(marked);
        await db.Agents.ExecuteUpdateAsync(u => u.SetProperty(a => a.PoolIdleSince, (DateTime?)null), ct);
        (await store.ListUnownedPoolCandidatesAsync(ct)).ShouldHaveSingleItem().Id.ShouldBe(marked);
    }

    [Test]
    public async Task Archived_pin_is_refused_before_create(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var agent = await StoppedAsync(db, ct);
        await ArchiveAsync(db, agent.Id, ct);
        var error = await Should.ThrowAsync<ConflictException>(() => Service(db).CreateAsync(
            new CreateAgentTaskRequest("work", AgentId: agent.Id, Workspace: WorkspaceMode.Shared),
            new AgentTaskService.Caller(null, null, Path.GetTempPath()), ct));
        error.Code.ShouldBe("worker_archived");
        (await db.AgentTasks.AnyAsync(ct)).ShouldBeFalse();
    }

    [Test]
    public async Task Queued_pin_archived_before_dispatch_cannot_reuse_or_launch_on_that_row(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (agent, session) = await WarmAgentDispatchFixture.SeedWarmAgentAsync(schema.ConnectionString, Path.GetTempPath(), Now);
        var pin = await WarmAgentDispatchFixture.SeedQueuedTaskAsync(schema.ConnectionString, Path.GetTempPath(),
            agent, AgentModelLevel.Medium, "queued", Now);
        await ArchiveAsync(db, agent, ct);
        var dispatcher = WarmAgentDispatchFixture.CreateDispatcher(schema.ConnectionString, new FakeTimeProvider(Now));

        await dispatcher.TickAsync(ct);

        var read = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == pin.Id, ct);
        read.Status.ShouldBe(AgentTaskStatus.Failed);
        read.FailureReason.ShouldNotBeNull().ShouldContain("worker_archived");
        read.AgentSessionId.ShouldBeNull();
        (await db.AgentSessions.SingleAsync(ct)).Id.ShouldBe(session);
        (await db.Agents.SingleAsync(ct)).WorkerArchivedAt.ShouldBe(Now);
    }

    [Test]
    public async Task Archived_follow_up_inherits_the_report_and_requires_a_proven_worktree_tip(CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var worker = await StoppedAsync(db, ct);
        await ArchiveAsync(db, worker.Id, ct);
        var id = Guid.NewGuid();
        var prior = new AgentTask
        {
            Id = id, RootTaskId = id, AgentId = worker.Id, Status = AgentTaskStatus.Succeeded, CreatedAt = Now,
            CompletedAt = Now, Workspace = WorkspaceMode.Shared, Title = "prior", Goal = "inspect", Result = "found 3",
            WorkingDirectory = worker.WorkingDirectory,
        };
        db.AgentTasks.Add(prior);
        await db.SaveChangesAsync(ct);
        var service = Service(db);
        var caller = new AgentTaskService.Caller(null, null, Path.GetTempPath());
        var request = new CreateAgentTaskRequest("continue", Workspace: WorkspaceMode.Shared, FollowUpOnTask: id.ToString());

        var next = await service.CreateAsync(request, caller, ct);
        var fresh = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == next.Id, ct);
        fresh.AgentId.ShouldBeNull();
        fresh.FollowUpOfTaskId.ShouldBe(id);
        fresh.Goal.ShouldContain("found 3");
        fresh.Goal.ShouldEndWith("continue");

        await db.AgentTasks.Where(t => t.Id == id).ExecuteUpdateAsync(u => u.SetProperty(t => t.Workspace, WorkspaceMode.Worktree), ct);
        var error = await Should.ThrowAsync<ValidationException>(() => service.CreateAsync(request with { Workspace = null }, caller, ct));
        error.Code.ShouldBe("follow_up_source_unavailable");
        (await db.AgentTasks.CountAsync(ct)).ShouldBe(2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Start_clears_both_stamps_in_the_status_write_even_after_a_racing_archive(bool race, CancellationToken ct)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var agent = await StoppedAsync(db, ct);
        await using var sweep = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await ArchiveAsync(sweep, agent.Id, ct);
        if (!race)
            await db.Entry(agent).ReloadAsync(ct);
        agent.WorkerArchivedAt.ShouldBe(race ? null : Now);
        await db.Database.ExecuteSqlRawAsync($"""
            ALTER TABLE "Agents" ADD CONSTRAINT active_has_no_stamps CHECK
                ("Status" = {(int)AgentStatus.Stopped} OR ("WorkerArchivedAt" IS NULL AND "WorkerArchiveMarkedAt" IS NULL))
            """, ct);

        agent.Status = AgentStatus.Running;
        agent.PersistentSessionId = Guid.NewGuid().ToString();
        if (race) await db.SaveChangesAsync(ct);
        else db.SaveChanges();

        var read = await sweep.Agents.AsNoTracking().SingleAsync(ct);
        read.Status.ShouldBe(AgentStatus.Running);
        read.WorkerArchiveMarkedAt.ShouldBeNull();
        read.WorkerArchivedAt.ShouldBeNull();
    }

    private static AgentTaskService Service(AppDbContext db) => new(
        new AgentTaskStore(db),
        new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance, (_, _) => Task.FromResult<string?>(null)),
        Options.Create(new DelegationSettings()), new MockEventBus(), new RecordingSessionStopper(),
        new FakeTimeProvider(Now), NullLogger<AgentTaskService>.Instance);

    private static async Task<Agent> StoppedAsync(AppDbContext db, CancellationToken ct)
    {
        var worker = new Agent
        {
            Id = Guid.NewGuid(), Name = "worker", Slug = "worker", Status = AgentStatus.Stopped, IsPoolDelegate = true,
            WorkingDirectory = Path.GetTempPath(), CreatedAt = Now.AddDays(-120), UpdatedAt = Now.AddDays(-90),
        };
        db.Agents.Add(worker);
        await db.SaveChangesAsync(ct);
        return worker;
    }

    private static Task ArchiveAsync(AppDbContext db, Guid id, CancellationToken ct) =>
        db.Agents.Where(a => a.Id == id).ExecuteUpdateAsync(u => u
            .SetProperty(a => a.WorkerArchiveMarkedAt, Now.AddDays(-7))
            .SetProperty(a => a.WorkerArchivedAt, Now), ct);
}
