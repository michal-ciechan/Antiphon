using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Review;

/// <summary>GitHub #172: one file a reviewer read or searched, as its transcript shows it.</summary>
public sealed record ReviewTranscriptRead(string Tool, string Path)
{
    public const string Read = "read";
    public const string Grep = "grep";
}

/// <summary>
/// GitHub #172: the files a reviewer opened (<c>Read</c>) or searched (<c>Grep</c>) in a retained transcript (#110 / #111):
/// Claude Code's <c>tool_use</c> blocks (Read, Grep with a file path), Codex's shell commands (<c>item.started</c>
/// <c>command_execution</c>, or a <c>function_call</c> named <c>shell</c>) whose program reads (cat, sed, head, nl, ...) or
/// searches (rg, grep, ...) named files. Paths are made repo-relative with the transcript's <c>cwd</c> and matched against the
/// repo's known paths; a path that matches none is dropped (it is outside the checkout, or not a file).
/// </summary>
public static partial class ReviewTranscriptReads
{
    private static readonly HashSet<string> ReadTools = new(StringComparer.OrdinalIgnoreCase) { "Read", "View", "NotebookRead", "read_file" };
    private static readonly HashSet<string> GrepTools = new(StringComparer.OrdinalIgnoreCase) { "Grep", "grep", "search" };

    private static readonly HashSet<string> ReadPrograms = new(StringComparer.OrdinalIgnoreCase)
        { "cat", "sed", "nl", "head", "tail", "less", "more", "bat", "awk", "type", "Get-Content", "gc" };

    private static readonly HashSet<string> GrepPrograms = new(StringComparer.OrdinalIgnoreCase)
        { "rg", "grep", "egrep", "fgrep", "ag", "ack", "findstr", "Select-String", "sls", "git-grep" };

    /// <summary>
    /// The reads in <paramref name="transcript"/> (JSONL), in order. <paramref name="known"/> holds the repo's paths (the head's
    /// files, else at least the changed and packed ones); with none known, a relative path is taken as it stands.
    /// </summary>
    public static IReadOnlyList<ReviewTranscriptRead> Parse(string? transcript, IReadOnlySet<string> known)
    {
        var reads = new List<ReviewTranscriptRead>();
        if (string.IsNullOrWhiteSpace(transcript))
            return reads;
        string? cwd = null;
        foreach (var line in transcript.Split('\n'))
        {
            if (line.Length < 2 || line[0] != '{')
                continue;
            JsonObject? row;
            try
            {
                row = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                continue;
            }

            if (row is null)
                continue;
            cwd ??= Text(row["cwd"]) ?? Text((row["payload"] as JsonObject)?["cwd"]);
            var type = Text(row["type"]);
            if (type == "assistant" && (row["message"] as JsonObject)?["content"] is JsonArray content)
            {
                foreach (var block in content.OfType<JsonObject>().Where(b => Text(b["type"]) is "tool_use" or "server_tool_use"))
                {
                    var name = Text(block["name"]) ?? "";
                    var input = block["input"] as JsonObject;
                    if (ReadTools.Contains(name))
                        Add(ReviewTranscriptRead.Read, Text(input?["file_path"]) ?? Text(input?["path"]));
                    else if (GrepTools.Contains(name))
                        Add(ReviewTranscriptRead.Grep, Text(input?["path"]));
                }
            }
            else if (type == "item.started" && row["item"] is JsonObject item && Text(item["type"]) == "command_execution")
            {
                Command(Text(item["command"]));
            }
            else if (type == "response_item" && row["payload"] is JsonObject payload && Text(payload["type"]) == "function_call"
                && Text(payload["name"]) is "shell" or "exec_command" or "shell_command" or "local_shell")
            {
                Command(Arguments(Text(payload["arguments"])));
            }
        }

        return reads;

        void Add(string tool, string? raw)
        {
            if (Resolve(raw, cwd, known) is { } path)
                reads.Add(new(tool, path));
        }

        void Command(string? command, int depth = 0)
        {
            if (string.IsNullOrWhiteSpace(command) || depth > 3)
                return;
            foreach (var segment in Segments().Split(command))
            {
                var tokens = Token().Matches(segment).Select(m => m.Value.Trim('"', '\'', '`')).Where(t => t.Length > 0).ToList();
                string? tool = null;
                foreach (var token in tokens)
                {
                    // A quoted inner command (bash -lc "sed -n '1,80p' src/Foo.cs") is read as a command of its own.
                    if (token.Any(char.IsWhiteSpace))
                    {
                        Command(token, depth + 1);
                        continue;
                    }

                    var program = token.Replace('\\', '/');
                    program = program[(program.LastIndexOf('/') + 1)..];
                    if (tool is null)
                    {
                        if (ReadPrograms.Contains(program))
                            tool = ReviewTranscriptRead.Read;
                        else if (GrepPrograms.Contains(program))
                            tool = ReviewTranscriptRead.Grep;
                        continue;
                    }

                    if (!token.StartsWith('-'))
                        Add(tool, token);
                }
            }
        }
    }

    /// <summary>
    /// A transcript path made repo-relative: <paramref name="cwd"/> stripped, <c>./</c> dropped, then matched against
    /// <paramref name="known"/> as it stands or by its longest known suffix; null when it names no known file.
    /// </summary>
    public static string? Resolve(string? raw, string? cwd, IReadOnlySet<string> known)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 1024)
            return null;
        var path = raw.Trim().Trim('"', '\'', '`').Replace('\\', '/');
        if (cwd is { Length: > 0 })
        {
            var root = cwd.Replace('\\', '/').TrimEnd('/') + "/";
            if (path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                path = path[root.Length..];
        }

        while (path.StartsWith("./", StringComparison.Ordinal))
            path = path[2..];
        if (path.Length == 0)
            return null;
        if (known.Count == 0)
            return path.StartsWith('/') || path.Contains(':') || !path.Contains('.') ? null : path;
        if (known.Contains(path))
            return path;
        for (var slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
        {
            var rest = path[(slash + 1)..];
            if (known.Contains(rest))
                return rest;
        }

        return null;
    }

    /// <summary>A Codex function call's command: its <c>command</c> (a string, or an argv array joined), else the raw arguments.</summary>
    private static string? Arguments(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            if (JsonNode.Parse(json) is JsonObject args)
                return args["command"] switch
                {
                    JsonArray argv => string.Join(' ', argv.Select(a => Text(a) ?? "")),
                    var other => Text(other) ?? Text(args["cmd"]),
                };
        }
        catch (JsonException)
        {
        }

        return json;
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    [GeneratedRegex(@"\|\||&&|[|;\n]")]
    private static partial Regex Segments();

    [GeneratedRegex("""(?:"[^"]*"|'[^']*'|\S)+""")]
    private static partial Regex Token();
}
