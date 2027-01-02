using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Orchestration;
using Antiphon.Server.Infrastructure.Supervision;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2932: GET /api/agents stays every agent, as scripts and docs/ops-http.md read it; ?hideStoppedWorkers=true, the form
/// the list pages poll, leaves out stopped task workers (stopped pool delegates) and nothing else. The host runs without the
/// task dispatcher and the session sweeps: the dispatcher releases idle pool delegates, which would change the seeded rows
/// between the reads.
/// </summary>
[NotInParallel]
[ClassDataSource<AgentListStoppedWorkersTests.Factory>(Shared = SharedType.PerClass)]
[Category("Integration")]
public class AgentListStoppedWorkersTests(AgentListStoppedWorkersTests.Factory factory)
{
    private readonly List<Guid> _agents = [];

    [Before(Test)]
    public Task ResetAsync() => factory.ResetAsync();

    [After(Test)]
    public async Task CleanupAsync()
    {
        if (_agents.Count == 0) return;
        using var scope = factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Agents.Where(a => _agents.Contains(a.Id)).ExecuteDeleteAsync();
        _agents.Clear();
    }

    [Test]
    public async Task The_default_list_is_every_agent_and_the_same_as_an_explicit_false()
    {
        var stoppedWorker = await SeedAsync("task-stopped", pool: true, AgentStatus.Stopped);
        var runningWorker = await SeedAsync("task-running", pool: true, AgentStatus.Running);
        var stoppedAgent = await SeedAsync("user-stopped", pool: false, AgentStatus.Stopped);
        using var client = factory.CreateClient();

        var full = await RowsAsync(client, "/api/agents");
        var explicitFalse = await RowsAsync(client, "/api/agents?hideStoppedWorkers=false");

        Ids(full).ShouldBe([stoppedWorker, runningWorker, stoppedAgent], ignoreOrder: true);
        explicitFalse.ShouldBe(full);
        Ids(full).ShouldBe(Ids(full).OrderBy(id => NameOf(full, id), StringComparer.Ordinal).ToList());
        Row(full, stoppedWorker).GetProperty("name").GetString().ShouldStartWith("task-stopped-");
        Row(full, stoppedWorker).GetProperty("status").ToString().ShouldBe(Row(full, stoppedAgent).GetProperty("status").ToString());
    }

    [Test]
    public async Task The_light_list_leaves_out_only_stopped_task_workers_and_keeps_order_and_fields()
    {
        var stoppedWorker = await SeedAsync("task-stopped", pool: true, AgentStatus.Stopped);
        var runningWorker = await SeedAsync("task-running", pool: true, AgentStatus.Running);
        var failedWorker = await SeedAsync("task-failed", pool: true, AgentStatus.Failed);
        var stoppedAgent = await SeedAsync("user-stopped", pool: false, AgentStatus.Stopped);
        using var client = factory.CreateClient();

        var full = await RowsAsync(client, "/api/agents");
        var light = await RowsAsync(client, "/api/agents?hideStoppedWorkers=true");

        Ids(full).ShouldBe([stoppedWorker, runningWorker, failedWorker, stoppedAgent], ignoreOrder: true);
        Ids(light).ShouldBe([runningWorker, failedWorker, stoppedAgent], ignoreOrder: true);
        light.ShouldBe(full.Where(row => row.Id != stoppedWorker).ToList());
    }

    private static List<Guid> Ids(List<AgentRow> rows) => [.. rows.Select(row => row.Id)];

    private static JsonElement Row(List<AgentRow> rows, Guid id) => JsonDocument.Parse(rows.Single(row => row.Id == id).Json).RootElement;

    private static string NameOf(List<AgentRow> rows, Guid id) => Row(rows, id).GetProperty("name").GetString()!;

    /// <summary>Each seeded row as its id and its whole JSON text, in the order the API sent them.</summary>
    private async Task<List<AgentRow>> RowsAsync(HttpClient client, string path) =>
        [.. (await client.GetFromJsonAsync<JsonElement>(path)).EnumerateArray()
            .Select(a => new AgentRow(a.GetProperty("id").GetGuid(), a.GetRawText()))
            .Where(row => _agents.Contains(row.Id))];

    private async Task<Guid> SeedAsync(string prefix, bool pool, AgentStatus status)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var id = Guid.NewGuid();
        db.Agents.Add(new Agent
        {
            Id = id, Name = $"{prefix}-{id:N}", Slug = $"{prefix}-{id:N}", Kind = AgentKind.ClaudeCode,
            WorkingDirectory = Path.GetTempPath(), IsPoolDelegate = pool, Status = status, CreatedAt = now, UpdatedAt = now
        });
        await db.SaveChangesAsync();
        _agents.Add(id);
        return id;
    }

    public sealed record AgentRow(Guid Id, string Json);

    /// <summary>The web host without the task dispatcher and the session sweeps, as AgentTaskAssignmentEndpointTests runs it.</summary>
    public sealed class Factory : AntiphonWebAppFactory
    {
        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            foreach (var hosted in services.Where(service => service.ServiceType == typeof(IHostedService)
                && (service.ImplementationType == typeof(AgentTaskDispatcherHostedService)
                    || service.ImplementationType == typeof(SessionReconciliationHostedService)
                    || service.ImplementationType == typeof(SessionHealthHostedService))).ToArray())
                services.Remove(hosted);
        }
    }
}
