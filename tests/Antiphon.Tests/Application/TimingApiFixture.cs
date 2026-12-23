using System.Net;
using System.Text;
using System.Text.Json;
using Antiphon.Nightly;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Antiphon.Tests.Application;

// One in-process server per test session. The two consumers share a non-parallel group.
// Every method owns its own schema, credential files and clock.
public sealed class TimingApiFixture : IAsyncDisposable
{
    private readonly Lazy<Task<WebApplication>> _host;
    private TimingWorld _current = null!;
    public TimingApiFixture() => _host = new(StartAsync);

    private async Task<WebApplication> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseTestServer();
        builder.Services.AddScoped<TimeProvider>(_ => _current.Clock);
        builder.Services.AddScoped(_ => _current.Store);
        builder.Services.AddScoped(_ => Options.Create(new PhoneHomeRunnerSettings { OperatorTokenPath = _current.Credential }));
        builder.Services.AddScoped(_ => Options.Create(new CheckpointReceiptSettings { StorageRoot = _current.ImportRoot ?? _current.Root }));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            try { await next(context); }
            catch (HttpException ex)
            {
                context.Response.StatusCode = ex.StatusCode;
                await context.Response.WriteAsJsonAsync(new { ex.Code });
            }
        });
        app.MapTaskTimingEndpoints();
        await app.StartAsync();
        return app;
    }

    internal async Task<TimingWorld> WorldAsync()
    {
        var app = await _host.Value;
        var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        return _current = new TimingWorld(schema, app.GetTestServer());
    }

    public async ValueTask DisposeAsync()
    {
        if (_host.IsValueCreated) await (await _host.Value).DisposeAsync();
    }
}

internal sealed class TimingWorld(IsolatedTestSchema schema, TestServer server) : IAsyncDisposable
{
    internal readonly string Root = Directory.CreateTempSubdirectory("timing-").FullName;
    internal readonly FakeTimeProvider Clock = new(new DateTimeOffset(2026, 12, 23, 1, 0, 0, TimeSpan.Zero));
    internal readonly DbContextOptions<AppDbContext> Options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
    internal FullCommandCounter? Queries { get; set; }
    internal string? ImportRoot { get; set; }
    internal string Connection => schema.ConnectionString;
    internal string Credential => Path.Combine(Root, "operator");
    internal DateTimeOffset Now => Clock.GetUtcNow();
    internal Action<int>? ImportRecordRead { get; set; }
    internal TaskTimingStore Store => new(Queries == null ? Options :
        new DbContextOptionsBuilder<AppDbContext>(Options).AddInterceptors(Queries).Options, Clock)
        { ImportRecordRead = ImportRecordRead };
    internal AppDbContext Db() => new(Options);
    internal HttpMessageInvoker Transport() => new(server.CreateHandler());
    internal HttpClient Client(AgentTask? task = null, bool privileged = false)
    {
        var client = server.CreateClient();
        if (task != null) client.DefaultRequestHeaders.Add(OperatorApi.TaskTokenHeader, Token(task));
        if (privileged) client.DefaultRequestHeaders.Add(OperatorApi.OperatorTokenHeader, OperatorTokenFile.ReadOrCreate(Credential));
        return client;
    }

    internal static string Token(AgentTask task) => "fixture-" + task.Id.ToString("N");
    internal static string PathFor(AgentTask task) => $"/api/agent-tasks/{task.Id}/timing";

    internal async Task<AgentTask> Seed(Guid? project = null, Guid? id = null, bool complete = false)
    {
        await using var db = Db();
        var taskId = id ?? Guid.NewGuid();
        var task = new AgentTask { Id = taskId, RootTaskId = taskId, Title = "timed", ProjectId = project,
            AgentSessionId = Guid.NewGuid(), CreatedAt = Now.AddSeconds(-30).UtcDateTime,
            CompletedAt = complete ? Now.UtcDateTime : null,
            Status = complete ? AgentTaskStatus.Succeeded : AgentTaskStatus.Working };
        task.TokenHash = AgentTaskTokens.Hash(Token(task));
        if (project.HasValue && !await db.Projects.AnyAsync(p => p.Id == project))
            db.Projects.Add(new Project { Id = project.Value, Name = project.ToString()! });
        db.AgentTasks.Add(task);
        await db.SaveChangesAsync();
        return task;
    }

    internal TaskPhase Span(AgentTask task, string phase = "build", double cost = 5) =>
        new(task.Id, task.AgentSessionId, task.Attempt, "grouped", "20261223-000000-" + Guid.NewGuid().ToString("N")[..4],
            1, Guid.NewGuid(), phase, Now.AddSeconds(-cost), Now, cost, "ok", Os: "linux", Runtime: 9);

    internal static byte[] Batch(TaskPhase phase, int count = 1) => Encoding.UTF8.GetBytes(string.Concat(
        Enumerable.Range(1, count + 1).Select(n => JsonSerializer.Serialize(phase with
        {
            EventId = n == 1 ? phase.EventId : Guid.NewGuid(), Sequence = n,
            Phase = n > count ? "terminal" : phase.Phase,
        }, TaskPhase.Json) + "\n")));

    internal static async Task<(HttpStatusCode Code, string Body)> Post(HttpClient client, AgentTask task,
        byte[] bytes, string? digest = null)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, PathFor(task)) { Content = new ByteArrayContent(bytes) };
        message.Headers.Add("X-Timing-Digest", digest ?? TaskPhase.Digest(bytes));
        using var reply = await client.SendAsync(message);
        return (reply.StatusCode, await reply.Content.ReadAsStringAsync());
    }

    internal async Task<JsonElement> Get(AgentTask task)
    {
        using var client = Client(privileged: true);
        return JsonSerializer.Deserialize<JsonElement>(await client.GetStringAsync(PathFor(task)));
    }

    internal async Task<TaskTimingSummary?> Read(Guid id)
    {
        await using var db = Db();
        return await db.TaskTimingSummaries.AsNoTracking().SingleOrDefaultAsync(s => s.TaskId == id);
    }

    internal async Task<(int Code, string Text)> Cli(HttpClient client, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var exit = await TimingCommand.RunAsync(args, client, Clock, output, error, TUnit.Core.TestContext.Current!.Execution.CancellationToken);
        if (exit == 0) Console.WriteLine($"Timing read operation={args[0]} ms={timer.Elapsed.TotalMilliseconds:F1}");
        return (exit, exit == 0 ? output.ToString() : error.ToString());
    }

    internal async Task<string> Success(HttpClient client, params string[] args)
    {
        var result = await Cli(client, args);
        result.Code.ShouldBe(0, result.Text);
        return result.Text;
    }

    public async ValueTask DisposeAsync()
    {
        await schema.DisposeAsync();
        Directory.Delete(Root, true);
    }
}
