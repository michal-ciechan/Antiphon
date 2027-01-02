using System.Collections.Concurrent;
using Antiphon.Server.Composition;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Api;

[Category("Unit")]
public sealed class RequestTelemetryTests
{
    [Test]
    public async Task Scrape_groups_streaming_responses_and_misses_without_path_values(CancellationToken ct)
    {
        await using var app = await StartAsync(new(), new());
        using var client = app.GetTestClient();
        foreach (var path in new[] { "/work/private-a?q=sensitive", "/work/private-b", "/private-c", "/private-d" })
        {
            using var response = await client.GetAsync(path, ct);
        }
        var scrape = await client.GetStringAsync("/metrics", ct);
        scrape.ShouldNotContain("private-");
        scrape.ShouldNotContain("sensitive");
        var lines = scrape.Split('\n');
        var work = lines.Single(l => l.StartsWith("http_server_request_duration_seconds_count{")
            && l.Contains("route=\"/work/{id}\""));
        work.ShouldContain("method=\"GET\"");
        work.ShouldContain("status_class=\"2xx\"");
        work.ShouldEndWith(" 2");
        lines.Single(l => l.StartsWith("antiphon_response_bytes_total{") && l.Contains("/work/{id}")).ShouldEndWith(" 10");
        lines.Single(l => l.StartsWith("http_server_request_duration_seconds_count{") && l.Contains("route=\"unmatched\""))
            .ShouldEndWith(" 2");
    }

    [Test]
    public async Task Slow_line_is_strictly_over_two_seconds_and_scopes_command_cost_to_one_request(CancellationToken ct)
    {
        var log = new Lines();
        await using var app = await StartAsync(new(), log);
        using var client = app.GetTestClient();
        await client.GetStringAsync("/work/boundary", ct);
        await client.GetStringAsync("/work/slow", ct);
        var slow = log.Messages.Single(m => m.StartsWith("Slow request "));
        slow.ShouldBe("Slow request GET /work/{id} 2001ms bytes=5 dbMs=14 commands=2");
    }

    [Test]
    public async Task Quarter_hour_ranks_by_total_and_resets_with_exact_counts(CancellationToken ct)
    {
        var clock = new FakeTimeProvider();
        var log = new Lines();
        await using var app = await StartAsync(clock, log);
        using var client = app.GetTestClient();
        for (var i = 1; i <= 16; i++)
            await client.GetStringAsync($"/route-{i}", ct);
        await client.GetStringAsync("/route-10", ct);
        await client.GetStringAsync("/route-10?extra=true", ct);
        clock.Advance(TimeSpan.FromMinutes(15));
        var first = log.Messages.Single(m => m.StartsWith("Request costs "));
        first.ShouldContain("GET /route-10 count=3 meanMs=12 p95Ms=16 maxMs=16 bytes=9");
        first.IndexOf("GET /route-10 ", StringComparison.Ordinal).ShouldBeLessThan(first.IndexOf("GET /route-16 ", StringComparison.Ordinal));
        first.Split("GET /route-").Length.ShouldBe(16);
        first.ShouldNotContain("GET /route-1 ");
        await client.GetStringAsync("/route-1", ct);
        clock.Advance(TimeSpan.FromMinutes(15));
        var last = log.Messages.Where(m => m.StartsWith("Request costs ")).ToArray();
        last.Length.ShouldBe(2);
        last[1].ShouldContain("GET /route-1 count=1");
        last[1].ShouldNotContain("/route-10");
    }

    internal static async Task<WebApplication> StartAsync(FakeTimeProvider clock, Lines log, bool enabled = true,
        Action<IServiceCollection>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(log);
        builder.Configuration["Observability:RequestCosts:Enabled"] = enabled.ToString();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton<DbCommandMetrics>();
        configure?.Invoke(builder.Services);
        builder.AddAntiphonOpenTelemetry();
        var app = builder.Build();
        app.MapAntiphonMetrics();
        app.MapGet("/work/{id}", async context =>
        {
            var id = (string)context.Request.RouteValues["id"]!;
            clock.Advance(TimeSpan.FromMilliseconds(id == "slow" ? 2001 : 2000));
            var metrics = context.RequestServices.GetRequiredService<DbCommandMetrics>();
            Command(metrics, clock);
            Command(metrics, clock);
            await context.Response.Body.WriteAsync("ab"u8.ToArray());
            await context.Response.BodyWriter.WriteAsync("cde"u8.ToArray());
        });
        for (var i = 1; i <= 16; i++)
        {
            var ms = i;
            app.MapGet($"/route-{ms}", (HttpContext context) =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(context.Request.Query.ContainsKey("extra") ? 16 : ms));
                return "abc";
            });
        }
        await app.StartAsync();
        return app;
    }

    internal static void Command(DbCommandMetrics metrics, TimeProvider clock, string tag = "session-state.seed") =>
        Execute(metrics, clock, $"-- {tag}\nSELECT 'sensitive'");

    internal static void Execute(DbCommandMetrics metrics, TimeProvider clock, string sql, string? value = null)
    {
        using var connection = new NpgsqlConnection();
        using var command = new NpgsqlCommand(sql, connection);
        if (value is not null) command.Parameters.AddWithValue("id", value);
        var end = new CommandExecutedEventData(null!, (_, _) => "sensitive", connection, command, null,
            DbCommandMethod.ExecuteScalar, Guid.Empty, Guid.Empty, 42, false, false,
            clock.GetUtcNow(), TimeSpan.FromMilliseconds(7), CommandSource.Unknown);
        metrics.ScalarExecuted(command, end, 42);
    }

    internal sealed class Lines : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Information;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, error));
    }
}
