using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using Antiphon.Nightly;
using Antiphon.Observability;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Composition;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR.Protocol;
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
public sealed class RequestCostReportTests
{
    [Test]
    public async Task Hour_and_day_merge_distributions_before_ranking(CancellationToken ct)
    {
        var log = new Messages();
        var clock = new FakeTimeProvider();
        await using var app = await StartAsync(clock, log, true, ct);
        var costs = app.Services.GetRequiredService<OperationCosts>();
        void Record(int ms)
        {
            costs.BeginRequest();
            costs.EndRequest("GET", "/items/{id}", "2xx", TimeSpan.FromMilliseconds(ms), 8);
            costs.Command("session-state.seed", TimeSpan.FromMilliseconds(3), 1);
        }

        Record(50);
        clock.Advance(TimeSpan.FromMinutes(15));
        clock.Advance(TimeSpan.FromMinutes(30));
        Record(30);
        clock.Advance(TimeSpan.FromMinutes(15));
        for (var i = 0; i < 19; i++) Record(10);
        clock.Advance(TimeSpan.FromMinutes(15));
        var lines = log.Lines.Select(l => $"[INF] {l} {{}}").ToArray();
        using var hour = new StringWriter();
        RequestCostReport.Print(lines, "hour", clock.GetUtcNow(), hour).ShouldBe(0);
        hour.ToString().ShouldContain("GET /items/{id}\t20\t220\t11\t10\t30\t160");
        hour.ToString().ShouldContain("session-state.seed\t20\t60\t3\t3\t3");
        using var day = new StringWriter();
        RequestCostReport.Print(lines, "day", clock.GetUtcNow(), day).ShouldBe(0);
        day.ToString().ShouldContain("GET /items/{id}\t21\t270\t12.86\t30\t50\t168");
        RequestCostReport.Print(lines, "day", clock.GetUtcNow().AddDays(1), TextWriter.Null).ShouldBe(1);
    }

    [Test]
    public async Task Max_bytes_ranks_routes_by_one_answer_across_windows_before_truncating(CancellationToken ct)
    {
        var clock = new FakeTimeProvider();
        var log = new Messages();
        await using var app = await StartAsync(clock, log, true, ct);
        var costs = app.Services.GetRequiredService<OperationCosts>();
        void Record(string route, long bytes, int ms) =>
            costs.EndRequest("GET", route, "2xx", TimeSpan.FromMilliseconds(ms), bytes);

        Record("/list", 29_000_000, 5);
        clock.Advance(TimeSpan.FromMinutes(15));
        Record("/list", 100, 3);
        for (var i = 0; i < 15; i++)
        {
            Record($"/bulk-{i}", 20_000_000, 50);
            Record($"/bulk-{i}", 20_000_000, 50);
        }
        costs.Command("session-state.seed", TimeSpan.FromMilliseconds(10), 1);
        costs.Command("prompt-span.read", TimeSpan.FromMilliseconds(1), 1);
        clock.Advance(TimeSpan.FromMinutes(15));
        using var output = new StringWriter();
        using var input = new StringReader(string.Join('\n', log.Lines));
        AntiphonLogs.RequestCosts(["--logs", "-", "--until", clock.GetUtcNow().ToString("O"), "--sort", "max-bytes"],
            "", NightlyHost.Production(output, TextWriter.Null), new System.IO.Abstractions.FileSystem(), input).ShouldBe(0);
        var lines = output.ToString().Split(Environment.NewLine);
        lines[1].ShouldEndWith("\tbytes\tmaxBytes");
        lines[2].ShouldBe("GET /list\t2\t8\t4\t5\t5\t29000100\t29000000");
        lines[3].ShouldEndWith("\t40000000\t20000000");
        lines[18].ShouldStartWith("session-state.seed\t");
        using var byTime = new StringWriter();
        RequestCostReport.Print(log.Lines, "hour", clock.GetUtcNow(), byTime).ShouldBe(0);
        byTime.ToString().ShouldNotContain("GET /list");
    }

    [Test]
    public async Task SignalR_counts_serialized_frames_and_folds_unknown_targets_without_exposing_payloads(CancellationToken ct)
    {
        await using var app = await StartAsync(new(), new(), true, ct);
        var json = app.Services.GetRequiredService<IHubProtocol>();
        var message = new InvocationMessage("BoardChanged", [new { title = "private-data-λ" }]);
        var expected = new JsonHubProtocol().GetMessageBytes(message).ToArray();
        json.GetMessageBytes(message).ToArray().ShouldBe(expected);
        var buffer = new ArrayBufferWriter<byte>();
        json.WriteMessage(message, buffer);
        buffer.WrittenSpan.ToArray().ShouldBe(expected);
        json.GetMessageBytes(new InvocationMessage("private-name", []));
        json.GetMessageBytes(new InvocationMessage("private-another", []));
        using var client = app.GetTestClient();
        var text = await client.GetStringAsync("/metrics", ct);
        text.ShouldNotContain("private-");
        var lines = text.Split('\n');
        lines.Single(l => l.StartsWith("antiphon_signalr_messages_total{") && l.Contains("event=\"BoardChanged\"")).ShouldEndWith(" 2");
        lines.Single(l => l.StartsWith("antiphon_signalr_bytes_total{") && l.Contains("event=\"BoardChanged\"")).ShouldEndWith($" {2 * expected.Length}");
        lines.Single(l => l.StartsWith("antiphon_signalr_messages_total{") && l.Contains("event=\"other\"")).ShouldEndWith(" 2");

        var clock = new FakeTimeProvider();
        var disabled = new Messages();
        await using var off = await StartAsync(clock, disabled, false, ct);
        off.Services.GetRequiredService<IHubProtocol>().GetMessageBytes(message).ToArray().ShouldBe(expected);
        using var other = off.GetTestClient();
        await other.GetStringAsync("/batch", ct);
        clock.Advance(TimeSpan.FromMinutes(15));
        var scrape = await other.GetStringAsync("/metrics", ct);
        scrape.ShouldNotContain("antiphon_signalr");
        scrape.ShouldNotContain("antiphon_response_bytes");
        disabled.Lines.ShouldNotContain(l => l.StartsWith("Request costs "));
    }

    [Test]
    [NotInParallel] // The CPU counter belongs to the test process.
    public async Task Accelerated_in_memory_load_fits_one_percent_of_one_core(CancellationToken ct)
    {
        const int seconds = 100;
        const int requestsPerSecond = 20;
        var offClock = new FakeTimeProvider();
        var onClock = new FakeTimeProvider();
        await using var off = await StartAsync(offClock, new(), false, ct);
        await using var on = await StartAsync(onClock, new(), true, ct);
        using var baseline = off.GetTestClient();
        using var measured = on.GetTestClient();
        (await measured.GetStringAsync("/batch", ct)).ShouldBe(await baseline.GetStringAsync("/batch", ct));
        (await baseline.GetStringAsync("/metrics", ct)).ShouldNotContain("antiphon_signalr_messages_total");
        (await measured.GetStringAsync("/metrics", ct)).ShouldContain("antiphon_signalr_messages_total");

        using var process = Process.GetCurrentProcess();
        async Task<double> CpuMillisecondsAsync(bool enabled)
        {
            var client = enabled ? measured : baseline;
            var clock = enabled ? onClock : offClock;
            var start = process.TotalProcessorTime;
            for (var i = 0; i < seconds * requestsPerSecond; i++)
                await client.GetStringAsync("/batch", ct);
            clock.Advance(TimeSpan.FromMinutes(15));
            await client.GetStringAsync("/metrics", ct);
            return (process.TotalProcessorTime - start).TotalMilliseconds;
        }

        // Pair adjacent samples and alternate the order so warm-up and GC don't always charge the same side.
        var differences = new double[5];
        for (var i = 0; i < differences.Length; i++)
        {
            var onFirst = i % 2 == 0;
            var first = await CpuMillisecondsAsync(onFirst);
            var second = await CpuMillisecondsAsync(!onFirst);
            differences[i] = onFirst ? first - second : second - first;
        }

        var median = differences.Order().ElementAt(differences.Length / 2);
        Console.WriteLine($"CARD-2939 CPU on-off ms=[{string.Join(", ", differences)}] median={median} " +
            $"modeledSeconds={seconds} requests/s={requestsPerSecond} commands/s=240");
        median.ShouldBeLessThan(TimeSpan.FromSeconds(seconds).TotalMilliseconds * 0.01);
    }

    private static async Task<WebApplication> StartAsync(FakeTimeProvider clock, Messages log, bool enabled, CancellationToken ct)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders().AddProvider(log);
        builder.Configuration["Observability:RequestCosts:Enabled"] = enabled.ToString();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton<DbCommandMetrics>();
        builder.Services.AddSignalR();
        builder.AddAntiphonOpenTelemetry();
        var app = builder.Build();
        app.MapAntiphonMetrics();
        app.MapGet("/batch", (IHubProtocol json, DbCommandMetrics db) =>
        {
            using var pass = app.Services.GetService<BackgroundCosts>()?.Start("sample");
            using var connection = new NpgsqlConnection();
            using var command = new NpgsqlCommand("-- session-state.seed\nSELECT 1", connection);
            var end = new CommandExecutedEventData(null!, (_, _) => "", connection, command, null,
                DbCommandMethod.ExecuteScalar, Guid.Empty, Guid.Empty, 1, false, false, clock.GetUtcNow(),
                TimeSpan.FromMilliseconds(1), CommandSource.Unknown);
            for (var i = 0; i < 12; i++) db.ScalarExecuted(command, end, 1);
            return Results.Bytes(json.GetMessageBytes(new InvocationMessage("BoardChanged", [new { value = 42 }])).ToArray());
        });
        await app.StartAsync(ct);
        return app;
    }

    private sealed class Messages : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Information;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception));
    }
}
