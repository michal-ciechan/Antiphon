using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review.Execution;

/// <summary>
/// CARD-2424 (GitHub #81 point 4): a <c>kind: command</c> node runs an allowlisted executable, with a list of arguments and
/// empty stdin, against a detached worktree of the pinned head, and reads its stdout as SARIF, one findings object or JSON
/// lines. It starts nothing unless <c>Review:CommandNodesEnabled</c> is on and the script backend is registered
/// (<c>Review:ScriptExtensionsEnabled</c>). An omitted <c>onFailure</c> continues (D-2), so a refused or failed command never
/// stops the review. The runner label, toolchain detection and a budget above 30 seconds are CARD-2216.
/// </summary>
internal static class ReviewCommandSteps
{
    internal const int MaxArguments = 16;
    internal const int MaxArgumentChars = 512;
    internal const int MaxArgumentBytes = 4 * 1024;
    internal const int MaxAcceptExit = 4;

    internal static readonly IReadOnlyList<string> Outputs = ["sarif", "findings", "jsonl"];
    internal static readonly IReadOnlyList<string> Placeholders = ["checkout", "scratch", "headSha"];

    /// <summary>The params a command node may carry besides kind, run and description.</summary>
    private static readonly HashSet<string> Fields = new(StringComparer.Ordinal)
    {
        "executable", "arguments", "output", "timeout", "acceptExit", "onFailure", "title", "fallback",
        ReviewWorkflowOverlay.OriginParam, ReviewWorkflowOverlay.LayerParam,
    };

    private static readonly Regex Placeholder = new(@"\{([^{}]*)\}", RegexOptions.CultureInvariant);

    /// <summary>
    /// The graph-validation problems of a command node's params (D-4, D-5, D-6), each with its field. A shell string
    /// (<c>command</c>, <c>shell</c>) and a runner label (<c>runner</c>, <c>label</c>, CARD-2216) are refused by name, so they
    /// never look configured. The executable allowlist is instance configuration and is checked at execution, not here.
    /// </summary>
    internal static IEnumerable<(string Field, string Message)> Problems(WorkflowNode node)
    {
        foreach (var field in node.Params.Keys.Where(field => !Fields.Contains(field)).Order(StringComparer.Ordinal))
        {
            yield return (field, field switch
            {
                "command" or "shell" => $"Command '{node.Id}' cannot take a shell string ('{field}'); give an absolute executable and a list of arguments.",
                "runner" or "label" => $"Command '{node.Id}' cannot choose a runner ('{field}'); runner placement is not built (CARD-2216).",
                _ => $"Command '{node.Id}' does not support '{field}'.",
            });
        }

        if (!node.Params.TryGetValue("executable", out var executable) || executable is not string path || !IsAbsolutePath(path))
            yield return ("executable", $"Command '{node.Id}' needs an absolute executable path.");

        if (!TryReadArguments(node, out _))
            yield return ("arguments", $"Command '{node.Id}' needs arguments as a list of at most {MaxArguments} quoted strings, each at most "
                + $"{MaxArgumentChars} characters and {MaxArgumentBytes} UTF-8 bytes in all, using only the placeholders "
                + string.Join(", ", Placeholders.Select(name => "{" + name + "}")) + ".");

        if (!node.Params.TryGetValue("output", out var output) || output is not string format || !Outputs.Contains(format, StringComparer.Ordinal))
            yield return ("output", $"Command '{node.Id}' needs output: {string.Join(", ", Outputs)}.");

        if (node.Params.ContainsKey("timeout") && !TryReadTimeout(node, out _))
            yield return ("timeout", $"Command '{node.Id}' needs a timeout of whole seconds from {ReviewCommandSettings.MinTimeoutSeconds} to "
                + $"{ReviewCommandSettings.MaxTimeoutSeconds}.");

        if (!TryReadAcceptExit(node, out _))
            yield return ("acceptExit", $"Command '{node.Id}' acceptExit must list 1 to {MaxAcceptExit} distinct exit codes from 0 to 255.");
    }

    /// <summary>
    /// Fully qualified on either platform's terms (<c>/usr/bin/x</c>, <c>C:\tools\x.exe</c>, <c>\\server\share\x</c>), so a graph
    /// validates the same on every host; the execution-time allowlist compares the exact configured path.
    /// </summary>
    internal static bool IsAbsolutePath(string path) =>
        path.Length > 1 && !path.Any(char.IsControl) && path.Trim() == path
        && ((path[0] == '/' && path[1] != '/')
            || (char.IsAsciiLetter(path[0]) && path.Length > 2 && path[1] == ':' && path[2] is '\\' or '/')
            || path.StartsWith(@"\\", StringComparison.Ordinal));

    internal static bool TryReadArguments(WorkflowNode node, out IReadOnlyList<string> arguments)
    {
        arguments = [];
        if (!node.Params.TryGetValue("arguments", out var raw) || raw is not IEnumerable<object?> items)
            return false;
        var list = new List<string>();
        foreach (var item in items)
        {
            if (item is not string text || text.Length > MaxArgumentChars || list.Count == MaxArguments)
                return false;
            if (Placeholder.Matches(text).Any(match => !Placeholders.Contains(match.Groups[1].Value, StringComparer.Ordinal)))
                return false;
            list.Add(text);
        }
        if (list.Sum(argument => Encoding.UTF8.GetByteCount(argument)) > MaxArgumentBytes)
            return false;
        arguments = list;
        return true;
    }

    /// <summary>The node's own <c>timeout</c>: a YAML whole number from 1 to 30. A quoted or decimal value is refused, not read.</summary>
    internal static bool TryReadTimeout(WorkflowNode node, out int? seconds)
    {
        seconds = null;
        if (!node.Params.TryGetValue("timeout", out var raw))
            return true;
        if (raw is not long value || value < ReviewCommandSettings.MinTimeoutSeconds || value > ReviewCommandSettings.MaxTimeoutSeconds)
            return false;
        seconds = (int)value;
        return true;
    }

    /// <summary><c>acceptExit</c>: 1 to 4 distinct whole numbers from 0 to 255; <c>[0]</c> when absent.</summary>
    internal static bool TryReadAcceptExit(WorkflowNode node, out IReadOnlyList<int> codes)
    {
        codes = [0];
        if (!node.Params.TryGetValue("acceptExit", out var raw))
            return true;
        if (raw is not IEnumerable<object?> items)
            return false;
        var list = new List<int>();
        foreach (var item in items)
        {
            if (item is not long code || code is < 0 or > 255 || list.Contains((int)code))
                return false;
            list.Add((int)code);
        }
        if (list.Count is 0 or > MaxAcceptExit)
            return false;
        codes = list;
        return true;
    }

    /// <summary>
    /// The succeeded command nodes' findings for collate, each under group <c>command:&lt;nodeId&gt;</c>. A failed row, even one
    /// holding an earlier body, contributes nothing (D-6).
    /// </summary>
    internal static IEnumerable<(string Group, ReviewerOutput Output)> Evidence(ReviewWalk walk) =>
        walk.Workflow.Nodes.Where(node => node.Kind == ReviewNodeKind.Command)
            .Select(node => (node.Id, Row: walk.Latest(node.Id)))
            .Where(item => item.Row?.Status == ReviewNodeStatus.Succeeded)
            .Select(item => (Group: "command:" + item.Id, Output: ReviewWalk.Output<ReviewerOutput>(item.Row)))
            .Where(item => item.Output is { Findings.Count: > 0 })
            .Select(item => (item.Group, item.Output!));

    /// <summary>
    /// D-3: the command flag first (<c>command-nodes-disabled</c>, no checkout and no process), then the runner, which needs the
    /// script backend (<c>script-extensions-disabled</c>). <c>{headSha}</c> is the iteration's pinned head; <c>{checkout}</c> and
    /// <c>{scratch}</c> are left for the launcher. On <c>ok</c> stdout becomes a <see cref="ReviewerOutput"/>; any failure has a
    /// null output, so collate reads nothing from it, and the summary records status, isolation and exit code, never stdout.
    /// </summary>
    public static async Task<NodeResult> RunAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var settings = walk.Services?.GetService<IOptionsMonitor<ReviewCommandSettings>>()?.CurrentValue ?? new ReviewCommandSettings();
        if (!settings.CommandNodesEnabled)
            return NodeResult.Fail("Command did not run (command-nodes-disabled): Review:CommandNodesEnabled is off.");
        if (walk.Services!.GetService<IReviewCommandRunner>() is not { } runner)
            return NodeResult.Fail("Command did not run (script-extensions-disabled): Review:ScriptExtensionsEnabled is off.");

        // The graph validator already refused these; a node that reaches here malformed is still refused, not repaired.
        if (node.StringParam("executable") is not { } executable || !IsAbsolutePath(executable)
            || !TryReadArguments(node, out var arguments) || !TryReadTimeout(node, out var timeout)
            || !TryReadAcceptExit(node, out var acceptExit)
            || node.StringParam("output") is not { } output || !Outputs.Contains(output, StringComparer.Ordinal))
            return NodeResult.Fail("Command did not run (invalid-configuration): the node's parameters are not valid.");

        // R-16: the pinned iteration head, never the run's live head.
        if (walk.Iteration.HeadSha is not { Length: > 0 } head)
            return NodeResult.Fail("Command did not run (checkout-unavailable): the iteration has no pinned head.");
        var subject = walk.Run.Subject;
        var request = new ReviewCommandRequest(node.Id, subject.Host, subject.Repo,
            subject.Host == ReviewHost.Local ? walk.Binding.Target.LocalPath : null, subject.PrNumber, head, executable,
            arguments.Select(argument => argument.Replace("{headSha}", head, StringComparison.Ordinal)).ToList(), acceptExit, timeout);
        var result = await runner.RunAsync(request, ct);
        var audit = $"Command {node.Id}: {result.Status}"
            + (result.Isolation is { } isolation ? $", isolation {isolation}" : "")
            + (result.ExitCode is { } exit ? $", exit {exit}" : "");
        walk.Warnings.Add(audit);
        if (result.Status != "ok" || result.Stdout is null)
            return NodeResult.Fail($"Command failed ({result.Status}). {audit}.");

        var diff = await walk.DiffAsync(walk.WholeRange, ct);
        var parsed = output switch
        {
            "sarif" => FromSarif(result.Stdout, diff, walk.Policy.ForRepo(subject.Repo).Policy.Sarif ?? new ReviewSarifSettings()),
            "findings" => FromFindings(ReadFindings(result.Stdout), diff),
            _ => FromFindings(ReadLines(result.Stdout), diff),
        };
        if (parsed is not { } body)
            return NodeResult.Fail($"Command failed (invalid-output): stdout is not {output}. {audit}.");

        var summary = $"{body.Findings.Count} {output} findings on changed lines; {body.OffDiff} off the diff"
            + (body.OverCap > 0 ? $", {body.OverCap} over the cap of {body.Cap}" : "") + $". {audit}.";
        var checks = body.Findings.Select(finding => finding.Check).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(check => new AbfCheckStatus(check, "ran", null,
                body.Findings.Where(finding => finding.Check == check).Select(finding => finding.Id).ToList(), 0)).ToList();
        return NodeResult.Ok(null, summary, new ReviewerOutput(body.Findings, checks, summary, []));
    }

    private sealed record Parsed(IReadOnlyList<AbfFinding> Findings, int OffDiff, int OverCap, int Cap);

    /// <summary>D-6: SARIF goes through <see cref="ReviewSarif.ToFindings"/>: off-diff results dropped, at most <c>MaxFindings</c>.</summary>
    private static Parsed? FromSarif(string stdout, string? diff, ReviewSarifSettings sarif)
    {
        try
        {
            using (var document = JsonDocument.Parse(stdout))
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return null;
            }
            var (findings, offDiff, overCap) = ReviewSarif.ToFindings(ReviewSarif.Parse(stdout), diff, sarif);
            return new(findings, offDiff, overCap, sarif.MaxFindings);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>One findings object with the extension evidence rules (at most 32 findings).</summary>
    private static IReadOnlyList<ReviewExtensionFinding>? ReadFindings(string stdout)
    {
        try
        {
            var evidence = JsonSerializer.Deserialize<ReviewExtensionEvidence>(stdout, ReviewExtensionEvidenceRules.Json);
            return ReviewExtensionEvidenceRules.IsValid(evidence) ? evidence!.Findings ?? [] : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>One finding per non-empty line, at most 32; one bad line refuses the whole body (no partial ingest).</summary>
    private static IReadOnlyList<ReviewExtensionFinding>? ReadLines(string stdout)
    {
        var findings = new List<ReviewExtensionFinding>();
        foreach (var line in stdout.Split('\n').Select(line => line.TrimEnd('\r')).Where(line => line.Trim().Length > 0))
        {
            if (findings.Count == ReviewExtensionEvidenceRules.MaxFindings)
                return null;
            try
            {
                var finding = JsonSerializer.Deserialize<ReviewExtensionFinding>(line, ReviewExtensionEvidenceRules.Json);
                if (!ReviewExtensionEvidenceRules.IsValid(finding))
                    return null;
                findings.Add(finding!);
            }
            catch (JsonException)
            {
                return null;
            }
        }
        return findings;
    }

    /// <summary>Findings on right-side diff lines, anchored like SARIF findings; the others are counted off the diff.</summary>
    private static Parsed? FromFindings(IReadOnlyList<ReviewExtensionFinding>? findings, string? diff)
    {
        if (findings is null)
            return null;
        var right = ReviewProxyAnchor.RightSideLines(diff);
        var kept = new List<AbfFinding>();
        var offDiff = 0;
        foreach (var finding in findings)
        {
            if (!right.TryGetValue(finding.File, out var lines) || lines.FirstOrDefault(row => row.Line == finding.Line) is not { Text: not null } line)
            {
                offDiff++;
                continue;
            }
            var first = finding.Message.Split('\n')[0].Trim();
            var title = $"{finding.RuleId}: {first}";
            kept.Add(new AbfFinding($"C{kept.Count + 1}", finding.RuleId, finding.Severity, 1.0, finding.File, line.Text.Trim(), finding.Message,
                title.Length <= 200 ? title : title[..200], [], new AbfLineRange(finding.Line, finding.Line), null, 0));
        }
        return new(kept, offDiff, 0, ReviewExtensionEvidenceRules.MaxFindings);
    }
}
