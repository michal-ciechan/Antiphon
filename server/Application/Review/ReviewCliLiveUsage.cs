using System.Text.Json;

namespace Antiphon.Server.Application.Review;

/// <summary>Accumulates usage reported by one reviewer process. The runner owns synchronization.</summary>
internal sealed class ReviewCliLiveUsage
{
    private readonly Dictionary<string, (long Input, long Output)> _messages = new(StringComparer.Ordinal);

    public string? Model { get; private set; }
    public long InputTokens { get; private set; }
    public long OutputTokens { get; private set; }

    /// <summary>
    /// GitHub #162: the process has produced its first output event: any event but the start-up ones (Claude Code's
    /// <c>system</c>, Codex's <c>thread.started</c> and <c>turn.started</c>), which come before the provider has the request.
    /// From then on the provider has processed the prompt, so its prefix is in the provider's prompt cache.
    /// </summary>
    public bool HasOutput { get; private set; }

    public void Capture(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var entry = document.RootElement;
            var type = String(entry, "type");
            if (type is not (null or "system" or "thread.started" or "turn.started"))
                HasOutput = true;
            switch (type)
            {
                case "assistant":
                    var message = Property(entry, "message");
                    Model = String(message, "model") ?? Model;
                    if (String(message, "id") is { } id && Property(message, "usage") is { ValueKind: JsonValueKind.Object } usage)
                    {
                        var previous = _messages.GetValueOrDefault(id);
                        var current = Read(usage);
                        var input = Math.Max(previous.Input, current.Input);
                        var output = Math.Max(previous.Output, current.Output);
                        _messages[id] = (input, output);
                        InputTokens += input - previous.Input;
                        OutputTokens += output - previous.Output;
                    }
                    break;
                case "turn.completed":
                    var turn = Read(Property(entry, "usage"));
                    InputTokens += turn.Input;
                    OutputTokens += turn.Output;
                    break;
                case "result" when Property(entry, "usage") is { ValueKind: JsonValueKind.Object } total:
                    (InputTokens, OutputTokens) = Read(total);
                    break;
            }
        }
        catch (JsonException)
        {
            // Some profiles also write non-event lines to stdout.
        }
    }

    private static (long Input, long Output) Read(JsonElement usage) =>
        (Number(usage, "input_tokens") + Number(usage, "cache_creation_input_tokens") + Number(usage, "cache_read_input_tokens"),
            Number(usage, "output_tokens"));

    private static JsonElement Property(JsonElement entry, string key) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(key, out var value) ? value : default;

    private static string? String(JsonElement entry, string key) =>
        Property(entry, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static long Number(JsonElement entry, string key) =>
        Property(entry, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var count) ? count : 0;
}
