using System.Text.Json;
using System.Text.Json.Serialization;

namespace Antiphon.RepoCommands;

/// <summary>
/// GitHub #257: what a command's last stdout line reported, when it is JSON of the form
/// <c>{"status":"ok|changed|failed","summary":"...","links":["..."]}</c>. Other keys (such as #255's <c>findings</c>) are kept in
/// <see cref="Json"/> for whoever reads the fire row.
/// </summary>
public sealed record RepoCommandReport(string Status, string? Summary, IReadOnlyList<string> Links, string? Json = null)
{
    public const string Ok = "ok";
    public const string Changed = "changed";
    public const string Failed = "failed";
    public const int MaxLineChars = 16_000;

    /// <summary>The report in a last stdout line, or null when the line is not such JSON.</summary>
    public static RepoCommandReport? TryParse(string? line)
    {
        var text = line?.Trim();
        if (string.IsNullOrEmpty(text) || text[0] != '{' || text.Length > MaxLineChars)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("status", out var statusNode) || statusNode.ValueKind != JsonValueKind.String)
                return null;
            var status = statusNode.GetString()!.Trim().ToLowerInvariant();
            if (status is not (Ok or Changed or Failed))
                return null;
            var summary = root.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String ? Cap(s.GetString()!, 2000) : null;
            var links = new List<string>();
            if (root.TryGetProperty("links", out var l) && l.ValueKind == JsonValueKind.Array)
            {
                foreach (var link in l.EnumerateArray())
                {
                    if (link.ValueKind == JsonValueKind.String && Uri.TryCreate(link.GetString(), UriKind.Absolute, out var uri)
                        && uri.Scheme is "https" or "http" && links.Count < 20)
                        links.Add(uri.ToString());
                }
            }

            return new RepoCommandReport(status, summary, links, text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Cap(string text, int max) => text.Length <= max ? text : text[..max];
}

/// <summary>
/// GitHub #257: one run of a repo command, wherever it ran (<see cref="Where"/>: <c>server</c> or a runner id). <see cref="Error"/>
/// says why it did not run (refused before anything ran, or the program could not start); otherwise <see cref="ExitCode"/> (null
/// when <see cref="TimedOut"/>), the last <see cref="LogTailLines"/> lines of output and the last stdout line, with the
/// <see cref="Report"/> it carries.
/// </summary>
public sealed record RepoCommandRun(
    string Repo,
    string Sha,
    string Name,
    string Where,
    int? ExitCode,
    bool TimedOut,
    string? Error,
    long DurationMs,
    string? LogTail,
    string? LastLine,
    RepoCommandReport? Report,
    string? Display = null)
{
    public const int LogTailLines = 60;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Refused or failed before the program ran.</summary>
    public static RepoCommandRun NotRun(string repo, string sha, string name, string where, string error) =>
        new(repo, sha, name, where, null, false, error, 0, null, null, null);

    /// <summary><c>ok</c>, <c>changed</c> or <c>failed</c>: a run that did not run, timed out or exited non-zero failed; otherwise the report's status (ok without one).</summary>
    public string Verdict =>
        Error is not null || TimedOut || ExitCode is not 0 ? RepoCommandReport.Failed : Report?.Status ?? RepoCommandReport.Ok;

    /// <summary>One line for the fire row and the schedule's last outcome.</summary>
    public string Describe()
    {
        var at = $"{Name} at {Short(Sha)} on {Where}";
        if (Error is not null)
            return $"{at}: {Error}";
        if (TimedOut)
            return $"{at}: did not finish in time and was stopped after {FormatDuration(DurationMs)}";
        var summary = Report?.Summary is { Length: > 0 } s ? $": {s}" : "";
        return $"{at}: exit {ExitCode} in {FormatDuration(DurationMs)}, {Verdict}{summary}";
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static RepoCommandRun? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<RepoCommandRun>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string Short(string sha) => sha.Length > 10 ? sha[..10] : sha;

    public static string FormatDuration(long ms)
    {
        var span = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return span.TotalHours >= 1 ? $"{(int)span.TotalHours}h{span.Minutes:D2}m"
            : span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes}m{span.Seconds:D2}s"
            : $"{span.TotalSeconds:0.#}s";
    }
}
