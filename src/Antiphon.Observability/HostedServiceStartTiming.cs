using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Antiphon.Observability;

/// <summary>
/// Times each hosted service's <see cref="IHostedService.StartAsync"/> without replacing the instance
/// dependency injection returns. The generic host keeps its list in a private field and reuses that list
/// when it is already set, so the list the host starts can be wrappers while <c>GetServices</c> still
/// returns the originals (OfType stays valid, and a <see cref="BackgroundService"/> fault is still observed).
/// </summary>
public static class HostedServiceStartTiming
{
    /// <summary>Arms <paramref name="app"/> so its start logs one hosted-service row per registration.</summary>
    public static void Arm(IHost app, LiveTiming timing)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(timing);
        var host = Locate(app);
        var field = host?.GetType().GetField("_hostedServices", BindingFlags.Instance | BindingFlags.NonPublic);
        if (host == null || field == null)
        {
            timing.NoteHostedServiceSplitSkipped();
            return;
        }
        if (field.GetValue(host) != null) return;
        var services = app.Services.GetRequiredService<IEnumerable<IHostedService>>();
        field.SetValue(host, services.Select(service => (IHostedService)new TimingHostedService(service, timing)).ToArray());
    }

    private static object? Locate(object root)
    {
        object? current = root;
        for (var depth = 0; depth < 4 && current != null; depth++)
        {
            var type = current.GetType();
            if (type.GetField("_hostedServices", BindingFlags.Instance | BindingFlags.NonPublic) != null)
                return current;
            current = type.GetField("_host", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(current);
        }
        return null;
    }

    private sealed class TimingHostedService(IHostedService inner, LiveTiming timing) : BackgroundService, IHostedLifecycleService
    {
        public override Task? ExecuteTask => (inner as BackgroundService)?.ExecuteTask;

        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            using var phase = timing.BeginHostedService(Subject(inner.GetType()));
            await inner.StartAsync(cancellationToken).ConfigureAwait(false);
            phase.Complete();
        }

        public override Task StopAsync(CancellationToken cancellationToken) => inner.StopAsync(cancellationToken);

        public Task StartingAsync(CancellationToken cancellationToken) =>
            inner is IHostedLifecycleService life ? life.StartingAsync(cancellationToken) : Task.CompletedTask;

        public Task StartedAsync(CancellationToken cancellationToken) =>
            inner is IHostedLifecycleService life ? life.StartedAsync(cancellationToken) : Task.CompletedTask;

        public Task StoppingAsync(CancellationToken cancellationToken) =>
            inner is IHostedLifecycleService life ? life.StoppingAsync(cancellationToken) : Task.CompletedTask;

        public Task StoppedAsync(CancellationToken cancellationToken) =>
            inner is IHostedLifecycleService life ? life.StoppedAsync(cancellationToken) : Task.CompletedTask;

        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;

        private static string Subject(Type type)
        {
            var name = type.Name;
            var tick = name.IndexOf('`');
            return tick >= 0 ? name[..tick] : name;
        }
    }
}
