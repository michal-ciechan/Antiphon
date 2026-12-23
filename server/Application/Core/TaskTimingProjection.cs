using System.Text.Json;

namespace Antiphon.Server.Application.Core;

internal sealed record TaskTimingBatch(string Digest, string Origin, TaskPhase[] Events)
{
    public static TaskTimingBatch[] Decode(string json) =>
        JsonSerializer.Deserialize<TaskTimingBatch[]>(json, TaskPhase.Json) ?? [];

    internal bool SameKey(TaskTimingBatch other)
    {
        var a = Events[0];
        var b = other.Events[0];
        if (a.Producer == "server" && b.Producer == "server") return a.EventId == b.EventId;
        return (a.Producer, a.RunId, a.AttemptId, a.Attempt, a.OperationId) ==
               (b.Producer, b.RunId, b.AttemptId, b.Attempt, b.OperationId);
    }
}

internal sealed record TaskWall(double? ElapsedSeconds, double? AdmissionOnlySeconds,
    double? ActiveSeconds, double? AttributedSeconds, double? UnattributedSeconds);

internal sealed record TaskTimingProjection(TaskWall Wall, TaskPhase[] Events,
    Dictionary<string, double> Phases, double? AgeSeconds)
{
    internal static TaskTimingProjection Reduce(IEnumerable<TaskPhase> source, DateTimeOffset start,
        DateTimeOffset? end, DateTimeOffset now, bool aligned, double? admissionOnly = null)
    {
        var events = source.DistinctBy(e => (e.TaskId, e.AttemptId, e.Attempt, e.RunId, e.Producer, e.EventId)).ToArray();
        var costs = events.Where(e => e.DurationSeconds.HasValue && e.Phase != "terminal")
            .GroupBy(e => e.Phase).ToDictionary(g => g.Key, g => g.Sum(e => e.DurationSeconds!.Value));
        double? elapsed = end >= start ? (end.Value - start).TotalSeconds : null;
        var unknown = new TaskWall(elapsed, admissionOnly, null, null, null);
        var open = events.Where(e => e.EndedAt == null).Min(e => (DateTimeOffset?)e.StartedAt);
        double? age = open.HasValue && now >= open ? (now - open.Value).TotalSeconds : null;
        if (!aligned || elapsed == null) return new(unknown, events, costs, age);

        // Sweep once. Parent envelopes and lease holds describe a population, not active work.
        var edges = new List<(DateTimeOffset At, int Work, int Wait)>();
        foreach (var e in events)
        {
            if (e.Phase is "terminal" or "hold" or "producer" || e.EndedAt is not { } finish || e.DurationSeconds == null)
                continue;
            if (finish < e.StartedAt || Math.Abs((finish - e.StartedAt).TotalSeconds - e.DurationSeconds.Value) > 2)
                return new(unknown, events, costs, age);
            var left = e.StartedAt < start ? start : e.StartedAt;
            var right = finish > end.Value ? end.Value : finish;
            if (right <= left) continue;
            var wait = e.Phase == "slot-wait" ? 1 : 0;
            edges.Add((left, 1 - wait, wait));
            edges.Add((right, wait - 1, -wait));
        }
        int working = 0, waiting = 0;
        double active = 0, idle = 0;
        var last = start;
        foreach (var edge in edges.OrderBy(e => e.At))
        {
            if (working > 0) active += (edge.At - last).TotalSeconds;
            else if (waiting > 0) idle += (edge.At - last).TotalSeconds;
            working += edge.Work;
            waiting += edge.Wait;
            last = edge.At;
        }
        var admission = admissionOnly ?? idle;
        var attributed = active + admission;
        if (attributed > elapsed + 0.001) return new(unknown, events, costs, age);
        return new(new(elapsed, admission, active, attributed, Math.Max(0, elapsed.Value - attributed)), events, costs, age);
    }
}
