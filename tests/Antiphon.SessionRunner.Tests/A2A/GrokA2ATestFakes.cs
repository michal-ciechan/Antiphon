using System.Collections.Concurrent;
using System.Threading.Channels;
using Antiphon.SessionRunner.Agent2Agent;

namespace Antiphon.SessionRunner.Tests.Agent2Agent;

/// <summary>
/// A scripted headless turn: the stdout lines a fake grok or codex prints. Block: stdout stays open and the process runs
/// until killed. HoldStdoutOpen: the process exits but stdout never reaches EOF, like a pipe a leftover child still holds.
/// </summary>
internal sealed record FakeTurn(string[] Lines, int ExitCode = 0, string Stderr = "", bool Block = false,
    bool HoldStdoutOpen = false)
{
    public TaskCompletionSource Running { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Killed { get; set; }
}

/// <summary>A fake grok, codex and claude launcher: no process starts; each Start takes the next scripted turn.</summary>
internal sealed class FakeTurnLauncher : IGrokTurnLauncher, ICodexTurnLauncher, IClaudeTurnLauncher
{
    private readonly ConcurrentQueue<FakeTurn> _turns = new();
    public ConcurrentQueue<HeadlessTurnStartInfo> Starts { get; } = new();

    /// <summary>The prompt file's text at start; the runner deletes the file after the turn.</summary>
    public ConcurrentQueue<string> Prompts { get; } = new();

    public void Script(params FakeTurn[] turns)
    {
        foreach (var turn in turns) _turns.Enqueue(turn);
    }

    public IHeadlessTurnProcess Start(HeadlessTurnStartInfo info)
    {
        Starts.Enqueue(info);
        var promptFile = info.Arguments.SkipWhile(arg => arg != "--prompt-file").Skip(1).FirstOrDefault();
        Prompts.Enqueue(promptFile is not null ? File.ReadAllText(promptFile) : info.Stdin ?? "");
        if (!_turns.TryDequeue(out var turn)) throw new InvalidOperationException("No scripted turn left.");
        // Grok echoes its session id on the end line (Claude on every line); the fake echoes the one it was given.
        var session = info.Arguments.SkipWhile(arg => arg is not ("--session-id" or "--resume")).Skip(1).FirstOrDefault();
        return new FakeProcess(turn, line => session is null ? line : line.Replace(GrokLines.Session, session, StringComparison.Ordinal));
    }

    private sealed class FakeProcess : IHeadlessTurnProcess
    {
        private readonly FakeTurn _turn;
        private readonly Channel<string> _lines = Channel.CreateUnbounded<string>();
        private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public FakeProcess(FakeTurn turn, Func<string, string> rewrite)
        {
            _turn = turn;
            foreach (var line in turn.Lines) _lines.Writer.TryWrite(rewrite(line));
            if (!turn.Block)
            {
                if (!turn.HoldStdoutOpen) _lines.Writer.TryComplete();
                _exit.TrySetResult();
            }
            StandardOutput = new PipeLikeReader(_lines.Reader, turn);
            StandardErrorTail = _exit.Task.ContinueWith(_ => turn.Stderr, TaskScheduler.Default);
        }

        public TextReader StandardOutput { get; }
        public Task<string> StandardErrorTail { get; }
        public int ExitCode => _turn.Killed ? -1 : _turn.ExitCode;
        public Task WaitForExitAsync(CancellationToken cancellationToken) => _exit.Task.WaitAsync(cancellationToken);

        public void KillTree()
        {
            if (_exit.Task.IsCompleted) return;
            _turn.Killed = true;
            _lines.Writer.TryComplete();
            _exit.TrySetResult();
        }

        public void Dispose() { }
    }

    /// <summary>Like a pipe: ReadLineAsync ignores the token and returns only on a line or EOF.</summary>
    private sealed class PipeLikeReader(ChannelReader<string> lines, FakeTurn turn) : TextReader
    {
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            if (lines.TryRead(out var line)) return line;
            turn.Running.TrySetResult();
            while (await lines.WaitToReadAsync(CancellationToken.None))
                if (lines.TryRead(out line)) return line;
            return null;
        }
    }
}

internal sealed class FakeSignIn : IGrokSignInCheck
{
    public bool? SignedIn { get; set; } = true;
    public Task<bool?> IsSignedInAsync(CancellationToken cancellationToken) => Task.FromResult(SignedIn);
}

/// <summary>grok streaming-json lines in the shape grok 1.0.67's built-in headless docs give.</summary>
internal static class GrokLines
{
    /// <summary>Replaced by the session id the fake was started with.</summary>
    public const string Session = "__SESSION__";

    public static string Text(string data) => System.Text.Json.JsonSerializer.Serialize(new { type = "text", data });
    public static string Thought(string data) => System.Text.Json.JsonSerializer.Serialize(new { type = "thought", data });

    public static string ToolCall(string id, string toolName, string kind, object rawInput) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "tool_call", toolCallId = id, title = toolName, kind, status = "in_progress", toolName, rawInput,
            content = Array.Empty<object>(), locations = Array.Empty<object>(),
        });

    public static string ToolUpdate(string id, string status) =>
        System.Text.Json.JsonSerializer.Serialize(new { type = "tool_call_update", toolCallId = id, status, content = Array.Empty<object>() });

    public const string Usage =
        """{"type":"usage","messageId":"resp_1","stopReason":"end_turn","usage":{"input_tokens":812,"output_tokens":45,"cache_read_input_tokens":0,"cache_creation_input_tokens":0,"reasoning_tokens":0}}""";

    public static string End(string sessionId = Session, string stopReason = "end_turn") =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "end", stopReason, sessionId, requestId = "xyz789", cwd = "/repo",
            usage = new { input_tokens = 812, output_tokens = 45 }, num_turns = 2, total_cost_usd = 0.0127,
            total_cost_usd_ticks = 127000000L, modelUsage = new { },
        });

    public static FakeTurn Turn(string answer) => new([Text(answer), Usage, End()]);
}
