using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Files;

// A single server owns this diagnostic directory. Only finalized, uniquely named shards
// participate in rotation. Out-of-band writes under the admitted root are unsupported.
public sealed class TaskTimingEvidence(IOptions<DelegationSettings> settings, TimeProvider clock)
{
    private readonly SemaphoreSlim _gate = new(1);
    private readonly PriorityQueue<(string Path, Guid Task, long Bytes), DateTime> _oldest = new();
    private readonly Dictionary<Guid, int> _counts = [];
    private long _bytes;
    // At most one directory per shard. Keep startup enumeration below its bound.
    internal int ShardLimit { get; init; } = 32000;
    private string? _root;

    private void Track(FileInfo file, Guid task)
    {
        _bytes += file.Length;
        _counts[task] = _counts.GetValueOrDefault(task) + 1;
        _oldest.Enqueue((file.FullName, task, file.Length), file.LastWriteTimeUtc);
    }

    private string Open(CancellationToken ct)
    {
        var configured = settings.Value.ReportStorageRoot;
        var parent = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Antiphon")
            : configured;
        if (!Path.IsPathFullyQualified(parent)) throw new IOException();
        var root = Path.Combine(parent, "timing");
        for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent)
            if (dir.LinkTarget != null) throw new IOException();
        var folder = Directory.CreateDirectory(root);
        _oldest.Clear();
        _counts.Clear();
        _bytes = 0;
        int remaining = 65536;
        foreach (var dir in folder.EnumerateDirectories())
        {
            ct.ThrowIfCancellationRequested();
            if (--remaining <= 0) throw new IOException();
            if (!Guid.TryParseExact(dir.Name, "D", out var task)) continue;
            if (dir.LinkTarget != null) throw new IOException();
            if (!dir.EnumerateFileSystemInfos().Any()) { dir.Delete(); continue; }
            foreach (var file in dir.EnumerateFiles("server-*.jsonl"))
            {
                if (--remaining <= 0) throw new IOException();
                if (file.LinkTarget == null && Guid.TryParseExact(file.Name[7..^6], "N", out _))
                    Track(file, task);
            }
        }
        return root;
    }

    internal async Task WriteAsync(Guid task, Guid eventId, byte[] bytes, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var root = _root ??= Open(ct);
            var cutoff = clock.GetUtcNow().UtcDateTime.AddDays(-14);
            const long capacity = 512L * 1024 * 1024;
            for (var i = 0; i < 32 && _oldest.TryPeek(out var item, out var timestamp)
                && (timestamp <= cutoff || _bytes + bytes.Length > capacity || _oldest.Count >= ShardLimit); i++)
            {
                ct.ThrowIfCancellationRequested();
                File.Delete(item.Path);
                _oldest.Dequeue();
                _bytes -= item.Bytes;
                if (--_counts[item.Task] == 0)
                {
                    _counts.Remove(item.Task);
                    var parent = Path.GetDirectoryName(item.Path)!;
                    if (!Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
                }
            }
            if (_oldest.Count >= ShardLimit || _bytes + bytes.Length > capacity || _counts.GetValueOrDefault(task) >= 16 || bytes.Length > TaskPhase.MaxBytes)
                return;
            var dir = Directory.CreateDirectory(Path.Combine(root, task.ToString("D")));
            var path = Path.Combine(dir.FullName, $"server-{eventId:N}.jsonl");
            var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try { await using (file) await file.WriteAsync(bytes, ct); }
            finally { Track(new FileInfo(path), task); }
        }
        finally { _gate.Release(); }
    }
}
