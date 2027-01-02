using System.Text;
using System.Text.Json;
using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Checkpoints;

public sealed class RunStateStore
{
    private readonly CheckpointCleanupContext _context;
    private readonly object _publicationGate = new();

    public RunStateStore() : this(CheckpointCleanupDefaults.Context) { }
    public RunStateStore(CheckpointCleanupContext context) => _context = context;

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private const string HistoryEnd = "{\"historyLimitReached\":true}\n";
    private string? _historyPath;
    private long _remaining;
    private JsonElement _previous;

    public string? Write(string path, RunState state)
    {
        // Scheduler and row continuations share this store. Keep serialization,
        // replacement verification, custody recording and history in one publication.
        lock (_publicationGate)
            return WriteCore(path, state);
    }

    private string? WriteCore(string path, RunState state)
    {
        if (string.IsNullOrEmpty(state.ToolOwner))
            state.ToolOwner = SafeWrite.Marker;
        var directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".";
        var write = new CheckpointWrite(_context);
        var ownership = write.Under(directory, state.RunId, WriteKind.ToolOwnedReplaceable);
        var history = Path.Combine(directory, "state.history.jsonl");
        var json = JsonSerializer.Serialize(state, Json);
        for (var attempt = 0; ; attempt++)
        {
            // A read-only destination is a permanent policy refusal, not contention.
            if (_context.Io.FileExists(path) && (_context.Io.Attributes(path) & FileAttributes.ReadOnly) != 0)
                return "read-only";
            try
            {
                var refusal = write.Text(path, json, ownership);
                if (refusal is not null)
                    return refusal;
                break;
            }
            catch (Exception ex) when (attempt < 5 && IsContention(ex))
            {
                _context.Delay(TimeSpan.FromMilliseconds(50 << attempt));
            }
        }
        try
        {
            AppendHistory(write, ownership, history, json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // An append can fail after writing. Resume with a fresh byte count and snapshot.
            _historyPath = null;
        }

        return null;
    }

    // The starter, executor and terminal recovery each begin with a full snapshot. Only the
    // current writer owns subsequent appends. History is diagnostic, state.json is authoritative.
    private void AppendHistory(CheckpointWrite write, WriteOwnership ownership, string path, string json)
    {
        if (_historyPath != path)
        {
            var io = _context.Io;
            var length = io.FileExists(path) ? io.Length(path) : 0;
            _remaining = EvidenceContentPolicy.FileLimit(io.EnvironmentVariable) - length;
            _previous = default;
            _historyPath = path;
            // A crash can leave the last history line without a line end. Close it before the next snapshot.
            if (length > 0 && !EndsWithLineEnd(io, path))
            {
                if (_remaining < HistoryEnd.Length + 1 || write.Append(path, "\n", ownership) is not null)
                {
                    _historyPath = null;
                    return;
                }
                _remaining--;
            }
        }
        if (_remaining < HistoryEnd.Length)
            return;

        // Compare the exact publication, never the mutable scheduler objects.
        var current = JsonSerializer.Deserialize<JsonElement>(json);
        var line = (_previous.ValueKind == JsonValueKind.Undefined
            ? JsonSerializer.Serialize(current)
            : JsonSerializer.Serialize(Changes(_previous, current))) + "\n";
        var bytes = Encoding.UTF8.GetByteCount(line);
        if (bytes > _remaining - HistoryEnd.Length)
        {
            _remaining = 0;
            write.Append(path, HistoryEnd, ownership);
        }
        else if (write.Append(path, line, ownership) is null)
        {
            _remaining -= bytes;
            _previous = current;
        }
    }

    // A changed value replaces the old one, including null. Stable-length progress arrays
    // use zero-based index replacements so a finished row is recorded only once.
    private static Dictionary<string, object> Changes(JsonElement previous, JsonElement current)
    {
        var changes = new Dictionary<string, object> { ["delta"] = true };
        foreach (var property in current.EnumerateObject())
        {
            var value = property.Value;
            if (!previous.TryGetProperty(property.Name, out var before))
            {
                changes[property.Name] = value;
                continue;
            }
            if (value.ValueKind == JsonValueKind.Array && before.ValueKind == JsonValueKind.Array
                && value.GetArrayLength() == before.GetArrayLength())
            {
                var entries = new Dictionary<int, JsonElement>();
                var index = 0;
                foreach (var (oldItem, item) in before.EnumerateArray().Zip(value.EnumerateArray()))
                {
                    if (!JsonElement.DeepEquals(oldItem, item))
                        entries[index] = item;
                    index++;
                }
                if (entries.Count > 0)
                    changes[property.Name] = entries;
            }
            else if (!JsonElement.DeepEquals(before, value))
                changes[property.Name] = value;
        }
        return changes;
    }

    private static bool EndsWithLineEnd(ICheckpointCleanupIo io, string path)
    {
        using var stream = io.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length == 0)
            return true;
        stream.Position = stream.Length - 1;
        return stream.ReadByte() == '\n';
    }

    public RunState? TryRead(string path) => TryRead(path, out _);

    private static bool IsContention(Exception failure)
    {
        if (failure is UnauthorizedAccessException)
            return true;
        if (failure is not IOException)
            return false;
        // 1175/1176/1177 are ReplaceFileW outcomes that can drop or rename the destination.
        if (failure.HResult is unchecked((int)0x80070005) or unchecked((int)0x80070020) or unchecked((int)0x80070021)
            or unchecked((int)0x80070497) or unchecked((int)0x80070498) or unchecked((int)0x80070499))
            return true;
        // ReceiptFile retains the typed native failure when adding path context.
        return failure.InnerException is { } inner && IsContention(inner);
    }

    public RunState? TryRead(string path, out string? refusal) => TryRead(path, out refusal, CancellationToken.None);

    public RunState? TryRead(string path, out string? refusal, CancellationToken cancellationToken)
    {
        refusal = null;
        try
        {
            var json = ReceiptFile.ReadText(_context, path, cancellationToken);
            if (string.IsNullOrWhiteSpace(json))
                return null;
            return ReceiptJson.Parse<RunState>(json, Json);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            refusal = "state-receipt-unreadable: " + ex.Message;
            return null;
        }
    }
}
