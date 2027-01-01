using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2932: GET /api/agents stays every agent, as scripts and docs/ops-http.md read it; ?hideStoppedWorkers=true, the form
/// the list pages poll, leaves out stopped task workers (stopped pool delegates) and nothing else.
/// </summary>
[NotInParallel]
[ClassDataSource<AntiphonWebAppFactory>(Shared = SharedType.PerTestSession)]
[Category("Integration")]
public class AgentListStoppedWorkersTests(AntiphonWebAppFactory factory)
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
    public async Task The_light_list_leaves_out_only_stopped_task_workers()
    {
        var stoppedWorker = await SeedAsync("task-stopped", pool: true, AgentStatus.Stopped);
        var runningWorker = await SeedAsync("task-running", pool: true, AgentStatus.Running);
        var failedWorker = await SeedAsync("task-failed", pool: true, AgentStatus.Failed);
        var stoppedAgent = await SeedAsync("user-stopped", pool: false, AgentStatus.Stopped);
        using var client = factory.CreateClient();

        var full = await IdsAsync(client, "/api/agents");
        full.ShouldContain(stoppedWorker);
        full.ShouldContain(runningWorker);
        full.ShouldContain(failedWorker);
        full.ShouldContain(stoppedAgent);

        var light = await IdsAsync(client, "/api/agents?hideStoppedWorkers=true");
        light.ShouldNotContain(stoppedWorker);
        light.ShouldContain(runningWorker);
        light.ShouldContain(failedWorker);
        light.ShouldContain(stoppedAgent);

        (await IdsAsync(client, "/api/agents?hideStoppedWorkers=false")).ShouldContain(stoppedWorker);
    }

    private static async Task<List<Guid>> IdsAsync(HttpClient client, string path) =>
        (await client.GetFromJsonAsync<JsonElement>(path)).EnumerateArray().Select(a => a.GetProperty("id").GetGuid()).ToList();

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
}
