using System.Text;
using System.Text.RegularExpressions;

namespace Antiphon.Checkpoints;

public sealed class ImportResult
{
    public CheckpointManifest? Manifest { get; init; }
    public List<string> Warnings { get; init; } = [];
    public int ExitCode { get; init; }
    public string? Error { get; init; }
}

public static class PlanTableImporter
{
    private static readonly string[] Header =
        ["CP", "After", "Build", "Group", "Filter", "Covers", "Expect", "Min", "EstimatedMinutes"];

    private const int RowTimeoutAdvisoryMinutes = 45;

    public static ImportResult ImportFile(string path, string? planProvenance = null, bool? isWindows = null) =>
        ImportMarkdown(ReceiptFile.ReadText(path), planProvenance ?? path, isWindows);

    public static ImportResult ImportMarkdown(string markdown, string? planProvenance = null, bool? isWindows = null)
    {
        var warnings = new List<string>();
        var section = ExtractSection(markdown);
        if (section.Count == 0)
            return Fail("no ### Checkpoints section");

        List<string>? header = null;
        var data = new List<List<string>>();
        foreach (var line in section)
        {
            if (!line.TrimStart().StartsWith('|'))
            {
                if (header is not null)
                    break;
                continue;
            }

            var cells = SplitRow(line);
            if (cells.All(c => c.Length == 0 || c.Trim('-', ':', ' ').Length == 0))
                continue;
            if (header is null)
            {
                header = cells;
                continue;
            }

            data.Add(cells);
        }

        if (header is null)
            return Fail("### Checkpoints has no table");

        if (header.Count == 8 && header.Take(8).SequenceEqual(Header.Take(8)))
        {
            return Fail("legacy eight-column checkpoint table: rename the time column to EstimatedMinutes (CARD-0617) and derive Min from the roster");
        }

        if (header.Count < 9 || !header.Take(9).SequenceEqual(Header))
            return Fail("checkpoint table header must be CP, After, Build, Group, Filter, Covers, Expect, Min, EstimatedMinutes");

        var optional = new HashSet<string>(["EstimatedMinutesWindows", "TimeoutMinutes", "Serial", "Environment", "Repeat", "ConditionalSkips"], StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in header.Skip(9))
        {
            if (!optional.Contains(name))
                return Fail($"unknown checkpoint column '{name}' (escape a literal filter pipe as \\|)");
            if (!seen.Add(name))
                return Fail($"duplicate checkpoint column '{name}'");
        }
        var windowsColumn = header.IndexOf("EstimatedMinutesWindows");
        var timeoutColumn = header.IndexOf("TimeoutMinutes");
        var serialColumn = header.IndexOf("Serial");
        var environmentColumn = header.IndexOf("Environment");
        var repeatColumn = header.IndexOf("Repeat");
        var conditionalColumn = header.IndexOf("ConditionalSkips");

        var manifest = new CheckpointManifest { Plan = planProvenance };
        var rowBuilds = new Dictionary<string, (string BuildId, string AfterKey)>(StringComparer.Ordinal);
        var definedBuilds = new List<(string BuildId, string Project, string AfterKey, int Repeat, string RowId)>();
        foreach (var cells in data)
        {
            if (cells.Count != header.Count)
                return Fail($"checkpoint row {cells.FirstOrDefault() ?? "?"} has {cells.Count} columns, expected {header.Count}; escape a literal Filter pipe as \\|");

            var id = cells[0].Trim();
            if (string.IsNullOrWhiteSpace(id)) return Fail("refused: manifest-identity: checkpoint id is empty");
            var after = AfterSelector.Expand(cells[1]).ToList();
            var buildCell = StripWrappingBackticks(cells[2].Trim());
            var group = cells[3].Trim();
            var filterCell = cells[4].Trim();
            var expectText = StripWrappingBackticks(cells[6].Trim());
            var minCell = cells[7].Trim();
            var estimateCell = cells[8].Trim();

            var row = new CheckpointSpec
            {
                Id = id,
                After = after,
                Group = group,
                ExpectText = expectText,
            };
            if (conditionalColumn >= 0)
            {
                // Formatting backticks are table syntax; the ID itself is never normalized.
                var contractId = cells[conditionalColumn];
                if (contractId.Length >= 2 && contractId[0] == '`' && contractId[^1] == '`')
                    contractId = contractId[1..^1];
                if (!ConditionalSkipContract.IsValidId(contractId))
                    return Fail($"{id}: ConditionalSkips must be a single nonempty contract ID");
                row.ConditionalSkips = contractId;
            }
            if (repeatColumn >= 0 && cells[repeatColumn].Trim().Length > 0)
            {
                if (!int.TryParse(cells[repeatColumn].Trim(), out var repeat) || repeat < 1)
                    return Fail($"{id}: Repeat must be a positive integer");
                row.Repeat = repeat;
            }
            if (serialColumn >= 0)
            {
                var serial = cells[serialColumn].Trim();
                var parsedSerial = false;
                if (serial.Length > 0 && !bool.TryParse(serial, out parsedSerial))
                    return Fail($"{id}: Serial must be true, false, or blank");
                row.Serial = serial.Length > 0 && parsedSerial;
            }
            if (environmentColumn >= 0)
            {
                var environmentText = StripWrappingBackticks(cells[environmentColumn].Trim());
                if (environmentText.Length > 0 && !environmentText.Equals("n/a", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var entry in environmentText.Split(';'))
                    {
                        var trimmedEntry = entry.Trim();
                        var equals = trimmedEntry.IndexOf('=');
                        if (equals < 0)
                            return Fail($"{id}: Environment entry '{entry.Trim()}' must be NAME=value");
                        var name = trimmedEntry[..equals].Trim();
                        var value = trimmedEntry[(equals + 1)..];
                        if (!Regex.IsMatch(name, @"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)
                            || name.IndexOfAny(['\0', '\n', '\r']) >= 0
                            || value.IndexOfAny(['\0', '\n', '\r']) >= 0)
                            return Fail($"{id}: Environment has invalid NAME=value entry '{entry.Trim()}'");
                        if (!row.Environment.TryAdd(name, value))
                            return Fail($"{id}: Environment duplicates '{name}'");
                    }
                }
            }
            if (!TryPositiveEstimate(estimateCell, out var estimate))
                return Fail($"{id}: EstimatedMinutes must be a positive integer with safe derived deadlines");
            row.EstimatedMinutes = estimate;
            if (windowsColumn >= 0 && windowsColumn < cells.Count)
            {
                var windowsCell = cells[windowsColumn].Trim();
                if (windowsCell.Length > 0 && !windowsCell.Equals("n/a", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryPositiveEstimate(windowsCell, out var windows))
                        return Fail($"{id}: EstimatedMinutesWindows must be a positive integer with safe derived deadlines");
                    row.EstimatedMinutesWindows = windows;
                    if (isWindows ?? OperatingSystem.IsWindows())
                        row.EstimatedMinutes = windows;
                }
            }
            var explicitTimeout = false;
            if (timeoutColumn >= 0 && timeoutColumn < cells.Count)
            {
                var timeoutCell = cells[timeoutColumn].Trim();
                if (timeoutCell.Length > 0 && !timeoutCell.Equals("n/a", StringComparison.OrdinalIgnoreCase))
                {
                    if (!int.TryParse(timeoutCell, out var timeout) || timeout < 1)
                        return Fail($"{id}: TimeoutMinutes must be a positive integer");
                    row.TimeoutMinutes = timeout;
                    explicitTimeout = true;
                }
            }
            if (!explicitTimeout)
                row.TimeoutMinutes = RowTimeout.DeriveRowMinutes(row.EstimatedMinutes, null, 15);
            if (!explicitTimeout && 3L * row.EstimatedMinutes > RowTimeoutAdvisoryMinutes)
                warnings.Add($"{id}: derived row timeout ({row.TimeoutMinutes} minutes) exceeds the {RowTimeoutAdvisoryMinutes} minute advisory threshold; consider splitting the row (timeout is not capped)");

            var payload = ExtractPayload(filterCell);
            if (Regex.IsMatch(payload, @"^same\s+as\s+CP-\d+$", RegexOptions.IgnoreCase))
                return Fail($"{id}: Filter must repeat the exact filter, not 'same as CP-n'");
            if (filterCell.StartsWith('`') && payload.StartsWith('/')
                && !filterCell.Equals("`" + payload + "`", StringComparison.Ordinal))
                return Fail($"{id}: Filter has trailing text; put NAME=value in Environment and keep the exact filter");
            if (payload.StartsWith('/'))
            {
                if (OrFilterError(id, payload) is string filterError)
                    return Fail(filterError);
                row.Filter = payload;
                row.Expect = RosterTokens(payload).ToList();
                if (row.Expect.Count(name => name.Contains("Land", StringComparison.Ordinal)) > 4)
                    warnings.Add($"{id}: names more than four land classes; split the row (about 120 tests)");
            }
            else
            {
                row.Command = payload;
            }

            if (!minCell.Equals("n/a", StringComparison.OrdinalIgnoreCase) && minCell.Length > 0)
            {
                if (!TryParseMin(minCell, isWindows ?? OperatingSystem.IsWindows(), out var min, out var minError))
                    return Fail($"{id}: {minError}");
                if (row.IsCommand)
                    return Fail($"{id}: command row Min must be n/a");
                row.MinExecuted = min;
            }
            else if (!row.IsCommand)
            {
                var floor = Regex.Match(expectText, @">=\s*(\d+)\s*executed");
                if (floor.Success)
                    row.MinExecuted = int.Parse(floor.Groups[1].Value);
            }
            if (row.MinExecuted is int minimum && (minimum < 0 || (long)minimum * row.Repeat > int.MaxValue))
                return Fail($"{id}: Repeat x Min exceeds the supported result count");
            if (row.IsCommand && row.Repeat != 1)
                return Fail($"{id}: command row cannot use Repeat > 1");

            if (row.IsCommand)
            {
                if (!StartsWithNa(buildCell) && buildCell.Length > 0 && !buildCell.Equals("n/a", StringComparison.OrdinalIgnoreCase))
                    warnings.Add($"{id}: command row build cell '{buildCell}' ignored");
            }
            else if (Regex.IsMatch(buildCell, @"^CP-\d+(?: \(-NoBuild\))?$", RegexOptions.IgnoreCase))
            {
                var priorId = Regex.Match(buildCell, @"^CP-\d+", RegexOptions.IgnoreCase).Value;
                if (!rowBuilds.TryGetValue(priorId, out var prior))
                    return Fail($"{id}: reuses {buildCell} which is not an earlier row");
                row.Build = prior.BuildId;
                var afterKey = string.Join(",", after);
                if (!string.Equals(prior.AfterKey, afterKey, StringComparison.Ordinal))
                {
                    return Fail($"{id}: After differs from {priorId}; a reused build requires the same After group");
                }
            }
            else
            {
                // '-> bin-x/' only names the build; it was a path until 2026-12-21 and older plans keep it.
                var match = Regex.Match(buildCell, @"^(?<project>.+?)\s*->\s*(?<output>bin-[A-Za-z0-9._-]+/)\s*$");
                var alone = !match.Success && ProjectAlone.IsMatch(buildCell);
                if (!match.Success && !alone)
                    return Fail($"refused: manifest-identity: {id}: Build '{buildCell}' is not '<project>', CP-n, or n/a");
                var project = alone ? buildCell : match.Groups["project"].Value.Trim().Trim('`');
                var output = alone
                    ? LabelFor(manifest, definedBuilds, project, string.Join(",", after), row.Repeat)
                    : match.Groups["output"].Value;
                var buildId = output.TrimEnd('/');
                var existingBuild = manifest.Builds.FirstOrDefault(b => b.Id == buildId);
                if (existingBuild is not null && existingBuild.Project != project)
                    return Fail($"{id}: Build '{buildId}' conflicts with project '{existingBuild.Project}' versus '{project}'");
                if (existingBuild is null)
                {
                    manifest.Builds.Add(new BuildSpec { Id = buildId, Project = project, OutputPath = output });
                    // CARD-1493: advisory only; an equivalent earlier build (same project, After and
                    // Repeat) could have been reused with a CP-n reference.
                    var normalizedProject = NormalizeProject(project);
                    var afterKey = string.Join(",", after);
                    var equivalent = definedBuilds.FirstOrDefault(prior =>
                        string.Equals(prior.Project, normalizedProject, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(prior.AfterKey, afterKey, StringComparison.Ordinal)
                        && prior.Repeat == row.Repeat);
                    if (equivalent.BuildId is not null)
                    {
                        // A CP-n reuse reference only accepts CP-<digits>; for any other row id
                        // recommend the earlier build's own '<project> -> bin-x/' cell.
                        var earlier = manifest.Builds.First(b => b.Id == equivalent.BuildId);
                        var reuseCell = Regex.IsMatch(equivalent.RowId, @"^CP-\d+$", RegexOptions.IgnoreCase)
                            ? equivalent.RowId
                            : $"{earlier.Project} -> {earlier.OutputPath}";
                        warnings.Add($"{id}: Build '{buildId}' duplicates '{equivalent.BuildId}' from {equivalent.RowId} (same project '{normalizedProject}', After '{afterKey}', Repeat {row.Repeat}); write '{reuseCell}' in the Build cell to reuse it and save one build");
                    }
                    definedBuilds.Add((buildId, normalizedProject, afterKey, row.Repeat, id));
                }

                row.Build = buildId;
            }

            if (!row.IsCommand && row.Build is not null)
            {
                var priorRepeat = manifest.Checkpoints.FirstOrDefault(previous => previous.Build == row.Build);
                if (priorRepeat is not null && priorRepeat.Repeat != row.Repeat)
                    return Fail($"{id}: reused build '{row.Build}' has a different Repeat; name a separate build");
                var priorBuild = rowBuilds.Values.FirstOrDefault(value => value.BuildId == row.Build);
                if (priorBuild.BuildId is not null && priorBuild.AfterKey != string.Join(",", after))
                    return Fail($"{id}: After differs for build '{row.Build}'; name a separate build");
                rowBuilds[id] = (row.Build, string.Join(",", after));
            }
            manifest.Checkpoints.Add(row);
        }

        if (2L * manifest.Checkpoints.Sum(row => (long)(row.EstimatedMinutes ?? 0)) + 10 > int.MaxValue)
            return Fail("EstimatedMinutes: derived total deadline overflows");
        var directive = ReadBudgetDirective(section);
        if (directive.Error is not null)
            return Fail(directive.Error);
        if (directive.Minutes is int explicitTotal)
        {
            var derived = RowTimeout.DeriveMinimumTotalMinutes(manifest.Checkpoints.Select(row => row.EstimatedMinutes ?? 0));
            if (explicitTotal < derived)
            {
                var message = $"refused: checkpoint-total-below-derived: explicit totalTimeoutMinutes {explicitTotal} is below derived {derived}";
                if (string.IsNullOrWhiteSpace(directive.Reason))
                    return Fail(message);
                warnings.Add(message);
            }

            manifest.Timeouts.ExplicitTotalMinutes = explicitTotal;
            if (!string.IsNullOrWhiteSpace(directive.Reason))
                manifest.Timeouts.TotalOverrideReason = directive.Reason;
        }

        try { ConditionalSkipContract.ValidateCombinations(manifest); }
        catch (ManifestValidationException ex) { return Fail(ex.Message); }
        return new ImportResult { Manifest = manifest, Warnings = warnings, ExitCode = ExitCodes.Green };
    }

    // A project path without a build name: a folder or project file below the repository root.
    private static readonly Regex ProjectAlone = new(@"^(?!bin-|[nN]/[aA]$)[A-Za-z0-9_.-]+(?:[/\\][A-Za-z0-9_.-]+)+$", RegexOptions.CultureInvariant);

    // Rows with the same project, After and Repeat share one build; any other row gets a name of its own.
    private static string LabelFor(CheckpointManifest manifest,
        List<(string BuildId, string Project, string AfterKey, int Repeat, string RowId)> defined, string project, string afterKey, int repeat)
    {
        var normalized = NormalizeProject(project);
        var same = defined.FirstOrDefault(prior => string.Equals(prior.Project, normalized, StringComparison.OrdinalIgnoreCase)
            && string.Equals(prior.AfterKey, afterKey, StringComparison.Ordinal) && prior.Repeat == repeat
            && manifest.Builds.Any(build => build.Id == prior.BuildId && build.Project == project));
        return (same.BuildId ?? BuildLabel.For(project, id => manifest.Builds.Any(build => build.Id == id))) + "/";
    }

    private readonly record struct BudgetDirective(int? Minutes, string? Reason, string? Error);

    private static BudgetDirective ReadBudgetDirective(IReadOnlyList<string> section)
    {
        int? minutes = null;
        string? reason = null;
        foreach (var raw in section)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('|') || line.StartsWith('#'))
                continue;
            if (line.StartsWith("totalTimeoutMinutes:", StringComparison.Ordinal))
            {
                if (minutes is not null)
                    return new BudgetDirective(null, null, "refused: checkpoint-total-below-derived: totalTimeoutMinutes is repeated");
                var text = line["totalTimeoutMinutes:".Length..].Trim();
                if (!int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) || value <= 0)
                    return new BudgetDirective(null, null, "refused: checkpoint-total-below-derived: totalTimeoutMinutes must be a positive integer");
                minutes = value;
                continue;
            }

            if (!line.StartsWith("totalTimeoutOverrideReason:", StringComparison.Ordinal))
                continue;
            if (reason is not null)
                return new BudgetDirective(null, null, "refused: checkpoint-total-below-derived: totalTimeoutOverrideReason is repeated");
            var reasonText = line["totalTimeoutOverrideReason:".Length..].Trim();
            if (reasonText.Length == 0)
                return new BudgetDirective(null, null, "refused: checkpoint-total-below-derived: totalTimeoutOverrideReason is empty");
            reason = reasonText;
        }

        return new BudgetDirective(minutes, reason, null);
    }

    private static bool TryPositiveEstimate(string cell, out int estimate) =>
        int.TryParse(cell, out estimate) && estimate > 0 && 3L * estimate <= int.MaxValue;

    // Check only the repository's canonical path OR form, not TUnit property expressions.
    // Preserve accepted filters verbatim: adding a wildcard can change the selected roster.
    internal static string? OrFilterError(string id, string filter)
    {
        if (!filter.Contains('|'))
            return null;
        var shapeError = $"refused: checkpoint-filter-or-shape: {id}: use parenthesized alternatives within one class or method segment";
        var path = new StringBuilder();
        var depth = 0;
        foreach (var character in filter)
        {
            if (character == '[') { depth++; continue; }
            if (character == ']')
            {
                if (--depth < 0) return shapeError;
                continue;
            }
            if (depth == 0) path.Append(character);
        }
        if (depth != 0) return shapeError;
        var pathText = path.ToString();
        if (!pathText.Contains('|')) return null;
        var segments = pathText.Split('/');
        if (segments.Length != 5 || segments[0].Length != 0 || segments.Skip(1).Any(string.IsNullOrWhiteSpace))
            return shapeError;
        for (var index = 1; index < segments.Length; index++)
        {
            var segment = segments[index];
            if (!segment.Contains('|')) continue;
            if (index < 3 || !Regex.IsMatch(segment, @"^\([^()|]+\)(?:\|\([^()|]+\))+$", RegexOptions.CultureInvariant))
                return shapeError;
            var operands = segment.Split('|');
            for (var operand = 0; operand < operands.Length; operand++)
            {
                if (!operands[operand].EndsWith("*)", StringComparison.Ordinal))
                    return $"refused: checkpoint-filter-or-wildcard: {id}: {(index == 3 ? "class" : "method")} operand {operand + 1} requires a trailing '*'; use (NameA*)|(NameB*) or separate exact-method rows sharing one build";
            }
        }
        return null;
    }

    public static bool TryParseMin(string cell, bool isWindows, out int? min, out string? error)
    {
        error = null;
        min = null;
        var text = cell.Trim();
        if (text.Length == 0 || text.Equals("n/a", StringComparison.OrdinalIgnoreCase))
            return true;
        if (int.TryParse(text, out var single))
        {
            min = single;
            return true;
        }

        var match = Regex.Match(text, @"^(?<linux>\d+)\s+linux\s*/\s*(?<windows>\d+)\s+windows$", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            error = $"Min '{cell}' is not an integer, n/a, or '<n> linux / <n> windows'";
            return false;
        }

        min = int.Parse(isWindows ? match.Groups["windows"].Value : match.Groups["linux"].Value, System.Globalization.CultureInfo.InvariantCulture);
        return true;
    }

    public static IReadOnlyList<string> RosterTokens(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return [];
        if (filter.Contains("[Category=", StringComparison.Ordinal))
            return [];

        var parens = Regex.Matches(filter, @"\(([A-Za-z_][A-Za-z0-9_]*)\*\)");
        if (parens.Count > 0)
        {
            var names = new List<string>();
            foreach (Match match in parens)
            {
                var name = match.Groups[1].Value;
                if (!names.Contains(name))
                    names.Add(name);
            }

            return names;
        }

        foreach (var part in filter.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "*" || part.Contains('[') || part.Contains('|') || part.Contains('('))
                continue;
            if (Regex.IsMatch(part, @"^[A-Za-z_][A-Za-z0-9_]*$"))
                return [part];
        }

        return [];
    }

    private static string NormalizeProject(string project)
    {
        var text = project.Trim().Trim('`').Replace('\\', '/');
        while (text.StartsWith("./", StringComparison.Ordinal))
            text = text[2..];
        text = text.TrimEnd('/');
        var slash = text.LastIndexOf('/');
        if (slash > 0 && text.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            var name = text[(slash + 1)..^".csproj".Length];
            var parent = text[..slash];
            if (string.Equals(parent[(parent.LastIndexOf('/') + 1)..], name, StringComparison.OrdinalIgnoreCase))
                text = parent;
        }

        return text;
    }

    private static ImportResult Fail(string message) =>
        new() { ExitCode = ExitCodes.Invalid, Error = message };

    private static List<string> ExtractSection(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var inside = false;
        var section = new List<string>();
        foreach (var line in lines)
        {
            if (!inside)
            {
                if (line.Trim().Equals("### Checkpoints", StringComparison.Ordinal))
                    inside = true;
                continue;
            }

            if (line.StartsWith("### ", StringComparison.Ordinal) || line.StartsWith("## ", StringComparison.Ordinal))
                break;
            section.Add(line);
        }

        return section;
    }

    public static List<string> SplitRow(string line)
    {
        var cells = new List<string>();
        var sb = new StringBuilder();
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\\' && i + 1 < line.Length && line[i + 1] == '|')
            {
                sb.Append('|');
                i++;
                continue;
            }

            if (c == '|')
            {
                cells.Add(sb.ToString().Trim());
                sb.Clear();
                continue;
            }

            sb.Append(c);
        }

        cells.Add(sb.ToString().Trim());
        if (cells.Count > 0 && cells[0].Length == 0)
            cells.RemoveAt(0);
        if (cells.Count > 0 && cells[^1].Length == 0)
            cells.RemoveAt(cells.Count - 1);
        return cells;
    }

    private static string ExtractPayload(string cell)
    {
        var trimmed = cell.Trim();
        var spans = Regex.Matches(trimmed, "`([^`]*)`");
        if (spans.Count >= 1)
        {
            var first = spans[0].Groups[1].Value.Trim();
            if (first.StartsWith('/'))
                return first;
        }

        return StripWrappingBackticks(trimmed);
    }

    private static string StripWrappingBackticks(string cell)
    {
        var text = cell.Trim();
        if (text.Length >= 2 && text.StartsWith('`') && text.EndsWith('`'))
            text = text[1..^1].Trim();
        return text;
    }

    private static bool StartsWithNa(string cell) =>
        cell.Equals("n/a", StringComparison.OrdinalIgnoreCase)
        || cell.StartsWith("n/a", StringComparison.OrdinalIgnoreCase)
        || cell.StartsWith("N/A", StringComparison.Ordinal);
}
