using System.Diagnostics;
using System.Diagnostics.Metrics;
using Antiphon.Observability;
using Antiphon.Resilience;
using Antiphon.Server.Api.Middleware;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Stats;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Server.Infrastructure.Realtime;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Antiphon.Server.Composition;

/// <summary>
/// OpenTelemetry tracing and metrics (NFR20), and GitHub #203's two switches.
/// <para>
/// <c>Observability:Metrics:Prometheus:Enabled</c> (default true) adds a Prometheus exporter for the server's meters
/// (resilience, decision chain, review events, code-host HTTP, artifact pruner, trace exporter) and maps the scrape endpoint at
/// <c>GET /metrics</c>. False maps nothing there and <see cref="ServerRoutePrefixes"/> gives up <c>/metrics</c>.
/// </para>
/// <para>
/// <c>Observability:ConsoleExporter:Enabled</c> (default false) prints every span to stdout. It used to be always on, and on a
/// container it was most of the log (every probe, UI request and outbound call as a 20-line block); the OTLP exporter (#125)
/// is the real tracing path.
/// </para>
/// </summary>
public static class ObservabilityComposition
{
    public const string PrometheusKey = "Observability:Metrics:Prometheus:Enabled";
    public const string ConsoleExporterKey = "Observability:ConsoleExporter:Enabled";
    public const string LiveExportKey = "Observability:ExportEnabled";

    public static bool IsPrometheusEnabled(IConfiguration configuration) => configuration.GetValue(PrometheusKey, true);

    public static bool IsConsoleExporterEnabled(IConfiguration configuration) => configuration.GetValue(ConsoleExporterKey, false);

    public static void AddAntiphonOpenTelemetry(this WebApplicationBuilder builder)
    {
        var configuration = builder.Configuration;
        var prometheus = IsPrometheusEnabled(configuration);
        var console = IsConsoleExporterEnabled(configuration);

        var costs = configuration.GetValue("Observability:RequestCosts:Enabled", true);
        if (costs)
        {
            builder.Services.TryAddSingleton(TimeProvider.System);
            builder.Services.AddSingleton<OperationCosts>();
            builder.Services.AddSingleton<BackgroundCosts>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<OperationCosts>());
            builder.Services.AddSingleton<IStartupFilter, RequestCostFilter>();
            var json = builder.Services.FirstOrDefault(d => d.ServiceType == typeof(IHubProtocol)
                && d.ImplementationType == typeof(JsonHubProtocol));
            if (json is not null)
                builder.Services[builder.Services.IndexOf(json)] = ServiceDescriptor.Singleton<IHubProtocol, MeasuredJsonHubProtocol>();
            builder.Services.ConfigureOpenTelemetryMeterProvider((services, metrics) =>
            {
                var scope = services.GetRequiredService<IMeterFactory>();
                metrics.AddMeter(OperationCosts.MeterName, BackgroundCosts.MeterName, "Microsoft.AspNetCore.Hosting", "Npgsql")
                    .AddView(instrument => instrument.Meter.Name switch
                    {
                        OperationCosts.MeterName or BackgroundCosts.MeterName or "Microsoft.AspNetCore.Hosting" when instrument.Meter.Scope != scope
                            => MetricStreamConfiguration.Drop,
                        OperationCosts.MeterName when instrument.Name is "antiphon.query.duration" or "antiphon.query.rows"
                            => new MetricStreamConfiguration { CardinalityLimit = OperationCosts.MaxNames + 1 },
                        "Microsoft.AspNetCore.Hosting" when instrument.Name == "http.server.request.duration"
                            => new MetricStreamConfiguration { TagKeys = ["method", "route", "status_class"] },
                        "Microsoft.AspNetCore.Hosting" => MetricStreamConfiguration.Drop,
                        // Npgsql 9 reports whole-driver totals. Drop every pool/connection label.
                        "Npgsql" when instrument.Name is "db.client.commands.duration" or
                            "db.client.commands.bytes_written" or "db.client.commands.bytes_read"
                            => new MetricStreamConfiguration { TagKeys = [] },
                        "Npgsql" => MetricStreamConfiguration.Drop,
                        _ => null
                    });
            });
        }

        // The 404 fallback and the BYOA gate read the owned prefixes; /metrics is one only while it is served.
        builder.Services.AddSingleton(new ServerRoutePrefixes(metricsOwned: prometheus));
        builder.Services.AddSingleton(services =>
        {
            var calls = new CodeHostCallStats();
            try
            {
                services.GetRequiredService<IMeterFactory>().Create(GitHubCodeHost.MeterName)
                    .CreateObservableGauge<double>("review.code_host.http.recent.duration", () => RecentDurations(calls), "s");
            }
            catch (Exception)
            {
                // Instrument publication can invoke third-party listeners while DI is constructing a GitHub adapter.
            }
            return calls;
        });

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService("Antiphon"))
            .WithTracing(tracing =>
            {
                tracing
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    // Existing request tracing is unchanged; live phase export is explicitly enabled.
                    .AddSource(configuration.GetValue<bool>(LiveExportKey) ? LiveTiming.SourceName : "Antiphon.Live.Disabled");
                if (console)
                    tracing.AddConsoleExporter();
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddAntiphonResilienceMetrics()
                    .AddMeter(DecisionChain.MeterName, ReviewKafkaEventPublisher.MeterName)
                    .AddMeter(ReviewArtifactPruner.MeterName, GitHubCodeHost.MeterName)
                    .AddMeter(ReviewTraceOtlpExporter.MeterName, Antiphon.Server.Infrastructure.Store.LocalStore.MeterName,
                ReviewTriggerMetrics.MeterName);
                if (prometheus)
                    metrics.AddPrometheusExporter();
            });
    }

    private static IEnumerable<Measurement<double>> RecentDurations(CodeHostCallStats calls)
    {
        foreach (var (method, route, caller, summary) in calls.ByRouteAndCaller())
        {
            Measurement<double> Sample(string statistic, double milliseconds) =>
                new(milliseconds / 1000, new TagList
                {
                    { "method", method }, { "route", route }, { "caller", caller }, { "statistic", statistic },
                });

            yield return Sample("p50", summary.P50Ms);
            yield return Sample("p95", summary.P95Ms);
            yield return Sample("max", summary.MaxMs);
        }
    }

    /// <summary>
    /// Maps the Prometheus scrape endpoint at <c>/metrics</c>, or says once at startup that it is off. Only the exact path:
    /// <c>/metrics/agent-tui</c> stays its own route.
    /// </summary>
    public static void MapAntiphonMetrics(this WebApplication app)
    {
        if (app.Services.GetRequiredService<ServerRoutePrefixes>().MetricsOwned)
        {
            app.MapPrometheusScrapingEndpoint(ServerRoutePrefixes.Metrics);
            return;
        }

        app.Logger.LogInformation(
            "Prometheus metrics disabled ({Key} is false): nothing is served at {Path}, and it is not a server-owned prefix",
            PrometheusKey, ServerRoutePrefixes.Metrics);
    }
}
