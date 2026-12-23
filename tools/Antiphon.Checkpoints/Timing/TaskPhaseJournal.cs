using System.Text.Json;
using Antiphon.Checkpoints.Coverage;

namespace Antiphon.Checkpoints;

// One immutable batch per invocation. Renaming the durable stage preserves event IDs even
// if the writer dies before the terminal marker or loses the acknowledgement.
internal sealed class TaskPhaseJournal(string run, Guid task, TimeProvider time,
    long rootBytes = TaskPhaseJournal.RootBytes, int shards = TaskPhaseJournal.Shards)
{
    internal const int Shards = 16;
    internal const int RootBytes = 512 * 1024 * 1024;
    internal const int Days = 14;
    internal const string Final = "checkpoint-v1.jsonl";
    internal const string Stage = "checkpoint-v1.pending";
    private string Root => Path.GetDirectoryName(run)!;
    private string DirectoryPath => Path.Combine(Root, "timing", task.ToString("D"), Path.GetFileName(run));
    internal static bool Fits(int bytes, int records) =>
        bytes <= TaskPhase.MaxBytes && records <= TaskPhase.MaxRecords;

    internal sealed record Shard(string Path, Guid Task, long Size, DateTime LastWrite, bool Finalized);

    internal static bool Admitted(string root)
    {
        // Reject existing links, including dangling ones, before creating new components.
        var dir = new DirectoryInfo(root);
        while (!dir.Exists)
        {
            if (dir.LinkTarget != null || dir.Parent == null) return false;
            dir = dir.Parent;
        }
        return ContainedCleanup.SafeAncestors(dir.FullName);
    }

    // Only the two reserved leaves below a canonical task ID can be timing shards. No
    // recursive descent, even when the results root also contains archives and receipts.
    internal static List<Shard> Inventory(string root, CancellationToken ct)
    {
        var result = new List<Shard>();
        var remaining = 32768;
        var timing = Path.Combine(root, "timing");
        if (!Directory.Exists(timing)) return result;
        if (File.GetAttributes(timing).HasFlag(FileAttributes.ReparsePoint)) throw new TimingRootException("timing-refused");
        foreach (var taskDir in Directory.EnumerateDirectories(timing))
        {
            ct.ThrowIfCancellationRequested();
            if (--remaining < 0) throw new TimingReadBoundException();
            if (!Guid.TryParseExact(Path.GetFileName(taskDir), "D", out var id)
                || File.GetAttributes(taskDir).HasFlag(FileAttributes.ReparsePoint)) continue;
            foreach (var dir in Directory.EnumerateDirectories(taskDir))
            {
                ct.ThrowIfCancellationRequested();
                if (--remaining < 0) throw new TimingReadBoundException();
                if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint)) continue;
                foreach (var name in new[] { Stage, Final })
                {
                    var file = new FileInfo(Path.Combine(dir, name));
                    if (file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        result.Add(new(file.FullName, id, file.Length, file.LastWriteTimeUtc, name == Final));
                }
            }
        }
        return result;
    }

    internal IReadOnlyList<Shard> Victims(List<Shard> existing, int bytes)
    {
        long size = existing.Sum(s => s.Size) + bytes;
        var cutoff = time.GetUtcNow().UtcDateTime.AddDays(-Days);
        List<Shard> victims = [];
        foreach (var old in existing.Where(s => s.Finalized).OrderBy(s => s.LastWrite).Take(32))
        {
            if (old.LastWrite > cutoff && size <= rootBytes) break;
            victims.Add(old);
            size -= old.Size;
        }
        return victims;
    }

    internal async Task WriteAsync(byte[] events, byte[] terminal, CancellationToken ct, TimingFault fault = TimingFault.None)
    {
        var directory = DirectoryPath;
        if (!Admitted(directory) || fault == TimingFault.BeforeSpool) throw new TimingRootException("timing-refused");
        if (events.Length > TaskPhase.MaxBytes - terminal.Length
            || !Fits(events.Length + terminal.Length, events.AsSpan().Count((byte)10) + 1))
            throw new TimingReadBoundException();
        var bytes = events.Length + terminal.Length;
        var root = Root;
        using var gate = await TimingJournal.LockAsync(Path.Combine(root, ".build-observation.lock"), ct);
        var existing = Inventory(root, ct);
        var victims = Victims(existing, bytes);
        var retained = existing.Except(victims).ToList();
        var same = retained.Where(s => s.Task == task).ToList();
        if (retained.Sum(s => s.Size) + bytes > rootBytes || same.Count >= shards
            || !BuildObservationReplay.WithinTaskBudget(run, same.Count + 1, checked((int)same.Sum(s => s.Size) + bytes), ct))
            throw new TimingReadBoundException();
        foreach (var old in victims)
        {
            File.Delete(old.Path);
            var parent = Path.GetDirectoryName(old.Path)!;
            if (!Directory.EnumerateFileSystemEntries(parent).Any()) Directory.Delete(parent);
            var owner = Path.GetDirectoryName(parent)!;
            if (!Directory.EnumerateFileSystemEntries(owner).Any()) Directory.Delete(owner);
        }
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, Stage);
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(events);
            stream.Flush(true);
            if (fault == TimingFault.AfterSpoolBeforeAppend) throw new TimingPersistenceException("unpublished");
            ct.ThrowIfCancellationRequested();
            stream.Write(terminal);
            stream.Flush(true);
        }
        if (fault == TimingFault.AfterFlushBeforeAck) throw new TimingPersistenceException("unacknowledged");
        File.Move(path, Path.Combine(directory, Final));
    }

    internal (TaskPhase[] Events, bool Complete) Read(CancellationToken ct)
    {
        var path = Path.Combine(DirectoryPath, Final);
        var complete = File.Exists(path);
        if (!complete) path = Path.Combine(DirectoryPath, Stage);
        if (!File.Exists(path)) return ([], false);
        var bytes = ConfinedFileReader.ReadBytes(Root, path, TaskPhase.MaxBytes, cancellationToken: ct);
        var records = new List<TaskPhase>();
        ReadOnlySpan<byte> remaining = bytes;
        while (remaining.IndexOf((byte)'\n') is >= 0 and var length)
        {
            if (records.Count == TaskPhase.MaxRecords) throw new TimingReadBoundException();
            var item = JsonSerializer.Deserialize<TaskPhase>(remaining[..length], TaskPhase.Json);
            if (item == null || item.TaskId != task || !item.ValidCheckpoint()) throw new TimingIntegrityException("invalid-stage");
            records.Add(item);
            remaining = remaining[(length + 1)..];
        }
        return (records.DistinctBy(p => p.EventId).ToArray(),
            complete && remaining.IsEmpty && records.LastOrDefault()?.Phase == "terminal");
    }
}
