using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.WorkspaceHooks;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class DispatchCancellationTests
{
    [Test]
    [Arguments("close", false)]
    [Arguments("sweep", false)]
    [Arguments("review", false)]
    [Arguments("close", true)]
    [Arguments("sweep", true)]
    [Arguments("review", true)]
    public async Task Internal_cancel_waits_for_the_claim_or_reports_a_refusal(string caller, bool refuse)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        // A separate database limit can still refuse an internal writer.
        var connection = new NpgsqlConnectionStringBuilder(schema.ConnectionString);
        if (refuse) connection.Options = "-c lock_timeout=300ms";
        await using var provider = DispatchBaseGuardFixture.CreateProvider(connection.ConnectionString, Path.GetTempPath(),
            configure: services =>
            {
                services.AddScoped<ICardTaskSettlementStore, CardTaskSettlementStore>();
                services.AddScoped<CardTaskSettlement>();
                services.AddScoped<IReviewTaskGatewayStore, ReviewTaskGatewayStore>();
                services.AddScoped<StartRefAvailability>();
                services.AddScoped<AgentTaskReviewGateway>();
            });
        await using var owner = provider.CreateAsyncScope();
        var db = owner.ServiceProvider.GetRequiredService<AppDbContext>();
        var card = await DispatchSiblingSeed.CardAsync(db);
        card.Status = CardStatus.Done;
        card.CompletedAt = DateTime.UtcNow;
        var task = await SeedAsync(db, card.Id);
        await using var claim = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT 1 FROM \"AgentTasks\" WHERE \"Id\" = {task.Id} FOR UPDATE");
        await using var scope = provider.CreateAsyncScope();
        var settlement = scope.ServiceProvider.GetRequiredService<CardTaskSettlement>();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        async Task<string> CancelAsync()
        {
            if (caller == "close")
            {
                var result = await settlement.SettleClosedCardAsync(new CardClosure(card.Id, card.Identifier,
                    card.BoardId, CardClosureKind.Closed, card.Status, "done", card.CompletedAt.Value), deadline.Token);
                result.Canceled.Count.ShouldBe(refuse ? 0 : 1);
                result.LeftOpen.Count.ShouldBe(refuse ? 1 : 0);
                return result.LeftOpen.SingleOrDefault()?.Note ?? "";
            }
            if (caller == "sweep")
            {
                var result = await settlement.SweepAsync(true, deadline.Token);
                var row = result.Rows.ShouldHaveSingleItem();
                row.Action.ShouldBe(refuse ? ClosedCardSweepAction.CancelFailed : ClosedCardSweepAction.Canceled);
                return row.Note ?? "";
            }
            var runner = new DelegationReviewAgentRunner(new DelegationReviewAgentRunnerStore(db),
                scope.ServiceProvider.GetRequiredService<AgentTaskReviewGateway>(),
                Options.Create(new ReviewAgentSettings { TimeoutMinutes = 1 }), TimeProvider.System,
                NullLogger<DelegationReviewAgentRunner>.Instance);
            var error = await Should.ThrowAsync<ReviewAgentRunnerException>(() => runner.RunAsync(
                new ReviewAgentRequest(Guid.NewGuid(), 1, 1, "g", "pack", "hash", [], "repo", null,
                    new string('a', 40), 1, Handle: task.Id.ToString()), deadline.Token));
            if (!refuse) error.Message.ShouldContain("it was cancelled");
            return error.Message;
        }

        var cancel = CancelAsync();
        try
        {
            if (refuse)
                await cancel;
            else
            {
                // Start the clock only after PostgreSQL observes this transaction blocking the caller.
                await using var blocked = new NpgsqlCommand(
                    "SELECT EXISTS (SELECT FROM pg_locks WHERE NOT granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid)))",
                    (NpgsqlConnection)db.Database.GetDbConnection());
                while (!cancel.IsCompleted && await blocked.ExecuteScalarAsync(deadline.Token) is not true)
                    await Task.Delay(10, deadline.Token);
                await Task.WhenAny(cancel, Task.Delay(700, deadline.Token));
            }
        }
        finally
        {
            await claim.RollbackAsync();
        }
        var note = await cancel;
        if (refuse)
        {
            note.ShouldContain("being prepared");
            note.ShouldNotContain("it was cancelled");
        }
        (await db.AgentTasks.AsNoTracking().SingleAsync()).Status.ShouldBe(
            refuse ? AgentTaskStatus.Queued : AgentTaskStatus.Canceled);
        (await db.AgentTaskEvents.CountAsync(e => e.Type == AgentTaskEventType.Canceled)).ShouldBe(refuse ? 0 : 1);
    }

    [Test]
    [Arguments("closed")]
    [Arguments("archived")]
    [Arguments("post-close")]
    public async Task Claim_respects_the_closed_card_sweep_cutoff(string scenario)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var sink = new RemoteWorkspacePreparerFixture.RecordingLaunchSink();
        await using var provider = DispatchBaseGuardFixture.CreateProvider(schema.ConnectionString, Path.GetTempPath(),
            configure: services => services.AddSingleton<IAgentTaskLaunchSink>(sink));
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var card = await DispatchSiblingSeed.CardAsync(db);
        var task = await SeedAsync(db, card.Id);
        if (scenario == "archived")
            card.ArchivedAt = DateTime.UtcNow;
        else
        {
            card.Status = CardStatus.Done;
            card.CompletedAt = scenario == "post-close" ? task.CreatedAt.AddMinutes(-1) : DateTime.UtcNow;
        }
        await db.SaveChangesAsync();
        await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().DispatchOneAsync(task, default);
        var stored = await db.AgentTasks.AsNoTracking().SingleAsync();
        if (scenario == "post-close")
        {
            stored.Status.ShouldBe(AgentTaskStatus.Dispatched);
            sink.Specs.ShouldHaveSingleItem();
            return;
        }
        stored.Status.ShouldBe(AgentTaskStatus.Canceled);
        sink.Specs.ShouldBeEmpty();
        (await db.AgentSessions.AnyAsync()).ShouldBeFalse();
        var canceled = await db.AgentTaskEvents.SingleAsync(e => e.Type == AgentTaskEventType.Canceled);
        canceled.Detail.ShouldContain(card.Identifier);
        canceled.Detail.ShouldContain(scenario);
    }

    [Test]
    [Arguments("retry")]
    [Arguments("escalate-left-open")]
    [Arguments("reroute")]
    [Arguments("retry-before-close")]
    public async Task Claim_uses_the_current_queue_entry_on_a_closed_card(string action)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var sink = new RemoteWorkspacePreparerFixture.RecordingLaunchSink();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var provider = DispatchBaseGuardFixture.CreateProvider(schema.ConnectionString, Path.GetTempPath(),
            clock: clock, configure: services =>
            {
                services.AddSingleton<IAgentTaskLaunchSink>(sink);
                services.AddScoped<ICardTaskSettlementStore, CardTaskSettlementStore>();
                services.AddScoped<CardTaskSettlement>();
            });
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var card = await DispatchSiblingSeed.CardAsync(db);
        var task = await SeedAsync(db, card.Id);
        var service = scope.ServiceProvider.GetRequiredService<AgentTaskService>();
        var beforeClose = action == "retry-before-close";
        if (action == "escalate-left-open")
            task.Status = AgentTaskStatus.Working;
        else if (action != "reroute")
        {
            task.Status = AgentTaskStatus.Failed;
            task.CompletedAt = task.CreatedAt.AddMinutes(1);
        }
        await db.SaveChangesAsync();
        if (beforeClose) await service.RetryAsync(task.Id, default);
        card.Status = CardStatus.Done;
        clock.Advance(TimeSpan.FromMinutes(1));
        card.CompletedAt = clock.GetUtcNow().UtcDateTime;
        clock.Advance(TimeSpan.FromMinutes(1));
        await db.SaveChangesAsync();

        if (action == "escalate-left-open")
        {
            var result = await scope.ServiceProvider.GetRequiredService<CardTaskSettlement>().SettleClosedCardAsync(
                new CardClosure(card.Id, card.Identifier, card.BoardId, CardClosureKind.Closed, card.Status,
                    "done", card.CompletedAt.Value), default);
            result.LeftOpen.ShouldHaveSingleItem().Note.ShouldContain("it was not stopped");
            await service.EscalateAsync(task.Id, AgentModelLevel.High, default);
        }
        else if (action == "reroute")
            await service.RerouteAsync(task.Id, AgentKind.ClaudeCode, AgentModelLevel.High, default);
        else if (!beforeClose)
            await service.RetryAsync(task.Id, default);

        task.Status.ShouldBe(AgentTaskStatus.Queued);
        await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().DispatchOneAsync(task, default);
        (await db.AgentTasks.AsNoTracking().SingleAsync()).Status.ShouldBe(
            beforeClose ? AgentTaskStatus.Canceled : AgentTaskStatus.Dispatched);
        sink.Specs.Count.ShouldBe(beforeClose ? 0 : 1);
    }

    [Test]
    [Arguments("before-enqueue")]
    [Arguments("stopped")]
    [Arguments("starting")]
    public async Task A_pool_launch_cannot_resurrect_a_stopped_generation(string window)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var sink = new RemoteWorkspacePreparerFixture.RecordingLaunchSink();
        var boundary = new AfterCommit();
        var adapter = new FakeAgentProtocolAdapter();
        await using var provider = DispatchBaseGuardFixture.CreateProvider(schema.ConnectionString, Path.GetTempPath(),
            boundary: boundary, configure: services =>
            {
                services.AddSingleton<IAgentTaskLaunchSink>(sink);
                // CARD-2834 sends a first stop only to a runner that advertises sessionGenerationV1. In the
                // starting window the fake advertises it and refuses the generation kill.
                services.AddSingleton<ISessionRunnerClient>(window switch
                {
                    "stopped" => new FakeSessionRunnerClient(),
                    "starting" => new FakeSessionRunnerClient { StopOverride = (_, _) => throw new NotSupportedException() },
                    _ => new ScriptedSessionRunnerClient(),
                });
                services.AddScoped<IAgentSessionStore, AgentSessionStore>();
                services.AddScoped<AgentSessionService>();
                services.AddScoped<IDelegateSessionStopper>(sp => sp.GetRequiredService<AgentSessionService>());
                services.AddSingleton<IAgentProtocolAdapterFactory>(new AgentControlServiceFixture.QueueAdapterFactory([adapter]));
                services.AddSingleton<IWorkspaceHookRunner, WorkspaceHookRunner>();
                services.AddScoped<WorkspaceHookService>();
            });
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var task = await SeedAsync(db, null);
        await using var caller = provider.CreateAsyncScope();
        if (window == "before-enqueue")
            boundary.Cancel = async () =>
            {
                sink.Specs.ShouldBeEmpty();
                var result = await caller.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(task.Id, default);
                result.Status.ShouldBe(AgentTaskStatus.Canceled);
            };
        await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().DispatchOneAsync(task, default);
        var spec = sink.Specs.ShouldHaveSingleItem();
        var session = await db.AgentSessions.AsNoTracking().SingleAsync();
        var agent = await db.Agents.AsNoTracking().SingleAsync();
        agent.IsPoolDelegate.ShouldBeTrue();
        var stop = caller.ServiceProvider.GetRequiredService<AgentSessionService>();
        await using var launch = provider.CreateAsyncScope();
        Task LaunchAsync() => launch.ServiceProvider.GetRequiredService<AgentSessionService>().LaunchInteractiveAsync(
            session.Id, agent.Id, spec, null, false, null, default, acceptedGeneration: session.StartedAt);
        if (window == "starting")
        {
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            adapter.ThrowOnStartFactory = () => { entered.TrySetResult(); return null; };
            adapter.StartGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var pending = LaunchAsync();
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await Should.ThrowAsync<NotSupportedException>(() => stop.KillAsync(session.Id, default));
            }
            finally
            {
                adapter.StartGate.SetResult();
                await pending;
            }
            adapter.Started.ShouldBeTrue();
            adapter.KillGenerationCalls.ShouldBe([session.StartedAt]);
            adapter.Lifecycle.ShouldBe(["KillGeneration", "Dispose"]);
        }
        else
        {
            if (window == "stopped") await stop.KillAsync(session.Id, default);
            else
            {
                session.Status.ShouldBe(SessionStatus.Stopping);
                agent.Status.ShouldBe(AgentStatus.Idle);
                (await db.AgentTasks.AsNoTracking().SingleAsync()).Status.ShouldBe(AgentTaskStatus.Canceled);
                (await db.SessionQueuedMessages.AnyAsync()).ShouldBeFalse();
            }
            await LaunchAsync();
            adapter.Started.ShouldBeFalse();
        }
        if (window is "starting" or "stopped")
        {
            var runner = provider.GetRequiredService<ISessionRunnerClient>().ShouldBeOfType<FakeSessionRunnerClient>();
            runner.KillGenerationCalls.ShouldBe([(session.Id, session.StartedAt)]);
            runner.KillCalls.ShouldBe(0);
        }
        (await db.AgentSessions.AsNoTracking().SingleAsync()).Status.ShouldBe(
            window == "before-enqueue" ? SessionStatus.Stopping : SessionStatus.Stopped);
        (await db.WorkspaceUseReservations.AnyAsync(r => r.SessionId == session.Id && r.Active)).ShouldBeFalse();
    }

    private sealed class AfterCommit : LandDeliveryBoundary
    {
        public Func<Task>? Cancel { get; set; }
        public override Task ReachedAsync(string boundary, Guid taskId, Guid identity, CancellationToken ct) =>
            boundary == "dispatch-warning-claim-committed" && Cancel is not null ? Cancel() : Task.CompletedTask;
    }

    private static async Task<AgentTask> SeedAsync(AppDbContext db, Guid? cardId)
    {
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, Title = "Review", Goal = "Read the notes.", CardId = cardId,
            Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Review, AgentKind = AgentKind.ClaudeCode,
            ModelLevel = AgentModelLevel.Medium, Workspace = WorkspaceMode.Shared,
            WorkingDirectory = Path.GetTempPath(), Status = AgentTaskStatus.Queued, ReplyTo = AgentTaskReplyTo.None,
            CreatedAt = DateTime.UtcNow.AddMinutes(-5), ConcurrencyToken = Guid.NewGuid(),
        };
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }
}
