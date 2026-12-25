using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.Server.Infrastructure.Supervision;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ClassDataSource<AgentTaskAssignmentEndpointTests.Factory>(Shared = SharedType.PerClass)]
public sealed class AgentTaskAssignmentEndpointTests(AgentTaskAssignmentEndpointTests.Factory factory)
{
    internal const string Route = "/api/agent-tasks/current-assignment";

    [Test]
    public async Task Task_credential_returns_its_current_attempt_and_state()
    {
        var seeded = await SeedTaskAsync(AgentTaskStatus.Working);
        using var response = await ReadAsync(seeded.Token);
        await AssertAssignmentAsync(response, seeded.TaskId, 2, "Working");
    }

    [Test]
    public async Task Session_credential_returns_assignment_not_applicable()
    {
        var (token, hash) = AgentTaskService.NewToken();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.AgentSessions.Add(Session(hash));
        await db.SaveChangesAsync();

        using var response = await ReadAsync(token);
        await AssertAssignmentAsync(response, null, null, "not-applicable");
    }

    [Test]
    public async Task Settled_task_credential_reports_ended_without_an_assignment()
    {
        var seeded = await SeedTaskAsync(AgentTaskStatus.Succeeded);
        using var response = await ReadAsync(seeded.Token);
        await AssertAssignmentAsync(response, null, null, "ended");
    }

    [Test]
    public async Task Forged_task_credential_is_refused()
    {
        using var response = await ReadAsync(AgentTaskService.NewToken().Token);
        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Test]
    public async Task Missing_task_credential_is_refused()
    {
        using var response = await ReadAsync(null);
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task Another_tasks_credential_cannot_select_the_target_assignment()
    {
        var target = await SeedTaskAsync(AgentTaskStatus.Working);
        var own = await SeedTaskAsync(AgentTaskStatus.Dispatched);
        using var response = await ReadAsync(own.Token, $"?taskId={target.TaskId:D}&sessionId={target.SessionId:D}&runnerId=foreign");
        await AssertAssignmentAsync(response, own.TaskId, 2, "Dispatched");
    }

    private async Task<HttpResponseMessage> ReadAsync(string? token, string query = "")
    {
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, Route + query);
        if (token is not null)
            request.Headers.Add(AgentTaskEndpoints.TokenHeader, token);
        return await client.SendAsync(request);
    }

    private static async Task AssertAssignmentAsync(HttpResponseMessage response, Guid? taskId, int? attempt, string state)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.CacheControl.ShouldNotBeNull().NoStore.ShouldBeTrue();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.EnumerateObject().Select(property => property.Name).Order().ShouldBe(new[] { "attempt", "state", "taskId" });
        body.GetProperty("taskId").Deserialize<Guid?>().ShouldBe(taskId);
        body.GetProperty("attempt").Deserialize<int?>().ShouldBe(attempt);
        body.GetProperty("state").GetString().ShouldBe(state);
    }

    private async Task<(Guid TaskId, Guid SessionId, string Token)> SeedTaskAsync(AgentTaskStatus status)
    {
        var (token, hash) = AgentTaskService.NewToken();
        var id = Guid.NewGuid();
        var session = Session();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.AgentSessions.Add(session);
        db.AgentTasks.Add(new AgentTask
        {
            Id = id,
            RootTaskId = id,
            Title = "checkpoint assignment",
            Goal = "checkpoint assignment",
            AgentSessionId = session.Id,
            Status = status,
            Attempt = 2,
            TokenHash = hash,
            CreatedAt = DateTime.UtcNow,
            DispatchedAt = DateTime.UtcNow,
            WorkingDirectory = session.Cwd,
        });
        await db.SaveChangesAsync();
        return (id, session.Id, token);
    }

    private static AgentSession Session(string? tokenHash = null) => new()
    {
        Id = Guid.NewGuid(),
        DefinitionName = "test-raw",
        Status = SessionStatus.Running,
        Cwd = Path.GetTempPath(),
        Cols = 120,
        Rows = 30,
        CreatedAt = DateTime.UtcNow,
        StartedAt = DateTime.UtcNow,
        LastSeenAt = DateTime.UtcNow,
        DelegationTokenHash = tokenHash,
    };

    public sealed class Factory : AntiphonWebAppFactory
    {
        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            foreach (var hosted in services.Where(service => service.ServiceType == typeof(IHostedService)
                && (service.ImplementationType == typeof(AgentTaskDispatcherHostedService)
                    || service.ImplementationType == typeof(SessionReconciliationHostedService)
                    || service.ImplementationType == typeof(SessionHealthHostedService))).ToArray())
                services.Remove(hosted);

            services.PostConfigure<ReviewExecutorSettings>(settings => settings.Enabled = false);
            services.PostConfigure<ReviewSettings>(settings =>
            {
                settings.Auth.Mode = ReviewAuthModes.GitHub;
                settings.Auth.ClientId = "assignment-test";
                settings.Auth.ClientSecret = "fixture-only";
                settings.Auth.KeyRingPath = Path.GetDirectoryName(OperatorTokenPath)!;
            });
        }
    }
}
