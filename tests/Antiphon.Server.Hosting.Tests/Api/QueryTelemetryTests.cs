using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Orchestration;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Api;

[Category("Unit")]
public sealed class QueryTelemetryTests
{
    [Test]
    public async Task Query_histogram_and_quarter_hour_use_only_known_operations(CancellationToken ct)
    {
        var clock = new FakeTimeProvider();
        var log = new RequestTelemetryTests.Lines();
        await using var app = await RequestTelemetryTests.StartAsync(clock, log);
        var commands = app.Services.GetRequiredService<DbCommandMetrics>();
        foreach (var name in new[] { "session-state.seed", "session-state.seed", "rt.private123", "session-state.fallback.private123" })
            RequestTelemetryTests.Command(commands, clock, name);
        using var client = app.GetTestClient();
        var scrape = await client.GetStringAsync("/metrics", ct);
        clock.Advance(TimeSpan.FromMinutes(15));
        var summary = log.Messages.Single(m => m.StartsWith("Request costs "));
        summary.ShouldContain("session-state.seed count=2 meanMs=7 p95Ms=7 maxMs=7");
        summary.ShouldContain("session-state.fallback count=1");
        summary.ShouldMatch(@"select unknown #[0-9a-f]+ count=1");
        (scrape + summary).ShouldNotContain("private123");
        (scrape + summary).ShouldNotContain("sensitive");
        var lines = scrape.Split('\n').Where(l => l.Contains("query=\"session-state.seed\"")).ToArray();
        lines.Single(l => l.StartsWith("antiphon_query_duration_seconds_count{")).ShouldEndWith(" 2");
        lines.Single(l => l.StartsWith("antiphon_query_duration_seconds_sum{")).ShouldEndWith(" 0.014");
    }

    [Test]
    public async Task Query_names_distinguish_projections_but_never_include_values_or_sql(CancellationToken ct)
    {
        var clock = new FakeTimeProvider();
        var log = new RequestTelemetryTests.Lines();
        await using var app = await RequestTelemetryTests.StartAsync(clock, log);
        var commands = app.Services.GetRequiredService<DbCommandMetrics>();
        const string lookup = """SELECT "Title" FROM public."AgentTasks" WHERE "Id" = @id""";
        RequestTelemetryTests.Execute(commands, clock, lookup, "private-one");
        RequestTelemetryTests.Execute(commands, clock, lookup, "private-two");
        RequestTelemetryTests.Execute(commands, clock,
            """SELECT 'FROM private_literal', "Goal" FROM public."AgentTasks" WHERE "Id" = @id""", "private-three");
        using var client = app.GetTestClient();
        var scrape = await client.GetStringAsync("/metrics", ct);
        clock.Advance(TimeSpan.FromMinutes(15));
        var counts = scrape.Split('\n').Where(l => l.StartsWith("antiphon_query_duration_seconds_count{")).ToArray();
        counts.Length.ShouldBe(2);
        var summary = log.Messages.Single(m => m.StartsWith("Request costs "));
        foreach (var count in new[] { 1, 2 })
        {
            var line = counts.Single(l => l.EndsWith($" {count}", StringComparison.Ordinal));
            var label = line.Split("query=\"")[1].Split('"')[0];
            label.ShouldMatch(@"^select AgentTasks #[0-9a-f]{6,12}$");
            summary.ShouldContain($"{label} count={count}");
        }
        var exported = scrape + string.Join('\n', log.Messages);
        foreach (var part in new[] { "private", "Title", "Goal", "@id", "WHERE" })
            exported.ShouldNotContain(part);
    }

    [Test]
    public async Task Query_name_limit_keeps_existing_shapes_and_groups_new_ones()
    {
        var clock = new FakeTimeProvider();
        var log = new RequestTelemetryTests.Lines();
        await using var app = await RequestTelemetryTests.StartAsync(clock, log);
        var commands = app.Services.GetRequiredService<DbCommandMetrics>();
        for (var i = 0; i < 2050; i++)
            RequestTelemetryTests.Execute(commands, clock, $"SELECT \"Column{i}\" FROM \"AgentTasks\"");
        RequestTelemetryTests.Execute(commands, clock, "SELECT \"Column0\" FROM \"AgentTasks\"");
        clock.Advance(TimeSpan.FromMinutes(15));
        const string marker = "Request cost data v1 ";
        var data = log.Messages.Single(m => m.StartsWith(marker));
        using var window = System.Text.Json.JsonDocument.Parse(data[marker.Length..]);
        var queries = window.RootElement.GetProperty("Queries");
        queries.EnumerateObject().Count().ShouldBe(2049);
        queries.GetProperty("other").GetProperty("Buckets").GetProperty("7").GetInt32().ShouldBe(2);
    }

    [Test]
    public async Task Sweep_records_one_failed_pass_without_charging_idle_time(CancellationToken ct)
    {
        var clock = new FakeTimeProvider();
        await using var app = await RequestTelemetryTests.StartAsync(clock, new(),
            configure: services => services.AddScoped<AgentTaskLandService>(_ =>
            {
                clock.Advance(TimeSpan.FromMilliseconds(25));
                throw new InvalidOperationException("private123");
            }));
        using var sweep = new AgentTaskLandSweepHostedService(app.Services.GetRequiredService<IServiceScopeFactory>(),
            new AgentTaskLandQueue(), Options.Create(new DelegationSettings()), NullLogger<AgentTaskLandSweepHostedService>.Instance);
        await sweep.StartAsync(ct);
        await sweep.StopAsync(ct);
        clock.Advance(TimeSpan.FromSeconds(50));
        using var client = app.GetTestClient();
        var scrape = await client.GetStringAsync("/metrics", ct);
        var lines = scrape.Split('\n').Where(l => l.Contains("job=\"AgentTaskLandSweepHostedService\"")).ToArray();
        lines.Single(l => l.StartsWith("antiphon_background_duration_seconds_count{")).ShouldEndWith(" 1");
        lines.Single(l => l.StartsWith("antiphon_background_duration_seconds_sum{")).ShouldEndWith(" 0.025");
        scrape.ShouldNotContain("private123");
    }
}
