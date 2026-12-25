using System.Text;
using System.Text.Json;

namespace Antiphon.SessionRunner.Agent2Agent;

/// <param name="SessionId">The Grok session: created with <c>-s</c> when <paramref name="Resume"/> is false, else resumed.</param>
public sealed record GrokTurnRequest(string Prompt, string WorkingDirectory, string SessionId, bool Resume);

public sealed record GrokTurnResult(string SessionId, bool SessionStarted, string? FinalMessage, JsonElement? Usage,
    string? Error, string? Stderr = null)
{
    public bool Succeeded => Error is null;
}

/// <summary>What a Grok turn reports while it runs.</summary>
public abstract record GrokTurnUpdate
{
    /// <summary>The session now exists in Grok's store; a later turn resumes it.</summary>
    public sealed record SessionStarted : GrokTurnUpdate;
    /// <summary>A finished run of assistant text: everything since the previous tool call, or up to the turn's end.</summary>
    public sealed record Message(string Text) : GrokTurnUpdate;
    /// <summary>A tool call or a failed tool, as a one-line summary.</summary>
    public sealed record Step(string Summary) : GrokTurnUpdate;
}

/// <summary>Starts a <c>grok -p</c> child. The seam that tests replace.</summary>
public interface IGrokTurnLauncher
{
    IHeadlessTurnProcess Start(HeadlessTurnStartInfo info);
}

/// <summary>Whether Grok is signed in on this runner. True, false, or null when it cannot tell (the turn then runs).</summary>
public interface IGrokSignInCheck
{
    Task<bool?> IsSignedInAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Drops a cached signed-in answer. A turn calls this when grok reports it is not signed in, so the next
    /// turn reads the store again instead of reusing the cache.
    /// </summary>
    void Invalidate() { }
}

public static class GrokTurnArguments
{
    /// <summary>
    /// <c>grok --prompt-file &lt;file&gt; --output-format streaming-json --cwd &lt;dir&gt; -s|-r &lt;session&gt;</c> plus the
    /// access mapping, model, reasoning effort and turn cap. The prompt goes in a file, so no prompt text reaches a command
    /// line. Access (<see cref="RunnerA2ASettings.Sandbox"/>):
    /// <list type="bullet">
    /// <item><c>read-only</c>: <c>--permission-mode dontAsk</c>. Read tools and Grok's built-in read-only shell commands run;
    /// anything that would need approval (edits, other commands) is denied, never prompted. No sandbox profile unless
    /// <see cref="RunnerA2ASettings.GrokSandbox"/> sets one.</item>
    /// <item><c>workspace-write</c>: <c>--always-approve --sandbox workspace</c>. Every tool runs; Grok's kernel sandbox
    /// limits writes to the working directory, temp and the Grok home. Grok refuses to start where it cannot apply it.</item>
    /// <item><c>danger-full-access</c>: <c>--always-approve --permission-mode bypassPermissions --sandbox off</c>.</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<string> Build(RunnerA2ASettings settings, GrokTurnRequest request, string promptFile)
    {
        var args = new List<string>
        {
            "--prompt-file", promptFile, "--output-format", "streaming-json", "--cwd", request.WorkingDirectory,
            request.Resume ? "--resume" : "--session-id", request.SessionId,
        };
        args.AddRange(Access(settings));
        if (!string.IsNullOrWhiteSpace(settings.GrokModel)) args.AddRange(["--model", settings.GrokModel]);
        if (!string.IsNullOrWhiteSpace(settings.GrokReasoningEffort)) args.AddRange(["--reasoning-effort", settings.GrokReasoningEffort]);
        if (settings.GrokMaxTurns is { } turns) args.AddRange(["--max-turns", turns.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        return args;
    }

    public static IReadOnlyList<string> Access(RunnerA2ASettings settings)
    {
        List<string> args;
        string? profile;
        switch (settings.Sandbox)
        {
            case "danger-full-access":
                args = ["--always-approve", "--permission-mode", "bypassPermissions"];
                profile = "off";
                break;
            case "workspace-write":
                args = ["--always-approve"];
                profile = "workspace";
                break;
            default:
                args = ["--permission-mode", "dontAsk"];
                profile = null;
                break;
        }
        if (!string.IsNullOrWhiteSpace(settings.GrokSandbox)) profile = settings.GrokSandbox;
        if (profile is not null) args.AddRange(["--sandbox", profile]);
        return args;
    }
}

/// <summary>Runs one Grok turn and reports its progress as it arrives.</summary>
public sealed class GrokTurnRunner(RunnerA2ASettings settings, IGrokTurnLauncher launcher, IGrokSignInCheck signIn, TimeProvider clock)
{
    public const string SignInRemedy =
        "Grok is not signed in on this runner. Run `grok login` as the runner's user (or `grok login --device-auth` without a browser), then send the message again.";

    private static readonly string[] SignInMarkers = ["grok login", "Not signed in", "Not logged in", "No cached credentials"];

    public async Task<GrokTurnResult> RunAsync(
        GrokTurnRequest request, Func<GrokTurnUpdate, ValueTask> onUpdate, CancellationToken cancellationToken)
    {
        // A headless run with no usable session starts Grok's interactive sign-in and waits for it; refuse instead.
        if (await signIn.IsSignedInAsync(cancellationToken) == false)
            return new(request.SessionId, request.Resume, null, null, SignInRemedy);

        var promptFile = WritePromptFile(request.Prompt);
        try { return await RunProcessAsync(request, promptFile, onUpdate, cancellationToken); }
        finally
        {
            try { File.Delete(promptFile); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private async Task<GrokTurnResult> RunProcessAsync(GrokTurnRequest request, string promptFile,
        Func<GrokTurnUpdate, ValueTask> onUpdate, CancellationToken cancellationToken)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(settings.GrokHome)) environment["GROK_HOME"] = settings.GrokHome;
        var info = new HeadlessTurnStartInfo(settings.GrokExecutable, GrokTurnArguments.Build(settings, request, promptFile),
            request.WorkingDirectory, environment, Stdin: null);

        IHeadlessTurnProcess process;
        try { process = launcher.Start(info); }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception
                                     or UnauthorizedAccessException)
        { return new(request.SessionId, request.Resume, null, null, $"Grok could not start: {e.Message}"); }

        using (process)
        using (var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(settings.TurnTimeoutMinutes), clock))
        using (var turn = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token))
        // A synchronous pipe read on Windows does not observe the token; killing the child closes stdout and ends it.
        using (turn.Token.Register(process.KillTree))
        {
            var sessionId = request.SessionId;
            var started = request.Resume;
            var segment = new StringBuilder();
            string? lastMessage = null, failure = null, stopReason = null;
            JsonElement? usage = null;
            var ended = false;
            var tools = new Dictionary<string, string>(StringComparer.Ordinal);

            async ValueTask MarkStartedAsync()
            {
                if (started) return;
                started = true;
                await onUpdate(new GrokTurnUpdate.SessionStarted());
            }

            async ValueTask CloseSegmentAsync()
            {
                if (segment.Length == 0) return;
                var text = segment.ToString().Trim();
                segment.Clear();
                if (text.Length == 0) return;
                lastMessage = text;
                await onUpdate(new GrokTurnUpdate.Message(text));
            }

            try
            {
                // Stop at the turn's own end: a command Grok left running may hold stdout open after Grok exits.
                while (!ended && failure is null && await process.StandardOutput.ReadLineAsync(turn.Token) is { } line)
                {
                    if (GrokStreamParser.Parse(line) is not { } parsed) continue;
                    if (parsed is not GrokStreamEvent.Error) await MarkStartedAsync();
                    switch (parsed)
                    {
                        case GrokStreamEvent.Text text:
                            segment.Append(text.Data);
                            break;
                        case GrokStreamEvent.ToolCall call:
                            await CloseSegmentAsync();
                            var summary = GrokStreamParser.Summarize(call);
                            if (call.ToolCallId is not null) tools[call.ToolCallId] = call.ToolName ?? call.Title ?? "tool";
                            await onUpdate(new GrokTurnUpdate.Step(summary));
                            break;
                        case GrokStreamEvent.ToolCallUpdate { Status: "failed" } update:
                            await CloseSegmentAsync();
                            var name = update.ToolCallId is not null && tools.TryGetValue(update.ToolCallId, out var known) ? known : "tool";
                            await onUpdate(new GrokTurnUpdate.Step($"failed: {name}"));
                            break;
                        case GrokStreamEvent.End end:
                            await CloseSegmentAsync();
                            ended = true;
                            stopReason = end.StopReason;
                            usage = end.Usage;
                            if (!string.IsNullOrWhiteSpace(end.SessionId)) sessionId = end.SessionId;
                            break;
                        case GrokStreamEvent.Error error:
                            await CloseSegmentAsync();
                            if (error.SessionStarted) await MarkStartedAsync();
                            failure = error.Message;
                            usage = error.Usage;
                            break;
                    }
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
                await CloseSegmentAsync();
                return new(sessionId, started, lastMessage, usage, $"Grok turn timed out after {settings.TurnTimeoutMinutes} minute(s).");
            }
            await CloseSegmentAsync();

            var endedNormally = ended && (stopReason is null || stopReason == GrokStreamParser.EndTurn);
            if (endedNormally && failure is null && process.ExitCode == 0)
                return new(sessionId, started, lastMessage, usage, null);
            var stderr = await HeadlessTurnWaits.StderrAsync(process, clock);
            if (IsSignInProblem(failure) || IsSignInProblem(stderr))
            {
                signIn.Invalidate();
                return new(sessionId, started, lastMessage, usage, SignInRemedy, stderr);
            }
            if (failure is not null) return new(sessionId, started, lastMessage, usage, failure, stderr);
            var reason = endedNormally ? $"Grok exited {process.ExitCode} after the turn ended."
                : ended ? $"Grok stopped the turn: {stopReason}."
                : $"Grok exited {process.ExitCode} without ending the turn.";
            // The caller gets a short tail; the runner log keeps the full one.
            var shown = HeadlessTurnWaits.ForCaller(stderr);
            return new(sessionId, started, lastMessage, usage, shown.Length == 0 ? reason : $"{reason}\n{shown}", stderr);
        }
    }

    internal static bool IsSignInProblem(string? text) =>
        text is not null && SignInMarkers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));

    /// <summary>The prompt in a private temp file, outside the workspace, deleted after the turn.</summary>
    private static string WritePromptFile(string prompt)
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "antiphon-a2a-grok")).FullName;
        var path = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".md");
        File.WriteAllText(path, prompt, new UTF8Encoding(false));
        return path;
    }
}

/// <summary>Starts the real grok CLI. The executable must be native (grok.exe on Windows).</summary>
public sealed class ProcessGrokTurnLauncher : IGrokTurnLauncher
{
    public IHeadlessTurnProcess Start(HeadlessTurnStartInfo info) => HeadlessProcessLauncher.Start(info, "GrokExecutable");
}

/// <summary>
/// Signed in when <see cref="GrokAuthProbe"/> says so. A signed-in answer is cached for
/// <see cref="GrokAuthProbe.DefaultSignedInCacheFor"/> so a turn does not re-read the store every time;
/// <see cref="Invalidate"/> drops it after grok reports it is not signed in. The home is
/// <see cref="RunnerA2ASettings.GrokHome"/>, else GROK_HOME, else <c>~/.grok</c>.
/// </summary>
public sealed class GrokAuthFileSignInCheck : IGrokSignInCheck
{
    private readonly GrokAuthProbe _probe;

    public GrokAuthFileSignInCheck(RunnerA2ASettings settings, ILogger<GrokAuthProbe> log, TimeProvider? clock = null)
    {
        _probe = new GrokAuthProbe(
            new PhoneHomeSettings { GrokHome = Home(settings) }, log, clock: clock,
            signedInCacheFor: GrokAuthProbe.DefaultSignedInCacheFor);
    }

    public async Task<bool?> IsSignedInAsync(CancellationToken cancellationToken)
    {
        var result = await _probe.ProbeAsync(GrokAuthProbe.ProviderName, cancellationToken);
        return result.LoggedIn;
    }

    public void Invalidate() => _probe.Invalidate();

    internal static string Home(RunnerA2ASettings settings) =>
        !string.IsNullOrWhiteSpace(settings.GrokHome) ? settings.GrokHome
        : Environment.GetEnvironmentVariable("GROK_HOME") is { Length: > 0 } home ? home
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok");
}
