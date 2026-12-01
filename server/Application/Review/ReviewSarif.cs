using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>One static-analysis diagnostic read from SARIF (GitHub #80).</summary>
public sealed record SarifDiagnostic(string Tool, string RuleId, string Level, string Message, string Uri, int Line);

/// <summary>
/// GitHub #80: static analysis from SARIF that CI (or a local build) already produced. Only diagnostics on right-side diff
/// lines are kept; each becomes a finding whose check id is the rule id, so collate, verify and publish treat it like a
/// model finding. Running the analyzers is not built: the step only ingests.
/// </summary>
public static class ReviewSarif
{
    public const string Group = "static-analysis";
    public const string Step = "AnalyseSarif";

    public static IReadOnlyList<SarifDiagnostic> Parse(string sarif)
    {
        var list = new List<SarifDiagnostic>();
        using var doc = JsonDocument.Parse(sarif);
        if (!doc.RootElement.TryGetProperty("runs", out var runs) || runs.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var run in runs.EnumerateArray())
        {
            var tool = run.TryGetProperty("tool", out var t) && t.TryGetProperty("driver", out var d) && d.TryGetProperty("name", out var n)
                ? n.GetString() ?? "analyzer" : "analyzer";
            if (!run.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                continue;
            foreach (var result in results.EnumerateArray())
            {
                var rule = result.TryGetProperty("ruleId", out var r) ? r.GetString() ?? "" : "";
                var level = result.TryGetProperty("level", out var l) ? l.GetString() ?? "warning" : "warning";
                var message = result.TryGetProperty("message", out var m) && m.TryGetProperty("text", out var text) ? text.GetString() ?? "" : "";
                if (!result.TryGetProperty("locations", out var locations) || locations.ValueKind != JsonValueKind.Array)
                    continue;
                foreach (var location in locations.EnumerateArray().Take(1))
                {
                    if (!location.TryGetProperty("physicalLocation", out var physical)
                        || !physical.TryGetProperty("artifactLocation", out var artifact) || !artifact.TryGetProperty("uri", out var uri)
                        || !physical.TryGetProperty("region", out var region) || !region.TryGetProperty("startLine", out var start))
                        continue;
                    list.Add(new SarifDiagnostic(tool, rule, level, message, uri.GetString() ?? "", start.GetInt32()));
                }
            }
        }

        return list;
    }

    /// <summary>The changed file a SARIF uri names (file:/// and checkout prefixes allowed), or null.</summary>
    public static string? ChangedPath(string uri, IEnumerable<string> changed)
    {
        var normal = Uri.UnescapeDataString(uri).Replace('\\', '/');
        if (normal.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            normal = normal[7..];
        normal = normal.TrimStart('/');
        return changed.Where(p => normal.Equals(p, StringComparison.OrdinalIgnoreCase) || normal.EndsWith("/" + p, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.Length).FirstOrDefault();
    }

    /// <summary>Diagnostics on right-side diff lines, as findings (capped), and how many were left out.</summary>
    public static (IReadOnlyList<AbfFinding> Findings, int OffDiff, int OverCap) ToFindings(IReadOnlyList<SarifDiagnostic> diagnostics, string? diff,
        ReviewSarifSettings settings)
    {
        var right = ReviewProxyAnchor.RightSideLines(diff);
        var findings = new List<AbfFinding>();
        var offDiff = 0;
        var overCap = 0;
        foreach (var diagnostic in diagnostics.OrderBy(d => Rank(d.Level)).ThenBy(d => d.Uri, StringComparer.Ordinal).ThenBy(d => d.Line))
        {
            var path = ChangedPath(diagnostic.Uri, right.Keys);
            var line = path is null ? default : right[path].FirstOrDefault(l => l.Line == diagnostic.Line);
            if (path is null || line == default)
            {
                offDiff++;
                continue;
            }

            if (findings.Count >= Math.Max(0, settings.MaxFindings))
            {
                overCap++;
                continue;
            }

            var severity = settings.LevelSeverities.GetValueOrDefault(diagnostic.Level, "minor");
            var title = $"{diagnostic.RuleId}: {FirstSentence(diagnostic.Message)}";
            findings.Add(new AbfFinding($"S{findings.Count + 1}", diagnostic.RuleId.Length > 0 ? diagnostic.RuleId : diagnostic.Tool, severity, 1.0,
                path, line.Text.Trim(), $"{diagnostic.Tool} reports {diagnostic.RuleId} ({diagnostic.Level}): {diagnostic.Message}",
                title.Length <= 200 ? title : title[..200], ["static-analysis"], new AbfLineRange(diagnostic.Line, diagnostic.Line), null, 0));
        }

        return (findings, offDiff, overCap);
    }

    /// <summary>The pack section that tells reviewers what the analyzers already reported, so they do not repeat it.</summary>
    public static string PackSection(IReadOnlyList<AbfFinding> findings)
    {
        if (findings.Count == 0)
            return "";
        var text = new StringBuilder().AppendLine().AppendLine("## Static analysis (already reported; do not repeat, explain impact only if it matters)");
        foreach (var f in findings)
            text.Append("- ").Append(f.File).Append(':').Append(f.Lines?.Start).Append(' ').AppendLine(f.Title);
        return text.ToString();
    }

    /// <summary>
    /// The step (GitHub #80): reads SARIF for the head SHA from <c>Review:Policy:Sarif</c> (a local path template, or a file
    /// in the repo at the head) and keeps the diagnostics on changed lines. Without a source it skips with a note.
    /// Insert it with an overlay on <c>group -&gt; packs</c> so packs list the diagnostics.
    /// </summary>
    public static async Task<NodeResult> AnalyseAsync(ReviewWalk walk, Workflows.WorkflowNode node, Domain.Entities.ReviewNodeExecution execution, CancellationToken ct)
    {
        var settings = walk.Policy.ForRepo(walk.Run.Subject.Repo).Policy.Sarif;
        var head = walk.Iteration.HeadSha ?? walk.HeadSha;
        string? sarif = null;
        string? source = null;
        if (settings?.PathTemplate is { Length: > 0 } template)
        {
            var path = template.Replace("{sha}", head, StringComparison.Ordinal)
                .Replace("{repo}", walk.Run.Subject.Repo.Replace('/', '_'), StringComparison.Ordinal);
            if (File.Exists(path))
            {
                sarif = await File.ReadAllTextAsync(path, ct);
                source = path;
            }
        }

        if (sarif is null && settings?.RepoPath is { Length: > 0 } repoPath && walk.Host.Capabilities.CanReadFiles)
        {
            sarif = await walk.Host.ReadFileAsync(walk.Binding.Target, head, repoPath, ct);
            source = sarif is null ? null : $"{repoPath} at {ReviewIntake.Short(head)}";
        }

        if (sarif is null && settings?.CodeScanning == true)
        {
            sarif = await walk.Host.GetCodeScanningSarifAsync(walk.Binding.Target, head, ct);
            source = sarif is null ? null : $"code scanning at {ReviewIntake.Short(head)}";
        }

        if (sarif is null)
            return NodeResult.Ok(null, "Not run: no SARIF for this head (Review:Policy:Sarif)", new ReviewerOutput([], [], "no SARIF", []));

        var diagnostics = Parse(sarif);
        var diff = await walk.DiffAsync(walk.WholeRange, ct);
        var (findings, offDiff, overCap) = ToFindings(diagnostics, diff, settings!);
        var summary = $"{findings.Count} static-analysis findings on changed lines from {source}; {offDiff} off the diff"
            + (overCap > 0 ? $", {overCap} over the cap of {settings!.MaxFindings}" : "");
        if (ConfigGaps(diagnostics) is { Count: > 0 } gaps)
            summary += "\nConfiguration gaps (rules the repo reports only as notes; raise them to catch these every build): " + string.Join("; ", gaps);
        var checks = findings.Select(f => f.Check).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(c => new AbfCheckStatus(c, "ran", null, findings.Where(f => f.Check == c).Select(f => f.Id).ToList(), 0)).ToList();
        return NodeResult.Ok(null, summary, new ReviewerOutput(findings, checks, summary, []));
    }

    private static int Rank(string level) => level switch { "error" => 0, "warning" => 1, "note" => 2, _ => 3 };

    private static string FirstSentence(string message)
    {
        var end = message.IndexOf(". ", StringComparison.Ordinal);
        return (end > 0 ? message[..end] : message).Trim().TrimEnd('.');
    }

    /// <summary>
    /// GitHub #80 item 3: rules the analyzer reported only at <c>note</c> (or <c>none</c>) level, with the setting that makes
    /// the build raise them: .NET rules (CA, IDE, CS) as <c>dotnet_diagnostic.&lt;rule&gt;.severity = warning</c> in
    /// <c>.editorconfig</c>, other tools as "raise &lt;rule&gt; to warning in the tool's configuration".
    /// </summary>
    public static IReadOnlyList<string> ConfigGaps(IReadOnlyList<SarifDiagnostic> diagnostics) =>
        diagnostics.Where(d => d.RuleId.Length > 0 && d.Level is "note" or "none")
            .Select(d => d.RuleId).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal)
            .Select(rule => rule.StartsWith("CA", StringComparison.OrdinalIgnoreCase) || rule.StartsWith("IDE", StringComparison.OrdinalIgnoreCase)
                    || rule.StartsWith("CS", StringComparison.OrdinalIgnoreCase)
                ? $"{rule}: dotnet_diagnostic.{rule}.severity = warning in .editorconfig"
                : $"{rule}: raise it to warning in the tool's configuration")
            .ToList();
}
