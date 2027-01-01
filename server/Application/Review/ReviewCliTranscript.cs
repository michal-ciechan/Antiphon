using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Application.Review;

/// <summary>Publishes bounded JSONL snapshots of a one-shot CLI's stdout events.</summary>
internal sealed class ReviewCliTranscript(
    IReviewArtifactStore artifacts, ReviewArtifactLocation location, int attempt, TimeProvider time,
    string part = ReviewArtifactParts.Transcript, Guid? taskId = null, Guid? runnerSessionId = null,
    string? nativeConversationId = null, bool publishFirst = true)
{
    public const string Part = ReviewArtifactParts.Transcript;
    private static readonly DiagnosticsRedactor Redactor = new(includePaths: true);
    private readonly SemaphoreSlim _gate = new(1);
    private readonly StringBuilder _head = new();
    private readonly Queue<(string Line, int Bytes)> _tail = new();
    private readonly StringBuilder _tools = new();
    private readonly int _eventBudget = Math.Max(0, artifacts.MaxBytes - (taskId is not null ? 620 : 400));
    private int _headBytes;
    private int _tailBytes;
    private int _toolBytes;
    private long _omittedToolSummaries;
    private bool _headClosed;
    private long _offset;
    private long _savedOffset;
    private bool _truncated;
    private bool _finished;
    private Guid? _sessionId;

    internal bool HasEvents => _offset > 0;

    internal void MarkTruncated() => _truncated = true;

    public async Task CaptureAsync(string line)
    {
        await _gate.WaitAsync();
        try
        {
            if (_finished || !TryReadEvent(line, out var entry))
                return;

            _offset++;
            if (_sessionId is null && (entry["session_id"] ?? entry["thread_id"]) is JsonValue id
                && id.TryGetValue<string>(out var text) && Guid.TryParse(text, out var sessionId))
                _sessionId = sessionId;
            RetainEvent(Redact(entry).ToJsonString());
            RetainToolSummaries(entry);

            if (publishFirst && _offset == 1)
                await SaveAsync("partial", CancellationToken.None);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void RetainEvent(string line)
    {
        var bytes = Encoding.UTF8.GetByteCount(line) + 1;
        if (!_headClosed && bytes <= _eventBudget / 3 - _headBytes)
        {
            _head.Append(line).Append('\n');
            _headBytes += bytes;
            return;
        }

        _headClosed = true;
        if (bytes > _eventBudget - _headBytes - _tailBytes)
            _truncated = true;
        var tailBudget = _eventBudget - _headBytes - (_truncated ? _eventBudget / 3 : 0);
        if (bytes <= tailBudget)
        {
            _tail.Enqueue((line, bytes));
            _tailBytes += bytes;
        }
        while (_tailBytes > tailBudget)
            _tailBytes -= _tail.Dequeue().Bytes;
    }

    private void RetainToolSummaries(JsonObject entry)
    {
        if (Text(entry["type"]) == "antiphon_native_gap")
        {
            MarkTruncated();
        }
        else if (Text(entry["type"]) == "response_item" && entry["payload"] is JsonObject payload
            && Text(payload["type"]) is "function_call" or "custom_tool_call" or "web_search_call")
        {
            RetainToolSummary(Text(payload["type"])!);
        }
        else if (Text(entry["type"]) == "assistant" && entry["message"] is JsonObject message
            && message["content"] is JsonArray content)
        {
            foreach (var block in content.OfType<JsonObject>())
            {
                var kind = Text(block["type"]);
                if (kind is "tool_use" or "server_tool_use")
                    RetainToolSummary(kind);
            }
        }
        else if (Text(entry["type"]) == "item.started" && entry["item"] is JsonObject item)
        {
            var kind = Text(item["type"]);
            if (kind is "command_execution" or "mcp_tool_call" or "web_search" or "file_change" or "collab_tool_call")
                RetainToolSummary(kind);
        }
    }

    private void RetainToolSummary(string kind)
    {
        var summary = JsonSerializer.Serialize(new { type = "antiphon_tool_summary", eventOffset = _offset, kind });
        // Tool summary fields contain only ASCII constants and an event counter.
        if (summary.Length + 1 > _eventBudget / 3 - _toolBytes)
        {
            _omittedToolSummaries++;
            return;
        }

        _tools.Append(summary).Append('\n');
        _toolBytes += summary.Length + 1;
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public async Task PublishPartialAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2), time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await _gate.WaitAsync(ct);
                try
                {
                    if (_offset > _savedOffset)
                        await SaveAsync("partial", ct);
                }
                finally
                {
                    _gate.Release();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    public async Task FinishAsync(string status, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            _finished = true;
            if (_offset > 0)
                await SaveAsync(status, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal Task<bool> SaveNativeAsync(bool final, long byteOffset, CancellationToken ct) =>
        SaveAsync(final ? "final" : "partial", ct, byteOffset);

    private async Task<bool> SaveAsync(string status, CancellationToken ct, long? byteOffset = null)
    {
        var metadata = JsonSerializer.Serialize(new
        {
            type = "antiphon_transcript_snapshot",
            status,
            final = status != "partial",
            capturedAt = time.GetUtcNow(),
            eventOffset = _offset,
            byteOffset,
            taskId,
            runnerSessionId,
            nativeConversationId,
            truncated = _truncated,
            sessionId = _sessionId,
            omittedToolSummaries = _truncated ? _omittedToolSummaries : 0,
        });
        var snapshot = new StringBuilder(metadata).Append('\n');
        if (Encoding.UTF8.GetByteCount(metadata) + 1 + _headBytes + _tailBytes + (_truncated ? _toolBytes : 0) > artifacts.MaxBytes)
        {
            // Native metadata contains bounded identifiers; leave enough room in the body budget.
            return false;
        }
        snapshot.Append(_head);
        if (_truncated)
            snapshot.Append(_tools);
        foreach (var entry in _tail)
            snapshot.Append(entry.Line).Append('\n');
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await artifacts.WriteAsync(location, attempt, part, snapshot.ToString(), deadline.Token);
            _savedOffset = _offset;
            return true;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            // Artifact I/O is best effort, including the last write after a cancelled CLI call.
            return false;
        }
    }

    private static bool TryReadEvent(string line, out JsonObject entry)
    {
        try
        {
            if (JsonNode.Parse(line) is JsonObject parsed && (Text(parsed["type"]) ?? Text(parsed["method"])) is not null)
            {
                entry = parsed;
                return true;
            }
        }
        catch (JsonException)
        {
            // CLI banners and incomplete JSON at EOF are not transcript events.
        }

        entry = null!;
        return false;
    }

    /// <summary>Key and pattern redaction of one event (also used by the GitHub #147 transcript trace for tool inputs).</summary>
    internal static JsonNode Redact(JsonNode node) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(field => KeyValuePair.Create(
            field.Key, field.Key.ToLowerInvariant() is "authorization" or "password" or "api_key" or "token" or "access_token" or "refresh_token"
                || (TranscriptEnvironment.IsSecretName(field.Key) && !string.IsNullOrWhiteSpace(Text(field.Value)))
                ? JsonValue.Create("***") : field.Value is null ? null : Redact(field.Value)))),
        JsonArray array => new JsonArray(array.Select(item => item is null ? null : Redact(item)).ToArray()),
        JsonValue value when value.TryGetValue<string>(out var text) => JsonValue.Create(Redactor.Redact(TranscriptEnvironment.Mask(text))),
        _ => node.DeepClone(),
    };
}
