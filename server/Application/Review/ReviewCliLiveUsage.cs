using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Review;

/// <summary>Accumulates usage reported by one reviewer process. The runner owns synchronization.</summary>
internal sealed class ReviewCliLiveUsage
{
    /// <summary>GitHub #164: the partial text kept for a capped call, at most this many characters (the latest ones).</summary>
    private const int MaxText = 1_000_000;

    private readonly Dictionary<string, Tokens> _messages = new(StringComparer.Ordinal);
    private readonly HashSet<string> _turns = new(StringComparer.Ordinal);
    private readonly HashSet<string> _toolIds = new(StringComparer.Ordinal);
    private readonly SortedDictionary<string, int> _tools = new(StringComparer.Ordinal);
    private readonly StringBuilder _text = new();
    private Tokens _total;
    private string? _firstId;
    private Tokens? _first;
    private string? _lastId;
    private Tokens? _last;
    private long _pendingChars;
    private bool _awaiting;

    /// <summary>
    /// GitHub #162 follow-up: the first turn's input against the provider's prompt cache (Claude Code's first assistant message, Codex's
    /// first <c>turn.completed</c>): read from the cache, written to it, sent uncached. Null before it is reported.
    /// </summary>
    public (long Read, long Write, long Uncached)? FirstTurn => _first is { } first ? (first.CacheRead, first.CacheWrite, first.Fresh) : null;

    public string? Model { get; private set; }
    public long InputTokens => _total.Input;
    public long OutputTokens => _total.Output;

    /// <summary>
    /// GitHub #164: the agent turns so far: Claude Code's assistant messages (one per model response), Codex's tool calls (its items
    /// other than messages and reasoning).
    /// </summary>
    public int Turns { get; private set; }

    /// <summary>
    /// GitHub #201: the tool calls so far: Claude Code's <c>tool_use</c> blocks (once per block id), Codex's tool items (by item type).
    /// </summary>
    public int ToolCalls { get; private set; }

    /// <summary>GitHub #201: <see cref="ToolCalls"/> by tool name (Claude Code) or item type (Codex).</summary>
    public IReadOnlyDictionary<string, int> Tools => _tools;

    /// <summary>GitHub #164: every text block the model wrote so far, in order (Claude Code assistant text, Codex agent messages).</summary>
    public string Text => _text.ToString();

    /// <summary>
    /// GitHub #162: the process has produced its first output event: any event but the start-up ones (Claude Code's
    /// <c>system</c>, Codex's <c>thread.started</c> and <c>turn.started</c>), which come before the provider has the request.
    /// From then on the provider has processed the prompt, so its prefix is in the provider's prompt cache.
    /// </summary>
    public bool HasOutput { get; private set; }

    /// <summary>
    /// GitHub #279: Claude Code sent the latest turn's tool results back and no assistant message has answered them yet, so a request
    /// is in flight. Its input is estimated: the latest turn's whole input, read again from the prompt cache, plus that turn's output
    /// and the tool results (about four characters a token), fresh. Null when no request is in flight.
    /// </summary>
    public (long CacheRead, long Fresh)? InFlight =>
        _awaiting && _last is { } last ? (last.Input, last.Output + CliReviewAgentRunner.EstimatedTokens((int)Math.Min(int.MaxValue, _pendingChars))) : null;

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
                    if (String(message, "id") is { } id)
                    {
                        if (_turns.Add(id))
                        {
                            Turns++;
                            // GitHub #279: this message answers the request that carried the tool results.
                            (_lastId, _last, _pendingChars, _awaiting) = (id, null, 0, false);
                        }
                        if (Property(message, "usage") is { ValueKind: JsonValueKind.Object } usage)
                        {
                            var previous = _messages.GetValueOrDefault(id);
                            var current = Tokens.Max(previous, Read(usage));
                            _messages[id] = current;
                            _total = _total.Add(current).Subtract(previous);
                            _firstId ??= id;
                            if (_firstId == id)
                                _first = current;
                            if (_lastId == id)
                                _last = current;
                        }
                    }

                    if (Property(message, "content") is { ValueKind: JsonValueKind.Array } content)
                    {
                        foreach (var block in content.EnumerateArray())
                        {
                            if (String(block, "type") == "text" && String(block, "text") is { Length: > 0 } text)
                                AppendText(text);
                            // GitHub #201: a tool call; the same block seen again (same id) is not counted twice.
                            else if (String(block, "type") == "tool_use" && (String(block, "id") is not { } toolId || _toolIds.Add(toolId)))
                                AddTool(String(block, "name"));
                        }
                    }

                    break;
                case "user" when Property(Property(entry, "message"), "content") is { ValueKind: JsonValueKind.Array } blocks:
                    // GitHub #279: tool results Claude Code sends back with its next request.
                    foreach (var block in blocks.EnumerateArray())
                    {
                        if (String(block, "type") != "tool_result")
                            continue;
                        _pendingChars += Chars(Property(block, "content"));
                        _awaiting = _lastId is not null;
                    }

                    break;
                case "item.started" when Property(entry, "item") is { ValueKind: JsonValueKind.Object } item
                                         && String(item, "type") is not (null or "agent_message" or "reasoning") and var itemType:
                    Turns++;
                    AddTool(itemType);
                    break;
                case "item.completed" when Property(entry, "item") is { ValueKind: JsonValueKind.Object } item
                                           && String(item, "type") == "agent_message" && String(item, "text") is { Length: > 0 } said:
                    AppendText(said);
                    break;
                case "turn.completed":
                    // Codex: cached_input_tokens are part of input_tokens.
                    var turn = Property(entry, "usage");
                    var cached = Number(turn, "cached_input_tokens");
                    var completed = new Tokens(Math.Max(0, Number(turn, "input_tokens") - cached), 0, cached, Number(turn, "output_tokens"));
                    _first ??= completed;
                    _total = _total.Add(completed);
                    break;
                case "result" when Property(entry, "usage") is { ValueKind: JsonValueKind.Object } total:
                    _total = Read(total);
                    break;
            }
        }
        catch (JsonException)
        {
            // Some profiles also write non-event lines to stdout.
        }
    }

    /// <summary>
    /// GitHub #164: the usage so far as a CLI result, for pricing a running call or recording a stopped one: the partial text, the
    /// model, the tokens and their split (fresh, cache read, cache write); the CLI's own cost is not known mid-call, so it is 0.
    /// </summary>
    public ClaudeCliResult Snapshot(string? requestedModel, bool withInFlight = false)
    {
        var model = Model ?? (string.IsNullOrWhiteSpace(requestedModel) ? "unknown" : requestedModel);
        var total = withInFlight && InFlight is { } turn ? _total.Add(new Tokens(turn.Fresh, 0, turn.CacheRead, 0)) : _total;
        return new ClaudeCliResult(Text, model, total.Input, total.Output, 0m)
        {
            Models = [new ClaudeCliModelUsage(model, total.Fresh, total.Output, total.CacheRead, total.CacheWrite)],
        };
    }

    /// <summary>The characters of a tool result's content: a string, or the text of its blocks.</summary>
    private static long Chars(JsonElement content) => content.ValueKind switch
    {
        JsonValueKind.String => content.GetString()?.Length ?? 0,
        JsonValueKind.Array => content.EnumerateArray().Sum(block => (long)(String(block, "text")?.Length ?? 0)),
        _ => 0,
    };

    private void AddTool(string? name)
    {
        var key = string.IsNullOrWhiteSpace(name) ? "unknown" : name.Trim();
        _tools[key] = _tools.GetValueOrDefault(key) + 1;
        ToolCalls++;
    }

    private void AppendText(string text)
    {
        _text.Append(_text.Length == 0 ? "" : "\n\n").Append(text);
        if (_text.Length > MaxText)
            _text.Remove(0, _text.Length - MaxText);
    }

    private static Tokens Read(JsonElement usage) =>
        new(Number(usage, "input_tokens"), Number(usage, "cache_creation_input_tokens"), Number(usage, "cache_read_input_tokens"),
            Number(usage, "output_tokens"));

    private static JsonElement Property(JsonElement entry, string key) =>
        entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(key, out var value) ? value : default;

    private static string? String(JsonElement entry, string key) =>
        Property(entry, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static long Number(JsonElement entry, string key) =>
        Property(entry, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var count) ? count : 0;

    /// <summary>Fresh input, cache write, cache read and output tokens; <see cref="Input"/> is all three input kinds.</summary>
    private readonly record struct Tokens(long Fresh, long CacheWrite, long CacheRead, long Output)
    {
        public long Input => Fresh + CacheWrite + CacheRead;

        public Tokens Add(Tokens other) =>
            new(Fresh + other.Fresh, CacheWrite + other.CacheWrite, CacheRead + other.CacheRead, Output + other.Output);

        public Tokens Subtract(Tokens other) =>
            new(Fresh - other.Fresh, CacheWrite - other.CacheWrite, CacheRead - other.CacheRead, Output - other.Output);

        public static Tokens Max(Tokens a, Tokens b) =>
            new(Math.Max(a.Fresh, b.Fresh), Math.Max(a.CacheWrite, b.CacheWrite), Math.Max(a.CacheRead, b.CacheRead), Math.Max(a.Output, b.Output));
    }
}
