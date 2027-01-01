using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Antiphon.Nightly;

/// <summary>Merge completed intervals before ranking. Per-interval top lists and p95s cannot be combined.</summary>
public static class RequestCostReport
{
    private const string Marker = "Request cost data v1 ";
    private sealed record Window(DateTimeOffset End, Dictionary<string, Sample> Routes, Dictionary<string, Sample> Queries);
    private sealed record Sample(double Milliseconds, double Max, long Bytes, Dictionary<int, long> Buckets);

    public static int Print(IEnumerable<string> lines, string last, DateTimeOffset until, TextWriter output)
    {
        var since = until - (last switch
        {
            "hour" => TimeSpan.FromHours(1),
            "day" => TimeSpan.FromDays(1),
            _ => throw new NightlyUsageException("--last requires hour or day")
        });
        var routes = new Dictionary<string, Sample>(StringComparer.Ordinal);
        var queries = new Dictionary<string, Sample>(StringComparer.Ordinal);
        var windows = 0;
        foreach (var line in lines)
        {
            var start = line.IndexOf(Marker, StringComparison.Ordinal);
            if (start < 0) continue;
            // Serilog appends structured properties after the message.
            var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(line[(start + Marker.Length)..]));
            var data = JsonSerializer.Deserialize<Window>(ref reader);
            if (data.End <= since || data.End > until) continue;
            windows++;
            Merge(routes, data.Routes);
            Merge(queries, data.Queries);
        }
        output.WriteLine(FormattableString.Invariant($"Windows={windows} ends in ({since:u}, {until:u}]"));
        if (windows == 0) return 1;
        Table("Routes", routes, output);
        Table("Queries", queries, output);
        return 0;
    }

    private static void Merge(Dictionary<string, Sample> into, Dictionary<string, Sample> rows)
    {
        foreach (var (key, sample) in rows)
        {
            if (!into.TryGetValue(key, out var previous))
            {
                into[key] = sample;
                continue;
            }
            foreach (var (ms, count) in sample.Buckets)
                previous.Buckets[ms] = previous.Buckets.GetValueOrDefault(ms) + count;
            into[key] = new Sample(previous.Milliseconds + sample.Milliseconds, Math.Max(previous.Max, sample.Max),
                previous.Bytes + sample.Bytes, previous.Buckets);
        }
    }

    private static void Table(string title, Dictionary<string, Sample> rows, TextWriter output)
    {
        output.WriteLine($"{title}\tcount\ttotalMs\tmeanMs\tp95Ms\tmaxMs\tbytes");
        foreach (var (key, row) in rows.OrderByDescending(r => r.Value.Milliseconds)
            .ThenBy(r => r.Key, StringComparer.Ordinal).Take(15))
        {
            var count = row.Buckets.Values.Sum();
            var remaining = count - count / 20;
            var p95 = row.Buckets.OrderBy(b => b.Key).First(b => (remaining -= b.Value) <= 0).Key;
            output.WriteLine(FormattableString.Invariant($"{key}\t{count}\t{row.Milliseconds:0.##}\t{row.Milliseconds / count:0.##}\t{Math.Min(p95, row.Max):0.##}\t{row.Max:0.##}\t{row.Bytes}"));
        }
    }
}
