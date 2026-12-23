using System.Text.Json;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Infrastructure.Data;

namespace Antiphon.Server.Application.Services;

internal static class TaskTimingInput
{
    internal const int ReadSeconds = 2;

    internal static ValidationException Invalid() => new("timing", "Invalid or incomplete timing batch.");

    internal static async Task<string> AcceptAsync(TaskTimingStore store, TimingOwner owner, byte[] bytes,
        string? digest, bool imported, CancellationToken ct)
    {
        if (bytes.Length is 0 or > TaskPhase.MaxBytes || !TaskPhase.Hash(digest) || TaskPhase.Digest(bytes) != digest)
            throw Invalid();
        TaskPhase[] records;
        try
        {
            if (imported && IsLegacy(bytes))
            {
                var legacy = Legacy(owner.Id, bytes);
                return await store.MergeAsync(owner, new(digest!, "legacy", [legacy]), ct);
            }
            records = Parse(bytes, ct);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        { throw Invalid(); }
        var attempt = await store.BindAsync(owner, records[0], ct);
        var batch = new TaskTimingBatch(digest!, imported ? "import" : "checkpoint",
            records.Select(e => e with { Attempt = attempt }).ToArray());
        return await store.MergeAsync(owner, batch, ct);
    }

    internal static TaskPhase[] Parse(ReadOnlySpan<byte> bytes, CancellationToken ct)
    {
        var records = new List<TaskPhase>();
        var ids = new HashSet<Guid>();
        while (!bytes.IsEmpty)
        {
            ct.ThrowIfCancellationRequested();
            int line = bytes.IndexOf((byte)'\n');
            if (line <= 0 || records.Count >= TaskPhase.MaxRecords) throw Invalid();
            var item = JsonSerializer.Deserialize<TaskPhase>(bytes[..line], TaskPhase.Json);
            bytes = bytes[(line + 1)..];
            if (item == null || !item.ValidCheckpoint() || item.Sequence != records.Count + 1
                || !ids.Add(item.EventId) || (item.Phase == "terminal") != bytes.IsEmpty) throw Invalid();
            if (records.Count != 0)
            {
                var first = records[0];
                if ((first.TaskId, first.AttemptId, first.Attempt, first.Producer, first.RunId) !=
                    (item.TaskId, item.AttemptId, item.Attempt, item.Producer, item.RunId)) throw Invalid();
            }
            records.Add(item);
        }
        if (records.Count == 0) throw Invalid();
        return records.ToArray();
    }

    private static bool IsLegacy(byte[] bytes)
    {
        var reader = new Utf8JsonReader(bytes);
        using var doc = JsonDocument.ParseValue(ref reader);
        return doc.RootElement.TryGetProperty("schemaVersion", out _);
    }

    // A receipt predating task journals has no reliable lease or session. The operator pins
    // its bytes under the task. Only its measured envelope is available for attribution.
    private static TaskPhase Legacy(Guid id, byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        var root = doc.RootElement;
        var run = root.GetProperty("runId").GetString();
        if (!TaskPhase.Run(run) || root.GetProperty("schemaVersion").GetInt32() is < 1 or > 3
            || root.TryGetProperty("taskId", out var task) && task.GetGuid() != id
            || root.GetProperty("rows").GetArrayLength() > TaskPhase.MaxRecords) throw Invalid();
        var start = root.GetProperty("startedAt").GetDateTimeOffset();
        var end = root.GetProperty("endedAt").GetDateTimeOffset();
        var wall = root.GetProperty("wallSeconds").GetDouble();
        if (end < start || wall is < 0 or > 604800) throw Invalid();
        return new(id, null, null, "legacy", run, 1, Guid.NewGuid(), "checkpoint-wall", start, end, wall, "partial");
    }
}
