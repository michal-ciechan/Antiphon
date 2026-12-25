using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>
/// GitHub #120: one CLI profile's argument template and output parser, for <see cref="ClaudeCliProcess"/>. The
/// descriptor (<see cref="ReviewCliProfile"/>) says what the profile is; the adapter says how to call it: the argument
/// list (prompt, model, tool restriction, settings isolation), whether the prompt goes on stdin, the environment
/// changes, and how its stdout and exit code become a <see cref="ClaudeCliResult"/> or a <see cref="ClaudeCliException"/>.
/// The working directory is the child's own working directory for every profile.
/// </summary>
public interface ICliProfileAdapter
{
    ReviewCliProfile Profile { get; }

    IReadOnlyList<string> Arguments(ClaudeCliRequest request);

    /// <summary>The text written to stdin; null when the prompt travels on the command line or in a file.</summary>
    string? Stdin(ClaudeCliRequest request);

    /// <summary>
    /// True when <see cref="ClaudeCliProcess"/> writes the prompt to a file and prepends <c>--prompt-file</c>.
    /// The adapter's own argument list stays free of that path.
    /// </summary>
    bool PromptFromFile { get; }

    /// <summary>Variables to set; a null value removes one.</summary>
    IReadOnlyDictionary<string, string?> Environment { get; }

    ClaudeCliResult Parse(int exitCode, string stdout, string stderr, ClaudeCliRequest request);

    /// <summary>The arguments that print the executable's version on stdout.</summary>
    IReadOnlyList<string> VersionArguments { get; }
}

/// <summary>The adapter of each built-in profile.</summary>
public static partial class CliProfileAdapters
{
    public static readonly ICliProfileAdapter ClaudeCode = new ClaudeCodeCliAdapter();
    public static readonly ICliProfileAdapter Codex = new CodexCliAdapter();
    public static readonly ICliProfileAdapter Grok = new GrokCliAdapter();

    public static ICliProfileAdapter For(ReviewCliProfile profile) => profile.Name switch
    {
        ReviewCliProfiles.ClaudeCodeName => ClaudeCode,
        ReviewCliProfiles.CodexName => Codex,
        ReviewCliProfiles.GrokName => Grok,
        _ => throw new CliProfileRefusedException(profile.Name, $"CLI profile '{profile.Name}' has no adapter."),
    };

    /// <summary>
    /// The version token in a <c>--version</c> line (<c>2.1.3 (Claude Code)</c>, <c>codex-cli 0.172.0</c>,
    /// <c>grok 1.0.13 (5e9a58528b76) [stable]</c>); else the first line, clipped; null for no output.
    /// </summary>
    public static string? ParseVersion(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return null;
        var match = VersionToken().Match(stdout);
        if (match.Success)
            return match.Value;
        var line = stdout.Trim().Split('\n')[0].Trim();
        return line.Length == 0 ? null : line.Length <= 64 ? line : line[..64];
    }

    [GeneratedRegex(@"\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z][0-9A-Za-z.-]*)?", RegexOptions.CultureInvariant)]
    private static partial Regex VersionToken();

    internal static long Long(JsonObject? node, string name) =>
        node?[name] is JsonValue value && value.TryGetValue<long>(out var n) ? n
        : node?[name] is JsonValue d && d.TryGetValue<double>(out var x) ? (long)x
        : 0;

    internal static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    internal static JsonObject? TryObject(string line)
    {
        var trimmed = line.Trim();
        if (!trimmed.StartsWith('{'))
            return null;
        try
        {
            return JsonNode.Parse(trimmed) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string Exit(int exitCode) => exitCode == 0 ? "" : $" (exit {exitCode})";
}

/// <summary>
/// Claude Code: the argument list, stdin, environment and JSON parsing <see cref="ClaudeCliProcess"/> always used
/// (<c>--tools</c> plus <c>--allowedTools</c> as the read-only allowlist, <c>--setting-sources ""</c> and
/// <c>--strict-mcp-config</c> as settings isolation). Unchanged by GitHub #120.
/// </summary>
internal sealed class ClaudeCodeCliAdapter : ICliProfileAdapter
{
    private static readonly IReadOnlyDictionary<string, string?> NoNesting = ClaudeCliProcess.NestingMarkers.ToDictionary(name => name, _ => (string?)null);

    public ReviewCliProfile Profile => ReviewCliProfiles.ClaudeCode;

    public IReadOnlyList<string> Arguments(ClaudeCliRequest request) => ClaudeCliProcess.Arguments(request);

    public string? Stdin(ClaudeCliRequest request) => request.Prompt;

    public bool PromptFromFile => false;

    public IReadOnlyDictionary<string, string?> Environment => NoNesting;

    public ClaudeCliResult Parse(int exitCode, string stdout, string stderr, ClaudeCliRequest request) => ClaudeCliProcess.Parse(exitCode, stdout, stderr);

    public IReadOnlyList<string> VersionArguments { get; } = ["--version"];
}

/// <summary>
/// Codex: <c>codex exec --json --skip-git-repo-check -c sandbox_mode="read-only" [-m &lt;model&gt;] -</c> with the prompt
/// on stdin, the shape the session runner's A2A turn runner measured (codex-cli 0.172.0). Codex names no tools: its
/// read-only sandbox refuses every write, and the model reads with the shell commands that sandbox allows, so the
/// reviewer contract (read, grep, glob) holds as "no writes" rather than as an exact tool list. No documented flag
/// isolates the user's Codex configuration (<c>CODEX_HOME</c>) or the checkout's <c>AGENTS.md</c>. The output is one
/// JSON event per line: the answer is the last <c>item.completed</c> <c>agent_message</c>, the usage is
/// <c>turn.completed</c>'s (<c>cached_input_tokens</c> is a subset of <c>input_tokens</c>), and <c>turn.failed</c> or
/// <c>error</c> is a failure. Codex reports no cost and no model, so the cost is 0 and the model is the requested one;
/// GitHub #152: the token split rides on <see cref="ClaudeCliResult.Models"/> so a <c>Review:Providers:codex-cli</c> price row can price it.
/// </summary>
internal sealed class CodexCliAdapter : ICliProfileAdapter
{
    public ReviewCliProfile Profile => ReviewCliProfiles.Codex;

    public IReadOnlyList<string> Arguments(ClaudeCliRequest request)
    {
        var arguments = new List<string> { "exec", "--json", "--skip-git-repo-check", "-c", "sandbox_mode=\"read-only\"" };
        if (!string.IsNullOrWhiteSpace(request.Model))
            arguments.AddRange(["-m", request.Model.Trim()]);
        arguments.Add("-");
        return arguments;
    }

    public string? Stdin(ClaudeCliRequest request) => request.Prompt;

    public bool PromptFromFile => false;

    public IReadOnlyDictionary<string, string?> Environment { get; } = new Dictionary<string, string?>();

    public IReadOnlyList<string> VersionArguments { get; } = ["--version"];

    public ClaudeCliResult Parse(int exitCode, string stdout, string stderr, ClaudeCliRequest request)
    {
        string? message = null, failure = null;
        JsonObject? usage = null;
        var completed = false;
        foreach (var line in stdout.Split('\n'))
        {
            if (CliProfileAdapters.TryObject(line) is not { } root || CliProfileAdapters.Text(root["type"]) is not { } type)
                continue;
            switch (type)
            {
                case "item.completed" when root["item"] is JsonObject item && CliProfileAdapters.Text(item["type"]) == "agent_message":
                    message = CliProfileAdapters.Text(item["text"]) ?? message;
                    break;
                case "turn.completed":
                    completed = true;
                    usage = root["usage"] as JsonObject;
                    break;
                case "turn.failed":
                    failure = (root["error"] as JsonObject)?["message"] is { } m ? CliProfileAdapters.Text(m) : null;
                    failure ??= "Codex reported turn.failed.";
                    break;
                case "error":
                    failure ??= CliProfileAdapters.Text(root["message"]) ?? "Codex reported an error.";
                    break;
            }
        }

        if (failure is not null || !completed || exitCode != 0)
        {
            var exit = CliProfileAdapters.Exit(exitCode);
            if (IsAuthenticationError(failure) || IsAuthenticationError(stderr))
                throw new ClaudeCliException($"codex exec authentication failed{exit}. Sign in on the server with codex login.",
                    ClaudeCliFailureKind.Authentication);
            var what = failure is not null ? "reported an error" : completed ? "exited after the turn completed" : "did not complete the turn";
            throw new ClaudeCliException($"codex exec {what}{exit}: {ClaudeCliProcess.SafeDiagnostic(failure ?? stderr)}",
                exitCode == 0 ? ClaudeCliFailureKind.Unavailable : ClaudeCliFailureKind.Exit);
        }

        if (string.IsNullOrWhiteSpace(message))
            throw new ClaudeCliException("codex exec answered with no agent message.");
        var model = string.IsNullOrWhiteSpace(request.Model) ? "unknown" : request.Model.Trim();
        // GitHub #152: the token split a price table prices. cached_input_tokens (and cache_write_input_tokens, when reported)
        // are part of input_tokens; output_tokens already counts the reasoning tokens. Codex reports no cost of its own.
        var input = CliProfileAdapters.Long(usage, "input_tokens");
        var output = CliProfileAdapters.Long(usage, "output_tokens");
        var cacheRead = CliProfileAdapters.Long(usage, "cached_input_tokens");
        var cacheWrite = CliProfileAdapters.Long(usage, "cache_write_input_tokens");
        var split = new ClaudeCliModelUsage(model, Math.Max(0, input - cacheRead - cacheWrite), output, cacheRead, cacheWrite);
        return new ClaudeCliResult(message, model, input, output, 0m) { Models = [split] };
    }

    private static bool IsAuthenticationError(string? text) => text is not null
        && Regex.IsMatch(text, @"\b401\b|\bunauthorized\b|\bnot logged in\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}

/// <summary>
/// Grok one-shot review (grok 1.0.41): <c>--output-format streaming-json --cwd --permission-mode dontAsk
/// --no-subagents --disable-web-search</c>, plus <c>--model</c> and <c>--max-turns</c> when set. The only read-only
/// enforcement is <c>--permission-mode dontAsk</c>: the CLI denies actions that need approval and does not prompt.
/// Read tools and Grok's built-in read-only shell commands still run. The launch passes no <c>--sandbox</c> and no
/// <c>--tools</c>. <see cref="ClaudeCliProcess"/> writes the prompt to a file and prepends <c>--prompt-file</c>.
/// The parser reads <c>streaming-json</c> in the shape <c>GrokStreamEvent</c> already records. It is not a capture
/// from grok 1.0.41.
/// </summary>
internal sealed class GrokCliAdapter : ICliProfileAdapter
{
    public ReviewCliProfile Profile => ReviewCliProfiles.Grok;

    public bool PromptFromFile => true;

    public IReadOnlyList<string> Arguments(ClaudeCliRequest request)
    {
        var arguments = new List<string>
        {
            "--output-format", "streaming-json",
            "--cwd", request.WorkingDirectory,
            "--permission-mode", "dontAsk",
            "--no-subagents",
            "--disable-web-search",
        };
        if (!string.IsNullOrWhiteSpace(request.Model))
            arguments.AddRange(["--model", request.Model.Trim()]);
        if (request.MaxTurns is > 0 and var turns)
            arguments.AddRange(["--max-turns", turns.ToString(CultureInfo.InvariantCulture)]);
        return arguments;
    }

    public string? Stdin(ClaudeCliRequest request) => null;

    public IReadOnlyDictionary<string, string?> Environment { get; } = new Dictionary<string, string?>();

    public IReadOnlyList<string> VersionArguments { get; } = ["--version"];

    public ClaudeCliResult Parse(int exitCode, string stdout, string stderr, ClaudeCliRequest request)
    {
        var text = new StringBuilder();
        JsonObject? usage = null;
        string? failure = null;
        var completed = false;
        foreach (var line in stdout.Split('\n'))
        {
            if (CliProfileAdapters.TryObject(line) is not { } root || CliProfileAdapters.Text(root["type"]) is not { } type)
                continue;
            switch (type)
            {
                case "text" when root["data"] is JsonValue data && data.TryGetValue<string>(out var chunk):
                    text.Append(chunk);
                    break;
                case "error":
                    failure ??= CliProfileAdapters.Text(root["message"]) ?? "Grok reported an error.";
                    break;
                case "end":
                    completed = true;
                    usage = root["usage"] as JsonObject;
                    break;
            }
        }

        if (failure is not null || !completed || exitCode != 0)
        {
            var exit = CliProfileAdapters.Exit(exitCode);
            if (IsAuthentication(failure) || IsAuthentication(stderr))
                throw new ClaudeCliException($"grok -p authentication failed{exit}. Sign in on the server with grok login.",
                    ClaudeCliFailureKind.Authentication);
            var what = failure is not null ? "reported an error" : completed ? "exited after the turn completed" : "did not complete the turn";
            throw new ClaudeCliException($"grok -p {what}{exit}: {ClaudeCliProcess.SafeDiagnostic(failure ?? stderr)}",
                exitCode == 0 ? ClaudeCliFailureKind.Unavailable : ClaudeCliFailureKind.Exit);
        }

        var answer = text.ToString();
        if (string.IsNullOrWhiteSpace(answer))
            throw new ClaudeCliException("grok -p answered with no text.");
        var model = string.IsNullOrWhiteSpace(request.Model) ? "unknown" : request.Model.Trim();
        var input = CliProfileAdapters.Long(usage, "input_tokens");
        var output = CliProfileAdapters.Long(usage, "output_tokens");
        var cacheRead = CliProfileAdapters.Long(usage, "cache_read_input_tokens");
        var cacheWrite = CliProfileAdapters.Long(usage, "cache_creation_input_tokens");
        var split = new ClaudeCliModelUsage(model, Math.Max(0, input - cacheRead - cacheWrite), output, cacheRead, cacheWrite);
        return new ClaudeCliResult(answer, model, input, output, 0m) { Models = [split] };
    }

    private static bool IsAuthentication(string? text) => text is not null
        && (text.Contains("grok login", StringComparison.Ordinal)
            || text.Contains("Not signed in", StringComparison.Ordinal)
            || text.Contains("Not logged in", StringComparison.Ordinal)
            || text.Contains("No cached credentials", StringComparison.Ordinal));
}
