using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Antiphon.Checkpoints;

/// <summary>
/// A plan row whose class segment names classes that now live in another test project. Written to manifest.resolved.yaml
/// and to report.json, and absent from both when no row was redirected, so an unredirected run writes the bytes it always did.
/// </summary>
public sealed class RowRedirect
{
    /// <summary>The CP id as the plan writes it.</summary>
    public string Row { get; set; } = "";
    /// <summary>The row's Min. With several parts it applies to their total.</summary>
    public int Min { get; set; }
    /// <summary>The parts' executed total, in the receipt only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Executed { get; set; }
    public List<RowRedirectPart> Parts { get; set; } = [];

    /// <summary>True when no run row carries the plan's id.</summary>
    [JsonIgnore]
    [YamlDotNet.Serialization.YamlIgnore]
    public bool IsSplit => Parts.Count > 1;
}

public sealed class RowRedirectPart
{
    /// <summary>The run row: the plan's id, or the plan's id and a project suffix when the row is split.</summary>
    public string RunRow { get; set; } = "";
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public List<string> Classes { get; set; } = [];
}

/// <summary>
/// Sends a checkpoint row to the project that compiles its classes. The run and start verbs resolve once, after the plan
/// is loaded and before the run folder, the storage admission and the slots, so the resolved manifest, the build and the
/// receipt name the project that ran. The plan and the imported YAML keep the row as written. Only an exact class name
/// (with or without the trailing * the OR form needs) that exactly one ordinary test project compiles is redirected.
/// Everything else keeps its project and gets a line that says why.
/// </summary>
public static class RowRedirects
{
    private static readonly Regex Operand = new(@"^[A-Za-z0-9_*?]*[A-Za-z_][A-Za-z0-9_*?]*$", RegexOptions.CultureInvariant);

    private enum Kind { Here, Moved, Kept }
    private readonly record struct Verdict(Kind Kind, string Detail = "");

    /// <summary>
    /// Redirects the selected rows in place and returns the lines to print. rows (empty: every row) keeps naming what runs.
    /// proofMode: why this run needs its rows exactly as written, or null. keepTotal: a total timeout was stated, so the
    /// extra parts of a split row do not raise the derived one.
    /// </summary>
    public static IReadOnlyList<string> Apply(CheckpointManifest manifest, List<string> rows, string root, string? proofMode, bool keepTotal)
    {
        var redirects = manifest.Redirects ?? [];
        if (redirects.Count > 0 && proofMode is not null)
            throw new ManifestValidationException("redirects",
                $"refused: checkpoint-redirect: the manifest already redirects {redirects[0].Row}, and {proofMode} needs its rows exactly as written");
        Expand(rows, redirects);
        var lines = new List<string>();
        Lookup? lookup = null;
        foreach (var row in manifest.Checkpoints.Where(item => rows.Count == 0 || rows.Contains(item.Id)).ToList())
        {
            if (row.IsCommand || row.Filter is null || redirects.Any(item => item.Parts.Any(part => part.RunRow == row.Id)))
                continue;
            var segments = row.Filter.Split('/');
            if (segments.Length < 4 || segments[0].Length != 0 || segments[2].Contains('[') || segments[3].Contains('['))
                continue;
            var from = RunScheduler.NormalizeProject(manifest.Builds.First(build => build.Id == row.Build).Project);
            lookup ??= new Lookup(root, manifest.Plan);
            if (!lookup.Owners.Has(from))
                continue;
            if (segments[3] == "*")
            {
                if (segments.Length > 4 && Regex.IsMatch(segments[4], @"^\(*[A-Za-z_]"))
                    lines.Add($"CLASS-OWNER {row.Id} filter={row.Filter} names methods and no class, so its project is not checked; it runs in {from}");
                continue;
            }

            var groups = new List<(string Project, List<string> Operands, List<string> Classes)> { (from, [], []) };
            foreach (var text in segments[3].Split('|'))
            {
                var operand = text.Trim().Trim('(', ')').Trim();
                var verdict = lookup.Resolve(row.Id, operand, segments[2], from);
                if (verdict.Kind == Kind.Kept)
                    lines.Add($"CLASS-OWNER {row.Id} class={operand} {verdict.Detail}; the row keeps it in {from}");
                var project = verdict.Kind == Kind.Moved ? verdict.Detail : from;
                var at = groups.FindIndex(group => group.Project == project);
                if (at < 0)
                {
                    at = groups.Count;
                    groups.Add((project, [], []));
                }
                groups[at].Operands.Add(text);
                groups[at].Classes.Add(operand);
            }
            groups.RemoveAll(group => group.Operands.Count == 0);
            if (groups.All(group => group.Project == from))
                continue;
            if (Refusal(row, proofMode) is { } refusal)
            {
                lines.AddRange(groups.Where(group => group.Project != from).SelectMany(group => group.Classes.Select(name =>
                    $"REDIRECT REFUSED {row.Id} class={name} from={from} to={group.Project}: {refusal} needs the row exactly as written, so it runs in {from}")));
                continue;
            }

            var redirect = new RowRedirect { Row = row.Id, Min = row.MinExecuted ?? 1 };
            var parts = new List<CheckpointSpec>();
            foreach (var group in groups)
            {
                var part = groups.Count == 1 ? row : Part(manifest, row, segments, group.Project, group.Operands, keepTotal && parts.Count > 0);
                if (group.Project != from)
                    part.Build = BuildFor(manifest, row, group.Project);
                parts.Add(part);
                redirect.Parts.Add(new RowRedirectPart { RunRow = part.Id, From = from, To = group.Project, Classes = group.Classes });
            }
            if (redirect.IsSplit)
            {
                var index = manifest.Checkpoints.IndexOf(row);
                manifest.Checkpoints.RemoveAt(index);
                manifest.Checkpoints.InsertRange(index, parts);
            }
            redirects.Add(redirect);
            lines.AddRange(Lines(redirect));
        }

        Expand(rows, redirects);
        var selected = redirects.Where(item => rows.Count == 0 || item.Parts.Any(part => rows.Contains(part.RunRow))).ToList();
        if (rows.Count > 0 && selected.FirstOrDefault(item => item.Parts.Any(part => !rows.Contains(part.RunRow))) is { } partial)
            throw new ManifestValidationException("rows", $"refused: checkpoint-redirect: select {partial.Row}, not one of its parts; its Min applies to their total");
        manifest.Redirects = selected.Count == 0 ? null : selected;
        return lines;
    }

    /// <summary>One line per class of a redirected row, and the total's floor when the row is split.</summary>
    public static IEnumerable<string> Lines(RowRedirect redirect)
    {
        foreach (var part in redirect.Parts)
        foreach (var name in part.Classes)
            yield return $"REDIRECT {redirect.Row} class={name} from={part.From} to={part.To} runs={part.RunRow}";
        if (redirect.IsSplit)
            yield return $"REDIRECT {redirect.Row} total min={redirect.Min} parts={redirect.Parts.Count}"
                + (redirect.Executed is int executed ? " executed=" + executed : "");
    }

    /// <summary>The redirects with each executed total, for a receipt; null when there are none.</summary>
    internal static List<RowRedirect>? WithTotals(IReadOnlyList<RowRedirect>? redirects, Func<string, int?> executed) =>
        redirects is not { Count: > 0 } ? null : redirects.Select(item => new RowRedirect
        {
            Row = item.Row, Min = item.Min, Parts = item.Parts, Executed = item.Parts.Sum(part => executed(part.RunRow) ?? 0),
        }).ToList();

    /// <summary>Only a split below its original Min needs the parts' other-host skips. Keep the actual totals in the receipt.</summary>
    internal static string? Shortfall(IReadOnlyList<RowRedirect>? redirects, Func<string, int?> executed, Func<string, int> otherHost) =>
        WithTotals(redirects, executed)?.Where(item => item.IsSplit && item.Executed < item.Min
                && item.Executed < PlatformSkip.Minimum(item.Min, item.Parts.Sum(part => otherHost(part.RunRow))))
            .Select(item => $"redirect-total-below-min: {item.Row} executed={item.Executed} min={item.Min}").FirstOrDefault();

    /// <summary>
    /// Qualifies the redirects of a receipt and answers a split row's plan id with its parts. Null when they hold, else the
    /// refusal reason. A strict receipt never carries one.
    /// </summary>
    internal static string? Admit(ReportModel report, IReadOnlyList<string> rows, out IReadOnlyList<string> expanded,
        Func<ReportRow, int>? otherHost = null)
    {
        expanded = rows;
        if (report.Redirects is not { Count: > 0 } redirects)
            return null;
        if (!report.Source.UsesHead)
            return "redirect_in_strict_receipt";
        foreach (var part in redirects.SelectMany(item => item.Parts))
        {
            var run = report.Rows.Where(row => row.Id == part.RunRow).ToList();
            if (run.Count != 1 || report.Builds.Where(build => build.Id == run[0].Build).ToList() is not [var build]
                || RunScheduler.NormalizeProject(build.Project) != part.To)
                return "redirect_project_mismatch";
        }
        ReportRow PartRow(string id) => report.Rows.First(row => row.Id == id);
        if (Shortfall(redirects, id => PartRow(id).Executed,
                id => otherHost?.Invoke(PartRow(id)) ?? ReceiptQualification.OtherHostSkips(report.Host, PartRow(id))) is not null)
            return "redirect_total_below_min";
        var selected = rows.ToList();
        Expand(selected, redirects);
        expanded = selected;
        return null;
    }

    /// <summary>
    /// The redirects of a merged report: each attempt ran every row the same way. A row that one attempt split and another
    /// ran whole, or split differently, has no single total.
    /// </summary>
    internal static List<RowRedirect>? Merge(IEnumerable<ReportModel> attempts, IReadOnlyCollection<ReportRow> rows)
    {
        var merged = new Dictionary<string, RowRedirect>(StringComparer.Ordinal);
        foreach (var redirect in attempts.SelectMany(attempt => attempt.Redirects ?? []))
        {
            if (merged.TryGetValue(redirect.Row, out var earlier) && !Lines(Plain(earlier)).SequenceEqual(Lines(Plain(redirect)), StringComparer.Ordinal))
                throw new InvalidOperationException("cannot merge incompatible redirects for row " + redirect.Row);
            merged[redirect.Row] = redirect;
        }
        if (merged.Values.FirstOrDefault(item => item.IsSplit && rows.Any(row => row.Id == item.Row)) is { } mixed)
            throw new InvalidOperationException("cannot merge incompatible redirects for row " + mixed.Row);
        return WithTotals(merged.Values.ToList(), id => rows.FirstOrDefault(row => row.Id == id)?.Executed);

        static RowRedirect Plain(RowRedirect item) => new() { Row = item.Row, Min = item.Min, Parts = item.Parts };
    }

    private static void Expand(List<string> rows, IReadOnlyList<RowRedirect> redirects)
    {
        foreach (var redirect in redirects.Where(item => item.IsSplit))
        {
            var at = rows.IndexOf(redirect.Row);
            if (at < 0)
                continue;
            rows.RemoveAt(at);
            rows.InsertRange(at, redirect.Parts.Select(part => part.RunRow).Where(id => !rows.Contains(id)));
        }
    }

    private static string? Refusal(CheckpointSpec row, string? proofMode) =>
        proofMode ?? (row.Id.StartsWith("CP-merge-", StringComparison.Ordinal)
                || row.Id.StartsWith("CP-invariants-", StringComparison.Ordinal) ? "a Merge proof row"
            : row.Repeat != 1 ? "a repeated row"
            : row.ConditionalSkips is not null ? "a conditional-skip row" : null);

    private static CheckpointSpec Part(CheckpointManifest manifest, CheckpointSpec row, string[] segments, string project,
        List<string> operands, bool withoutEstimate)
    {
        var filter = (string[])segments.Clone();
        filter[3] = string.Join('|', operands);
        var text = string.Join('/', filter);
        var name = project[(project.LastIndexOf('/') + 1)..].ToLowerInvariant();
        name = name.StartsWith("antiphon.", StringComparison.Ordinal) ? name["antiphon.".Length..] : name;
        var id = row.Id + "." + name;
        if (manifest.Checkpoints.Any(other => other.Id == id))
            throw new ManifestValidationException("redirects", $"refused: checkpoint-redirect: {row.Id} needs the row id '{id}', which the plan already uses");
        return new CheckpointSpec
        {
            Id = id, After = row.After.ToList(), Build = row.Build, Group = row.Group, Filter = text, ExpectText = row.ExpectText,
            Expect = PlanTableImporter.RosterTokens(text).ToList(), Serial = row.Serial,
            Environment = new Dictionary<string, string>(row.Environment, StringComparer.OrdinalIgnoreCase),
            // A part that selects nothing fails by itself; the row's Min is judged on the parts' total.
            MinExecuted = 1,
            EstimatedMinutes = withoutEstimate ? null : row.EstimatedMinutes,
            EstimatedMinutesWindows = withoutEstimate ? null : row.EstimatedMinutesWindows,
            TimeoutMinutes = row.TimeoutMinutes ?? RowTimeout.DeriveRowMinutes(row.EstimatedMinutes, null, manifest.Timeouts.RowMinutes),
        };
    }

    // A build of the project whose rows share the row's After and Repeat is reused (the CARD-0585 rule), else one is added.
    private static string BuildFor(CheckpointManifest manifest, CheckpointSpec row, string project)
    {
        var after = string.Join(",", row.After);
        var existing = manifest.Builds.FirstOrDefault(build => RunScheduler.NormalizeProject(build.Project) == project
            && manifest.Checkpoints.Where(other => other.Build == build.Id)
                .All(other => string.Join(",", other.After) == after && other.Repeat == row.Repeat));
        if (existing is not null)
            return existing.Id;
        var id = "bin-owner-" + project[(project.LastIndexOf('/') + 1)..].ToLowerInvariant();
        for (var next = 2; manifest.Builds.Any(build => build.Id == id); next++)
            id = "bin-owner-" + project[(project.LastIndexOf('/') + 1)..].ToLowerInvariant() + "-" + next;
        manifest.Builds.Add(new BuildSpec { Id = id, Project = project, OutputPath = id + "/" });
        return id;
    }

    private sealed class Lookup(string root, string? plan)
    {
        private readonly Lazy<IReadOnlyList<string>> _files = new(() => TestClassIndex.Files(root));
        private readonly Dictionary<(string Operand, string Namespace, string From), Verdict> _verdicts = [];
        private readonly Dictionary<string, HashSet<string>> _homes = new(StringComparer.Ordinal);
        private TestClassIndex? _index;
        private Dictionary<string, HashSet<string>>? _retired;

        public TestProjectOwners Owners { get; } = TestProjectOwners.Read(root);

        private TestClassIndex Index => _index ??= TestClassIndex.Read(root, _files.Value);

        public Verdict Resolve(string row, string operand, string space, string from)
        {
            if (!Operand.IsMatch(operand))
                return new Verdict(Kind.Here);
            if (!_verdicts.TryGetValue((operand, space, from), out var verdict))
                _verdicts[(operand, space, from)] = verdict = Judge(operand, space, from);
            return verdict.Detail == Missing ? new Verdict(Kind.Kept, IsRetired(row, operand)
                ? $"is gone: {RetiredSelections.LedgerPath} lists it as retired, so the row cannot pass"
                : "is declared nowhere under tests/: it was deleted or never written, so the row cannot pass") : verdict;
        }

        private const string Missing = "missing";

        private Verdict Judge(string operand, string space, string from)
        {
            var open = operand.EndsWith('*');
            var name = open ? operand[..^1] : operand;
            var exact = name.IndexOfAny(['*', '?']) < 0;
            // A row whose class sits in a file of its own name in its own project needs no index.
            if (exact && _files.Value.Any(file => IsNamedFor(file, name) && Owners.Compiles(from, file)
                    && TestClassIndex.Declared(root, file) is var (names, site) && names.Contains(name) && site.In(space)))
                return new Verdict(Kind.Here);

            if (!exact || Index.Sites(name).Count == 0)
            {
                var names = Index.Names(operand).ToList();
                if (names.Count == 0)
                    return new Verdict(Kind.Kept, Missing);
                return names.Any(item => Index.Sites(item).Any(site => site.In(space) && Owners.Compiles(from, site.File)))
                    ? new Verdict(Kind.Here)
                    : new Verdict(Kind.Kept, "is a wildcard, which is not guessed; it matches classes in " + List(Projects(names, space)));
            }

            var sites = Index.Sites(name).Where(item => item.In(space)).ToList();
            if (sites.Count == 0)
                return new Verdict(Kind.Kept, $"is not declared in namespace {space}, only in "
                    + List(Index.Sites(name).SelectMany(item => item.Namespaces)));
            var owners = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var site in sites)
            {
                if (Owners.Of(site.File) is not { } compiled)
                    return new Verdict(Kind.Kept, $"has no certain project: a conditional Compile item covers {site.File}");
                owners.UnionWith(compiled);
            }
            if (owners.Contains(from))
                return new Verdict(Kind.Here);
            if (owners.Count != 1)
                return new Verdict(Kind.Kept, owners.Count == 0 ? "is compiled by no test project" : "is ambiguous: it is compiled by " + List(owners));
            var to = owners.Single();
            if (!Owners.IsOrdinarySuite(to))
                return new Verdict(Kind.Kept, $"lives in {to}, which {TestProjectOwners.CatalogPath} does not list as an unattended suite");
            // A class keeps its namespace when it moves. One whose namespace belongs to a project the row's project shares no
            // namespace with is a different class of the same name, and running it would pass a row whose own class was deleted.
            var own = from[(from.LastIndexOf('/') + 1)..];
            var spaces = sites.SelectMany(item => item.Namespaces).Distinct(StringComparer.Ordinal).ToList();
            if (!spaces.Any(item => TestProjectOwners.IsUnder(item, own) || Homes(from).Contains(Owners.Home(item))))
                return new Verdict(Kind.Kept, $"is declared in {to} in namespace {List(spaces)}, which {from} does not share, so it may be a different class of the same name");
            // The trailing * also selects longer names; another project's test class among them makes the operand a guess.
            var others = !open ? [] : Projects(Index.Names(operand).Where(other => other != name && other.EndsWith("Tests", StringComparison.Ordinal)), space)
                .Where(project => project != to).ToList();
            return others.Count > 0
                ? new Verdict(Kind.Kept, $"lives in {to}, but the wildcard also matches classes in " + List(others))
                : new Verdict(Kind.Moved, to);
        }

        private SortedSet<string> Projects(IEnumerable<string> names, string space) => new(names.SelectMany(name => Index.Sites(name))
            .Where(site => site.In(space)).SelectMany(site => Owners.Of(site.File) ?? []), StringComparer.Ordinal);

        // The projects whose namespaces the project's own sources use.
        private HashSet<string> Homes(string project)
        {
            if (!_homes.TryGetValue(project, out var homes))
                _homes[project] = homes = Index.All.Distinct().Where(site => Owners.Compiles(project, site.File))
                    .SelectMany(site => site.Namespaces).Select(Owners.Home).ToHashSet(StringComparer.Ordinal);
            return homes;
        }

        private bool IsRetired(string row, string operand)
        {
            if (_retired is null)
            {
                var path = plan is null ? "" : Path.GetRelativePath(root, Path.IsPathRooted(plan) ? plan : Path.Combine(root, plan)).Replace('\\', '/');
                _retired = RetiredSelections.Read(root).GetValueOrDefault(path) ?? [];
            }
            return _retired.TryGetValue(row, out var operands) && operands.Contains(operand);
        }

        private static bool IsNamedFor(string file, string name)
        {
            var leaf = file[(file.LastIndexOf('/') + 1)..];
            return leaf.StartsWith(name + ".", StringComparison.Ordinal);
        }

        private static string List(IEnumerable<string> values)
        {
            var distinct = values.Distinct(StringComparer.Ordinal).ToList();
            return string.Join(", ", distinct.Take(4)) + (distinct.Count > 4 ? $" and {distinct.Count - 4} more" : "");
        }
    }
}
