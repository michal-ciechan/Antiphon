using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;

namespace Antiphon.Server.Application.Core;

/// <summary>Time active passes, including exceptional exits. Never include a worker's wait for its next tick.</summary>
public sealed class BackgroundCosts(IMeterFactory meters, TimeProvider clock)
{
    public const string MeterName = "Antiphon.Background";
    private readonly Histogram<double> _duration = meters.Create(MeterName)
        .CreateHistogram<double>("antiphon.background.duration", "s");

    public static IDisposable? Start(IServiceProvider services, string job) =>
        services.GetService<BackgroundCosts>()?.Start(job);

    public IDisposable Start(string job) => new Pass(_duration, clock, job);

    private sealed class Pass(Histogram<double> duration, TimeProvider time, string job) : IDisposable
    {
        private readonly long _start = time.GetTimestamp();
        public void Dispose() => duration.Record(time.GetElapsedTime(_start).TotalSeconds,
            new KeyValuePair<string, object?>("job", job));
    }
}
