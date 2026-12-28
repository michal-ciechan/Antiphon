using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>
/// <see cref="IClaudeCli"/> over a real <c>claude</c> process (review engine design 7.2):
/// <c>claude -p --model &lt;m&gt; --output-format json --tools &lt;t&gt; [--allowedTools &lt;t&gt;] --setting-sources ""
/// --no-session-persistence --strict-mcp-config [--append-system-prompt-file &lt;f&gt;]</c> with the prompt on stdin. The command is
/// <c>Review:Agents:Cli:Command</c> (<c>claude</c>). Never <c>--bare</c>: it disables the subscription
/// sign-in. The Claude Code nesting markers are removed from the child's environment so a server started
/// from a Claude session can still run it. The prompt is never logged and never put in an exception.
/// GitHub #120: that is the <c>claude-code</c> CLI profile; a request may name another profile, whose argument
/// template and parser are its <see cref="ICliProfileAdapter"/> (<c>codex exec</c>; <c>grok</c> uses
/// <c>--permission-mode dontAsk</c> and a prompt file). The prompt is never logged.
/// </summary>
public sealed partial class ClaudeCliProcess(IOptions<ReviewAgentSettings> settings, ILogger<ClaudeCliProcess> logger)
    : IClaudeCli, IClaudeCliVersionProbe
{
    /// <summary>The variables a parent Claude Code session sets that would make the child think it is nested.</summary>
    public static readonly IReadOnlyList<string> NestingMarkers =
    [
        "CLAUDECODE",
        "CLAUDE_CODE_CHILD_SESSION",
        "CLAUDE_CODE_SESSION_ID",
        "CLAUDE_CODE_BRIDGE_SESSION_ID",
        "CLAUDE_CODE_ENTRYPOINT",
    ];

    /// <summary>How long a <c>--version</c> probe may take; a probe that fails records no version.</summary>
    public static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<string, string> _versions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Runs the request's CLI profile (GitHub #120; null is <c>claude-code</c>). A profile that is unknown or cannot keep
    /// the call read-only is refused before anything is launched (<see cref="ClaudeCliFailureKind.Refused"/>). After a
    /// good answer the executable's <c>--version</c> is read once per command and recorded on the result.
    /// </summary>
    public async Task<ClaudeCliResult> RunAsync(ClaudeCliRequest request, CancellationToken ct)
    {
        ReviewCliProfile profile;
        ICliProfileAdapter adapter;
        try
        {
            profile = ReviewCliProfiles.RequireReadOnly(request.Profile);
            adapter = CliProfileAdapters.For(profile);
        }
        catch (CliProfileRefusedException ex)
        {
            throw new ClaudeCliException(ex.Message, ClaudeCliFailureKind.Refused);
        }

        // GitHub #157: a credential profile past its spend cap launches nothing. GitHub #159: nor does a stored credential that is
        // revoked, expired or not allowed for this CLI.
        if (ReviewCredentialScope.Current is { } credentialScope
            && credentialScope.RefusalFor(profile.Provider, credentialScope.BaseUrlFor(profile.Provider)) is { } refusal)
            throw new ClaudeCliException(refusal, ClaudeCliFailureKind.Refused);

        var command = settings.Value.Cli.CommandFor(profile);
        var started = Stopwatch.GetTimestamp();
        ReviewChildProcess.Outcome outcome;
        var native = request.CaptureNativeEventLineAsync is { } sink
            ? new ReviewOneShotNativeTranscript(profile.Name, adapter.Environment, sink) : null;
        // GitHub #158: the profile's key is read at launch and set in the child's environment; the process keeps it to the end.
        var credential = ReviewCredentialEnvironment.ForLaunch(profile);
        // GitHub #159: the launched key is redacted from this call's artifacts (stdout, stderr), as an HTTP call's key is.
        if (ReviewModelCallCapture.Current is { } capture
            && (credential.Environment.GetValueOrDefault("ANTHROPIC_API_KEY") ?? credential.Environment.GetValueOrDefault("OPENAI_API_KEY")) is { } launchedKey)
            capture.Credential ??= launchedKey;
        string? promptFile = null;
        try
        {
            var arguments = adapter.Arguments(request);
            string? stdin = adapter.Stdin(request);
            if (adapter.PromptFromFile)
            {
                promptFile = Path.Combine(Path.GetTempPath(), "antiphon-review-grok-" + Guid.NewGuid().ToString("N") + ".txt");
                File.WriteAllText(promptFile, request.Prompt, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                var launched = new List<string> { "--prompt-file", promptFile };
                launched.AddRange(arguments);
                arguments = launched;
                stdin = null;
            }

            outcome = await ReviewChildProcess.RunAsync(command, arguments, stdin, request.WorkingDirectory,
                request.Timeout, LaunchEnvironment(adapter, request, credential.Environment), ct,
                native is null ? request.CaptureEventLineAsync : CaptureEventAsync, request.Stop);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or FileNotFoundException or DirectoryNotFoundException)
        {
            var reason = ex is FileNotFoundException or DirectoryNotFoundException or Win32Exception { NativeErrorCode: 2 or 3 }
                ? "the executable or its directory was not found"
                : "the server could not launch the executable";
            var setting = profile.Name == ReviewCliProfiles.ClaudeCodeName
                ? "Set Review:Agents:Cli:Command to the claude executable on the server."
                : $"Set Review:Agents:Cli:Profiles:{profile.Name}:Command to the {profile.DefaultCommand} executable on the server.";
            throw new ClaudeCliException($"'{Excerpt(RedactDiagnostic(Path.GetFileName(command)))}' could not be started: {reason}. {setting}",
                ClaudeCliFailureKind.Start);
        }

        finally
        {
            if (promptFile is not null)
            {
                try
                {
                    File.Delete(promptFile);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            if (native is not null)
                await native.CollectAsync();
        }

        request.CaptureOutput?.Invoke(new(outcome.ExitCode, outcome.StandardOutput, outcome.StandardError));
        if (outcome.Stopped)
            throw new ClaudeCliException($"{profile.Label} was stopped at a per-call cap. Its process tree was killed.", ClaudeCliFailureKind.Capped);
        if (outcome.TimedOut)
            throw new ClaudeCliException($"{profile.Label} did not finish within {Describe(request.Timeout)}. Its process tree was killed.",
                ClaudeCliFailureKind.Timeout);
        var result = adapter.Parse(outcome.ExitCode, outcome.StandardOutput, outcome.StandardError, request);
        logger.LogInformation("{Cli} {Model} answered in {Elapsed:0.0}s as {ResolvedModel} ({InputTokens} in, {OutputTokens} out, ${Cost})",
            profile.Label, request.Model, Stopwatch.GetElapsedTime(started).TotalSeconds, result.Model, result.InputTokens, result.OutputTokens,
            result.CostUsd);
        return result with
        {
            CliName = profile.Name, CliVersion = await VersionAsync(command, adapter, ct), CredentialFingerprint = credential.Fingerprint,
        };

        async Task CaptureEventAsync(string line)
        {
            native!.Observe(line);
            if (request.CaptureEventLineAsync is { } streamSink)
                await streamSink(line);
        }
    }

    /// <summary>
    /// GitHub #129: the environment changes for a call: the request's <see cref="ClaudeCliRequest.LaunchEnvironment"/> under
    /// the profile adapter's own (so the nesting markers are always removed). Without request variables this is the
    /// adapter's environment itself, so a launch without trace propagation is unchanged.
    /// </summary>
    /// <param name="credential">GitHub #157: the step's credential profile variables (<see cref="ReviewCredentialEnvironment"/>), over
    /// the request's; empty or null keeps the launch exactly as before. Never logged.</param>
    /// <param name="inherited">GitHub #162 follow-up: reads the server's own variable (the child inherits it); null reads the process environment.</param>
    public static IReadOnlyDictionary<string, string?> LaunchEnvironment(ICliProfileAdapter adapter, ClaudeCliRequest request,
        IReadOnlyDictionary<string, string>? credential = null, Func<string, string?>? inherited = null)
    {
        var extra = request.LaunchEnvironment ?? new Dictionary<string, string?>();
        // GitHub #162 follow-up: Claude Code sends the request's headers (the cache affinity key) through ANTHROPIC_CUSTOM_HEADERS.
        var headers = adapter.Profile.Name == ReviewCliProfiles.ClaudeCodeName ? request.CustomHeaders : null;
        if (extra.Count == 0 && credential is not { Count: > 0 } && headers is not { Count: > 0 })
            return adapter.Environment;
        var merged = new Dictionary<string, string?>(extra, StringComparer.Ordinal);
        foreach (var (name, value) in credential ?? new Dictionary<string, string>())
            merged[name] = value;
        foreach (var (name, value) in adapter.Environment)
            merged[name] = value;
        if (headers is { Count: > 0 })
        {
            var existing = merged.TryGetValue(CustomHeadersVariable, out var set)
                ? set
                : (inherited ?? Environment.GetEnvironmentVariable)(CustomHeadersVariable);
            merged[CustomHeadersVariable] = CustomHeaders(existing, headers);
        }
        return merged;
    }

    /// <summary>GitHub #118: the profile's executable version (read once per command), for the model-call cache key.</summary>
    public Task<string?> VersionAsync(string? profile, CancellationToken ct)
    {
        try
        {
            var resolved = ReviewCliProfiles.RequireReadOnly(profile);
            return VersionAsync(settings.Value.Cli.CommandFor(resolved), CliProfileAdapters.For(resolved), ct);
        }
        catch (CliProfileRefusedException)
        {
            return Task.FromResult<string?>(null);
        }
    }

    /// <summary>The executable's version, read once per command with <c>--version</c>; null when it cannot be read.</summary>
    private async Task<string?> VersionAsync(string command, ICliProfileAdapter adapter, CancellationToken ct)
    {
        if (_versions.TryGetValue(command, out var known))
            return known;
        try
        {
            var outcome = await ReviewChildProcess.RunAsync(command, adapter.VersionArguments, null, Path.GetTempPath(), VersionTimeout,
                adapter.Environment, ct);
            var version = outcome is { TimedOut: false, ExitCode: 0 } ? CliProfileAdapters.ParseVersion(outcome.StandardOutput) : null;
            if (version is null)
                return null;
            _versions[command] = version;
            return version;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            logger.LogDebug("{Cli} --version could not be read: {Reason}", adapter.Profile.Label, ex.GetType().Name);
            return null;
        }
    }

    /// <summary>The argument list; an empty tool list is <c>--tools ""</c> (no tools) and sends no <c>--allowedTools</c>.</summary>
    public static IReadOnlyList<string> Arguments(ClaudeCliRequest request)
    {
        var tools = string.Join(",", request.Tools.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()));
        var arguments = new List<string> { "-p", "--model", request.Model, "--output-format",
            request.CaptureEventLineAsync is null ? "json" : "stream-json" };
        if (request.CaptureEventLineAsync is not null)
            arguments.Add("--verbose");
        arguments.AddRange(["--tools", tools]);
        if (tools.Length > 0)
            arguments.AddRange(["--allowedTools", tools]);
        arguments.AddRange(["--setting-sources", ""]);
        // GitHub #270: a shared reviewer session keeps (or resumes) its session; every other call persists none.
        if (request.SessionId is { Length: > 0 } session)
        {
            arguments.AddRange([request.ResumeSession ? "--resume" : "--session-id", session]);
            // GitHub #342: a fork continues from the base session in a new one, so every group sees the base and its own turns only.
            if (request.ResumeSession && request.ForkSession)
                arguments.Add("--fork-session");
        }
        else
        {
            arguments.Add("--no-session-persistence");
        }
        arguments.Add("--strict-mcp-config");
        // GitHub #164: the per-call caps the CLI enforces itself; it then ends with an error_max_turns / error_max_budget_usd result.
        if (request.MaxTurns is > 0 and var turns)
            arguments.AddRange(["--max-turns", turns.ToString(CultureInfo.InvariantCulture)]);
        if (request.MaxBudgetUsd is > 0m and var budget)
            arguments.AddRange(["--max-budget-usd", budget.ToString(CultureInfo.InvariantCulture)]);
        // GitHub #162 follow-up: the reviewers' shared prefix as appended system text, its own cached block ahead of the user message.
        if (!string.IsNullOrWhiteSpace(request.AppendSystemPromptFile))
            arguments.AddRange(["--append-system-prompt-file", request.AppendSystemPromptFile]);
        return arguments;
    }

    /// <summary>The variable Claude Code reads extra request headers from: one <c>Name: Value</c> line each.</summary>
    public const string CustomHeadersVariable = "ANTHROPIC_CUSTOM_HEADERS";

    /// <summary>
    /// GitHub #162 follow-up: <paramref name="existing"/> (an <c>ANTHROPIC_CUSTOM_HEADERS</c> value, or null) with a <c>Name: Value</c> line
    /// for each of <paramref name="headers"/> it does not already name (case-insensitive); <paramref name="existing"/> itself when it names
    /// them all.
    /// </summary>
    public static string? CustomHeaders(string? existing, IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is not { Count: > 0 })
            return existing;
        var lines = (existing ?? "").Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0).ToList();
        var named = lines.Select(l => l.IndexOf(':') is > 0 and var colon ? l[..colon].Trim() : null).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = headers.Where(h => !named.Contains(h.Key.Trim())).Select(h => $"{h.Key.Trim()}: {h.Value}").ToList();
        return added.Count == 0 ? existing : string.Join("\n", lines.Concat(added));
    }

    /// <summary>GitHub #164: the cap a Claude Code result subtype reports, or null for any other result.</summary>
    internal static string? CapOf(string? subtype) => subtype switch
    {
        "error_max_turns" => "MaxTurns",
        "error_max_budget_usd" => "MaxCostUsd",
        _ => null,
    };

    /// <summary>
    /// GitHub #164: every text block of the assistant messages in a <c>stream-json</c> output, in order: what the model wrote before
    /// a cap ended the call. Empty for <c>json</c> output or a model that wrote nothing.
    /// </summary>
    internal static string PartialText(string stdout)
    {
        var text = new StringBuilder();
        foreach (var line in stdout.Split('\n'))
        {
            if (CliProfileAdapters.TryObject(line) is not { } entry || Text(entry["type"]) != "assistant"
                || (entry["message"] as JsonObject)?["content"] is not JsonArray content)
                continue;
            foreach (var block in content.OfType<JsonObject>().Where(b => Text(b["type"]) == "text"))
            {
                if (Text(block["text"]) is { } part)
                    text.Append(text.Length == 0 ? "" : "\n\n").Append(part);
            }
        }

        return text.ToString();
    }

    /// <summary>
    /// Reads the <c>--output-format json</c> result. A non-zero exit, <c>is_error: true</c>, no JSON object
    /// or no <c>result</c> text is a <see cref="ClaudeCliException"/> with a bounded, redacted diagnostic.
    /// </summary>
    public static ClaudeCliResult Parse(int exitCode, string stdout, string stderr)
    {
        var root = ReadResult(stdout);
        var text = Text(root?["result"]);
        // GitHub #164: the CLI ended the call at --max-turns or --max-budget-usd. That is a clean stop, not a failure: the usage is
        // kept and the text is what the model wrote before it (the result's, else the streamed assistant text), possibly nothing.
        if (root is not null && CapOf(Text(root["subtype"])) is { } cap)
            return Usage(root, text ?? PartialText(stdout)) with
            {
                CapReason = cap,
                Turns = root["num_turns"] is JsonValue turns && turns.TryGetValue<int>(out var count) ? count : null,
            };
        var isError = root?["is_error"] is JsonValue e && e.TryGetValue<bool>(out var flag) && flag;
        if (root is null || isError || exitCode != 0)
        {
            var exit = exitCode == 0 ? "" : $" (exit {exitCode})";
            var apiStatus = (root?["api_error_status"] as JsonValue)?.ToString();
            var errorText = isError ? text : null;
            if (apiStatus is "401" or "403" || IsAuthenticationError(stderr) || IsAuthenticationError(root is null ? stdout : errorText))
            {
                var reason = apiStatus is "401" or "403" ? $"API {apiStatus} rejected the credentials." : "Not logged in or credentials rejected.";
                throw new ClaudeCliException($"claude -p authentication failed{exit}. {reason} " +
                    "Open Claude Code on the server and sign in with /login.", ClaudeCliFailureKind.Authentication);
            }

            var failure = root is null ? "printed no JSON result" : "reported an error";
            // Plain stdout may contain an incomplete answer. Only stderr or a structured error result is diagnostic text.
            var diagnostic = SafeDiagnostic(string.IsNullOrWhiteSpace(stderr) ? errorText : stderr);
            throw new ClaudeCliException($"claude -p {failure}{exit}: {diagnostic}",
                exitCode == 0 ? ClaudeCliFailureKind.Unavailable : ClaudeCliFailureKind.Exit);
        }

        if (string.IsNullOrWhiteSpace(text))
            throw new ClaudeCliException("claude -p answered with no result text.");
        return Usage(root, text);
    }

    /// <summary>The result's text with its model, tokens, cost and per-model token split.</summary>
    private static ClaudeCliResult Usage(JsonObject root, string text)
    {
        var usage = root["usage"] as JsonObject;
        var input = Long(usage, "input_tokens") + Long(usage, "cache_creation_input_tokens") + Long(usage, "cache_read_input_tokens");
        var output = Long(usage, "output_tokens");
        string? model = null;
        // GitHub #152: each model's tokens split as a price table prices them (fresh input, output, cache read, cache write).
        var split = new List<ClaudeCliModelUsage>();
        if (root["modelUsage"] is JsonObject models && models.Count > 0)
        {
            foreach (var (name, node) in models)
            {
                if (node is JsonObject entry)
                    split.Add(new(name, Long(entry, "inputTokens"), Long(entry, "outputTokens"), Long(entry, "cacheReadInputTokens"),
                        Long(entry, "cacheCreationInputTokens"), Decimal(entry["costUSD"])));
            }

            var main = models.Where(m => m.Value is JsonObject)
                .OrderByDescending(m => Decimal(m.Value!["costUSD"]))
                .ThenByDescending(m => Long(m.Value as JsonObject, "outputTokens"))
                .FirstOrDefault();
            model = main.Key;
            if (usage is null)
            {
                foreach (var (_, node) in models)
                {
                    var entry = node as JsonObject;
                    input += Long(entry, "inputTokens") + Long(entry, "cacheReadInputTokens") + Long(entry, "cacheCreationInputTokens");
                    output += Long(entry, "outputTokens");
                }
            }
        }

        var cost = Decimal(root["total_cost_usd"]);
        if (split.Count == 0 && usage is not null)
            split.Add(new(model ?? "unknown", Long(usage, "input_tokens"), output, Long(usage, "cache_read_input_tokens"),
                Long(usage, "cache_creation_input_tokens"), cost));
        // GitHub #339: the call's own usage, kept apart from modelUsage (the session's totals so far on a resume).
        var own = usage is null ? null : new ClaudeCliModelUsage(model ?? "unknown", Long(usage, "input_tokens"), Long(usage, "output_tokens"),
            Long(usage, "cache_read_input_tokens"), Long(usage, "cache_creation_input_tokens"));
        return new ClaudeCliResult(text, model ?? "unknown", input, output, cost) { Models = split.Count == 0 ? null : split, CallUsage = own };
    }

    private static JsonObject? ReadResult(string stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return null;
        if (TryObject(stdout.Trim()) is { } whole)
            return whole;
        // A warning printed ahead of the result: take the last line that is a JSON object.
        foreach (var line in stdout.Split('\n').Select(l => l.Trim()).Reverse())
        {
            if (line.StartsWith('{') && TryObject(line) is { } found)
                return found;
        }

        return null;
    }

    private static JsonObject? TryObject(string text)
    {
        try
        {
            return JsonNode.Parse(text) is JsonObject root && (root.ContainsKey("result") || root.ContainsKey("is_error")) ? root : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static long Long(JsonObject? node, string name) =>
        node?[name] is JsonValue value && value.TryGetValue<long>(out var n) ? n
        : node?[name] is JsonValue d && d.TryGetValue<double>(out var x) ? (long)x
        : 0;

    private static decimal Decimal(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<decimal>(out var d) ? d
        : node is JsonValue v && v.TryGetValue<double>(out var x) ? (decimal)x
        : 0m;

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static bool IsAuthenticationError(string? text) => text is not null && AuthenticationError().IsMatch(AnsiEscape().Replace(text, ""));

    internal static string SafeDiagnostic(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Excerpt(null);

        // Remove whole values before clipping. The final projection emits only fixed reasons,
        // so identifiers and credential formats unknown to the first pass also stay private.
        var excerpt = Excerpt(RedactDiagnostic(text));
        var reason = PublicDiagnosticReason().Match(excerpt);
        if (reason.Groups["overload"].Success)
            return "CLI backend overloaded";
        if (reason.Groups["rateLimit"].Success)
            return "CLI request rate limited";
        if (reason.Groups["network"].Success)
            return "CLI backend connection failed";
        if (reason.Groups["unknownOption"].Success)
            return "CLI reported an unknown option";
        // CARD-2522: a resume that found no conversation (the CLI kept no session store); the fan-out stops chaining on it.
        if (reason.Groups["noConversation"].Success)
            return ReviewAgentDiagnostics.NoConversation;
        return "CLI output contained no recognized public diagnostic.";
    }

    private static string RedactDiagnostic(string text)
    {
        var plain = AnsiEscape().Replace(text, "");
        plain = new string(plain.Where(c => c is '\r' or '\n' or '\t'
            || (!char.IsControl(c) && char.GetUnicodeCategory(c) != UnicodeCategory.Format)).ToArray());
        var scrubbed = SensitiveDiagnosticText().Replace(plain, "[redacted]");
        return new DiagnosticsRedactor(includePaths: false).Redact(scrubbed);
    }

    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\))")]
    private static partial Regex AnsiEscape();

    [GeneratedRegex(@"^\s*(?:error:\s*)?(?:not logged in\b|please run /login\b|invalid api key\b|authentication (?:failed|required)\b|oauth token (?:has )?expired\b|api error:\s*(?:401|403)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Multiline)]
    private static partial Regex AuthenticationError();

    [GeneratedRegex("""
        \b(?:[\w-]*[-_])?(?:authorization|cookie)["']?[ \t]*[:=][ \t]*
            (?:"(?:\\[\s\S]|[^"\\])*"?|'(?:\\[\s\S]|[^'\\])*'?|[^\r\n]*(?:\r?\n[ \t]+[^\r\n]*)*)
        | \b(?:bearer|basic)[ \t]+[^\r\n]+
        | \b[\w-]*(?:key|token|secret|password|account(?:[_-]?id)?|user(?:[_-]?name|[_-]?id))["']?[ \t]*[:=][ \t]*
            (?:"(?:\\[\s\S]|[^"\\])*"?|'(?:\\[\s\S]|[^'\\])*'?|[^\s,;}\]]+)
        | \b[a-z][a-z0-9+.-]*://[^\s/?#<>]+@
        | \b[\w.%+'-]+@[\w.-]+
        | \b(?:sk-|ghp_|gho_|github_pat_|xox[a-z]*-)[a-z0-9_-]+
        | \b(?:eyj[a-z0-9_-]*|e30)\.[a-z0-9_-]+\.[a-z0-9_-]+\b
        | [a-z0-9_+/-]{32,}={0,2}
        | (?:[a-z]:[\\/]users[\\/]|/(?:home|users)/)[^\\/\s"']+
        """, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.IgnorePatternWhitespace | RegexOptions.NonBacktracking)]
    private static partial Regex SensitiveDiagnosticText();

    [GeneratedRegex(
        @"\b(?:(?<overload>(?:529|overloaded))|(?<rateLimit>(?:429|rate[ -]limit(?:ed)?))|"
        + @"(?<network>(?:ECONNREFUSED|ECONNRESET|ENOTFOUND|connection (?:refused|reset)))|"
        + @"(?<unknownOption>unknown option)|(?<noConversation>no conversation found))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PublicDiagnosticReason();

    public static string Excerpt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "(no output)";
        var trimmed = text.Trim().ReplaceLineEndings(" ");
        return trimmed.Length <= 500 ? trimmed : trimmed[..500] + "...";
    }

    private static string Describe(TimeSpan span) => span.TotalMinutes >= 1 ? $"{span.TotalMinutes:0.#} minutes" : $"{span.TotalSeconds:0}s";
}

/// <summary>
/// <see cref="IReviewCheckout"/> over the <c>git</c> CLI: <c>git -C &lt;repo&gt; fetch --no-tags origin
/// +refs/pull/&lt;n&gt;/head:refs/antiphon/review/pull/&lt;n&gt;</c> when the head is missing, then
/// <c>git -C &lt;repo&gt; worktree add --detach &lt;dir&gt; &lt;sha&gt;</c>; afterwards the folder
/// is deleted here (<see cref="IScratchFolders"/>), and <c>worktree remove --force</c> and <c>worktree prune</c> drop its
/// registration. Calls on one repository run one at a time, so two reviewer groups never fetch the same ref at once. A GitHub remote's fetch carries the code host's
/// token as an <c>http.&lt;web root&gt;.extraheader</c> given to git through <c>GIT_CONFIG_COUNT</c> /
/// <c>GIT_CONFIG_KEY_0</c> / <c>GIT_CONFIG_VALUE_0</c> in its environment only, scoped to that host; and a
/// missing mirror (<c>Review:Agents:MirrorRoot</c>) is first created with <c>git init --bare</c> and an origin
/// of <c>{web root}/{owner}/{name}.git</c>.
/// </summary>
public sealed class GitReviewCheckout(ILogger<GitReviewCheckout> logger, IScratchFolders folders, IReviewGitCredentials? credentials = null) : IReviewCheckout
{
    private static readonly TimeSpan LocalTimeout = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan AddTimeout = TimeSpan.FromMinutes(5);

    private static readonly IReadOnlyDictionary<string, string?> GitEnvironment = new Dictionary<string, string?>
    {
        ["GIT_TERMINAL_PROMPT"] = "0",
    };

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);

    public Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct) =>
        AddAsync(repoPath, remote, prNumber, headSha, directory, fetchSha: false, ct);

    /// <summary>GitHub #232: a package repo's commit has no PR to fetch it by, so a mirror without it fetches the SHA itself.</summary>
    public Task AddCommitAsync(string repoPath, ReviewCheckoutRemote remote, string sha, string directory, CancellationToken ct) =>
        AddAsync(repoPath, remote, null, sha, directory, fetchSha: true, ct);

    /// <summary>GitHub #368: makes the head reachable without a worktree, so a run can find out before any model call.</summary>
    public async Task<string?> TryReachHeadAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, CancellationToken ct)
    {
        var gate = Gate(repoPath);
        await gate.WaitAsync(ct);
        try
        {
            return await ReachAsync(repoPath, remote, prNumber, headSha, fetchSha: false, ct);
        }
        catch (ReviewAgentRunnerException ex)
        {
            return ex.Message;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, bool fetchSha,
        CancellationToken ct)
    {
        var gate = Gate(repoPath);
        await gate.WaitAsync(ct);
        try
        {
            if (await ReachAsync(repoPath, remote, prNumber, headSha, fetchSha, ct) is { } problem)
                throw new ReviewAgentRunnerException(problem);

            if (folders.Delete(directory) is { } left)
                throw new ReviewAgentRunnerException($"There is no room for the checkout: {left}");
            folders.Make(directory);
            try
            {
                // Forced twice, here and below: a server stopped earlier may have left the path registered, and locked if git was adding it.
                var add = await GitAsync(repoPath, ["worktree", "add", "--force", "--force", "--detach", directory, headSha], AddTimeout, ct);
                if (!add.Succeeded)
                    throw new ReviewAgentRunnerException($"git worktree add at {headSha} in {repoPath} failed: {add.Diagnostic}");
            }
            catch
            {
                if (folders.Delete(directory) is { } rest)
                    logger.LogWarning("The failed one-shot reviewer worktree of {RepoPath} is still there: {Reason}", repoPath, rest);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The commit made reachable in the repository (a missing mirror created first): by its SHA for a package commit, else from the PR ref,
    /// then by its SHA when the ref no longer holds it. Returns why it cannot be, null when it is. Runs under the repository's gate.
    /// </summary>
    private async Task<string?> ReachAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, bool fetchSha,
        CancellationToken ct)
    {
        ReviewGitCredential? credential = null;
        if (remote is { CreateMirror: true } && !Directory.Exists(repoPath))
        {
            credential = await MirrorCredentialAsync(remote.Repo, ct);
            await CreateMirrorAsync(repoPath, new Uri(credential.WebRoot, remote.Repo.Trim() + ".git"), ct);
        }

        if (fetchSha && remote is not null && !await ResolvesAsync(repoPath, headSha, ct))
        {
            credential ??= await CredentialAsync(remote.Repo, ct);
            var fetched = await GitAsync(repoPath, ["fetch", "--no-tags", "origin", headSha], FetchTimeout, ct, FetchEnvironment(credential));
            if (!fetched.Succeeded)
                return $"Fetching {headSha} from origin into {repoPath} failed: {fetched.Diagnostic}";
        }

        if (await ResolvesAsync(repoPath, headSha, ct))
            return null;
        if (prNumber is not { } number || number <= 0)
            return $"The reviewed head {headSha} is not in {repoPath}, and there is no PR number to fetch it by.";
        if (remote is not null)
            credential ??= await CredentialAsync(remote.Repo, ct);
        var target = $"refs/antiphon/review/pull/{number}";
        var fetch = await GitAsync(repoPath, ["fetch", "--no-tags", "origin", $"+refs/pull/{number}/head:{target}"], FetchTimeout, ct,
            FetchEnvironment(credential));
        if (fetch.Succeeded && await ResolvesAsync(repoPath, headSha, ct))
        {
            logger.LogInformation("Fetched PR {PrNumber} head {HeadSha} into {RepoPath} for a one-shot reviewer", number, headSha, repoPath);
            return null;
        }

        // GitHub #368: a force-push or rebase leaves an earlier head (an eval case's pinned headSha) off refs/pull/<n>/head, but the code
        // host still serves the commit by its SHA.
        var bySha = await GitAsync(repoPath, ["fetch", "--no-tags", "origin", headSha], FetchTimeout, ct, FetchEnvironment(credential));
        if (bySha.Succeeded && await ResolvesAsync(repoPath, headSha, ct))
        {
            logger.LogInformation("Fetched {HeadSha} into {RepoPath} by its SHA: PR {PrNumber}'s head ref no longer holds it", headSha, repoPath, number);
            return null;
        }

        return fetch.Succeeded
            ? $"origin's refs/pull/{number}/head does not contain {headSha}, and origin did not serve it by its SHA either ({bySha.Diagnostic}) "
              + "(the PR moved; Refresh the run)."
            : $"Fetching refs/pull/{number}/head from origin into {repoPath} failed: {fetch.Diagnostic}; fetching {headSha} by its SHA failed too "
              + $"({bySha.Diagnostic}).";
    }

    public async Task<string?> DiffAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string fromSha, string headSha,
        CancellationToken ct)
    {
        if (!IsCommit(fromSha) || !IsCommit(headSha))
            throw new ReviewAgentRunnerException($"'{fromSha}...{headSha}' is not a commit range.");
        var gate = Gate(repoPath);
        await gate.WaitAsync(ct);
        try
        {
            ReviewGitCredential? credential = null;
            if (remote is { CreateMirror: true } && !Directory.Exists(repoPath))
            {
                credential = await MirrorCredentialAsync(remote.Repo, ct);
                await CreateMirrorAsync(repoPath, new Uri(credential.WebRoot, remote.Repo.Trim() + ".git"), ct);
            }

            foreach (var sha in new[] { fromSha, headSha }.Distinct(StringComparer.Ordinal))
            {
                if (await ResolvesAsync(repoPath, sha, ct))
                    continue;
                if (remote is null)
                    throw new ReviewAgentRunnerException($"{sha} is not in {repoPath}, and there is no remote to fetch it from.");
                credential ??= await CredentialAsync(remote.Repo, ct);
                var fetched = await GitAsync(repoPath, ["fetch", "--no-tags", "origin", sha], FetchTimeout, ct, FetchEnvironment(credential));
                if (!fetched.Succeeded && sha == headSha && prNumber is int number && number > 0)
                    fetched = await GitAsync(repoPath, ["fetch", "--no-tags", "origin", $"+refs/pull/{number}/head:refs/antiphon/review/pull/{number}"],
                        FetchTimeout, ct, FetchEnvironment(credential));
                if (!fetched.Succeeded || !await ResolvesAsync(repoPath, sha, ct))
                    throw new ReviewAgentRunnerException($"Fetching {sha} from origin into {repoPath} failed: {fetched.Diagnostic}");
            }

            var diff = await StartGitAsync(repoPath, ["diff", "--find-renames", $"{fromSha}...{headSha}", "--"], AddTimeout, ct);
            if (diff.TimedOut || diff.ExitCode != 0)
                throw new ReviewAgentRunnerException(diff.TimedOut
                    ? $"git diff did not finish within {AddTimeout.TotalMinutes:0} minutes"
                    : $"git diff {fromSha}...{headSha} in {repoPath} failed: exit {diff.ExitCode}: {ClaudeCliProcess.Excerpt(diff.StandardError)}");
            logger.LogInformation("Read the diff {From}...{Head} from {RepoPath} ({Chars} characters)", fromSha, headSha, repoPath, diff.StandardOutput.Length);
            return diff.StandardOutput;
        }
        finally
        {
            gate.Release();
        }
    }

    private static bool IsCommit(string sha) => sha.Length is >= 7 and <= 64 && sha.All(Uri.IsHexDigit);

    public async Task RemoveAsync(string repoPath, string directory, CancellationToken ct)
    {
        var gate = Gate(repoPath);
        try
        {
            await gate.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        try
        {
            if (await Task.Run(() => folders.Delete(directory), CancellationToken.None) is { } left)
            {
                logger.LogWarning("The one-shot reviewer worktree of {RepoPath} is still there: {Reason}", repoPath, left);
                return;
            }

            // The folder is gone, so this only drops the registration.
            var remove = await GitAsync(repoPath, ["worktree", "remove", "--force", "--force", directory], LocalTimeout, ct);
            if (!remove.Succeeded)
                logger.LogWarning("git worktree remove {Directory} in {RepoPath} failed: {Diagnostic}", directory, repoPath, remove.Diagnostic);

            var prune = await GitAsync(repoPath, ["worktree", "prune"], LocalTimeout, ct);
            if (!prune.Succeeded)
                logger.LogWarning("git worktree prune in {RepoPath} failed: {Diagnostic}", repoPath, prune.Diagnostic);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Removing the one-shot reviewer worktree {Directory} in {RepoPath} failed", directory, repoPath);
        }
        finally
        {
            gate.Release();
        }
    }

    private SemaphoreSlim Gate(string repoPath) => _gates.GetOrAdd(Path.GetFullPath(repoPath).TrimEnd('\\', '/'), _ => new SemaphoreSlim(1, 1));

    /// <summary>
    /// The host's credential for a fetch into an existing clone, or none when it cannot be had: the fetch then
    /// runs without a token, as it did before (a public repo, or a clone with its own credential helper).
    /// </summary>
    private async Task<ReviewGitCredential?> CredentialAsync(string repo, CancellationToken ct)
    {
        if (credentials is null)
            return null;
        try
        {
            return await credentials.GetAsync(repo, ct);
        }
        catch (CodeHostException ex)
        {
            // The message is ours or GitHub's error text; neither carries a token.
            logger.LogWarning("No git credential for {Repo} ({Reason}); fetching without one", repo, ex.Message);
            return null;
        }
    }

    /// <summary>
    /// The credential a new mirror needs for its origin's web root: a host that cannot give one fails the
    /// reviewer with the reason rather than leave a mirror pointing at the wrong host.
    /// </summary>
    private async Task<ReviewGitCredential> MirrorCredentialAsync(string repo, CancellationToken ct)
    {
        if (credentials is null)
            return new ReviewGitCredential(GitHubWebRoot.Default, null);
        try
        {
            return await credentials.GetAsync(repo, ct);
        }
        catch (CodeHostException ex)
        {
            throw new ReviewAgentRunnerException($"No mirror of {repo} could be made: {ex.Message}");
        }
    }

    /// <summary><c>git init --bare</c> plus the origin; a half-made mirror is deleted so the next review tries again.</summary>
    private async Task CreateMirrorAsync(string repoPath, Uri origin, CancellationToken ct)
    {
        var full = Path.GetFullPath(repoPath);
        var parent = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(parent);
        var init = await GitAsync(parent, ["init", "--bare", "--quiet", full], LocalTimeout, ct);
        var remote = init.Succeeded ? await GitAsync(full, ["remote", "add", "origin", origin.AbsoluteUri], LocalTimeout, ct) : init;
        if (!remote.Succeeded)
        {
            ReviewChildProcess.TryDeleteDirectory(full);
            throw new ReviewAgentRunnerException($"Creating the mirror {full} of {origin.AbsoluteUri} failed: {remote.Diagnostic}");
        }

        logger.LogInformation("Created the reviewer mirror {RepoPath} of {Origin}", full, origin.AbsoluteUri);
    }

    /// <summary>
    /// The fetch's environment: with a token, one <c>http.&lt;web root&gt;.extraheader</c> through git's
    /// <c>GIT_CONFIG_*</c> variables, so the token is never an argument and only goes to that host.
    /// </summary>
    internal static IReadOnlyDictionary<string, string?> FetchEnvironment(ReviewGitCredential? credential)
    {
        if (credential is not { Token: { Length: > 0 } token })
            return GitEnvironment;
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + token));
        return new Dictionary<string, string?>(GitEnvironment)
        {
            ["GIT_CONFIG_COUNT"] = "1",
            ["GIT_CONFIG_KEY_0"] = $"http.{credential.WebRoot.AbsoluteUri}.extraheader",
            ["GIT_CONFIG_VALUE_0"] = "AUTHORIZATION: basic " + basic,
        };
    }

    private async Task<bool> ResolvesAsync(string repoPath, string sha, CancellationToken ct)
    {
        try { return await new Antiphon.GitApi.GitCommandRepository(new LocalGitRunner(), repoPath).ResolveCommitAsync(sha, ct) is not null; }
        catch (Antiphon.GitApi.GitCommandException) { return false; }
    }

    private static async Task<(bool Succeeded, string Diagnostic)> GitAsync(string repoPath, IReadOnlyList<string> arguments, TimeSpan timeout,
        CancellationToken ct, IReadOnlyDictionary<string, string?>? environment = null)
    {
        var outcome = await StartGitAsync(repoPath, arguments, timeout, ct, environment);
        if (outcome.TimedOut)
            return (false, $"git {arguments[0]} did not finish within {timeout.TotalMinutes:0} minutes");
        return (outcome.ExitCode == 0, outcome.ExitCode == 0 ? "" : $"exit {outcome.ExitCode}: " +
            ClaudeCliProcess.Excerpt(string.IsNullOrWhiteSpace(outcome.StandardError) ? outcome.StandardOutput : outcome.StandardError));
    }

    private static async Task<ReviewChildProcess.Outcome> StartGitAsync(string repoPath, IReadOnlyList<string> arguments,
        TimeSpan timeout, CancellationToken ct, IReadOnlyDictionary<string, string?>? environment = null)
    {
        try
        {
            return await ReviewChildProcess.RunAsync("git", ["-C", repoPath, .. arguments], null, Path.GetTempPath(), timeout,
                environment ?? GitEnvironment, ct);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            throw new ReviewAgentRunnerException($"git could not be started: {ex.Message}");
        }
    }

    /// <summary>Local git reads under <see cref="LocalTimeout"/> and the checkout's git environment; a timeout is a failed exit.</summary>
    private sealed class LocalGitRunner : Antiphon.GitApi.IGitCommandRunner
    {
        public async Task<Antiphon.Server.Application.Dtos.LandingGitResult> RunAsync(string repository,
            IReadOnlyList<string> arguments, CancellationToken ct)
        {
            var outcome = await StartGitAsync(repository, arguments, LocalTimeout, ct);
            return outcome.TimedOut
                ? new(-1, "", $"git {arguments[0]} did not finish within {LocalTimeout.TotalMinutes:0} minutes")
                : new(outcome.ExitCode, outcome.StandardOutput, outcome.StandardError);
        }
    }
}

/// <summary>
/// One child process for the review engine's one-shot transports: arguments as a list (no shell), optional
/// stdin written as UTF-8 and closed, stdout and stderr captured, and the whole process tree killed on the
/// timeout or on cancellation.
/// </summary>
internal static class ReviewChildProcess
{
    /// <summary><see cref="Stopped"/> (GitHub #164): the caller's stop token ended the run (not the timeout); the tree was killed.</summary>
    public sealed record Outcome(int ExitCode, string StandardOutput, string StandardError, bool TimedOut, bool Stopped = false);

    private static readonly TimeSpan DrainAfterKill = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Runs <paramref name="fileName"/>. <paramref name="environment"/> sets variables, and a null value removes one.
    /// Returns <see cref="Outcome.TimedOut"/> after killing the tree at the timeout, and <see cref="Outcome.Stopped"/> after killing
    /// it when <paramref name="stop"/> is cancelled (GitHub #164: a per-call cap); throws
    /// <see cref="OperationCanceledException"/> after killing it when <paramref name="ct"/> is cancelled.
    /// </summary>
    public static async Task<Outcome> RunAsync(string fileName, IReadOnlyList<string> arguments, string? stdin, string workingDirectory,
        TimeSpan timeout, IReadOnlyDictionary<string, string?>? environment, CancellationToken ct,
        Func<string, Task>? captureEventLineAsync = null, CancellationToken stop = default)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = stdin is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        if (stdin is not null)
            info.StandardInputEncoding = new UTF8Encoding(false);
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        if (environment is not null)
        {
            foreach (var (name, value) in environment)
            {
                if (value is null)
                    info.Environment.Remove(name);
                else
                    info.Environment[name] = value;
            }
        }

        using var process = new Process { StartInfo = info };
        process.Start();
        using var stopCapture = new CancellationTokenSource();
        var stdout = captureEventLineAsync is null
            ? process.StandardOutput.ReadToEndAsync(CancellationToken.None)
            : ReadEventsAsync(process.StandardOutput, captureEventLineAsync, stopCapture.Token);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, stop);
        limit.CancelAfter(timeout > TimeSpan.Zero ? timeout : TimeSpan.FromMilliseconds(1));
        try
        {
            if (stdin is not null)
            {
                try
                {
                    await process.StandardInput.WriteAsync(stdin.AsMemory(), limit.Token);
                    await process.StandardInput.FlushAsync(limit.Token);
                }
                catch (IOException)
                {
                    // The child exited (or closed stdin) before reading it all; its exit code and stderr say why.
                }
                finally
                {
                    try
                    {
                        process.StandardInput.Close();
                    }
                    catch (IOException)
                    {
                    }
                }
            }

            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            var partialOut = await DrainAsync(stdout);
            await stopCapture.CancelAsync();
            var partialErr = await DrainAsync(stderr);
            ct.ThrowIfCancellationRequested();
            var stopped = stop.IsCancellationRequested;
            return new Outcome(-1, partialOut, partialErr, TimedOut: !stopped, Stopped: stopped);
        }

        return new Outcome(process.ExitCode, await stdout, await stderr, TimedOut: false);
    }

    private static async Task<string> ReadEventsAsync(StreamReader reader, Func<string, Task> capture, CancellationToken ct)
    {
        var stdout = new StringBuilder();
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            await capture(line);
            stdout.Append(line).Append('\n');
        }
        return stdout.ToString();
    }

    public static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            process.WaitForExit(DrainAfterKill);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
        }
    }

    private static async Task<string> DrainAsync(Task<string> read)
    {
        var done = await Task.WhenAny(read, Task.Delay(DrainAfterKill));
        return done == read && read.IsCompletedSuccessfully ? read.Result : "";
    }
}
