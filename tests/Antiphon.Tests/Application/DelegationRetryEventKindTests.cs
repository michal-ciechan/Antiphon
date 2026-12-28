using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0084 S4, the half that needs a database: the task EVENTS a retry writes. The event feed is
/// the durable record of what happened to a task — it outlives the session, and it is what the board
/// and any later reader see — so a Grok retry recorded as "Retried at opus" is a permanently wrong
/// row, not a transient screen glitch. The escalation events are pinned next door in
/// <c>GrokDelegateDispatchTests</c> (S3 shipped them); this is the retry path they do not cover.
/// </summary>
[Category("Integration")]
[NotInParallel("AgentQueue")]
public class DelegationRetryEventKindTests
{
    [Test]
    public async Task retrying_a_grok_task_records_a_grok_model_in_the_event()
    {
        var task = await SeedAsync(AgentKind.Grok, AgentModelLevel.Medium);

        await using var db = CreateContext();
        await CreateService(db).RetryAsync(task.Id, CancellationToken.None);

        var detail = await LatestRetryDetailAsync(task.Id);
        detail.ShouldBe("Retried at grok-4.7.");
    }

    [Test]
    public async Task retrying_a_claude_task_reads_exactly_as_it_did_before()
    {
        var task = await SeedAsync(AgentKind.ClaudeCode, AgentModelLevel.Medium);

        await using var db = CreateContext();
        await CreateService(db).RetryAsync(task.Id, CancellationToken.None);

        var detail = await LatestRetryDetailAsync(task.Id);
        detail.ShouldBe("Retried at sonnet.");
    }

    // ---- helpers --------------------------------------------------------------------------------

    private static async Task<string> LatestRetryDetailAsync(Guid taskId)
    {
        await using var db = CreateContext();
        var detail = await db.AgentTaskEvents.AsNoTracking()
            .Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Retried)
            .OrderByDescending(e => e.At)
            .Select(e => e.Detail)
            .FirstOrDefaultAsync();
        return detail.ShouldNotBeNull();
    }

    private static async Task<AgentTask> SeedAsync(AgentKind agentKind, AgentModelLevel level)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "retry me",
            Goal = "retry me",
            Kind = AgentTaskKind.Worker,
            Role = AgentTaskRole.Docs,
            AgentKind = agentKind,
            ModelLevel = level,
            Workspace = WorkspaceMode.Shared,
            // Anything but Queued — RetryAsync refuses a task that has not run yet. Failed needs no
            // session to stop, so the event text is the whole subject here.
            Status = AgentTaskStatus.Failed,
            WorkingDirectory = Path.GetTempPath(),
            CreatedAt = DateTime.UtcNow,
        };
        await using var db = CreateContext();
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    private static AgentTaskService CreateService(AppDbContext db) => new(
        new AgentTaskStore(db),
        new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
        Options.Create(new DelegationSettings { AllowedRoots = [] }),
        new MockEventBus(),
        new RecordingSessionStopper(),
        TimeProvider.System,
        NullLogger<AgentTaskService>.Instance);

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());
}
