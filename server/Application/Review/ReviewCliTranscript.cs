using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Application.Review;

/// <summary>Publishes bounded JSONL snapshots of a one-shot reviewer's stdout events.</summary>
internal sealed class ReviewCliTranscript(
    IReviewArtifactStore artifacts, ReviewArtifactLocation location, int attempt, TimeProvider time)
{
    public const string Part = "transcript";
    private static readonly DiagnosticsRedactor Redactor = new(includePaths: true);
    private readonly SemaphoreSlim _gate = new(1);
    private readonly StringBuilder _events = new();
    private int _bytes;
    private long _offset;
    private long _savedOffset;
    private bool _truncated;
    private bool _finished;
    private Guid? _sessionId;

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
            if (!_truncated)
            {
                var redacted = Redact(entry).ToJsonString();
                var bytes = Encoding.UTF8.GetByteCount(redacted) + 1;
                // Leave space for the snapshot record, including its counters.
                if (bytes > artifacts.MaxBytes - 256 - _bytes)
                    _truncated = true;
                else
                {
                    _bytes += bytes;
                    _events.Append(redacted).Append('\n');
                }
            }

            if (_offset == 1)
                await SaveAsync("partial", CancellationToken.None);
        }
        finally
        {
            _gate.Release();
        }
    }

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

    private async Task SaveAsync(string status, CancellationToken ct)
    {
        var metadata = JsonSerializer.Serialize(new
        {
            type = "antiphon_transcript_snapshot",
            status,
            capturedAt = time.GetUtcNow(),
            eventOffset = _offset,
            truncated = _truncated,
            sessionId = _sessionId,
        });
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await artifacts.WriteAsync(location, attempt, Part, metadata + "\n" + _events, deadline.Token);
            _savedOffset = _offset;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            // Artifact I/O is best effort, including the last write after a cancelled CLI call.
        }
    }

    private static bool TryReadEvent(string line, out JsonObject entry)
    {
        try
        {
            if (JsonNode.Parse(line) is JsonObject parsed && parsed["type"] is JsonValue type && type.TryGetValue<string>(out _))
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

    private static JsonNode Redact(JsonNode node) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(field => KeyValuePair.Create(
            field.Key, field.Key.ToLowerInvariant() is "authorization" or "password" or "api_key" or "token" or "access_token" or "refresh_token"
                ? JsonValue.Create("***") : field.Value is null ? null : Redact(field.Value)))),
        JsonArray array => new JsonArray(array.Select(item => item is null ? null : Redact(item)).ToArray()),
        JsonValue value when value.TryGetValue<string>(out var text) => JsonValue.Create(Redactor.Redact(text)),
        _ => node.DeepClone(),
    };
}
