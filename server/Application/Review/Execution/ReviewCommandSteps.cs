using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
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
    /// holding an earlier body, contributes nothing (D-6). S2: no command node runs yet, so there is nothing to collate.
    /// </summary>
    internal static IEnumerable<(string Group, ReviewerOutput Output)> Evidence(ReviewWalk walk) => [];

    /// <summary>
    /// D-3: the command flag first (<c>command-nodes-disabled</c>, no checkout and no process), then the script backend
    /// (<c>script-extensions-disabled</c>). S2 refuses every call: the runner is wired in S4.
    /// </summary>
    public static Task<NodeResult> RunAsync(ReviewWalk walk, WorkflowNode node, ReviewNodeExecution execution, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var settings = walk.Services?.GetService<IOptionsMonitor<ReviewCommandSettings>>()?.CurrentValue ?? new ReviewCommandSettings();
        return Task.FromResult(settings.CommandNodesEnabled
            ? NodeResult.Fail("Command did not run (script-extensions-disabled): Review:ScriptExtensionsEnabled is off.")
            : NodeResult.Fail("Command did not run (command-nodes-disabled): Review:CommandNodesEnabled is off."));
    }
}
