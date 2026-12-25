using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #274: one lookup a reviewer made, as its transcript shows it, in call order. <see cref="Tool"/> is <c>read</c>, <c>grep</c> or
/// <c>glob</c>. <see cref="Path"/> is the repo file it names (a Read's file, a search scoped to one file), or null; <see cref="SearchPath"/>
/// is a search's directory (repo-relative) when it names no single file. <see cref="Pattern"/> is a grep's pattern or a glob's;
/// <see cref="Glob"/> a grep's file filter (<c>type:cs</c> for a type filter). A partial Read has <see cref="LineStart"/>..<see cref="LineEnd"/>
/// (an open end is null). <see cref="Files"/> are the repo files a search's result named (at most
/// <see cref="ReviewTranscriptLookups.MaxResultFiles"/>). <see cref="Turn"/> counts the model's tool-calling turns from 1, and
/// <see cref="Order"/> the lookups.
/// </summary>
public sealed record ReviewTranscriptLookup(int Turn, int Order, string Tool, string? Path, string? SearchPath, string? Pattern, string? Glob,
    int? LineStart, int? LineEnd, IReadOnlyList<string> Files)
{
    public const string Read = "read";
    public const string Grep = "grep";
    public const string GlobTool = "glob";
}

/// <summary>
/// GitHub #274: every lookup a reviewer made in a retained transcript, with what <see cref="ReviewTranscriptReads"/> drops: grep and
/// glob patterns, searches of a directory or the whole repo, the files a search returned, the line range of a partial read, and the
/// turn of each call. Claude Code's <c>tool_use</c> blocks (Read, Grep, Glob) are matched with their <c>tool_result</c>; Codex's shell
/// commands read (cat, sed, head, ...) or search (rg, grep, ...; <c>rg --files</c> is a glob), matched with their output. Paths are made
/// repo-relative as the reads are; a Read of a file the repo does not know is dropped, a search is kept with its pattern.
/// </summary>
public static partial class ReviewTranscriptLookups
{
    /// <summary>The result files kept per search.</summary>
    public const int MaxResultFiles = 20;

    private static readonly HashSet<string> ReadTools = new(StringComparer.OrdinalIgnoreCase) { "Read", "View", "NotebookRead", "read_file" };
    private static readonly HashSet<string> GrepTools = new(StringComparer.OrdinalIgnoreCase) { "Grep", "grep", "search" };
    private static readonly HashSet<string> GlobTools = new(StringComparer.OrdinalIgnoreCase) { "Glob", "glob", "find_files" };
    private static readonly HashSet<string> ShellCalls = new(StringComparer.Ordinal) { "shell", "exec_command", "shell_command", "local_shell" };

    private static readonly HashSet<string> ReadPrograms = new(StringComparer.OrdinalIgnoreCase)
        { "cat", "sed", "nl", "head", "tail", "less", "more", "bat", "awk", "type", "Get-Content", "gc" };

    private static readonly HashSet<string> GrepPrograms = new(StringComparer.OrdinalIgnoreCase)
        { "rg", "grep", "egrep", "fgrep", "ag", "ack", "findstr", "Select-String", "sls", "git-grep" };

    // Search flags whose value is the next token: the pattern, a file filter, a path, or a value to skip.
    private static readonly HashSet<string> PatternFlags = new(StringComparer.Ordinal) { "-e", "--regexp", "-Pattern" };
    private static readonly HashSet<string> GlobFlags = new(StringComparer.Ordinal) { "-g", "--glob", "--iglob", "--include", "-Include" };
    private static readonly HashSet<string> TypeFlags = new(StringComparer.Ordinal) { "-t", "--type" };
    private static readonly HashSet<string> PathFlags = new(StringComparer.Ordinal) { "-Path", "-LiteralPath" };
    private static readonly HashSet<string> ValueFlags = new(StringComparer.Ordinal)
        { "-T", "--type-not", "-A", "-B", "-C", "-m", "--max-count", "--context", "--after-context", "--before-context", "--max-depth", "-d" };

    /// <summary>The lookups in <paramref name="transcript"/> (JSONL), in order; <paramref name="known"/> as for <see cref="ReviewTranscriptReads.Parse"/>.</summary>
    public static IReadOnlyList<ReviewTranscriptLookup> Parse(string? transcript, IReadOnlySet<string> known)
    {
        if (string.IsNullOrWhiteSpace(transcript))
            return [];
        var lookups = new List<Builder>();
        // Searches waiting for their output, by tool-use or call id.
        var pending = new Dictionary<string, List<Builder>>(StringComparer.Ordinal);
        string? cwd = null;
        string? lastMessage = null;
        var turn = 0;
        // Codex: consecutive shell calls (parallel calls, or a call and its output) are one turn; reasoning or a message ends it.
        var inCalls = false;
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
            if (type == "assistant" && row["message"] is JsonObject message && message["content"] is JsonArray content)
            {
                var calls = content.OfType<JsonObject>().Where(b => Text(b["type"]) is "tool_use" or "server_tool_use").ToList();
                if (calls.Count == 0)
                    continue;
                // Claude Code may stream one row per content block of a message; a turn is one message.
                var id = Text(message["id"]);
                if (id is null || id != lastMessage)
                    turn++;
                lastMessage = id;
                foreach (var block in calls)
                {
                    if (Call(Text(block["name"]) ?? "", block["input"] as JsonObject) is { } search && Text(block["id"]) is { } callId)
                        pending[callId] = [search];
                }
            }
            else if (type == "user" && (row["message"] as JsonObject)?["content"] is JsonArray results)
            {
                foreach (var result in results.OfType<JsonObject>().Where(b => Text(b["type"]) == "tool_result"))
                    Answer(Text(result["tool_use_id"]), ResultText(result["content"]));
            }
            else if (type is "item.started" or "item.completed" && row["item"] is JsonObject item)
            {
                var itemType = Text(item["type"]);
                if (itemType != "command_execution")
                {
                    if (itemType is "reasoning" or "agent_message")
                        inCalls = false;
                    continue;
                }

                if (type == "item.started")
                    Shell(Text(item["id"]), Text(item["command"]));
                else
                    Answer(Text(item["id"]), Text(item["aggregated_output"]));
            }
            else if (type == "response_item" && row["payload"] is JsonObject payload)
            {
                switch (Text(payload["type"]))
                {
                    case "function_call" when ShellCalls.Contains(Text(payload["name"]) ?? ""):
                        Shell(Text(payload["call_id"]), Arguments(Text(payload["arguments"])));
                        break;
                    case "function_call_output":
                        Answer(Text(payload["call_id"]), Output(payload["output"]));
                        break;
                    case "reasoning" or "message":
                        inCalls = false;
                        break;
                }
            }
        }

        return lookups.Select((b, i) => new ReviewTranscriptLookup(b.Turn, i + 1, b.Tool, b.Path, b.SearchPath, b.Pattern, b.Glob,
            b.LineStart, b.LineEnd, b.Files)).ToList();

        void Shell(string? id, string? command)
        {
            if (!inCalls)
                turn++;
            inCalls = true;
            var searches = new List<Builder>();
            Command(command, searches);
            if (id is not null && searches.Count > 0)
                pending[id] = searches;
        }

        void Answer(string? id, string? output)
        {
            if (id is null || !pending.Remove(id, out var searches))
                return;
            var files = ResultFiles(output);
            foreach (var search in searches)
                search.Files = files;
        }

        Builder? Call(string name, JsonObject? input)
        {
            if (ReadTools.Contains(name))
            {
                var offset = Number(input?["offset"]);
                var limit = Number(input?["limit"]);
                var start = offset ?? (limit is null ? null : 1);
                AddRead(Text(input?["file_path"]) ?? Text(input?["path"]), start, start is { } s && limit is { } l ? s + l - 1 : null);
                return null;
            }

            if (GrepTools.Contains(name))
            {
                var filter = Text(input?["glob"]) ?? (Text(input?["type"]) is { Length: > 0 } t ? "type:" + t : null);
                return AddSearch(ReviewTranscriptLookup.Grep, Text(input?["pattern"]), Text(input?["path"]), filter);
            }

            return GlobTools.Contains(name) ? AddSearch(ReviewTranscriptLookup.GlobTool, Text(input?["pattern"]), Text(input?["path"]), null) : null;
        }

        void AddRead(string? raw, int? start, int? end)
        {
            if (ReviewTranscriptReads.Resolve(raw, cwd, known) is { } path)
                lookups.Add(new Builder(turn, ReviewTranscriptLookup.Read) { Path = path, LineStart = start, LineEnd = end });
        }

        Builder AddSearch(string tool, string? pattern, string? raw, string? glob)
        {
            var file = ReviewTranscriptReads.Resolve(raw, cwd, known);
            var search = new Builder(turn, tool)
            {
                Path = file,
                SearchPath = file is null ? Relative(raw, cwd) : null,
                Pattern = Cut(pattern, 500),
                Glob = Cut(glob, 300),
            };
            lookups.Add(search);
            return search;
        }

        // The repo files a search's output names: a path per line (files mode), or a path before ":line:" (content mode).
        List<string> ResultFiles(string? output)
        {
            var files = new List<string>();
            if (string.IsNullOrWhiteSpace(output))
                return files;
            foreach (var raw in output.Split('\n'))
            {
                var entry = raw.Trim();
                if (entry.Length == 0 || entry.StartsWith("Found ", StringComparison.Ordinal))
                    continue;
                var path = ReviewTranscriptReads.Resolve(entry, cwd, known);
                if (path is null && ContentLine().Match(entry) is { Success: true } hit)
                    path = ReviewTranscriptReads.Resolve(hit.Groups[1].Value, cwd, known);
                if (path is null && ContextLine().Match(entry) is { Success: true } context)
                    path = ReviewTranscriptReads.Resolve(context.Groups[1].Value, cwd, known);
                if (path is not null && !files.Contains(path, StringComparer.Ordinal))
                    files.Add(path);
                if (files.Count >= MaxResultFiles)
                    break;
            }

            return files;
        }

        void Command(string? command, List<Builder> searches, int depth = 0)
        {
            if (string.IsNullOrWhiteSpace(command) || depth > 3)
                return;
            foreach (var segment in Segments().Split(command))
            {
                var tokens = Token().Matches(segment).Select(m => m.Value.Trim('"', '\'', '`')).Where(t => t.Length > 0).ToList();
                string? program = null;
                string? tool = null;
                string? pattern = null, glob = null;
                int? start = null, end = null;
                var listFiles = false;
                var paths = new List<string>();
                for (var i = 0; i < tokens.Count; i++)
                {
                    var token = tokens[i];
                    if (tool is null)
                    {
                        // A quoted inner command (bash -lc "sed -n '1,80p' src/Foo.cs") is read as a command of its own.
                        if (token.Any(char.IsWhiteSpace))
                        {
                            Command(token, searches, depth + 1);
                            continue;
                        }

                        program = token.Replace('\\', '/');
                        program = program[(program.LastIndexOf('/') + 1)..];
                        tool = ReadPrograms.Contains(program) ? ReviewTranscriptLookup.Read
                            : GrepPrograms.Contains(program) ? ReviewTranscriptLookup.Grep : null;
                        continue;
                    }

                    var next = i + 1 < tokens.Count ? tokens[i + 1] : null;
                    if (tool == ReviewTranscriptLookup.Read)
                    {
                        if (SedRange().Match(token) is { Success: true } range)
                        {
                            start = Int(range.Groups[1].Value);
                            end = !range.Groups[2].Success ? start : range.Groups[2].Value == "$" ? null : Int(range.Groups[2].Value);
                        }
                        else if (token is "-n" && string.Equals(program, "head", StringComparison.OrdinalIgnoreCase)
                            && int.TryParse(next, CultureInfo.InvariantCulture, out var lines))
                        {
                            (start, end) = (1, lines);
                            i++;
                        }
                        else if (!token.StartsWith('-'))
                            paths.Add(token);
                        continue;
                    }

                    if (token == "--files")
                        listFiles = true;
                    else if (PatternFlags.Contains(token) && next is not null)
                        (pattern, i) = (pattern ?? next, i + 1);
                    else if (GlobFlags.Contains(token) && next is not null)
                        (glob, i) = (glob ?? next, i + 1);
                    else if (TypeFlags.Contains(token) && next is not null)
                        (glob, i) = (glob ?? "type:" + next, i + 1);
                    else if (PathFlags.Contains(token) && next is not null)
                        (paths, i) = ([.. paths, next], i + 1);
                    else if (ValueFlags.Contains(token) && next is not null && !next.StartsWith('-'))
                        i++;
                    else if (token.StartsWith('-') || token.StartsWith('/') && token.Length <= 3 && program is "findstr")
                        continue;
                    else if (pattern is null && !listFiles)
                        pattern = token;
                    else
                        paths.Add(token);
                }

                if (tool == ReviewTranscriptLookup.Read)
                {
                    foreach (var path in paths)
                        AddRead(path, start, end);
                }
                else if (tool == ReviewTranscriptLookup.Grep)
                {
                    // rg --files lists files (a glob over its -g filters); otherwise a grep of each path, or of the working tree.
                    var kind = listFiles ? ReviewTranscriptLookup.GlobTool : ReviewTranscriptLookup.Grep;
                    var searched = listFiles ? glob : pattern;
                    var filter = listFiles ? null : glob;
                    if (paths.Count == 0)
                        searches.Add(AddSearch(kind, searched, null, filter));
                    foreach (var path in paths)
                        searches.Add(AddSearch(kind, searched, path, filter));
                }
            }
        }
    }

    private static string? ResultText(JsonNode? content) => content switch
    {
        JsonValue value when value.TryGetValue<string>(out var text) => text,
        JsonArray parts => string.Join('\n', parts.OfType<JsonObject>().Select(p => Text(p["text"])).OfType<string>()),
        _ => null,
    };

    /// <summary>A Codex function call's output: a string, or a JSON string or object carrying <c>output</c>.</summary>
    private static string? Output(JsonNode? node)
    {
        var text = Text(node) ?? Text((node as JsonObject)?["output"]);
        if (text is not { Length: > 1 } || text[0] != '{')
            return text;
        try
        {
            return JsonNode.Parse(text) is JsonObject parsed && Text(parsed["output"]) is { } inner ? inner : text;
        }
        catch (JsonException)
        {
            return text;
        }
    }

    /// <summary>A search directory made repo-relative (the transcript's cwd stripped); null outside the checkout or for its root.</summary>
    private static string? Relative(string? raw, string? cwd)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 1024)
            return null;
        var path = raw.Trim().Trim('"', '\'', '`').Replace('\\', '/');
        if (cwd is { Length: > 0 })
        {
            var root = cwd.Replace('\\', '/').TrimEnd('/');
            if (string.Equals(path.TrimEnd('/'), root, StringComparison.OrdinalIgnoreCase))
                return null;
            if (path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                path = path[(root.Length + 1)..];
        }

        while (path.StartsWith("./", StringComparison.Ordinal))
            path = path[2..];
        path = path.TrimEnd('/');
        return path.Length == 0 || path == "." || path.StartsWith('/') || path.Contains(':') || path.StartsWith("..", StringComparison.Ordinal)
            ? null : Cut(path, 1000);
    }

    /// <summary>A Codex function call's command: its <c>command</c> (a string, or an argv array, quoted where a part has spaces).</summary>
    private static string? Arguments(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            if (JsonNode.Parse(json) is JsonObject args)
                return args["command"] switch
                {
                    JsonArray argv => string.Join(' ', argv.Select(a => Text(a) ?? "").Select(t => t.Any(char.IsWhiteSpace) ? $"\"{t}\"" : t)),
                    var other => Text(other) ?? Text(args["cmd"]),
                };
        }
        catch (JsonException)
        {
        }

        return json;
    }

    private static int? Int(string value) => int.TryParse(value, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static int? Number(JsonNode? node) =>
        node is JsonValue value && (value.TryGetValue<int>(out var n) || (value.TryGetValue<string>(out var s)
            && int.TryParse(s, CultureInfo.InvariantCulture, out n))) && n > 0 ? n : null;

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string? Cut(string? value, int max) => value is null ? null : value.Length <= max ? value : value[..max];

    private sealed class Builder(int turn, string tool)
    {
        public int Turn { get; } = turn;
        public string Tool { get; } = tool;
        public string? Path { get; init; }
        public string? SearchPath { get; init; }
        public string? Pattern { get; init; }
        public string? Glob { get; init; }
        public int? LineStart { get; init; }
        public int? LineEnd { get; init; }
        public IReadOnlyList<string> Files { get; set; } = [];
    }

    [GeneratedRegex(@"\|\||&&|[|;\n]")]
    private static partial Regex Segments();

    [GeneratedRegex("""(?:"[^"]*"|'[^']*'|\S)+""")]
    private static partial Regex Token();

    // sed -n '40,120p' (or '40,$p', '40p').
    [GeneratedRegex(@"^(\d+)(?:,(\d+|\$))?p$")]
    private static partial Regex SedRange();

    // A content-mode result line, path:line:text; a Windows drive letter stays in the path.
    [GeneratedRegex(@"^((?:[A-Za-z]:)?[^:]+):\d+:")]
    private static partial Regex ContentLine();

    // A context line, path-line-text.
    [GeneratedRegex(@"^((?:[A-Za-z]:)?.+?)-\d+-")]
    private static partial Regex ContextLine();
}
