using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;

namespace Antiphon.Tests.Application;

// Hold the real reader between polls so each test controls whether an appended row is visible.
internal sealed class GhostNativeSeat : IAsyncDisposable
{
    private readonly SemaphoreSlim _permit = new(0);
    private readonly SemaphoreSlim _arrived = new(0);
    private readonly AgentKind _kind;
    private readonly Guid _id;
    private readonly ITranscriptTailer _tailer;
    public string FilePath { get; }
    public SessionRunnerRuntime Runtime { get; }
    public SessionRunnerRuntime.RunnerSession Session { get; }
    public RunnerSeatReleaseFixture.LiveSeat.NativeChild Child { get; } = new() { Write = _ => Task.CompletedTask };

    public GhostNativeSeat(string root, Guid id, DateTime generation, AgentKind kind)
    {
        _kind = kind;
        _id = id;
        FilePath = Path.Combine(root, "native.jsonl");
        var settings = new SessionRunnerSettings { SessionLogPath = Path.Combine(root, "logs") };
        Runtime = new(Options.Create(settings), NullLogger<SessionRunnerRuntime>.Instance);
        var hub = new SessionRunnerEventHub();
        var claims = new TranscriptClaimRegistry();
        var interval = TimeSpan.FromMilliseconds(1);
        _tailer = kind switch
        {
            AgentKind.Grok => new GrokTranscriptTailer(id, FilePath, hub, NullLogger.Instance, pollInterval: interval),
            AgentKind.Codex => new CodexTranscriptTailer(id, root, hub, NullLogger.Instance, claims: claims,
                knownTranscriptPath: FilePath, sessionsRoot: root, pollInterval: interval),
            _ => new TranscriptTailer(id, root, hub, NullLogger.Instance, claims: claims,
                knownTranscriptPath: FilePath, forkScanInterval: TimeSpan.FromDays(1)),
        };
        var observer = _tailer switch
        {
            GrokTranscriptTailer g => g.TerminalObservation,
            CodexTranscriptTailer c => c.TerminalObservation,
            TranscriptTailer t => t.TerminalObservation,
            _ => throw new InvalidOperationException(),
        };
        observer.BeforePoll = async ct => { _arrived.Release(); await _permit.WaitAsync(ct); };
        Session = new(id, settings, hub, NullLogger.Instance);
        Session.BindChildForTest(Child, _tailer, generation);
        Runtime.Track(Session);
    }

    public async Task StartAsync(DateTime? heartbeat = null)
    {
        var body = _kind switch
        {
            AgentKind.Grok => """
                {"method":"session/update","params":{"update":{"sessionUpdate":"user_message_chunk","content":{"type":"text","text":"Keep working"}},"_meta":{"eventId":"first","promptId":"one"}}}
                {"method":"session/update","params":{"update":{"sessionUpdate":"turn_completed","prompt_id":"one","stop_reason":"end_turn"},"_meta":{"eventId":"last","promptId":"one"}}}
                """,
            AgentKind.Codex => """
                {"timestamp":"2026-11-05T11:29:00Z","type":"event_msg","payload":{"type":"user_message","message":"Keep working"}}
                {"timestamp":"2026-11-05T11:30:00Z","type":"event_msg","payload":{"type":"task_complete","turn_id":"one"}}
                """,
            _ => """
                {"type":"user","uuid":"first","message":{"role":"user","content":"Keep working"}}
                {"type":"assistant","uuid":"last","message":{"role":"assistant","content":[],"stop_reason":"end_turn"}}
                """,
        };
        if (heartbeat is not null)
            body += "\n" + JsonSerializer.Serialize(new { type = "event_msg", timestamp = heartbeat, payload = new { type = "token_count" } });
        await File.WriteAllTextAsync(FilePath, body + "\n");
        _tailer.Start();
        (await _arrived.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();
        await PollAsync();
    }

    public async Task PollAsync()
    {
        _permit.Release();
        (await _arrived.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();
    }

    public async Task AppendPromptAsync(string body)
    {
        await File.AppendAllTextAsync(FilePath, JsonSerializer.Serialize(new
        {
            type = "user", uuid = "new-prompt", message = new { role = "user", content = body },
        }) + "\n");
        await PollAsync();
    }

    public SessionRunnerTranscriptDto Snapshot() => new RunnerContractMapper().MapTranscript(Runtime.GetTranscript(_id));

    public async ValueTask DisposeAsync()
    {
        await Runtime.DisposeAsync();
        _permit.Dispose();
        _arrived.Dispose();
    }
}
