using System.Text.Json;

namespace Antiphon.SessionRunner;

/// <summary>Raw Claude JSONL receipt state for one native file binding. Mutated under the tailer lock.</summary>
internal sealed class ClaudeNativeArmReceipts
{
    internal const string Command = "/remote-control";
    internal const string QualifiedVersion = "2.1.327";
    private const string CommandName = "remote-control";
    private const string NameTag = "<command-name>/remote-control</command-name>";
    private const string MessageTag = "<command-message>remote-control</command-message>";
    private const string EmptyArgsTag = "<command-args></command-args>";
    private const string StdoutStart = "<local-command-stdout>";
    private const string StdoutEnd = "</local-command-stdout>";
    private const int MaxPendingCommands = 64;
    private const int MaxSeenUuids = 256;

    internal enum RowKind { Unqualified, Command, Stdout }
    internal readonly record struct Row(Guid Id, RowKind Kind, Guid ParentId = default);
    private readonly record struct Candidate(long Ordinal, NativeArmReceiptBinding? Binding);

    private readonly HashSet<Guid> _seen = [];
    private readonly Dictionary<Guid, Candidate> _pending = [];
    private NativeArmReceiptBinding? _enterBinding;
    private bool _overflowed;

    internal long RawOrdinal { get; private set; }
    internal NativeArmReceipt? Latest { get; private set; }

    internal void PinEnter(NativeArmReceiptBinding binding)
    {
        _enterBinding = binding;
        Latest = null;
    }

    internal string? ObserveRow(Row? row)
    {
        RawOrdinal = checked(RawOrdinal + 1);
        if (_overflowed || row is not { } native || _seen.Contains(native.Id))
            return null;
        if (_seen.Count == MaxSeenUuids)
            return DisableProof("seen-uuid-limit");

        // Even a rejected or orphaned native row consumes its UUID. Replaying it with
        // different metadata or a newly arrived parent cannot turn it into evidence.
        _seen.Add(native.Id);
        if (native.Kind == RowKind.Command)
        {
            if (_pending.Count == MaxPendingCommands)
                return DisableProof("pending-command-limit");
            _pending.Add(native.Id, new(RawOrdinal, _enterBinding));
        }
        else if (native.Kind == RowKind.Stdout && _pending.Remove(native.ParentId, out var command)
            && _enterBinding is { } binding && command.Binding == binding
            && (Latest is null || command.Ordinal > Latest.CommandOrdinal))
        {
            Latest = new(binding, command.Ordinal, RawOrdinal);
        }
        return null;
    }

    private string DisableProof(string reason)
    {
        _overflowed = true;
        _pending.Clear();
        _seen.Clear();
        Latest = null;
        return reason;
    }

    internal static Row? Classify(JsonElement root)
    {
        if (!IsString(root, "type", "system") || !IsString(root, "subtype", "local_command")
            || !HasUniqueKeys(root) || !root.TryGetProperty("uuid", out var uuid) || !TryReadUuid(uuid, out var id))
            return null;

        var rejected = new Row(id, RowKind.Unqualified);
        if (!IsString(root, "version", QualifiedVersion))
            return rejected;

        var parent = Guid.Empty;
        if (root.TryGetProperty("parentUuid", out var parentUuid) && parentUuid.ValueKind != JsonValueKind.Null
            && !TryReadUuid(parentUuid, out parent))
            return rejected;

        var hasCommandRun = root.TryGetProperty("commandRun", out var commandRun);
        if (hasCommandRun && (commandRun.ValueKind != JsonValueKind.Object || !HasUniqueKeys(commandRun)
            || !IsString(commandRun, "command", CommandName) || !IsString(commandRun, "args", "")))
            return rejected;

        if (!root.TryGetProperty("content", out var content))
            return hasCommandRun ? new(id, RowKind.Command) : rejected;
        if (content.ValueKind != JsonValueKind.String)
            return rejected;

        var text = content.GetString().AsSpan();
        if (text.StartsWith(StdoutStart, StringComparison.Ordinal))
        {
            return hasCommandRun && parent != Guid.Empty && parent != id
                && text.EndsWith(StdoutEnd, StringComparison.Ordinal)
                ? new(id, RowKind.Stdout, parent) : rejected;
        }

        if (text.StartsWith(NameTag, StringComparison.Ordinal))
        {
            var message = text[NameTag.Length..].TrimStart();
            if (message.StartsWith(MessageTag, StringComparison.Ordinal)
                && message[MessageTag.Length..].TrimStart().SequenceEqual(EmptyArgsTag))
                return new(id, RowKind.Command);
        }
        return rejected;
    }

    private static bool IsString(JsonElement element, string key, string value) =>
        element.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String
        && field.ValueEquals(value);

    private static bool TryReadUuid(JsonElement value, out Guid id)
    {
        id = default;
        return value.ValueKind == JsonValueKind.String && value.GetString() is { Length: 36 } text
            && Guid.TryParseExact(text, "D", out id) && id != Guid.Empty;
    }

    private static bool HasUniqueKeys(JsonElement element)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in element.EnumerateObject())
        {
            if (!keys.Add(field.Name))
                return false;
        }
        return true;
    }
}
