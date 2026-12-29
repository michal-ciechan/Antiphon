using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Application.AgentTaskReplyIntegrationTests;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class TaskCompletionRestartTests
{
    [Test]
    [Arguments(AgentTaskStatus.Blocked, false)]
    [Arguments(AgentTaskStatus.Blocked, true)]
    [Arguments(AgentTaskStatus.Failed, false)]
    [Arguments(AgentTaskStatus.Failed, true)]
    [Arguments(AgentTaskStatus.Succeeded, false)]
    [Arguments(AgentTaskStatus.Canceled, false)]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Hard_stop_after_commit_recovers_one_prompt(AgentTaskStatus status, bool profiled)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var connection = schema.ConnectionString;
        var request = await SeedAsync(connection, workspace.Path, status, profiled, mirror: status != AgentTaskStatus.Succeeded);
        var prepared = CrashWorkerProcess.Prepare(new(TaskCompletionCrashWorker.Marker,
            JsonSerializer.Serialize(request), TaskCompletionCrashWorker.Database, connection,
            "/*/*/TaskCompletionRestartTests/Ordinary_restart_keeps_one_prompt", request.Ready, status.ToString()));
        await using (var child = CrashWorkerProcess.Start(prepared))
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            var ready = await CrashWorkerProcess.ObserveAsync(child.Process, request.Ready, status.ToString(), guard.Token);
            ready.Outcome.ShouldBe("accepted", ready.ExitCode is null ? ready.Error : await child.Stderr);
            ready.Error.ShouldBeNull();
            await using var db = CreateContext(connection);
            (await db.AgentTasks.SingleAsync(t => t.Id == request.Id)).Status.ShouldBe(status);
            (await db.SessionQueuedMessages.AnyAsync(m => m.SourceTaskId == request.Id)).ShouldBeFalse();
            child.Process.Kill(entireProcessTree: false);
            await child.Process.WaitForExitAsync(guard.Token);
        }

        await AssertRecoveredAsync(request, connection);
    }

    [Test]
    [Arguments(AgentTaskStatus.Blocked)]
    [Arguments(AgentTaskStatus.Failed)]
    [Arguments(AgentTaskStatus.Succeeded)]
    [Arguments(AgentTaskStatus.Canceled)]
    public async Task Ordinary_restart_keeps_one_prompt(AgentTaskStatus status)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var request = await SeedAsync(schema.ConnectionString, workspace.Path, status, false);
        var counter = new FullCommandCounter();
        await TaskCompletionCrashWorker.SettleAsync(request, schema.ConnectionString, counter);
        Console.WriteLine($"CARD-2865 {status} statements={counter.Total}");
        await AssertRecoveredAsync(request, schema.ConnectionString);
    }

    [Test]
    public async Task Stopped_caller_keeps_the_obligation_without_a_submission()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        using var workspace = new TempWorkspace();
        var connection = schema.ConnectionString;
        var request = await SeedAsync(connection, workspace.Path, AgentTaskStatus.Blocked, false);
        await using var db = CreateContext(connection);
        await db.AgentSessions.Where(s => s.Id == request.Caller)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped));
        await TaskCompletionCrashWorker.SettleAsync(request, connection);
        await ScanAsync(connection);
        var note = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == request.Id);
        note.State.ShouldBe(LandNotificationState.DestinationUnavailable);
        note.LastErrorCode.ShouldBe("destination_stopped");
        note.ConfirmedAt.ShouldBeNull();
        (await db.SessionQueuedMessages.AnyAsync(m => m.SourceTaskId == request.Id)).ShouldBeFalse();
    }

    private static async Task<TaskCompletionCrashWorker.Request> SeedAsync(
        string connection, string cwd, AgentTaskStatus status, bool profiled, bool mirror = false)
    {
        var caller = await SeedSessionAsync(cwd, connection);
        var (task, session) = await SeedDispatchedTaskAsync(cwd, caller, t =>
        {
            if (mirror)
            {
                t.Workspace = WorkspaceMode.Worktree;
                t.RunnerId = "fixture";
                t.RemoteWorktreePath = cwd;
            }
            if (!profiled) return;
            t.VerificationProfileVersion = 1;
            t.VerificationRound = VerificationRound.Final;
        }, connection);
        await EntryAsync(caller, TranscriptKinds.UserPrompt, "Start the delegate.", connection);
        await EntryAsync(caller, TranscriptKinds.TurnEnd, null, connection);
        var report = $"Outcome for {task.Id:D}";
        if (status != AgentTaskStatus.Canceled)
        {
            var verdict = status == AgentTaskStatus.Succeeded ? "done" : status.ToString().ToLowerInvariant();
            await EntryAsync(session, TranscriptKinds.UserPrompt, DelegationReportFormatter.TaskMarker(task.Id), connection);
            await EntryAsync(session, TranscriptKinds.AssistantText,
                report + "\n" + DelegationReportFormatter.ReportToken(task.Id, verdict), connection);
            await EntryAsync(session, TranscriptKinds.TurnEnd, null, connection);
        }
        return new(task.Id, session, caller, status, report, Path.Combine(cwd, "committed"));
    }

    private static Task EntryAsync(Guid session, string kind, string? text, string connection) =>
        BridgeQueueHarness.InsertEntryAsync(session, kind, text, stopReason: kind == TranscriptKinds.TurnEnd ? "end_turn" : null,
            timestamp: DateTime.UtcNow, connectionString: connection);

    private static async Task AssertRecoveredAsync(TaskCompletionCrashWorker.Request request, string connection)
    {
        await using var db = CreateContext(connection);
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == request.Id);
        task.Status.ShouldBe(request.Status);
        var committed = (await db.AgentTaskLandNotifications.AsNoTracking()
            .Where(n => n.TaskId == request.Id).ToListAsync()).ShouldHaveSingleItem("the end must commit its own caller note");
        var source = await db.AgentTaskEvents.SingleAsync(e => e.Id == committed.SourceEventId);
        source.AgentTaskId.ShouldBe(task.Id);
        source.Type.ShouldBe(request.Status switch
        {
            AgentTaskStatus.Canceled => AgentTaskEventType.Canceled,
            AgentTaskStatus.Blocked => AgentTaskEventType.Blocked,
            AgentTaskStatus.Failed => AgentTaskEventType.Failed,
            _ => AgentTaskEventType.Completed,
        });
        source.At.ShouldBe(task.CompletedAt.ShouldNotBeNull());
        committed.Body.ShouldContain(request.Report);
        if (task.RunnerId is not null)
        {
            // A dead producer cannot finish inspection. The backstop becomes eligible on its saved deadline.
            committed.NextAttemptAt.ShouldBeGreaterThan(committed.CreatedAt);
            await ScanAsync(connection, clock: new FakeTimeProvider(new DateTimeOffset(committed.NextAttemptAt)));
        }
        else await ScanAsync(connection);
        (await db.SessionQueuedMessages.CountAsync(m => m.SourceLandNotificationId == committed.Id)).ShouldBe(1);
        await ScanAsync(connection, request.Caller);
        var unmarked = await db.AgentTaskLandNotifications.AsNoTracking().SingleAsync(n => n.Id == committed.Id);
        unmarked.ConfirmedAt.ShouldBeNull();
        unmarked.CompletionDeliveryJson.ShouldNotBeNull();
        var prompt = await db.TranscriptEntries.SingleAsync(e => e.AgentSessionId == request.Caller
            && e.Kind == TranscriptKinds.UserPrompt && e.Text!.Contains(request.Report));

        // Lost acknowledgement. Fresh hosts must use the saved wire text and caller transcript.
        await ScanAsync(connection, request.Caller);
        var confirmed = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == request.Id);
        confirmed.State.ShouldBe(LandNotificationState.Confirmed);
        confirmed.ConfirmingPromptSequence.ShouldBe(prompt.Sequence);
        var queued = await db.SessionQueuedMessages.SingleAsync(m => m.SourceTaskId == request.Id);
        queued.SourceLandNotificationId.ShouldBe(confirmed.Id);
        queued.DeliveryAttempts.ShouldBe(1);
        prompt.Text.ShouldBe(queued.Body);
        (await db.TranscriptEntries.CountAsync(e => e.AgentSessionId == request.Caller
            && e.Kind == TranscriptKinds.UserPrompt && e.Text!.Contains(request.Report))).ShouldBe(1);
    }

    internal static async Task ScanAsync(string connection, Guid? flush = null, TimeProvider? clock = null)
    {
        using var host = TaskCompletionCrashWorker.BuildHost(connection, clock: clock);
        await host.StartAsync();
        if (flush is Guid caller)
        {
            var adapter = new FakeAgentProtocolAdapter
            {
                OnSubmitted = async body =>
                {
                    await EntryAsync(caller, TranscriptKinds.UserPrompt, body, connection);
                    await EntryAsync(caller, TranscriptKinds.TurnEnd, null, connection);
                },
            };
            await adapter.EnableClaudeDialogObservationAsync(connection, caller);
            host.Services.GetRequiredService<AgentSessionRuntime>().Register(caller, adapter);
        }
        using var scanner = new AgentTaskLandNotificationHostedService(
            host.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<AgentTaskLandNotificationHostedService>.Instance);
        await scanner.ScanLandNotificationsOnceAsync(default);
        if (flush is Guid id)
            await host.Services.GetRequiredService<SessionMessageQueueService>().FlushSessionAsync(id, default);
        await host.StopAsync();
    }
}

// Same isolated server graph on both sides of a real process death. The parent owns PostgreSQL.
internal static class TaskCompletionCrashWorker
{
    internal const string Marker = "ANTIPHON_C2865_CRASH_WORKER";
    internal const string Database = "ANTIPHON_C2865_TEST_CONNECTION";
    internal sealed record Request(Guid Id, Guid Session, Guid Caller, AgentTaskStatus Status, string Report, string Ready);

    internal static Task RunAsync(string payload)
    {
        var request = JsonSerializer.Deserialize<Request>(payload)!;
        var root = Directory.GetParent(request.Ready)!;
        if (root.Parent?.FullName != Path.TrimEndingDirectorySeparator(Path.GetTempPath())
            || !root.Name.StartsWith("antiphon-reply-test", StringComparison.Ordinal)
            || Path.GetFileName(request.Ready) != "committed")
            throw new InvalidOperationException("Unowned settlement marker.");
        return SettleAsync(request, Environment.GetEnvironmentVariable(Database)!, new Cut(request));
    }

    private sealed class Cut(Request request) : SaveChangesInterceptor
    {
        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<AgentTask>()
                .Any(t => t.Entity.Id == request.Id && t.Entity.Status == request.Status))
            {
                await File.WriteAllTextAsync(request.Ready, JsonSerializer.Serialize(
                    new { cut = request.Status.ToString(), worker = Environment.ProcessId }), cancellationToken);
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            return result;
        }
    }

    internal static async Task SettleAsync(Request request, string connection, IInterceptor? observer = null)
    {
        using var host = BuildHost(connection, observer);
        await host.StartAsync();
        await using var scope = host.Services.CreateAsyncScope();
        if (request.Status == AgentTaskStatus.Canceled)
            await scope.ServiceProvider.GetRequiredService<AgentTaskService>().CancelAsync(request.Id, default, request.Report);
        else
            await scope.ServiceProvider.GetRequiredService<AgentTaskReplyService>().OnTurnEndAsync(request.Session, default);
        await host.StopAsync();
    }

    internal static IHost BuildHost(string connection, IInterceptor? observer = null, TimeProvider? clock = null) =>
        new HostBuilder().ConfigureServices(services =>
        {
            services.AddDbContext<AppDbContext>(o =>
            {
                o.UseNpgsql(connection);
                if (observer != null) o.AddInterceptors(observer);
            });
            services.AddSingleton(clock ?? TimeProvider.System);
            services.AddSingleton<IEventBus, MockEventBus>();
            services.AddSingleton(Options.Create(new DelegationSettings { CommitOnSettle = false, OutputDistillerEnabled = false }));
            services.AddSingleton(Options.Create(new AgentSessionSettings()));
            services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
            services.AddSingleton(Options.Create(new SupervisionSettings()));
            services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
            services.AddSingleton<DelegationWorkspaceResolver>();
            services.AddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
            services.AddSingleton<AgentSessionRuntime>();
            services.AddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
            services.AddSingleton<SessionMessageQueueService>();
            services.AddScoped<IAgentTaskStore, AgentTaskStore>();
            services.AddScoped<AgentTaskService>();
            services.AddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
            services.AddSingleton<AgentTaskReplyService>();
            services.AddGitWorkspaceService();
        }).Build();
}
