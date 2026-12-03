using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// One fact about a change (GitHub #117), such as <c>env</c> or <c>app.riskCategory</c>, with every value the change
/// has for it (a PR touching two apps has two) and the source that answered: <c>path</c>, <c>change-ticket</c>,
/// <c>static</c> or a registered <see cref="IReviewFactsSource"/>.
/// </summary>
public sealed record ReviewFact(string Key, IReadOnlyList<string> Values, string Source)
{
    /// <summary>The values as one line, for a rationale slot.</summary>
    public string Text => string.Join(", ", Values);
}

/// <summary>
/// The facts resolved for one head of a run (GitHub #117), shown on the needs-human-approval execution and reused by later
/// executions of the run at the same head. <see cref="Notes"/> names a source that failed, so a missing fact is explained.
/// </summary>
public sealed record ReviewFactSet(string HeadSha, IReadOnlyList<ReviewFact> Facts, IReadOnlyList<string> Notes)
{
    public static ReviewFactSet Empty(string headSha) => new(headSha, [], []);

    public ReviewFact? Find(string key) => Facts.FirstOrDefault(f => string.Equals(f.Key, key, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// What a facts source is asked (GitHub #117): the repo and head, the repo's facts settings, and the facts already known
/// (path captures and the change ticket first, then earlier sources' answers), so a source can look up by app or ticket.
/// </summary>
public sealed record ReviewFactsRequest(string Repo, string HeadSha, ReviewFactsSettings Settings,
    IReadOnlyDictionary<string, IReadOnlyList<string>> Known);

/// <summary>
/// A source of facts about a change (GitHub #117): a service catalog, CMDB or change system. Sources run in registration
/// order after the path and change-ticket facts; the first source to answer a key wins, like the identity resolver chain
/// (GitHub #97). A source that throws is logged and noted on the run, and its facts are missing, so a <c>RequireFacts</c>
/// that needed one sends the PR to a person. This is the seam a GitHub #103 extension or an HTTP resolver plugs into: register
/// another <c>IReviewFactsSource</c>.
/// </summary>
public interface IReviewFactsSource
{
    /// <summary>The source name recorded on each fact it answers.</summary>
    string Name { get; }

    /// <summary>Facts by key (for example <c>app.riskCategory</c>), each with one or more values; keys already known are ignored.</summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetFactsAsync(ReviewFactsRequest request, CancellationToken ct);
}

/// <summary>
/// The built-in facts source (GitHub #117): <c>Review:Policy:Facts:Apps</c>, static facts keyed by app name. Each key of the
/// app's entry answers <c>app.&lt;key&gt;</c> (riskCategory, owner, criticality or any other) for every app the change touches.
/// </summary>
public sealed class ReviewStaticFactsSource : IReviewFactsSource
{
    public string Name => "static";

    public Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetFactsAsync(ReviewFactsRequest request, CancellationToken ct)
    {
        var facts = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (request.Known.TryGetValue("app", out var apps))
        {
            foreach (var app in apps)
            {
                if (!request.Settings.Apps.TryGetValue(app, out var entry))
                    continue;
                foreach (var (key, value) in entry)
                {
                    if (string.IsNullOrWhiteSpace(key) || value is null)
                        continue;
                    var list = facts.TryGetValue($"app.{key.Trim()}", out var existing) ? existing : facts[$"app.{key.Trim()}"] = [];
                    if (!list.Contains(value.Trim(), StringComparer.Ordinal))
                        list.Add(value.Trim());
                }
            }
        }

        return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<string>>>(
            facts.ToDictionary(f => f.Key, f => (IReadOnlyList<string>)f.Value, StringComparer.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Path facts (GitHub #117): <c>tenants/&lt;team&gt;/&lt;cluster&gt;_&lt;env&gt;/apps/&lt;app&gt;/</c> turns each changed path
/// under it into the facts <c>team</c>, <c>cluster</c>, <c>env</c>, <c>app</c> and <c>app.name</c>.
/// </summary>
public static partial class ReviewPathFacts
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    [GeneratedRegex(@"<([A-Za-z][A-Za-z0-9_]*)>")]
    private static partial Regex Capture();

    /// <summary>Why <paramref name="pattern"/> cannot be used, or null; startup validation reports it with its key.</summary>
    public static string? Problem(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return "is empty";
        var stripped = Capture().Replace(pattern, "");
        if (stripped.Contains('<') || stripped.Contains('>'))
            return $"'{pattern}' has a '<' or '>' that is not a capture such as <app> (a letter, then letters, digits or '_')";
        var names = Capture().Matches(pattern).Select(m => m.Groups[1].Value).ToList();
        if (names.Count == 0)
            return $"'{pattern}' captures nothing: name at least one segment, such as <app>";
        if (names.GroupBy(n => n, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } repeated)
            return $"'{pattern}' captures <{repeated.Key}> more than once";
        return null;
    }

    /// <summary>The pattern as an anchored regular expression; throws <see cref="ArgumentException"/> for a pattern with a <see cref="Problem"/>.</summary>
    public static Regex Compile(string pattern)
    {
        if (Problem(pattern) is { } problem)
            throw new ArgumentException($"Path pattern {problem}.", nameof(pattern));
        var text = pattern.Trim().TrimStart('/');
        var folder = text.EndsWith('/');
        var regex = new StringBuilder("^");
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '<')
            {
                var end = text.IndexOf('>', i);
                regex.Append("(?<").Append(text, i + 1, end - i - 1).Append(">[^/]+?)");
                i = end;
            }
            else if (c == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                regex.Append(".*");
                i++;
            }
            else if (c == '*')
            {
                regex.Append("[^/]*");
            }
            else
            {
                regex.Append(Regex.Escape(c.ToString()));
            }
        }

        regex.Append(folder ? "" : "$");
        return new Regex(regex.ToString(), RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeout);
    }

    /// <summary>The facts the changed <paramref name="paths"/> give: each path takes the first pattern it matches.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> Extract(IReadOnlyList<string> patterns, IEnumerable<string> paths)
    {
        var compiled = patterns.Where(p => Problem(p) is null).Select(Compile).ToList();
        var facts = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            foreach (var regex in compiled)
            {
                Match match;
                try
                {
                    match = regex.Match(path);
                }
                catch (RegexMatchTimeoutException)
                {
                    continue;
                }

                if (!match.Success)
                    continue;
                foreach (var name in regex.GetGroupNames().Where(n => !int.TryParse(n, out _)))
                {
                    var value = match.Groups[name].Value;
                    if (value.Length == 0)
                        continue;
                    Add(facts, name, value);
                    if (string.Equals(name, "app", StringComparison.OrdinalIgnoreCase))
                        Add(facts, "app.name", value);
                }

                break;
            }
        }

        return facts.ToDictionary(f => f.Key, f => (IReadOnlyList<string>)f.Value, StringComparer.OrdinalIgnoreCase);
    }

    internal static void Add(Dictionary<string, List<string>> facts, string key, string value)
    {
        var list = facts.TryGetValue(key, out var existing) ? existing : facts[key] = [];
        if (!list.Contains(value, StringComparer.Ordinal))
            list.Add(value);
    }
}

/// <summary>
/// The optional change-ticket link (GitHub #117): <c>Review:Policy:Facts:ChangeTicketPattern</c> over the PR title,
/// description and head branch. A match is the fact <c>change.ticket</c>; its risk class comes only from a facts source.
/// </summary>
public static class ReviewChangeTicket
{
    public const string FactKey = "change.ticket";

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>Why <paramref name="pattern"/> cannot be used, or null.</summary>
    public static string? Problem(string pattern)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.CultureInvariant, MatchTimeout);
            return null;
        }
        catch (ArgumentException ex)
        {
            return $"'{pattern}' is not a valid regular expression ({ex.Message})";
        }
    }

    /// <summary>Every distinct ticket in the texts, in order; a pattern that is invalid or times out finds none.</summary>
    public static IReadOnlyList<string> Find(string? pattern, params string?[] texts)
    {
        if (string.IsNullOrWhiteSpace(pattern) || Problem(pattern) is not null)
            return [];
        var regex = new Regex(pattern, RegexOptions.CultureInvariant, MatchTimeout);
        var tickets = new List<string>();
        foreach (var text in texts)
        {
            if (string.IsNullOrEmpty(text))
                continue;
            try
            {
                foreach (Match match in regex.Matches(text))
                {
                    var value = (match.Groups["ticket"] is { Success: true } group ? group.Value : match.Value).Trim();
                    if (value.Length > 0 && !tickets.Contains(value, StringComparer.Ordinal))
                        tickets.Add(value);
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // A pattern that runs away on one text finds nothing there.
            }
        }

        return tickets;
    }
}

/// <summary>
/// Resolves a change's facts (GitHub #117): path captures, the change ticket, then every <see cref="IReviewFactsSource"/> in
/// registration order (the built-in <see cref="ReviewStaticFactsSource"/> first). The first answer for a key wins.
/// </summary>
public sealed class ReviewFactsResolver(IEnumerable<IReviewFactsSource> sources, ILogger<ReviewFactsResolver> logger)
{
    /// <summary>The PR text the change-ticket pattern reads.</summary>
    public sealed record PullRequestText(string? Title, string? Description, string? Branch);

    public async Task<ReviewFactSet> ResolveAsync(string repo, string headSha, ReviewFactsSettings? settings, IReadOnlyList<string> paths,
        PullRequestText? text, CancellationToken ct)
    {
        settings ??= new ReviewFactsSettings();
        var facts = new List<ReviewFact>();
        var known = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();

        void Take(string key, IReadOnlyList<string> values, string source)
        {
            var kept = values.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct(StringComparer.Ordinal).ToList();
            if (string.IsNullOrWhiteSpace(key) || kept.Count == 0 || known.ContainsKey(key.Trim()))
                return;
            known[key.Trim()] = kept;
            facts.Add(new ReviewFact(key.Trim(), kept, source));
        }

        foreach (var (key, values) in ReviewPathFacts.Extract(settings.PathPatterns, paths))
            Take(key, values, "path");
        if (text is not null)
            Take(ReviewChangeTicket.FactKey, ReviewChangeTicket.Find(settings.ChangeTicketPattern, text.Title, text.Description, text.Branch), "change-ticket");

        foreach (var source in sources)
        {
            try
            {
                var answered = await source.GetFactsAsync(new ReviewFactsRequest(repo, headSha, settings, known), ct);
                foreach (var (key, values) in answered)
                    Take(key, values ?? [], source.Name);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Review facts source {Source} failed for {Repo}", source.Name, repo);
                notes.Add($"facts source {source.Name} failed: {ex.Message}");
            }
        }

        return new ReviewFactSet(headSha, facts, notes);
    }
}
