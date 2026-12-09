using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Composition;
using Antiphon.Tests.Application;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Api;

/// <summary>
/// GitHub #203: GET /metrics is a Prometheus scrape of the server's meters (Observability:Metrics:Prometheus:Enabled, default
/// on; off gives up the /metrics prefix and says so once), and the console span exporter is opt-in
/// (Observability:ConsoleExporter:Enabled, default off). Composes the server's own OpenTelemetry registration on a test server.
/// </summary>
[Category("Unit")]
public sealed class ObservabilityCompositionTests
{
    [Test]
    public async Task Metrics_is_a_prometheus_scrape_of_the_server_meters_by_default(CancellationToken cancellationToken)
    {
        var log = new LogLines();
        await using var app = await StartAsync(new Dictionary<string, string?>(), log);
        // A meter the server already exports (the artifact pruner's), with an instrument only this test records.
        using var meter = new Meter(ReviewArtifactPruner.MeterName);
        meter.CreateCounter<long>("antiphon_issue203_probe").Add(3);

        using var response = await app.GetTestClient().GetAsync("/metrics", cancellationToken);

        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, text);
        (response.Content.Headers.ContentType?.MediaType).ShouldBe("text/plain");
        text.ShouldContain("antiphon_issue203_probe");
        text.ShouldContain(" 3");
        var prefixes = app.Services.GetRequiredService<ServerRoutePrefixes>();
        prefixes.MetricsOwned.ShouldBeTrue();
        prefixes.Owns(new PathString("/metrics/no-such-metric")).ShouldBeTrue();
        log.Lines.ShouldNotContain(line => line.Contains("Prometheus metrics disabled", StringComparison.Ordinal));
    }

    [Test]
    public async Task Prometheus_off_serves_nothing_at_metrics_gives_up_the_prefix_and_says_so_once(CancellationToken cancellationToken)
    {
        var log = new LogLines();
        await using var app = await StartAsync(
            new Dictionary<string, string?> { [ObservabilityComposition.PrometheusKey] = "false" }, log);

        using var response = await app.GetTestClient().GetAsync("/metrics", cancellationToken);

        // No endpoint: the test server's empty pipeline answers. The server's own fallback then serves the client.
        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var prefixes = app.Services.GetRequiredService<ServerRoutePrefixes>();
        prefixes.MetricsOwned.ShouldBeFalse();
        prefixes.Owns(new PathString("/metrics")).ShouldBeFalse();
        prefixes.Owns(new PathString("/metrics/no-such-metric")).ShouldBeFalse();
        prefixes.Owns(new PathString("/api/no-such-route")).ShouldBeTrue();
        prefixes.Owns(new PathString("/health/x")).ShouldBeTrue();
        log.Lines.Count(line => line.Contains("Prometheus metrics disabled", StringComparison.Ordinal)
            && line.Contains(ObservabilityComposition.PrometheusKey, StringComparison.Ordinal)).ShouldBe(1);
    }

    [Test]
    public void The_console_span_exporter_is_opt_in_and_prometheus_opt_out()
    {
        var unset = new ConfigurationBuilder().Build();
        ObservabilityComposition.IsConsoleExporterEnabled(unset).ShouldBeFalse();
        ObservabilityComposition.IsPrometheusEnabled(unset).ShouldBeTrue();

        var set = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [ObservabilityComposition.ConsoleExporterKey] = "true",
            [ObservabilityComposition.PrometheusKey] = "false",
        }).Build();
        ObservabilityComposition.IsConsoleExporterEnabled(set).ShouldBeTrue();
        ObservabilityComposition.IsPrometheusEnabled(set).ShouldBeFalse();
    }

    [Test]
    public void The_review_compose_file_turns_the_console_span_exporter_off()
    {
        var compose = File.ReadAllText(Path.Combine(DelegateScriptRunner.RepoRoot, "docker-compose.review.yml"));

        compose.ShouldContain("Observability__ConsoleExporter__Enabled: \"false\"");
    }

    private static async Task<WebApplication> StartAsync(Dictionary<string, string?> settings, LogLines log)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(log);
        builder.AddAntiphonOpenTelemetry();
        var app = builder.Build();
        try
        {
            app.MapAntiphonMetrics();
            await app.StartAsync();
            return app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    private sealed class LogLines : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _lines = new();

        public IReadOnlyList<string> Lines => _lines.ToArray();

        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
                _lines.Enqueue(formatter(state, exception));
        }
    }
}
