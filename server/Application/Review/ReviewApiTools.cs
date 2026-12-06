using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #173: the tools an <c>api</c> reviewer's tool loop may call, run by Antiphon read-only inside the reviewed checkout:
/// <c>Read(path, start_line, end_line)</c> and <c>Grep(pattern, glob)</c>. A path is repo-relative; one that is absolute (a drive or
/// a UNC root), climbs out with <c>..</c>, enters <c>.git</c> or passes through a link is refused. Every result is cut at the
/// configured size with a note, a file over <see cref="MaxFileBytes"/> or with a NUL byte is not read, and a search stops at
/// <see cref="MaxGrepMatches"/> matches or <see cref="MaxGrepFiles"/> files, with a regex timeout. Nothing is ever written.
/// </summary>
public sealed class ReviewApiTools
{
    public const string ReadTool = "Read";
    public const string GrepTool = "Grep";
    public const int MaxReadLines = 2_000;
    public const long MaxFileBytes = 2_000_000;
    public const int MaxGrepFiles = 20_000;
    public const int MaxGrepMatches = 500;
    private const int MaxLineChars = 400;
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The two tools as the model sees them.</summary>
    public static IReadOnlyList<ReviewApiTool> Definitions { get; } =
    [
        new(ReadTool,
            "Read a file of the reviewed checkout (read-only). path is relative to the repository root. start_line and end_line (1-based, "
            + $"inclusive) pick a range; at most {MaxReadLines} lines are returned, numbered.",
            """{"type":"object","properties":{"path":{"type":"string","description":"Repository-relative file path, such as src/Lease.cs"},"start_line":{"type":"integer","minimum":1},"end_line":{"type":"integer","minimum":1}},"required":["path"],"additionalProperties":false}"""),
        new(GrepTool,
            "Search the reviewed checkout's files for a regular expression (.NET syntax; (?i) for case-insensitive). glob limits the files "
            + "(src/**/*.cs; a glob with no / matches file names anywhere, such as *.ts). Answers path:line: text lines.",
            """{"type":"object","properties":{"pattern":{"type":"string"},"glob":{"type":"string"}},"required":["pattern"],"additionalProperties":false}"""),
    ];

    private readonly string _root;
    private readonly int _maxChars;

    public ReviewApiTools(string root, int maxOutputChars)
    {
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        _maxChars = Math.Max(1, maxOutputChars);
    }

    /// <summary>Runs one call; a refused or failed call is an error result the model sees, never an exception.</summary>
    public ReviewApiToolResult Execute(ReviewApiToolCall call)
    {
        JsonObject? args;
        try
        {
            args = JsonNode.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson) as JsonObject;
        }
        catch (JsonException)
        {
            return Error(call, "the arguments are not a JSON object");
        }

        if (args is null)
            return Error(call, "the arguments are not a JSON object");
        try
        {
            return call.Name switch
            {
                ReadTool => ReadFile(call, Text(args["path"]), Number(args["start_line"]), Number(args["end_line"])),
                GrepTool => Search(call, Text(args["pattern"]), Text(args["glob"])),
                _ => Error(call, $"unknown tool '{call.Name}'; the tools are {ReadTool} and {GrepTool}"),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or RegexMatchTimeoutException)
        {
            return Error(call, ex is RegexMatchTimeoutException ? "the pattern took too long" : $"could not read ({ex.GetType().Name})");
        }
    }

    /// <summary>
    /// The full path of repo-relative <paramref name="path"/> inside the checkout, or null when it is refused: empty, a drive or
    /// UNC path, <c>..</c>, inside <c>.git</c>, or through a link (a symlink or junction anywhere below the root).
    /// </summary>
    public string? Resolve(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 1024)
            return null;
        var relative = path.Trim().Replace('\\', '/');
        if (relative.Contains(':') || relative.StartsWith("//", StringComparison.Ordinal))
            return null;
        var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToList();
        if (parts.Count == 0 || parts.Any(p => p == ".." || p.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            return null;
        var full = Path.GetFullPath(Path.Combine([_root, .. parts]));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, PathComparison))
            return null;
        var current = _root;
        foreach (var part in parts)
        {
            current = Path.Combine(current, part);
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                return null;
        }

        return full;
    }

    private ReviewApiToolResult ReadFile(ReviewApiToolCall call, string? path, int? start, int? end)
    {
        if (Resolve(path) is not { } full)
            return Error(call, $"'{path}' is not a path inside the checkout");
        if (!File.Exists(full))
            return Error(call, $"{Relative(full)} does not exist (or is a folder)");
        if (new FileInfo(full).Length > MaxFileBytes || IsBinary(full))
            return Error(call, $"{Relative(full)} is binary or larger than {MaxFileBytes:N0} bytes");
        var first = Math.Max(1, start ?? 1);
        var last = Math.Min(end is { } e && e >= first ? e : first + MaxReadLines - 1, first + MaxReadLines - 1);
        var text = new StringBuilder();
        var number = 0;
        var total = 0;
        foreach (var line in File.ReadLines(full))
        {
            number++;
            total = number;
            if (number < first || number > last)
                continue;
            text.Append(number.ToString().PadLeft(6)).Append('\t').Append(line).Append('\n');
        }

        var header = $"{Relative(full)} lines {first}-{Math.Min(last, total)} of {total}\n";
        return new ReviewApiToolResult(call.Id, Cap(header + text));
    }

    private ReviewApiToolResult Search(ReviewApiToolCall call, string? pattern, string? glob)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return Error(call, "pattern is required");
        Regex regex;
        try
        {
            regex = new Regex(pattern, RegexOptions.CultureInvariant, RegexTimeout);
        }
        catch (ArgumentException ex)
        {
            return Error(call, $"the pattern is not a valid regular expression: {ex.Message}");
        }

        var filter = string.IsNullOrWhiteSpace(glob) ? null : Glob(glob.Trim());
        var text = new StringBuilder();
        var matches = 0;
        var files = 0;
        string? stopped = null;
        foreach (var file in Files(_root))
        {
            var relative = Relative(file);
            if (filter is not null && !filter(relative))
                continue;
            if (++files > MaxGrepFiles)
            {
                stopped = $"[stopped after {MaxGrepFiles:N0} files; narrow the glob]";
                break;
            }

            if (new FileInfo(file).Length > MaxFileBytes || IsBinary(file))
                continue;
            var number = 0;
            foreach (var line in File.ReadLines(file))
            {
                number++;
                if (!regex.IsMatch(line))
                    continue;
                text.Append(relative).Append(':').Append(number).Append(": ")
                    .Append(line.Length <= MaxLineChars ? line : line[..MaxLineChars] + "...").Append('\n');
                if (++matches >= MaxGrepMatches || text.Length > _maxChars)
                {
                    stopped = $"[stopped after {matches} matches; narrow the pattern or the glob]";
                    break;
                }
            }

            if (stopped is not null)
                break;
        }

        if (matches == 0)
            return new ReviewApiToolResult(call.Id, stopped ?? "No matches.");
        return new ReviewApiToolResult(call.Id, Cap(text + (stopped is null ? "" : stopped + "\n")));
    }

    /// <summary>Every file below <paramref name="folder"/>, in a stable order, skipping <c>.git</c> and links.</summary>
    private static IEnumerable<string> Files(string folder)
    {
        var pending = new Stack<string>();
        pending.Push(folder);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            string[] entries;
            string[] folders;
            try
            {
                entries = Directory.GetFiles(current);
                folders = Directory.GetDirectories(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            Array.Sort(entries, StringComparer.Ordinal);
            foreach (var file in entries)
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                    yield return file;
            }

            Array.Sort(folders, StringComparer.Ordinal);
            foreach (var sub in folders.Reverse())
            {
                if (Path.GetFileName(sub).Equals(".git", StringComparison.OrdinalIgnoreCase)
                    || (File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                    continue;
                pending.Push(sub);
            }
        }
    }

    /// <summary>A file glob over repo-relative paths: <c>**</c> any run of folders, <c>*</c> within one name, <c>?</c> one character; no <c>/</c>: the file name.</summary>
    internal static Func<string, bool> Glob(string glob)
    {
        var pattern = glob.Replace('\\', '/').TrimStart('/');
        var byName = !pattern.Contains('/');
        var regex = new Regex("^" + Regex.Escape(pattern).Replace(@"\*\*/", "\u0002").Replace(@"\*\*", "\u0001").Replace(@"\*", "[^/]*")
            .Replace(@"\?", "[^/]").Replace("\u0002", "(.*/)?").Replace("\u0001", ".*") + "$",
            RegexOptions.CultureInvariant | (OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None), RegexTimeout);
        return path => regex.IsMatch(byName ? path[(path.LastIndexOf('/') + 1)..] : path);
    }

    private static bool IsBinary(string file)
    {
        using var stream = File.OpenRead(file);
        var buffer = new byte[8192];
        var read = stream.Read(buffer, 0, buffer.Length);
        return Array.IndexOf(buffer, (byte)0, 0, read) >= 0;
    }

    private string Relative(string full) => Path.GetRelativePath(_root, full).Replace('\\', '/');

    private string Cap(string text) =>
        text.Length <= _maxChars ? text : text[.._maxChars] + $"\n[cut at {_maxChars:N0} of {text.Length:N0} characters; read a narrower range]";

    private static ReviewApiToolResult Error(ReviewApiToolCall call, string message) => new(call.Id, $"Error: {message}.", IsError: true);

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static int? Number(JsonNode? node) =>
        node is not JsonValue value ? null
        : value.TryGetValue<int>(out var n) ? n
        : value.TryGetValue<double>(out var d) ? (int)d
        : value.TryGetValue<string>(out var s) && int.TryParse(s, out var parsed) ? parsed
        : null;
}
