using System.Diagnostics;
using System.Net.Http.Json;
using Antiphon.Server.Infrastructure.Security;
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
/// CARD-2932: GET /api/agents includes every unarchived agent; ?hideStoppedWorkers=true, the form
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
    public async Task The_default_list_is_every_unarchived_agent_and_the_same_as_an_explicit_false()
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

    [Test]
    public async Task Archived_workers_keep_detail_and_obey_both_list_filters()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var old = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 3148; i++)
        {
            var id = Guid.NewGuid();
            _agents.Add(id);
            db.Agents.Add(new Agent
            {
                Id = id, Name = $"worker-{i:D4}", Slug = $"worker-{id:N}", Kind = AgentKind.ClaudeCode,
                WorkingDirectory = Path.GetTempPath(), IsPoolDelegate = i < 3115, Status = AgentStatus.Stopped,
                CreatedAt = old, UpdatedAt = old, WorkerArchiveMarkedAt = i < 3115 ? old : null,
                WorkerArchivedAt = i < 3114 ? old.AddDays(7) : null,
            });
        }
        await db.SaveChangesAsync();
        using var client = factory.CreateClient();
        var ids = _agents.ToHashSet();
        async Task<List<JsonElement>> Measure(string query)
        {
            factory.Counter.Reset();
            var start = Stopwatch.GetTimestamp();
            var bytes = await client.GetByteArrayAsync("/api/agents" + query);
            var sql = factory.Counter.Total;
            Console.WriteLine($"LIST {query} bytes={bytes.Length} sql={sql} httpMs={Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1}");
            sql.ShouldBeGreaterThan(0);
            return JsonSerializer.Deserialize<JsonElement[]>(bytes)!.Where(a => ids.Contains(a.GetProperty("id").GetGuid())).ToList();
        }
        var visible = await Measure("");
        visible.Count.ShouldBe(34);
        visible.First().GetProperty("id").GetGuid().ShouldBe(_agents[3114]);
        var all = await Measure("?includeArchived=true");
        all.Select(a => a.GetProperty("id").GetGuid()).ShouldBe(_agents);
        all.First().GetProperty("workerArchivedAt").GetDateTime().ShouldBe(old.AddDays(7));
        (await Measure("?includeArchived=true&hideStoppedWorkers=true")).Select(a => a.GetProperty("id").GetGuid())
            .ShouldBe(_agents.Skip(3115));
        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/agents/{_agents[0]}");
        detail.GetProperty("id").GetGuid().ShouldBe(_agents[0]);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Only_an_operator_can_preview_or_restore_once_without_starting(bool archived)
    {
        var id = await SeedAsync("restore", true, AgentStatus.Stopped);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var old = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await db.Agents.Where(a => a.Id == id).ExecuteUpdateAsync(u => u.SetProperty(a => a.WorkerArchiveMarkedAt, old)
            .SetProperty(a => a.WorkerArchivedAt, archived ? old : (DateTime?)null).SetProperty(a => a.UpdatedAt, old));
        Task<Agent> Read() => db.Agents.AsNoTracking().SingleAsync(a => a.Id == id);
        using var client = factory.CreateClient();
        var route = $"/api/operator/worker-archive/{id}/restore";
        var apply = route + "?execute=true";
        (await client.PostAsync(route, null)).StatusCode.ShouldBe(System.Net.HttpStatusCode.Forbidden);
        (await client.PostAsync(apply, null)).StatusCode.ShouldBe(System.Net.HttpStatusCode.Forbidden);
        client.DefaultRequestHeaders.Add(OperatorTokenFile.Header, OperatorTokenFile.ReadOrCreate(factory.OperatorTokenPath));
        (await client.PostAsync(route, null)).EnsureSuccessStatusCode();
        var preview = await Read();
        preview.WorkerArchiveMarkedAt.ShouldBe(old);
        preview.WorkerArchivedAt.ShouldBe(archived ? old : null);
        preview.UpdatedAt.ShouldBe(old);
        (await client.PostAsync(apply, null)).EnsureSuccessStatusCode();
        var restored = await Read();
        restored.WorkerArchiveMarkedAt.ShouldBeNull();
        restored.WorkerArchivedAt.ShouldBeNull();
        restored.UpdatedAt.ShouldBeGreaterThan(old);
        restored.Status.ShouldBe(AgentStatus.Stopped);
        restored.PersistentSessionId.ShouldBeNull();
        (await client.PostAsync(apply, null)).EnsureSuccessStatusCode();
        (await Read()).UpdatedAt.ShouldBe(restored.UpdatedAt);
        Ids(await RowsAsync(client, "/api/agents")).ShouldContain(id);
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
        public FullCommandCounter Counter { get; } = new();

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.ConfigureDbContext<AppDbContext>(options => options.AddInterceptors(Counter));
            foreach (var hosted in services.Where(service => service.ServiceType == typeof(IHostedService)
                && (service.ImplementationType == typeof(AgentTaskDispatcherHostedService)
                    || service.ImplementationType == typeof(SessionReconciliationHostedService)
                    || service.ImplementationType == typeof(SessionHealthHostedService))).ToArray())
                services.Remove(hosted);
        }
    }
}
