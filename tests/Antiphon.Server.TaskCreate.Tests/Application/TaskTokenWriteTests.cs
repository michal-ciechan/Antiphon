using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[ClassDataSource<TaskTokenWriteTests.Factory>(Shared = SharedType.PerClass)]
public sealed class TaskTokenWriteTests(TaskTokenWriteTests.Factory factory)
{
    [Test]
    [Arguments(AgentTaskStatus.Succeeded)]
    [Arguments(AgentTaskStatus.Failed)]
    [Arguments(AgentTaskStatus.Canceled)]
    public async Task Settled_callers_cannot_mark_a_report_read(AgentTaskStatus status)
    {
        var (caller, token) = await SeedAsync(status);
        using var client = Client(token);
        using var response = await client.PostAsync($"/api/agent-tasks/{caller.Id}/read", null);
        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.AgentTasks.SingleAsync(t => t.Id == caller.Id)).ReadAt.ShouldBeNull();
    }

    [Test]
    [Arguments("POST", "/api/agent-tasks/")]
    [Arguments("POST", "/api/agent-tasks/{id}/reply")]
    [Arguments("POST", "/api/agent-tasks/{id}/land/v2")]
    [Arguments("PUT", "/api/settings/templates/{id}")]
    [Arguments("DELETE", "/api/settings/templates/{id}")]
    [Arguments("PATCH", "/api/agents/{id}")]
    public async Task Refusal_precedes_body_binding_and_target_checks(string method, string path)
    {
        var (_, token) = await SeedAsync(AgentTaskStatus.Succeeded);
        using var client = Client(token);
        using var request = new HttpRequestMessage(new HttpMethod(method), path.Replace("{id}", Guid.NewGuid().ToString()));
        using var response = await client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().ShouldBe("task_ended");
    }

    [Test]
    [Arguments(AgentTaskStatus.Queued)]
    [Arguments(AgentTaskStatus.Dispatched)]
    [Arguments(AgentTaskStatus.Working)]
    [Arguments(AgentTaskStatus.Blocked)]
    public async Task Open_parent_can_still_receive_and_acknowledge_a_finished_childs_report(AgentTaskStatus status)
    {
        var (parent, token) = await SeedAsync(status);
        var (child, _) = await SeedAsync(AgentTaskStatus.Succeeded, parent);
        using var client = Client(token);
        using var poll = await client.GetAsync($"/api/agent-tasks/{child.Id}");
        poll.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var response = await client.PostAsync($"/api/agent-tasks/{child.Id}/read", null);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.AgentTasks.SingleAsync(t => t.Id == child.Id);
        stored.ReceivedReportSessionId.ShouldBe(parent.AgentSessionId);
        stored.ReadAt.ShouldNotBeNull();
    }

    [Test]
    public async Task An_ended_callers_status_poll_can_read_but_does_not_receipt_a_childs_report()
    {
        var (parent, token) = await SeedAsync(AgentTaskStatus.Failed);
        var (child, _) = await SeedAsync(AgentTaskStatus.Succeeded, parent);
        using var client = Client(token);
        using var poll = await client.GetAsync($"/api/agent-tasks/{child.Id}");
        poll.StatusCode.ShouldBe(HttpStatusCode.OK);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        (await db.AgentTasks.SingleAsync(t => t.Id == child.Id)).ReceivedReportSessionId.ShouldBeNull();
    }

    [Test]
    public async Task Manual_session_and_capability_callers_keep_their_existing_write_path()
    {
        var (session, sessionHash) = AgentTaskService.NewToken();
        var (capability, capabilityHash) = AgentTaskService.NewToken();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.AgentSessions.Add(new AgentSession
        {
            Id = Guid.NewGuid(), Status = SessionStatus.Running, DelegationTokenHash = sessionHash,
            DefinitionName = "test-raw", Cwd = Path.GetTempPath(), StartedAt = DateTime.UtcNow,
        });
        db.DelegationCapabilities.Add(new DelegationCapability
        {
            Id = Guid.NewGuid(), Name = "reports", TokenHash = capabilityHash,
            RootsJson = JsonSerializer.Serialize(new[] { Path.GetTempPath() }), CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        foreach (var token in new[] { null, session, capability })
        {
            var (child, _) = await SeedAsync(AgentTaskStatus.Succeeded);
            using var client = token is null ? factory.CreateClient() : Client(token);
            using var response = await client.PostAsync($"/api/agent-tasks/{child.Id}/read", null);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    [Test]
    public async Task Retry_replaces_the_credential_and_a_continued_assignment_can_reuse_it()
    {
        var (task, previous) = await SeedAsync(AgentTaskStatus.Failed);
        var (current, hash) = AgentTaskService.NewToken();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var retry = await db.AgentTasks.SingleAsync(t => t.Id == task.Id);
        retry.Status = AgentTaskStatus.Working;
        retry.TokenHash = hash;
        retry.Attempt++;
        await db.SaveChangesAsync();
        using var retired = Client(previous);
        using var active = Client(current);
        var path = $"/api/agent-tasks/{task.Id}/read";
        using var oldResponse = await retired.PostAsync(path, null);
        oldResponse.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        using var newResponse = await active.PostAsync(path, null);
        newResponse.StatusCode.ShouldBe(HttpStatusCode.OK);

        var (followUp, _) = await SeedAsync(AgentTaskStatus.Dispatched);
        retry.Status = AgentTaskStatus.Succeeded;
        retry.TokenHash = null;
        await db.SaveChangesAsync();
        (await db.AgentTasks.SingleAsync(t => t.Id == followUp.Id)).TokenHash = hash;
        await db.SaveChangesAsync();
        using var continued = await active.PostAsync($"/api/agent-tasks/{followUp.Id}/read", null);
        continued.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private HttpClient Client(string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add(AgentTaskEndpoints.TokenHeader, token);
        return client;
    }

    private async Task<(AgentTask Task, string Token)> SeedAsync(AgentTaskStatus status, AgentTask? parent = null)
    {
        var (token, hash) = AgentTaskService.NewToken();
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id, RootTaskId = parent?.Id ?? id, AgentSessionId = Guid.NewGuid(),
            ParentTaskId = parent?.Id, ParentSessionId = parent?.AgentSessionId,
            Kind = parent is null ? AgentTaskKind.Orchestrator : AgentTaskKind.Worker,
            Status = status, TokenHash = hash, CreatedAt = DateTime.UtcNow, WorkingDirectory = Path.GetTempPath(),
            Title = "report", Goal = "report", Result = parent is null ? null : "done",
            CompletedAt = parent is null ? null : DateTime.UtcNow,
        };
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return (task, token);
    }

    public sealed class Factory : AntiphonWebAppFactory
    {
        protected override void ApplyTestOverrides(IServiceCollection services) => services.RemoveAll<IHostedService>();
    }
}
