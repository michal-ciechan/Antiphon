using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// What a run download can carry (2026-12-17 operator request: download the inputs, logic and outputs of any agent, group
/// or decision step). A part of an execution belongs to one kind; <see cref="Of"/> names it.
/// </summary>
public static class ReviewDownloadParts
{
    /// <summary>Briefs and inputs, context packs, prompt and pack spans, model-call requests.</summary>
    public const string Inputs = "inputs";

    /// <summary>Answers, the structured output, the full summary, model-call responses and records.</summary>
    public const string Outputs = "outputs";

    /// <summary>Retained transcripts (normalised, native, ranges).</summary>
    public const string Transcripts = "transcripts";

    /// <summary>Each execution's OTLP trace, transcript text included; a whole-run download adds the run's trace.</summary>
    public const string Trace = "trace";

    /// <summary>The logic: the step's definition and routes, and each execution's decision, approval, prompt fields and timing.</summary>
    public const string Decisions = "decisions";

    /// <summary>Every kind, in the order the client lists them.</summary>
    public static readonly IReadOnlyList<string> All = [Inputs, Outputs, Transcripts, Trace, Decisions];

    /// <summary>The kind a stored part belongs to, or null for a part no download carries.</summary>
    public static string? Of(string part)
    {
        if (part is ReviewExecutionArtifactReadService.Input or ReviewArtifactParts.Pack or ReviewArtifactParts.PromptSpans
            or ReviewArtifactParts.PackSpans)
            return Inputs;
        if (part is ReviewExecutionArtifactReadService.Output or ReviewArtifactParts.OutputMetadata)
            return Outputs;
        if (ReviewArtifactParts.IsTranscript(part))
            return Transcripts;
        if (ReviewArtifactParts.TryParseCall(part, out _, out var piece))
            return piece == "request" ? Inputs : Outputs;
        return null;
    }
}

/// <summary>One part read for a download: its file stem, its stored name, its text, or why it was not kept.</summary>
public sealed record ReviewDownloadedPart(string Name, string Part, string? Text, string? Reason);

/// <summary>
/// Which executions a run download takes and what it carries. No execution, node, iteration or item is the whole run. An
/// execution is taken when <see cref="Executions"/> names it or <see cref="Nodes"/> names its step (the workflow node id);
/// <see cref="Iteration"/> and <see cref="Item"/> then narrow every pick.
/// </summary>
public sealed record ReviewDownloadSelection(IReadOnlyList<Guid> Executions, IReadOnlyList<string> Nodes, int? Iteration, string? Item,
    IReadOnlyList<string> Include)
{
    public bool WholeRun => Executions.Count == 0 && Nodes.Count == 0 && Iteration is null && Item is null;

    public bool Has(string kind) => Include.Contains(kind);

    /// <summary>
    /// The query of <c>GET /api/review-runs/{id}/artifacts.zip</c>: repeated <c>execution</c> and <c>node</c>, <c>iteration</c>,
    /// <c>item</c>, and <c>include</c>, a comma-separated list of <see cref="ReviewDownloadParts.All"/> (blank: all of them).
    /// </summary>
    public static ReviewDownloadSelection Parse(IReadOnlyList<Guid>? executions, IReadOnlyList<string>? nodes, int? iteration, string? item,
        string? include)
    {
        if (iteration is < 1)
            throw new ValidationException("iteration", "iteration must be 1 or more.");
        var kinds = string.IsNullOrWhiteSpace(include)
            ? ReviewDownloadParts.All
            : include.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToList();
        if (kinds.FirstOrDefault(kind => !ReviewDownloadParts.All.Contains(kind)) is { } unknown)
            throw new ValidationException("include", $"'{unknown}' is not one of {string.Join(", ", ReviewDownloadParts.All)}.");
        if (kinds.Count == 0)
            throw new ValidationException("include", "include names nothing to download.");
        return new(
            (executions ?? []).Distinct().ToList(),
            (nodes ?? []).Where(node => !string.IsNullOrWhiteSpace(node)).Select(node => node.Trim()).Distinct(StringComparer.Ordinal).ToList(),
            iteration,
            string.IsNullOrWhiteSpace(item) ? null : item.Trim(),
            ReviewDownloadParts.All.Where(kinds.Contains).ToList());
    }
}

/// <summary>A built download: the zip (a delete-on-close temporary file, at position 0) and its file name.</summary>
public sealed record ReviewDownload(Stream Content, string FileName);

/// <summary>
/// <c>GET /api/review-runs/{id}/artifacts.zip</c>: the run, or some of its executions, as one zip. The run and every part are
/// read through the viewer's scope and the artifact routes' rules (a denied run is the masked 404; a part the policy does not
/// keep is listed with its reason, never read around). Layout: <c>manifest.json</c> (the selection, and per execution its
/// folder, files and parts not kept), <c>run.trace.otlp.json</c> for a whole-run download with the trace, and one folder per
/// execution, <c>it{iteration}/{step}[/{item}]</c>, holding <c>execution.json</c> and <c>step.json</c> (decisions),
/// <c>output.json</c> and <c>summary.md</c> (outputs), the stored parts as <c>[{attempt}-]{part}.txt</c>, and
/// <c>trace.otlp.json</c> (trace).
/// </summary>
public sealed class ReviewRunDownloadService(IReviewStore store, ReviewReadScope reads, ReviewViewer viewer, TimeProvider time,
    ReviewExecutionArtifactReadService artifacts, ReviewExecutionTraceService executionTraces, ReviewTraceExportService runTraces,
    ReviewWorkflowService workflows)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public async Task<ReviewDownload> ExportAsync(Guid runId, ReviewDownloadSelection selection, CancellationToken ct)
    {
        var run = await store.FindRunAsync(reads.ScopeFor(viewer), runId, ReviewRunGraph.Detail, tracked: false, ct)
            ?? throw reads.RunNotFound(runId);
        if (selection.Executions.FirstOrDefault(id => run.Nodes.All(node => node.Id != id)) is var missing && missing != Guid.Empty)
            throw reads.NotFound("Review execution", missing);
        var nodes = Select(run, selection);
        if (!selection.WholeRun && nodes.Count == 0)
            throw new NotFoundException("Review execution", run.Id, "No execution of this run matches the download.");

        var graph = selection.Has(ReviewDownloadParts.Decisions)
            ? ReviewWorkflowService.ToDto(await workflows.LoadPinnedAsync(store, run.WorkflowRevisionId, ct), run.WorkflowRevisionId)
            : null;

        var path = Path.Combine(Path.GetTempPath(), $"review-download-{Guid.NewGuid():N}.zip");
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            var manifest = new JsonArray();
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
            {
                if (selection.WholeRun && selection.Has(ReviewDownloadParts.Trace))
                {
                    var trace = await runTraces.ExportAsync(run.Id, ReviewTraceExportService.Otlp, sessions: true, content: true, ct);
                    await WriteAsync(zip, "run.trace.otlp.json", trace.Content, ct);
                }

                var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var node in nodes)
                {
                    ct.ThrowIfCancellationRequested();
                    var folder = Folder(node, folders);
                    var files = new JsonArray();
                    var notKept = new JsonArray();

                    async Task Add(string name, string text)
                    {
                        await WriteAsync(zip, $"{folder}/{name}", text, ct);
                        files.Add(name);
                    }

                    if (graph is not null)
                    {
                        await Add("execution.json", JsonSerializer.Serialize(ReviewService.ToDto(node), Json));
                        await Add("step.json", JsonSerializer.Serialize(Step(graph, node.NodeId), Json));
                    }
                    if (selection.Has(ReviewDownloadParts.Outputs))
                    {
                        var output = ReviewExecutionArtifactReadService.StoredOutput(Ref(run, node), int.MaxValue);
                        if (output.Output is { } json)
                            await Add("output.json", JsonSerializer.Serialize(json, Json));
                        else if (output.Text is { } text)
                            await Add("output.txt", text);
                        if (!string.IsNullOrEmpty(node.Summary))
                            await Add("summary.md", node.Summary);
                    }
                    var parts = selection.Has(ReviewDownloadParts.Inputs) || selection.Has(ReviewDownloadParts.Outputs)
                        || selection.Has(ReviewDownloadParts.Transcripts)
                            ? await artifacts.ReadPartsAsync(Ref(run, node), part => ReviewDownloadParts.Of(part) is { } kind && selection.Has(kind), ct)
                            : [];
                    foreach (var part in parts)
                    {
                        if (part.Text is { } text)
                            await Add(part.Name + ".txt", text);
                        else
                            notKept.Add(new JsonObject { ["part"] = part.Name, ["reason"] = part.Reason });
                    }
                    if (selection.Has(ReviewDownloadParts.Trace))
                    {
                        var trace = await executionTraces.ExportAsync(run, node, ReviewTraceExportService.Otlp, attempt: null, part: null,
                            content: true, ct);
                        await Add("trace.otlp.json", trace.Content);
                    }

                    manifest.Add(new JsonObject
                    {
                        ["id"] = node.Id,
                        ["step"] = node.NodeId,
                        ["kind"] = node.Kind.ToString(),
                        ["iteration"] = node.Iteration,
                        ["item"] = node.ItemKey,
                        ["status"] = (node.IsSuperseded ? "Superseded" : node.Status.ToString()),
                        ["folder"] = folder,
                        ["files"] = files,
                        ["notRetained"] = notKept,
                    });
                }

                var document = new JsonObject
                {
                    ["runId"] = run.Id,
                    ["repo"] = run.Subject.Repo,
                    ["prNumber"] = run.Subject.PrNumber,
                    ["title"] = run.Subject.Title,
                    ["workflowRevisionId"] = run.WorkflowRevisionId,
                    ["exportedAt"] = time.GetUtcNow().UtcDateTime,
                    ["selection"] = new JsonObject
                    {
                        ["wholeRun"] = selection.WholeRun,
                        ["executions"] = new JsonArray(selection.Executions.Select(id => (JsonNode)JsonValue.Create(id)).ToArray()),
                        ["nodes"] = new JsonArray(selection.Nodes.Select(node => (JsonNode)JsonValue.Create(node)!).ToArray()),
                        ["iteration"] = selection.Iteration,
                        ["item"] = selection.Item,
                    },
                    ["include"] = new JsonArray(selection.Include.Select(kind => (JsonNode)JsonValue.Create(kind)!).ToArray()),
                    ["executions"] = manifest,
                };
                await WriteAsync(zip, "manifest.json", document.ToJsonString(Json), ct);
            }
            file.Position = 0;
            return new ReviewDownload(file, FileName(run, selection, nodes));
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    internal static IReadOnlyList<ReviewNodeExecution> Select(ReviewRun run, ReviewDownloadSelection selection) =>
        run.Nodes
            .Where(node => selection.Executions.Count == 0 && selection.Nodes.Count == 0
                || selection.Executions.Contains(node.Id) || selection.Nodes.Contains(node.NodeId))
            .Where(node => selection.Iteration is null || node.Iteration == selection.Iteration)
            .Where(node => selection.Item is null || node.ItemKey == selection.Item)
            .OrderBy(node => node.Iteration).ThenBy(node => node.Sequence).ThenBy(node => node.ItemKey, StringComparer.Ordinal)
            .ToList();

    /// <summary><c>it{iteration}/{step}[/{item}]</c>, made safe for a zip path; a second execution there gets <c>~{id}</c>.</summary>
    internal static string Folder(ReviewNodeExecution node, ISet<string> used)
    {
        var folder = $"it{node.Iteration}/{Safe(node.NodeId)}" + (node.ItemKey is { } item ? "/" + Safe(item) : "");
        if (used.Add(folder))
            return folder;
        var unique = folder + "~" + node.Id.ToString("N")[..8];
        used.Add(unique);
        return unique;
    }

    /// <summary>
    /// <c>review-{run}-artifacts.zip</c> for the whole run; otherwise what was picked: one execution
    /// (<c>{step}[-{item}]-it{n}</c>), one step (<c>{step}[-{item}][-it{n}]</c>), or a count.
    /// </summary>
    internal static string FileName(ReviewRun run, ReviewDownloadSelection selection, IReadOnlyList<ReviewNodeExecution> nodes)
    {
        if (selection.WholeRun)
            return $"review-{run.Id:N}-artifacts.zip";
        string label;
        if (nodes.Count == 1)
            label = $"{nodes[0].NodeId}{(nodes[0].ItemKey is { } item ? "-" + item : "")}-it{nodes[0].Iteration}";
        else if (selection.Executions.Count == 0 && selection.Nodes.Count == 1)
            label = selection.Nodes[0] + (selection.Item is { } item ? "-" + item : "") + (selection.Iteration is { } n ? $"-it{n}" : "");
        else if (selection.Executions.Count == 0 && selection.Nodes.Count == 0)
            label = (selection.Item ?? "") + (selection.Iteration is { } n ? $"{(selection.Item is null ? "" : "-")}it{n}" : "");
        else
            label = $"{nodes.Count}-executions";
        return $"review-{run.Id.ToString("N")[..8]}-{Safe(label)}.zip";
    }

    /// <summary>
    /// The step's definition, section and routes in the pinned workflow. A fan-out's child (the reviewer) has no routes of its
    /// own, so the fan-out that runs it comes too, with its routes.
    /// </summary>
    private static object Step(WorkflowGraphDto graph, string nodeId)
    {
        var parent = graph.Nodes.FirstOrDefault(node => node.Kind == ReviewNodeKind.FanOut
            && node.Params?.GetValueOrDefault("node") is string child && child == nodeId);
        return new
        {
            Step = graph.Nodes.FirstOrDefault(node => node.Id == nodeId),
            Section = graph.Sections.FirstOrDefault(section => section.NodeIds.Contains(nodeId))?.Title,
            Incoming = graph.Edges.Where(edge => edge.To == nodeId).ToList(),
            Outgoing = graph.Edges.Where(edge => edge.From == nodeId).ToList(),
            FanOut = parent is null ? null : new
            {
                Step = parent,
                Incoming = graph.Edges.Where(edge => edge.To == parent.Id).ToList(),
                Outgoing = graph.Edges.Where(edge => edge.From == parent.Id).ToList(),
            },
            Workflow = new { graph.Name, graph.RevisionId, graph.Hash },
        };
    }

    private static ReviewExecutionRef Ref(ReviewRun run, ReviewNodeExecution node) =>
        new(node.Id, run.Id, node.Iteration, node.Kind, node.ItemKey, node.Transport, node.OutputJson, ReviewArtifactLocation.For(run, node));

    private static string Safe(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
            builder.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '-');
        var safe = builder.ToString().Trim('.', '-');
        return safe.Length == 0 ? "step" : safe;
    }

    private static async Task WriteAsync(ZipArchive zip, string name, string text, CancellationToken ct)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
        await using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        await writer.WriteAsync(text.AsMemory(), ct);
    }
}
