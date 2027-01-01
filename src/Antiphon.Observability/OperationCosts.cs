using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Antiphon.Observability;

/// <summary>Per-host totals. Only the current request's two counters flow to EF continuations.</summary>
public sealed class OperationCosts(IMeterFactory meters, TimeProvider clock, ILogger<OperationCosts> logger)
    : IHostedService, IDisposable
{
    public const string MeterName = "Antiphon.Costs";
    private readonly Counter<long> _bytes = meters.Create(MeterName).CreateCounter<long>("antiphon.response.bytes");
    private readonly Histogram<double> _queryDuration = meters.Create(MeterName)
        .CreateHistogram<double>("antiphon.query.duration", "s");
    private readonly Counter<long> _rows = meters.Create(MeterName).CreateCounter<long>("antiphon.query.rows");
    private readonly CostWindow _queries = new();
    private readonly AsyncLocal<DatabaseTotal?> _current = new();
    private readonly CostWindow _routes = new();
    private ITimer? _timer;

    private sealed class DatabaseTotal
    {
        public long Ticks;
        public long Commands;
    }

    public void BeginRequest() => _current.Value = new();

    public void Command(string name, TimeSpan duration, int rows)
    {
        var tag = new KeyValuePair<string, object?>("query", name);
        _queryDuration.Record(duration.TotalSeconds, tag);
        if (rows >= 0) _rows.Add(rows, tag);
        _queries.Record(name, duration, 0);
        if (_current.Value is { } current)
        {
            Interlocked.Add(ref current.Ticks, duration.Ticks);
            Interlocked.Increment(ref current.Commands);
        }
    }

    public void EndRequest(string method, string route, string status, TimeSpan duration, long bytes)
    {
        var db = _current.Value;
        _current.Value = null;
        var tags = new TagList { { "method", method }, { "route", route }, { "status_class", status } };
        _bytes.Add(bytes, tags);
        _routes.Record(method + " " + route, duration, bytes);
        if (duration > TimeSpan.FromSeconds(2))
            logger.LogInformation("Slow request {Method} {Route} {ElapsedMs}ms bytes={Bytes} dbMs={DbMs} commands={Commands}",
                method, route, duration.TotalMilliseconds, bytes, TimeSpan.FromTicks(db?.Ticks ?? 0).TotalMilliseconds,
                db?.Commands ?? 0);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromMinutes(15);
        _timer = clock.CreateTimer(_ => Publish(), null, interval, interval);
        return Task.CompletedTask;
    }

    private void Publish() => logger.LogInformation("Request costs {Routes} Queries {Queries}", _routes.Drain(), _queries.Drain());

    public Task StopAsync(CancellationToken cancellationToken) => _timer?.DisposeAsync().AsTask() ?? Task.CompletedTask;

    public void Dispose() => _timer?.Dispose();
}

internal sealed class CostWindow
{
    private readonly object _gate = new();
    private Dictionary<string, Totals> _totals = new(StringComparer.Ordinal);

    public void Record(string key, TimeSpan elapsed, long bytes)
    {
        lock (_gate)
        {
            if (!_totals.TryGetValue(key, out var totals))
            {
                if (_totals.Count >= 2048) key = "other";
                if (!_totals.TryGetValue(key, out totals)) _totals[key] = totals = new();
            }
            totals.Add(elapsed.TotalMilliseconds, bytes);
        }
    }

    public string Drain()
    {
        Dictionary<string, Totals> completed;
        lock (_gate)
        {
            completed = _totals;
            _totals = new(StringComparer.Ordinal);
        }
        return string.Join(" | ", completed.OrderByDescending(row => row.Value.Milliseconds)
            .ThenBy(row => row.Key, StringComparer.Ordinal).Take(15).Select(row => $"{row.Key} {row.Value}"));
    }

    private sealed class Totals
    {
        // Sparse upper bounds, millisecond resolution to 100 ms and two significant digits thereafter.
        private readonly Dictionary<int, long> _buckets = new();
        private long _count;
        private long _bytes;
        private double _max;
        public double Milliseconds { get; private set; }

        public void Add(double ms, long bytes)
        {
            _count++;
            _bytes += bytes;
            Milliseconds += ms;
            _max = Math.Max(_max, ms);
            var step = 1;
            while (step < 10_000_000 && ms > 100d * step) step *= 10;
            var bucket = (int)Math.Ceiling(Math.Min(ms, 1_000_000_000) / step) * step;
            _buckets[bucket] = _buckets.GetValueOrDefault(bucket) + 1;
        }

        public override string ToString()
        {
            var remaining = _count - _count / 20;
            var p95 = _buckets.OrderBy(b => b.Key).First(b => (remaining -= b.Value) <= 0).Key;
            return FormattableString.Invariant($"count={_count} meanMs={Milliseconds / _count:0.##} p95Ms={Math.Min(p95, _max):0.##} maxMs={_max:0.##} bytes={_bytes}");
        }
    }
}
