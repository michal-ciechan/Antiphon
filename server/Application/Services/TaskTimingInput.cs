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
        string? digest, bool imported, CancellationToken ct, bool staged = false)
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
            records = Parse(bytes, ct, staged, imported ? store.ImportRecordRead : null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        { throw Invalid(); }
        var attempt = await store.BindAsync(owner, records[0], digest!, imported, ct);
        if (attempt == null) return "replay";
        var batch = new TaskTimingBatch(digest!, staged ? "pending" : imported ? "import" : "checkpoint",
            records.Select(e => e with { Attempt = attempt }).ToArray());
        return await store.MergeAsync(owner, batch, ct);
    }

    internal static TaskPhase[] Parse(ReadOnlySpan<byte> bytes, CancellationToken ct, bool staged = false, Action<int>? recordRead = null)
    {
        try { return TaskPhase.ReadJournal(bytes, staged, ct, recordRead); }
        catch (InvalidDataException) { throw Invalid(); }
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
