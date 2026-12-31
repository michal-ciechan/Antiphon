using Antiphon.Observability;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Observability.Tests;

/// <summary>CARD-2907: host-start is one line per hosted service, and the resolved instance stays the original type.</summary>
[Category("Unit")]
public sealed class HostedServiceStartTimingTests
{
    [Test]
    public async Task The_host_logs_each_start_in_order_and_still_resolves_the_original_instance()
    {
        var log = new CaptureLogger();
        var first = new FirstProbe();
        var second = new SecondProbe();
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<ILogger<LiveTiming>>(log);
        builder.Services.AddSingleton<LiveTiming>();
        builder.Services.AddSingleton<IHostedService>(first);
        builder.Services.AddSingleton<IHostedService>(second);
        using var host = builder.Build();
        HostedServiceStartTiming.Arm(host, host.Services.GetRequiredService<LiveTiming>());

        await host.StartAsync();
        host.Services.GetServices<IHostedService>().OfType<Probe>().Select(probe => probe.Name).ShouldBe(["FirstProbe", "SecondProbe"]);
        first.Starts.ShouldBe(1);
        second.Starts.ShouldBe(1);
        first.Started.ShouldBe(1);
        log.Rows.Select(row => row.Text).ShouldContain(text => text.Contains("FirstProbe", StringComparison.Ordinal) && text.Contains("completed", StringComparison.Ordinal));
        var names = string.Join("\n", log.Rows.Select(row => row.Text));
        names.IndexOf("FirstProbe", StringComparison.Ordinal).ShouldBeGreaterThanOrEqualTo(0);
        names.IndexOf("SecondProbe", StringComparison.Ordinal).ShouldBeGreaterThan(names.IndexOf("FirstProbe", StringComparison.Ordinal));

        await host.StopAsync();
        first.Stops.ShouldBe(1);
        second.Stops.ShouldBe(1);
    }

    [Test]
    public async Task A_failed_start_is_logged_failed_and_the_exception_still_propagates()
    {
        var log = new CaptureLogger();
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<ILogger<LiveTiming>>(log);
        builder.Services.AddSingleton<LiveTiming>();
        builder.Services.AddSingleton<IHostedService>(new BrokenProbe());
        using var host = builder.Build();
        HostedServiceStartTiming.Arm(host, host.Services.GetRequiredService<LiveTiming>());

        var thrown = await Should.ThrowAsync<InvalidOperationException>(() => host.StartAsync());
        thrown.Message.ShouldBe("broken");
        log.Rows.ShouldContain(row => row.Text.Contains("BrokenProbe", StringComparison.Ordinal) && row.Text.Contains("failed-or-canceled", StringComparison.Ordinal));
        host.Services.GetRequiredService<LiveTiming>().ReadStartup().Phases.ShouldNotContain(row => row.Operation == "hosted-service");
    }

    [Test]
    public async Task A_background_service_still_runs_and_stops_through_the_wrapper()
    {
        var log = new CaptureLogger();
        var worker = new IdleWorker();
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<ILogger<LiveTiming>>(log);
        builder.Services.AddSingleton<LiveTiming>();
        builder.Services.AddSingleton<IHostedService>(worker);
        using var host = builder.Build();
        HostedServiceStartTiming.Arm(host, host.Services.GetRequiredService<LiveTiming>());

        await host.StartAsync();
        // .NET 10 runs ExecuteAsync on the thread pool, so the start can land after StartAsync returns.
        await worker.Running.WaitAsync(TimeSpan.FromSeconds(30));
        host.Services.GetServices<IHostedService>().OfType<IdleWorker>().ShouldHaveSingleItem().ShouldBeSameAs(worker);
        log.Rows.Select(row => row.Text).ShouldContain(text => text.Contains("IdleWorker", StringComparison.Ordinal) && text.Contains("completed", StringComparison.Ordinal));

        await host.StopAsync();
        await worker.Stopped.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Test]
    public void A_web_application_host_is_armed_without_replacing_dependency_injection()
    {
        var log = new CaptureLogger();
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton<ILogger<LiveTiming>>(log);
        builder.Services.AddSingleton<LiveTiming>();
        builder.Services.AddSingleton<IHostedService>(new WebProbe());
        using var app = builder.Build();
        HostedServiceStartTiming.Arm(app, app.Services.GetRequiredService<LiveTiming>());

        app.Services.GetServices<IHostedService>().OfType<Probe>().ShouldHaveSingleItem().Name.ShouldBe("WebProbe");
        log.Rows.ShouldNotContain(row => row.Text.Contains("skipped", StringComparison.Ordinal));
    }

    private class Probe(bool fail = false) : IHostedService, IHostedLifecycleService
    {
        public string Name => GetType().Name;
        public int Starts { get; private set; }
        public int Stops { get; private set; }
        public int Started { get; private set; }

        public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Starts++;
            if (fail) throw new InvalidOperationException("broken");
            return Task.CompletedTask;
        }

        public Task StartedAsync(CancellationToken cancellationToken)
        {
            Started++;
            return Task.CompletedTask;
        }

        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Stops++;
            return Task.CompletedTask;
        }

        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class IdleWorker : BackgroundService
    {
        private readonly TaskCompletionSource _running = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Running => _running.Task;
        public Task Stopped => _stopped.Task;

        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            _running.TrySetResult();
            return Task.Delay(Timeout.Infinite, stoppingToken);
        }

        public override Task StopAsync(CancellationToken cancellationToken)
        {
            _stopped.TrySetResult();
            return base.StopAsync(cancellationToken);
        }
    }

    private sealed class FirstProbe() : Probe;
    private sealed class SecondProbe() : Probe;
    private sealed class BrokenProbe() : Probe(true);
    private sealed class WebProbe() : Probe;
}
