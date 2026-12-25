using System.Text.Json;

namespace Antiphon.SessionRunner.Agent2Agent;

/// <param name="SessionId">The Claude session: created with <c>--session-id</c> when <paramref name="Resume"/> is false, else resumed.</param>
public sealed record ClaudeTurnRequest(string Prompt, string WorkingDirectory, string SessionId, bool Resume);

public sealed record ClaudeTurnResult(string SessionId, bool SessionStarted, string? FinalMessage, JsonElement? Usage,
    string? Error, string? Stderr = null)
{
    public bool Succeeded => Error is null;
}

/// <summary>What a Claude turn reports while it runs.</summary>
public abstract record ClaudeTurnUpdate
{
    /// <summary>The session now exists in Claude Code's store; a later turn resumes it.</summary>
    public sealed record SessionStarted : ClaudeTurnUpdate;
    /// <summary>A text block of an assistant message.</summary>
    public sealed record Message(string Text) : ClaudeTurnUpdate;
    /// <summary>A tool call, a refused or failed tool, or an API retry, as a one-line summary.</summary>
    public sealed record Step(string Summary) : ClaudeTurnUpdate;
}

/// <summary>Starts a <c>claude -p</c> child. The seam that tests replace.</summary>
public interface IClaudeTurnLauncher
{
    IHeadlessTurnProcess Start(HeadlessTurnStartInfo info);
}

public static class ClaudeTurnArguments
{
    /// <summary>
    /// <c>claude -p --output-format stream-json --verbose --session-id|--resume &lt;session&gt; --permission-mode &lt;mode&gt;</c>
    /// plus the model, effort and turn cap. The prompt goes on stdin, so no prompt text reaches a command line.
    /// </summary>
    public static IReadOnlyList<string> Build(RunnerA2ASettings settings, ClaudeTurnRequest request)
    {
        var args = new List<string>
        {
            "-p", "--output-format", "stream-json", "--verbose",
            request.Resume ? "--resume" : "--session-id", request.SessionId,
            "--permission-mode", PermissionMode(settings),
        };
        if (!string.IsNullOrWhiteSpace(settings.ClaudeModel)) args.AddRange(["--model", settings.ClaudeModel]);
        if (!string.IsNullOrWhiteSpace(settings.ClaudeEffort)) args.AddRange(["--effort", settings.ClaudeEffort]);
        if (settings.ClaudeMaxTurns is { } turns) args.AddRange(["--max-turns", turns.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        return args;
    }

    /// <summary>
    /// <see cref="RunnerA2ASettings.Sandbox"/> as a Claude Code permission mode, measured on 2.1.354 in <c>-p</c> mode:
    /// <list type="bullet">
    /// <item><c>read-only</c>: <c>dontAsk</c>. Read, Glob, Grep and Claude's built-in read-only commands run; Write, Edit and
    /// any other command are refused (a <c>permission_denied</c> line), never prompted.</item>
    /// <item><c>workspace-write</c>: <c>acceptEdits</c>. File edits and file-system commands such as <c>mkdir</c> in the
    /// working directory run; a command that needs approval (<c>node -e ...</c>) is refused, since <c>-p</c> has no one to
    /// ask. There is no kernel sandbox.</item>
    /// <item><c>danger-full-access</c>: <c>bypassPermissions</c>. Every tool runs.</item>
    /// </list>
    /// </summary>
    public static string PermissionMode(RunnerA2ASettings settings) => settings.Sandbox switch
    {
        "danger-full-access" => "bypassPermissions",
        "workspace-write" => "acceptEdits",
        _ => "dontAsk",
    };
}

/// <summary>Runs one Claude Code turn and reports its progress as it arrives.</summary>
public sealed class ClaudeTurnRunner(RunnerA2ASettings settings, IClaudeTurnLauncher launcher, TimeProvider clock)
{
    public const string SignInRemedy =
        "Claude Code is not signed in on this runner. Sign in as the runner's user (run `claude`, then /login), or give the "
        + "runner a CLAUDE_CODE_OAUTH_TOKEN from `claude setup-token`, then send the message again. An ANTHROPIC_API_KEY is not used.";

    private const string NoConversation = "No conversation found with session ID";
    private const string AlreadyInUse = "is already in use";
    private const string MaxTurns = "error_max_turns";

    private static readonly string[] SignInMarkers =
        ["Not logged in", "Please run /login", "Invalid API key", "OAuth token has expired", "OAuth token revoked", "authentication_failed"];

    public async Task<ClaudeTurnResult> RunAsync(
        ClaudeTurnRequest request, Func<ClaudeTurnUpdate, ValueTask> onUpdate, CancellationToken cancellationToken)
    {
        var (result, storeDisagrees) = await RunOnceAsync(request, onUpdate, cancellationToken);
        if (!storeDisagrees) return result;
        // Claude's store disagrees with the context: a resume of a session it never stored (the first turn died before
        // Claude wrote it), or a new session under an id it already holds (the first turn was stopped after Claude wrote
        // it but before init reached the runner). Either way nothing ran; flip once.
        return (await RunOnceAsync(request with { Resume = !request.Resume }, onUpdate, cancellationToken)).Result;
    }

    private async Task<(ClaudeTurnResult Result, bool StoreDisagrees)> RunOnceAsync(ClaudeTurnRequest request,
        Func<ClaudeTurnUpdate, ValueTask> onUpdate, CancellationToken cancellationToken)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["DISABLE_AUTOUPDATER"] = "1" };
        if (!string.IsNullOrWhiteSpace(settings.ClaudeConfigDir)) environment["CLAUDE_CONFIG_DIR"] = settings.ClaudeConfigDir;
        // No API-key fallback (CARD-0628, as ClaudeAuthProbe): the turn uses the sign-in or CLAUDE_CODE_OAUTH_TOKEN.
        var info = new HeadlessTurnStartInfo(settings.ClaudeExecutable, ClaudeTurnArguments.Build(settings, request),
            request.WorkingDirectory, environment, request.Prompt, ClaudeAuthProbe.StrippedVariables);

        IHeadlessTurnProcess process;
        try { process = launcher.Start(info); }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception
                                     or UnauthorizedAccessException)
        { return (new(request.SessionId, request.Resume, null, null, $"Claude could not start: {e.Message}"), false); }

        using (process)
        using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(settings.TurnTimeoutMinutes), clock))
        using (var turn = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token))
        // A synchronous pipe read on Windows does not observe the token; killing the child closes stdout and ends it.
        using (turn.Token.Register(process.KillTree))
        {
            var sessionId = request.SessionId;
            var started = request.Resume;
            var sawInit = false;
            var sawAny = false;
            var signInRefused = false;
            string? lastMessage = null;
            ClaudeStreamEvent.Result? result = null;
            var tools = new Dictionary<string, string>(StringComparer.Ordinal);
            var denied = new HashSet<string>(StringComparer.Ordinal);

            try
            {
                // Stop at the turn's own end: a command Claude left running may hold stdout open after Claude exits.
                while (result is null && !signInRefused && await process.StandardOutput.ReadLineAsync(turn.Token) is { } line)
                {
                    foreach (var parsed in ClaudeStreamParser.Parse(line))
                    {
                        sawAny = true;
                        switch (parsed)
                        {
                            case ClaudeStreamEvent.Init init:
                                sawInit = true;
                                if (!string.IsNullOrWhiteSpace(init.SessionId)) sessionId = init.SessionId;
                                if (!started)
                                {
                                    started = true;
                                    await onUpdate(new ClaudeTurnUpdate.SessionStarted());
                                }
                                break;
                            case ClaudeStreamEvent.Text text when text.Data.Trim() is { Length: > 0 } trimmed:
                                lastMessage = trimmed;
                                await onUpdate(new ClaudeTurnUpdate.Message(trimmed));
                                break;
                            case ClaudeStreamEvent.ToolUse call:
                                if (call.Id is not null) tools[call.Id] = call.Name;
                                await onUpdate(new ClaudeTurnUpdate.Step(ClaudeStreamParser.Summarize(call)));
                                break;
                            case ClaudeStreamEvent.PermissionDenied refusal:
                                if (refusal.ToolUseId is not null) denied.Add(refusal.ToolUseId);
                                await onUpdate(new ClaudeTurnUpdate.Step($"denied: {refusal.ToolName}"));
                                break;
                            case ClaudeStreamEvent.ToolResult { IsError: true } failed
                                when failed.ToolUseId is null || !denied.Contains(failed.ToolUseId):
                                var name = failed.ToolUseId is not null && tools.TryGetValue(failed.ToolUseId, out var known) ? known : "tool";
                                await onUpdate(new ClaudeTurnUpdate.Step($"failed: {name}"));
                                break;
                            case ClaudeStreamEvent.ApiRetry retry when retry.ErrorStatus == 401 || IsSignInProblem(retry.Error):
                                // Claude retries a rejected credential ten times over minutes; it will not succeed.
                                signInRefused = true;
                                break;
                            case ClaudeStreamEvent.ApiRetry retry:
                                await onUpdate(new ClaudeTurnUpdate.Step(
                                    $"API retry {retry.Attempt?.ToString() ?? "?"}/{retry.MaxRetries?.ToString() ?? "?"}: "
                                    + (retry.Error ?? retry.ErrorStatus?.ToString() ?? "error")));
                                break;
                            case ClaudeStreamEvent.Result done:
                                result = done;
                                if (!string.IsNullOrWhiteSpace(done.SessionId)) sessionId = done.SessionId;
                                break;
                        }
                        if (signInRefused || result is not null) break;
                    }
                }
                if (signInRefused) process.KillTree();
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
                return (new(sessionId, started, lastMessage, result?.Usage,
                    $"Claude turn timed out after {settings.TurnTimeoutMinutes} minute(s)."), false);
            }
            if (signInRefused)
                return (new(sessionId, started, lastMessage, null, SignInRemedy), false);

            if (result is { IsError: false, Subtype: ClaudeStreamParser.Success } && process.ExitCode == 0)
            {
                var answer = string.IsNullOrWhiteSpace(result.Answer) ? lastMessage : result.Answer.Trim();
                return (new(sessionId, started, answer, result.Usage, null), false);
            }

            var stderr = await HeadlessTurnWaits.StderrAsync(process, clock);
            if (request.Resume && !sawInit && result?.Errors.Any(error => error.Contains(NoConversation, StringComparison.Ordinal)) == true)
                return (new(sessionId, false, null, null, string.Join("; ", result.Errors), stderr), true);
            if (!request.Resume && !sawAny && stderr.Contains(AlreadyInUse, StringComparison.Ordinal))
                return (new(sessionId, true, null, null, stderr, stderr), true);

            var reported = result is null ? null : result.Errors.Count > 0 ? string.Join("; ", result.Errors) : result.Answer?.Trim();
            if (IsSignInProblem(reported) || IsSignInProblem(stderr))
                return (new(sessionId, started, null, result?.Usage, SignInRemedy, stderr), false);
            if (result is not null && (result.IsError || result.Subtype != ClaudeStreamParser.Success))
            {
                var reason = string.IsNullOrWhiteSpace(reported) ? $"Claude ended the turn with {result.Subtype ?? "an error"}."
                    : result.Subtype == MaxTurns ? $"Claude stopped the turn: {reported}." : reported;
                return (new(sessionId, started, lastMessage, result.Usage, reason, stderr), false);
            }
            var exited = result is not null ? $"Claude exited {process.ExitCode} after the turn ended."
                : $"Claude exited {process.ExitCode} without a result.";
            // The caller gets a short tail; the runner log keeps the full one.
            var shown = HeadlessTurnWaits.ForCaller(stderr);
            return (new(sessionId, started, lastMessage, result?.Usage, shown.Length == 0 ? exited : $"{exited}\n{shown}", stderr), false);
        }
    }

    internal static bool IsSignInProblem(string? text) =>
        text is not null && SignInMarkers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Starts the real claude CLI. The executable must be native (claude.exe on Windows).</summary>
public sealed class ProcessClaudeTurnLauncher : IClaudeTurnLauncher
{
    public IHeadlessTurnProcess Start(HeadlessTurnStartInfo info) => HeadlessProcessLauncher.Start(info, "ClaudeExecutable");
}
