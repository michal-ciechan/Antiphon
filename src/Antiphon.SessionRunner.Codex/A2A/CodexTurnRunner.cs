using System.Text.Json;

namespace Antiphon.SessionRunner.Agent2Agent;

public sealed record CodexTurnRequest(string Prompt, string WorkingDirectory, string? ResumeThreadId);

public sealed record CodexTurnResult(string? ThreadId, string? FinalMessage, JsonElement? Usage, string? Error,
    string? Stderr = null)
{
    public bool Succeeded => Error is null;
}

/// <summary>Starts a <c>codex exec</c> child. The seam that tests replace.</summary>
public interface ICodexTurnLauncher
{
    IHeadlessTurnProcess Start(HeadlessTurnStartInfo info);
}

public static class CodexExecArguments
{
    /// <summary>
    /// <c>codex exec --json</c> for a new thread, <c>codex exec resume --json &lt;thread&gt;</c> to continue one. The
    /// prompt always goes on stdin (<c>-</c>), so no prompt text reaches a command line.
    /// </summary>
    public static IReadOnlyList<string> Build(RunnerA2ASettings settings, CodexTurnRequest request)
    {
        var args = new List<string> { "exec" };
        if (request.ResumeThreadId is not null) args.Add("resume");
        args.AddRange(["--json", "--skip-git-repo-check", "-c", $"sandbox_mode=\"{settings.Sandbox}\""]);
        if (!string.IsNullOrWhiteSpace(settings.Model)) args.AddRange(["-m", settings.Model]);
        if (request.ResumeThreadId is not null) args.Add(request.ResumeThreadId);
        args.Add("-");
        return args;
    }
}

/// <summary>Runs one Codex turn and reports its events as they arrive.</summary>
public sealed class CodexTurnRunner(RunnerA2ASettings settings, ICodexTurnLauncher launcher, TimeProvider clock)
{
    public async Task<CodexTurnResult> RunAsync(
        CodexTurnRequest request, Func<CodexExecEvent, ValueTask> onEvent, CancellationToken cancellationToken)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(settings.CodexHome)) environment["CODEX_HOME"] = settings.CodexHome;
        var info = new HeadlessTurnStartInfo(settings.CodexExecutable, CodexExecArguments.Build(settings, request),
            request.WorkingDirectory, environment, request.Prompt);

        IHeadlessTurnProcess process;
        try { process = launcher.Start(info); }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception
                                     or UnauthorizedAccessException)
        { return new(request.ResumeThreadId, null, null, $"Codex could not start: {e.Message}"); }

        using (process)
        using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(settings.TurnTimeoutMinutes), clock))
        using (var turn = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token))
        // A synchronous pipe read on Windows does not observe the token; killing the child closes stdout and ends it.
        using (turn.Token.Register(process.KillTree))
        {
            var threadId = request.ResumeThreadId;
            string? lastMessage = null, failure = null, streamError = null;
            JsonElement? usage = null;
            var completed = false;
            try
            {
                // Stop at the turn's own end: a command Codex left running may hold stdout open after Codex exits.
                while (!completed && failure is null && await process.StandardOutput.ReadLineAsync(turn.Token) is { } line)
                {
                    if (CodexExecEventParser.Parse(line) is not { } parsed) continue;
                    switch (parsed)
                    {
                        case CodexExecEvent.ThreadStarted started: threadId = started.ThreadId; break;
                        case CodexExecEvent.ItemCompleted { ItemType: "agent_message" } message: lastMessage = message.Text; break;
                        case CodexExecEvent.TurnCompleted done: completed = true; usage = done.Usage; break;
                        case CodexExecEvent.TurnFailed failed: failure = failed.Message; break;
                        case CodexExecEvent.StreamError error: streamError = error.Message; break;
                    }
                    await onEvent(parsed);
                }
                await process.WaitForExitAsync(turn.Token);
            }
            catch (OperationCanceledException) when (turn.IsCancellationRequested) { }
            // The kill on cancel can end the read and the process before any await observes the token, so ask the
            // token rather than rely on an OperationCanceledException.
            if (turn.IsCancellationRequested)
            {
                process.KillTree();
                await HeadlessTurnWaits.WaitAfterKillAsync(process, clock);
                cancellationToken.ThrowIfCancellationRequested();
                return new(threadId, lastMessage, usage, $"Codex turn timed out after {settings.TurnTimeoutMinutes} minute(s).");
            }

            if (failure is not null) return new(threadId, lastMessage, usage, failure);
            if (completed && process.ExitCode == 0) return new(threadId, lastMessage, usage, null);
            var stderr = await HeadlessTurnWaits.StderrAsync(process, clock);
            var reason = streamError ?? (completed
                ? $"Codex exited {process.ExitCode} after the turn completed."
                : $"Codex exited {process.ExitCode} without completing the turn.");
            // The caller gets a short tail; the runner log keeps the full one.
            var shown = HeadlessTurnWaits.ForCaller(stderr);
            return new(threadId, lastMessage, usage, shown.Length == 0 ? reason : $"{reason}\n{shown}", stderr);
        }
    }
}

/// <summary>Starts the real Codex CLI. The executable must be native (codex.exe on Windows), not the npm .cmd shim.</summary>
public sealed class ProcessCodexTurnLauncher : ICodexTurnLauncher
{
    public IHeadlessTurnProcess Start(HeadlessTurnStartInfo info) => HeadlessProcessLauncher.Start(info, "CodexExecutable");
}
