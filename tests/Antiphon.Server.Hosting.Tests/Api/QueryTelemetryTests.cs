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
        summary.ShouldContain("untagged count=1");
        (scrape + summary).ShouldNotContain("private123");
        (scrape + summary).ShouldNotContain("sensitive");
        var lines = scrape.Split('\n').Where(l => l.Contains("query=\"session-state.seed\"")).ToArray();
        lines.Single(l => l.StartsWith("antiphon_query_duration_seconds_count{")).ShouldEndWith(" 2");
        lines.Single(l => l.StartsWith("antiphon_query_duration_seconds_sum{")).ShouldEndWith(" 0.014");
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
