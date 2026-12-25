using System.IO.Abstractions;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Nightly;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Api;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class DelegateWatchDeliveryTests
{
    [Test]
    public async Task Task_tokens_watch_only_their_own_children_by_full_or_short_id()
    {
        await using var rig = await C544DeliveryRig.CreateAsync(busy: true, postEvidenceSettleMs: 0);
        await using var db = rig.World.CreateContext();
        var secondSession = C544World.Session(Guid.NewGuid(), "second-watch-parent", rig.World.Clock.GetUtcNow().UtcDateTime);
        db.AgentSessions.Add(secondSession);
        await db.SaveChangesAsync();

        var first = await rig.RootOrchestratorAsync();
        var second = await rig.RootOrchestratorAsync(secondSession.Id);
        var (firstToken, firstHash) = AgentTaskService.NewToken();
        var (secondToken, secondHash) = AgentTaskService.NewToken();
        await db.AgentTasks.Where(t => t.Id == first.Id).ExecuteUpdateAsync(set => set.SetProperty(t => t.TokenHash, firstHash));
        await db.AgentTasks.Where(t => t.Id == second.Id).ExecuteUpdateAsync(set => set.SetProperty(t => t.TokenHash, secondHash));

        var firstChild = await rig.World.CreateTaskAsync(rig.World.FinalReview(),
            rig.World.Caller() with { Task = first, SessionId = first.AgentSessionId });
        var secondChild = await rig.World.CreateTaskAsync(rig.World.FinalReview(),
            rig.World.Caller() with { Task = second, SessionId = second.AgentSessionId });
        await using var app = await StartApiAsync(rig);
        using var http = app.GetTestClient();

        foreach (var (token, own, other) in new[] { (firstToken, firstChild.Id, secondChild.Id), (secondToken, secondChild.Id, firstChild.Id) })
        {
            foreach (var length in new[] { 8, 36 })
            {
                using var allowed = await WatchAsync(token, own.ToString("D")[..length]);
                allowed.StatusCode.ShouldBe(HttpStatusCode.OK);
                using var payload = JsonDocument.Parse(await allowed.Content.ReadAsStringAsync());
                payload.RootElement.GetProperty("summary").GetProperty("id").GetGuid().ShouldBe(own);

                using var refused = await WatchAsync(token, other.ToString("D")[..length]);
                refused.StatusCode.ShouldBe(HttpStatusCode.NotFound, "a task token cannot watch another parent's child");
            }
        }

        async Task<HttpResponseMessage> WatchAsync(string token, string taskId)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/agent-tasks/{taskId}/watch");
            request.Headers.Add("X-Antiphon-Task-Token", token);
            return await http.SendAsync(request);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Watch_admission_preserves_the_complete_report_until_the_parent_receives_it(bool recoverEnqueue)
    {
        await using var rig = await C544DeliveryRig.CreateAsync(busy: true, postEvidenceSettleMs: 0);
        if (recoverEnqueue)
            rig.Fault.Cut = "note-insert";
        var (taskId, report) = await rig.SettleReviewAsync(padding: 3);
        var note = (await rig.NotificationAsync(taskId)).ShouldNotBeNull();
        var snapshot = TaskCompletionNotification.TryReadSnapshot(note.CompletionSnapshotJson).ShouldNotBeNull();
        snapshot.RawBody.ShouldContain(report);

        if (recoverEnqueue)
        {
            rig.Fault.Throws.ShouldBe(1);
            (await rig.RowsAsync(taskId)).ShouldBeEmpty();
            await rig.RestartAsync();
            rig.World.Clock.Advance(TimeSpan.FromMinutes(10));
        }
        else
        {
            await rig.FlushAsync();
            (await rig.RowAsync(taskId)).Status.ShouldBe(QueuedMessageStatus.Pending);
        }
        rig.Caller.SubmittedBodies.ShouldBeEmpty();

        var (token, hash) = AgentTaskService.NewToken();
        await using var db = rig.World.CreateContext();
        var parent = rig.World.CallerSessionId;
        await db.AgentSessions.Where(s => s.Id == parent).ExecuteUpdateAsync(set => set.SetProperty(s => s.DelegationTokenHash, hash));
        await using var app = await StartApiAsync(rig);
        var watch = RunWatch(app, rig, token, taskId, Guid.NewGuid());

        var watched = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        watched.ReceivedReportCompletedAt.ShouldBeNull("watch must leave the parent receipt untouched");
        watched.LastPolledResultHash.ShouldBeNull("watch must not record the report digest as read");
        watch.Exit.ShouldBe(2, watch.Output + watch.Error);
        watch.Output.ShouldNotContain("FIRST ");
        var stillOwed = await CallerWakeStore.OwedReports(db, rig.World.Clock.GetUtcNow().UtcDateTime, parent)
            .AnyAsync(t => t.Id == taskId);
        stillOwed.ShouldBeTrue("caller-wake must still see a report owed to the parent");
        if (recoverEnqueue)
            await rig.ScanAsync();
        rig.Caller.SubmittedBodies.ShouldBeEmpty("recovery still observes the parent's busy turn");
        await rig.EndCallerTurnAsync();
        await rig.FlushAsync();
        await rig.ScanAsync();

        var delivered = (await rig.NotificationAsync(taskId)).ShouldNotBeNull();
        var prompt = (await rig.CallerPromptsAsync()).Single(p => p.Sequence == delivered.ConfirmingPromptSequence);
        prompt.Text.ShouldBe(snapshot.RawBody, "the confirmed UserPrompt must contain the entire producer note");
    }

    [Test]
    public async Task Watch_prints_the_reported_handoff_then_refuses_to_reuse_it_after_a_failed_retry()
    {
        await using var rig = await C544DeliveryRig.CreateAsync(busy: true, postEvidenceSettleMs: 0);
        var (taskId, _) = await rig.SettleReviewAsync();
        var (token, hash) = AgentTaskService.NewToken();
        var parent = rig.World.CallerSessionId;
        await using var db = rig.World.CreateContext();
        await db.AgentSessions.Where(s => s.Id == parent).ExecuteUpdateAsync(set => set.SetProperty(s => s.DelegationTokenHash, hash));
        await using var app = await StartApiAsync(rig);

        using var http = app.GetTestClient();
        using var denied = await http.GetAsync($"/api/agent-tasks/{taskId:D}/watch");
        denied.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var first = RunWatch(app, rig, token, taskId);
        first.Exit.ShouldBe(0, first.Output + first.Error);
        first.Output.ShouldContain("next=land report=marked");

        rig.World.Clock.Advance(TimeSpan.FromSeconds(1));
        await using (var scope = rig.World.Services.CreateAsyncScope())
        {
            var retry = await scope.ServiceProvider.GetRequiredService<AgentTaskService>().RetryAsync(taskId, default);
            retry.Attempt.ShouldBe(2);
            retry.Status.ShouldBe(AgentTaskStatus.Queued);
        }

        // An unscoped checkout has no sibling inspection to complete. The dispatcher reaches
        // repository admission and fails before launch because this directory has no Git metadata.
        var plain = Directory.CreateDirectory(Path.Combine(rig.World.CallerDirectory, "plain")).FullName;
        await db.AgentTasks.Where(t => t.Id == taskId).ExecuteUpdateAsync(set => set
            .SetProperty(t => t.CardId, (Guid?)null)
            .SetProperty(t => t.Workspace, WorkspaceMode.Worktree)
            .SetProperty(t => t.WorkingDirectory, plain)
            .SetProperty(t => t.RepoPath, plain));
        await using (var scope = rig.World.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(default);

        var failed = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        var dispatchEvents = await db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == taskId)
            .OrderBy(e => e.At).Select(e => e.Detail).ToListAsync();
        failed.Status.ShouldBe(AgentTaskStatus.Failed, string.Join("\n", dispatchEvents));
        failed.DispatchedAt.ShouldBeNull();
        failed.FailureReason.ShouldNotBeNull().ShouldStartWith("Dispatch failed before a session existed:");
        failed.NextStage.ShouldBe(PipelineHandoffKind.Land);
        failed.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked);
        var failure = await db.AgentTaskLandNotifications.SingleAsync(n => n.TaskId == taskId
            && n.Kind == LandNotificationKind.DeliveryFailure);
        failure.Body.ShouldNotContain("next=land");
        failure.Body.ShouldNotContain("report=marked");

        var second = RunWatch(app, rig, token, taskId);
        second.Exit.ShouldBe(0, second.Output + second.Error);
        second.Output.ShouldContain("Succeeded -> Failed");
        second.Output.ShouldContain("next=unknown");
        second.Output.ShouldNotContain("report=");
    }

    private static (int Exit, string Output, string Error) RunWatch(WebApplication app, C544DeliveryRig rig,
        string token, params Guid[] taskIds)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var host = NightlyHost.Production(output, error);
        var server = app.GetTestServer();
        var options = DelegateCliOptions.Parse(["watch", .. taskIds.Select(id => id.ToString("D")),
            "--state-file", Path.Combine(rig.World.CallerDirectory, "watch.json")], new DelegateCliEnvironment
        {
            Api = server.BaseAddress.ToString(), TaskToken = token, WorkingDirectory = rig.World.CallerDirectory,
        });
        using var handler = server.CreateHandler();
        var http = NightlyReport.HttpTransport(handler);
        var exit = DelegateCli.Run(options, host, new FileSystem(), http, http, null!);
        return (exit, output.ToString(), error.ToString());
    }

    internal static async Task<WebApplication> StartApiAsync(C544DeliveryRig rig, Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        foreach (var descriptor in rig.World.ServiceGraph)
            ((IServiceCollection)builder.Services).Add(descriptor);
        // Unused endpoints still need their service parameters identified by the mapper.
        foreach (var type in typeof(AgentTaskService).Assembly.GetTypes().Where(type =>
                     !type.IsGenericTypeDefinition && !type.IsAbstract && type.Namespace == typeof(AgentTaskService).Namespace))
            if (!builder.Services.Any(descriptor => descriptor.ServiceType == type))
                builder.Services.AddScoped(type, _ => throw new InvalidOperationException($"Unexpected endpoint service {type.Name}."));

        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Error);
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddSingleton<AgentTaskGetPollMetrics>();
        builder.Services.AddSingleton(Options.Create(new ReviewSettings()));
        builder.Services.AddSingleton<CodeHostRouter>();
        builder.Services.AddScoped<IReviewStore, ReviewStore>();
        builder.Services.AddScoped<ReviewReadScope>();
        builder.Services.AddScoped(_ => new ReviewViewer("delegate-watch-test", null, []));
        // Keep the endpoint's real service on this database without resolving optional
        // dispatch dependencies registered above solely for route metadata.
        builder.Services.AddScoped(sp => new AgentTaskService(
            new AgentTaskStore(sp.GetRequiredService<AppDbContext>()), sp.GetRequiredService<DelegationWorkspaceResolver>(),
            sp.GetRequiredService<IOptions<DelegationSettings>>(), sp.GetRequiredService<IEventBus>(),
            sp.GetRequiredService<IDelegateSessionStopper>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<AgentTaskService>>()));
        // POST /api/agent-tasks takes ICurrentUser. Route metadata is inferred for every mapped
        // endpoint, including ones these tests never call.
        builder.Services.AddScoped<ICurrentUser>(_ => new RegisteredCurrentUser());
        configure?.Invoke(builder.Services);
        var app = builder.Build();
        try
        {
            app.UseMiddleware<ExceptionMiddleware>();
            app.MapAgentTaskEndpoints();
            await app.StartAsync();
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private sealed class RegisteredCurrentUser : ICurrentUser
    {
        public Guid UserId => CurrentUserMiddleware.DefaultAdminId;
        public string UserName => CurrentUserMiddleware.DefaultAdminUserName;
        public string IpAddress => "127.0.0.1";
    }
}
