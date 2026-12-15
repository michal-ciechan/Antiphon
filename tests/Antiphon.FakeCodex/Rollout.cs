using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Antiphon.FakeCodex;

/// <summary>
/// The rollout JSONL in the TUI's thread-item dialect, row shapes copied from the captured codex-tui rollouts
/// (Antiphon.Agents.Codex.Tests/Fixtures/codex-tui-turn.jsonl). Created at the first submit, held open for the session
/// with shared read and delete (CodexTranscriptTailer reads it live), one flushed line per event.
/// </summary>
internal sealed class Rollout : IDisposable
{
    private readonly FileStream _stream;
    private readonly string _sessionId;
    private int _ordinal;

    private Rollout(FileStream stream, string sessionId)
    {
        _stream = stream;
        _sessionId = sessionId;
    }

    /// <summary>The rollout file's full path.</summary>
    public string FilePath => _stream.Name;

    public static Rollout Create(string codexHome, string cwd, string model, string cliVersion, string provider)
    {
        var now = DateTime.Now;
        var sessionId = Guid.CreateVersion7().ToString();
        var dir = Path.Combine(codexHome, "sessions", now.ToString("yyyy"), now.ToString("MM"), now.ToString("dd"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"rollout-{now:yyyy-MM-ddTHH-mm-ss}-{sessionId}.jsonl");
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var rollout = new Rollout(stream, sessionId);
        var ts = Timestamp();
        rollout.Append("session_meta", new Dictionary<string, object?>
        {
            ["session_id"] = sessionId,
            ["id"] = sessionId,
            ["timestamp"] = ts,
            ["cwd"] = cwd,
            ["originator"] = "codex-tui",
            ["cli_version"] = cliVersion,
            ["source"] = "cli",
            ["thread_source"] = "user",
            ["model_provider"] = provider,
            ["model"] = model,
        });
        return rollout;
    }

    public void TaskStarted(string turnId) => Event(new Dictionary<string, object?>
    {
        ["type"] = "task_started",
        ["turn_id"] = turnId,
        ["started_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
    });

    public void UserMessage(string turnId, string text) => Event(new Dictionary<string, object?>
    {
        ["type"] = "item_completed",
        ["thread_id"] = _sessionId,
        ["turn_id"] = turnId,
        ["item"] = new Dictionary<string, object?>
        {
            ["type"] = "UserMessage",
            ["id"] = Guid.CreateVersion7().ToString(),
            ["content"] = new object[] { new Dictionary<string, object?> { ["type"] = "text", ["text"] = text, ["text_elements"] = Array.Empty<object>() } },
        },
    });

    public void AgentMessage(string turnId, string text) => Event(new Dictionary<string, object?>
    {
        ["type"] = "item_completed",
        ["thread_id"] = _sessionId,
        ["turn_id"] = turnId,
        ["item"] = new Dictionary<string, object?>
        {
            ["type"] = "AgentMessage",
            ["id"] = "msg_" + Guid.NewGuid().ToString("N"),
            ["content"] = new object[] { new Dictionary<string, object?> { ["type"] = "Text", ["text"] = text } },
            ["phase"] = "final_answer",
        },
    });

    public void TaskComplete(string turnId, string? lastAgentMessage, string? error)
    {
        var payload = new Dictionary<string, object?>
        {
            ["type"] = "task_complete",
            ["turn_id"] = turnId,
            ["last_agent_message"] = lastAgentMessage,
        };
        if (error is not null)
            payload["error"] = new Dictionary<string, object?> { ["message"] = error };
        Event(payload);
    }

    private void Event(Dictionary<string, object?> payload) => Append("event_msg", payload);

    private void Append(string type, Dictionary<string, object?> payload)
    {
        var line = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["timestamp"] = Timestamp(),
            ["ordinal"] = _ordinal++,
            ["type"] = type,
            ["payload"] = payload,
        });
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        _stream.Write(bytes, 0, bytes.Length);
        _stream.Flush(flushToDisk: false);
    }

    private static string Timestamp() => DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    public void Dispose() => _stream.Dispose();
}

/// <summary>
/// The Responses-API provider calls with <c>wire_api="responses"</c>: <c>GET {base}/models</c> once at startup and a
/// streaming <c>POST {base}/responses</c> per turn, both with the provider's Bearer. The reply is the
/// <c>response.output_text</c> text the provider streamed (FakeLlmApiServer's OpenAiResponsesSse). Real codex-cli 0.170.0
/// and 0.177.4 make only the POST (CARD-2502); the startup read is a fake-only difference no test may require.
/// </summary>
internal sealed class ModelClient
{
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(60) };
    private readonly string _baseUrl;
    private readonly string? _bearer;
    private readonly string _model;
    private Task _models = Task.CompletedTask;

    public ModelClient(string baseUrl, string? bearer, string model)
    {
        _baseUrl = baseUrl;
        _bearer = bearer;
        _model = model;
    }

    public void StartModelsProbe() => _models = Task.Run(async () =>
    {
        try
        {
            using var request = Request(HttpMethod.Get, "/models");
            using var response = await _http.SendAsync(request);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            // Real Codex carries on without a model list.
        }
    });

    public async Task<TurnResult> RunTurnAsync(string prompt)
    {
        try
        {
            await _models;
            using var request = Request(HttpMethod.Post, "/responses");
            var body = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["model"] = _model,
                ["stream"] = true,
                ["input"] = new object[]
                {
                    new Dictionary<string, object?>
                    {
                        ["type"] = "message",
                        ["role"] = "user",
                        ["content"] = new object[] { new Dictionary<string, object?> { ["type"] = "input_text", ["text"] = prompt } },
                    },
                },
            });
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            var text = await response.Content.ReadAsStringAsync();
            if (!response.IsSuccessStatusCode)
                return new TurnResult(null, $"{{\"status\":{(int)response.StatusCode},\"body\":{JsonSerializer.Serialize(text)}}}");
            return ParseStream(text);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return new TurnResult(null, "stream disconnected: " + ex.Message);
        }
    }

    private static TurnResult ParseStream(string sse)
    {
        var deltas = new StringBuilder();
        string? done = null;
        foreach (var raw in sse.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!line.StartsWith("data:", StringComparison.Ordinal))
                continue;
            var json = line[5..].Trim();
            if (json.Length == 0 || json == "[DONE]")
                continue;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                if (type == "response.output_text.delta" && root.TryGetProperty("delta", out var d))
                    deltas.Append(d.GetString());
                else if (type == "response.output_text.done" && root.TryGetProperty("text", out var x))
                    done = x.GetString();
                else if (type is "response.failed" or "error")
                    return new TurnResult(null, json);
            }
            catch (JsonException)
            {
                // A malformed event is skipped, as a partial line would be.
            }
        }
        var reply = done ?? deltas.ToString();
        return reply.Length == 0 ? new TurnResult(null, "the provider streamed no output text") : new TurnResult(reply, null);
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        var request = new HttpRequestMessage(method, _baseUrl + path);
        if (!string.IsNullOrEmpty(_bearer))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearer);
        return request;
    }
}
