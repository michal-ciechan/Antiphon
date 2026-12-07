using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>One raw part of an execution: <c>pack</c>, or a reviewer attempt's <c>input</c> (brief) or <c>output</c> (answer).</summary>
public sealed record ReviewExecutionArtifactDto(string Part, int? Attempt, Guid? TaskId, bool Available, string? Reason);

public sealed record RetainedReviewTranscriptDto(string Part, int Attempt, Guid? TaskId, string? Status,
    DateTimeOffset? CapturedAt, string? NativeConversationId, bool Truncated);

public sealed record RetainedReviewTranscriptEventsDto(IReadOnlyList<string> Events, int? NextOffset);

public sealed record ReviewExecutionArtifactsDto(Guid ExecutionId, ReviewNodeKind Kind, IReadOnlyList<ReviewExecutionArtifactDto> Items);

/// <summary>
/// GitHub #167: one execution's stored structured output (collate's candidates and drops, the verifier's kept and dropped
/// lists, publish's placement lists, ...), redacted. <see cref="Output"/> is the JSON when it fits in <see cref="MaxBytes"/>;
/// otherwise <see cref="Output"/> is null, <see cref="Truncated"/> is true and <see cref="Text"/> holds the first
/// <see cref="MaxBytes"/> UTF-8 bytes of the redacted JSON. <see cref="Bytes"/> is the redacted JSON's whole size.
/// </summary>
public sealed record ReviewExecutionOutputDto(Guid ExecutionId, ReviewNodeKind Kind, int Iteration, string? ItemKey,
    JsonElement? Output, string? Text, bool Truncated, int Bytes, int MaxBytes);

/// <summary>GitHub #147: one retained transcript artifact of an attempt (<c>transcript</c>, <c>transcript-native</c> or a range).</summary>
public sealed record ReviewRetainedTranscript(string Part, string Text);

/// <summary>
/// GitHub #147: what one attempt of an execution kept, read through the same rules as the artifact routes: its input
/// (only when asked for), its output or output metadata, and its transcripts.
/// </summary>
public sealed record ReviewRetainedAttempt(int Attempt, string? Input, string? Output, IReadOnlyList<ReviewRetainedTranscript> Transcripts);

/// <summary>
/// GitHub #171: one model call's record and the paged artifact routes of its request and response (null when not kept).
/// GitHub #199: <see cref="TranscriptUrl"/> is the web page that shows the call's attempt as a transcript, full width.
/// </summary>
public sealed record ReviewModelCallDto(Decisions.ReviewModelCallRecord Record, string? RequestUrl, string? ResponseUrl, string TranscriptUrl);

/// <summary>GitHub #171: an execution's model-call records, oldest first.</summary>
public sealed record ReviewModelCallsDto(Guid ExecutionId, IReadOnlyList<ReviewModelCallDto> Calls);

/// <summary>
/// Lists and pages stored one-shot artifacts or delegated reviewer task text by scoped execution id.
/// </summary>
public sealed class ReviewExecutionArtifactReadService(IReviewStore store, ReviewReadScope reads, ReviewViewer viewer,
    IReviewArtifactStore artifacts, IOptions<ReviewArtifactSettings>? settings = null)
{
    public const string Pack = "pack";
    public const string Input = "input";
    public const string Output = "output";
    public const string Expired = "expired";
    public const string Pending = "pending";

    private bool Exclude => settings?.Value.ExcludePullRequestText == true;

    private static readonly DiagnosticsRedactor Redactor = new(includePaths: true);

    public async Task<ReviewExecutionArtifactsDto> ListAsync(Guid runId, Guid executionId, CancellationToken ct) =>
        await ListAsync(await FindAsync(runId, executionId, ct), ct);

    private async Task<ReviewExecutionArtifactsDto> ListAsync(ReviewExecutionRef execution, CancellationToken ct)
    {
        var (executionId, runId) = (execution.Id, execution.RunId);
        if (artifacts.Enabled)
        {
            var location = execution.Location;
            var parts = await artifacts.ListAsync(location, ct);
            var inputs = parts.Where(part => part.Part == Input).Select(part => part.Attempt).ToHashSet();
            var outputs = parts.Where(part => part.Part == ReviewArtifactParts.OutputMetadata || !Exclude && part.Part == Output)
                .Select(part => part.Attempt).ToHashSet();
            var extra = parts.Where(part => part.Part is ReviewArtifactParts.PromptSpans or ReviewArtifactParts.PackSpans
                or ReviewArtifactParts.Pack || !Exclude && ReviewArtifactParts.IsTranscript(part.Part) || ReviewArtifactParts.IsCall(part.Part));
            if (Exclude)
            {
                foreach (var attempt in inputs.ToArray())
                    if (await ReadStoredAsync(location, attempt, Input, ct) is null)
                        inputs.Remove(attempt);
            }

            var retained = inputs.Union(outputs).Order().SelectMany(attempt => new ReviewExecutionArtifactDto[]
            {
                new(Input, attempt, null, inputs.Contains(attempt), inputs.Contains(attempt) ? null : Expired),
                new(Output, attempt, null, outputs.Contains(attempt), outputs.Contains(attempt) ? null : Pending),
            }).ToList();
            foreach (var part in extra.OrderBy(part => part.Attempt))
            {
                if (!Exclude || await ReadStoredAsync(location, part.Attempt, part.Part, ct) is not null)
                    retained.Add(new(part.Part, part.Attempt, null, true, null));
            }
            if (retained.Count > 0)
                return new(executionId, execution.Kind, retained);
        }
        if (Exclude)
            return new(executionId, execution.Kind, []);
        if (NoRawReason(execution) is { } none)
            return new(executionId, execution.Kind, [new(Input, null, null, false, none), new(Output, null, null, false, none)]);

        var hasPack = await store.ContextPackExistsAsync(runId, execution.Iteration, execution.ItemKey!, ct);
        var items = new List<ReviewExecutionArtifactDto>
        {
            new(Pack, null, null, hasPack, hasPack ? null : "No context pack was stored for this reviewer."),
        };
        var ids = Attempts(execution).Select(attempt => (Attempt: attempt, TaskId: TaskId(execution, attempt))).ToList();
        var taskIds = ids.Select(id => id.TaskId).ToList();
        var answered = await store.ReviewerTaskAnswersAsync(execution.RunId, execution.Id, taskIds, ct);
        foreach (var (attempt, taskId) in ids)
        {
            var kept = answered.TryGetValue(taskId, out var hasAnswer);
            items.Add(new(Input, attempt, taskId, kept, kept ? null : Expired));
            items.Add(new(Output, attempt, taskId, kept && hasAnswer, !kept ? Expired : hasAnswer ? null : Pending));
        }
        return new(executionId, execution.Kind, items);
    }

    public async Task<IReadOnlyList<RetainedReviewTranscriptDto>> ListTranscriptsAsync(
        Guid runId, Guid executionId, Guid? taskId, CancellationToken ct)
    {
        var execution = await FindAsync(runId, executionId, ct);
        if (Exclude || !artifacts.Enabled) return [];
        var parts = await artifacts.ListAsync(execution.Location, ct);
        var result = new List<RetainedReviewTranscriptDto>();
        foreach (var part in parts.Where(part => ReviewArtifactParts.IsTranscript(part.Part)).OrderBy(part => part.Attempt))
        {
            var text = await artifacts.ReadAsync(execution.Location, part.Attempt, part.Part, ct);
            if (text is null) continue;
            var header = RetainedTranscriptHeader.Parse(text);
            if (taskId is not null && taskId != header?.TaskId) continue;
            result.Add(new(part.Part, part.Attempt, header?.TaskId, header?.Status, header?.CapturedAt,
                header?.NativeConversationId, header?.Truncated == true));
        }
        return result.OrderBy(item => item.Attempt).ThenBy(item => item.CapturedAt).ToArray();
    }

    public async Task<RetainedReviewTranscriptEventsDto> ReadTranscriptEventsAsync(Guid runId, Guid executionId,
        string part, int attempt, Guid? taskId, int offset, CancellationToken ct)
    {
        var execution = await FindAsync(runId, executionId, ct);
        if (!ReviewArtifactParts.IsTranscript(part) || attempt < 1 || offset < 0 || Exclude || !artifacts.Enabled)
            throw reads.NotFound("Review transcript", executionId.ToString());
        var text = await artifacts.ReadAsync(execution.Location, attempt, part, ct);
        if (text is null || taskId is not null && RetainedTranscriptHeader.Parse(text)?.TaskId != taskId)
            throw reads.NotFound("Review transcript", executionId.ToString());

        using var reader = new StringReader(text);
        for (var index = 0; index < offset && reader.ReadLine() is not null; index++) { }
        var events = new List<string>();
        var bytes = 0;
        while (events.Count < 50 && bytes < 64 * 1024 && reader.ReadLine() is { } line)
        {
            // Oversized events remain available through the raw, byte-paged artifact endpoint.
            if (Encoding.UTF8.GetByteCount(line) > 16 * 1024)
                line = """{"type":"antiphon_large_event","description":"Open the raw artifact to read this event."}""";
            events.Add(line);
            bytes += Encoding.UTF8.GetByteCount(line);
        }
        return new(events, reader.Peek() < 0 ? null : offset + events.Count);
    }

    /// <summary>GitHub #147: at most this many attempts (the latest) are read for one execution trace.</summary>
    public const int MaxTraceAttempts = 20;

    /// <summary>
    /// GitHub #147: every retained attempt of an execution the caller has already read through its scope, with the same
    /// exclusion and fallback rules as the artifact and transcript routes (no transcripts while pull request text is
    /// excluded; a delegated reviewer's brief and answer from its task when the store keeps none). The input is read only
    /// when <paramref name="includeInput"/>.
    /// </summary>
    internal async Task<IReadOnlyList<ReviewRetainedAttempt>> ReadAttemptsAsync(ReviewExecutionRef execution, bool includeInput,
        CancellationToken ct)
    {
        var listing = await ListAsync(execution, ct);
        var numbers = new SortedSet<int>(listing.Items
            .Where(item => item.Available && item.Attempt is > 0 && item.Part is Input or Output)
            .Select(item => item.Attempt!.Value));
        var transcripts = new Dictionary<int, List<ReviewRetainedTranscript>>();
        if (!Exclude && artifacts.Enabled)
        {
            var parts = (await artifacts.ListAsync(execution.Location, ct))
                .Where(part => part.Attempt > 0 && ReviewArtifactParts.IsTranscript(part.Part))
                .OrderBy(part => part.Attempt).ThenBy(part => part.Part, StringComparer.Ordinal);
            foreach (var part in parts)
            {
                if (await artifacts.ReadAsync(execution.Location, part.Attempt, part.Part, ct) is not { } text)
                    continue;
                if (!transcripts.TryGetValue(part.Attempt, out var list))
                    transcripts[part.Attempt] = list = [];
                list.Add(new ReviewRetainedTranscript(part.Part, text));
                numbers.Add(part.Attempt);
            }
        }

        var attempts = new List<ReviewRetainedAttempt>();
        foreach (var number in numbers.TakeLast(MaxTraceAttempts))
        {
            bool Has(string part) => listing.Items.Any(item => item.Part == part && item.Attempt == number && item.Available);
            var output = Has(Output) ? await ReadTextAsync(execution, Output, number, ct) : null;
            var input = includeInput && Has(Input) ? await ReadTextAsync(execution, Input, number, ct) : null;
            attempts.Add(new ReviewRetainedAttempt(number, input, output,
                transcripts.TryGetValue(number, out var kept) ? kept : []));
        }
        return attempts;
    }

    /// <summary>GitHub #171: at most this many call records are listed for one execution.</summary>
    public const int MaxListedCalls = 500;

    /// <summary>
    /// GitHub #171: an execution's model-call records (one per call: ids, chain and entry, usage split, cost and basis, provider
    /// call id, outcome, HTTP status and error class), oldest first, each with the routes of its request and response parts.
    /// </summary>
    public async Task<ReviewModelCallsDto> ListCallsAsync(Guid runId, Guid executionId, CancellationToken ct)
    {
        var execution = await FindAsync(runId, executionId, ct);
        var calls = new List<ReviewModelCallDto>();
        if (artifacts.Enabled)
        {
            var records = (await artifacts.ListAsync(execution.Location, ct))
                .Where(part => ReviewArtifactParts.TryParseCall(part.Part, out _, out var piece) && piece == "record")
                .OrderBy(part => part.Attempt).Take(MaxListedCalls);
            foreach (var part in records)
            {
                if (ReviewModelCallRecord.Parse(await ReadStoredAsync(execution.Location, part.Attempt, part.Part, ct)) is { } record)
                    calls.Add(CallDto(execution, record));
            }
        }
        return new(executionId, calls.OrderBy(call => call.Record.StartedAt).ThenBy(call => call.Record.CallSequence).ToList());
    }

    /// <summary>GitHub #171: one model call's record by its call id (the span's <c>antiphon.call.id</c>); 404 when none is kept.</summary>
    public async Task<ReviewModelCallDto> ReadCallAsync(Guid runId, Guid executionId, Guid callId, CancellationToken ct)
    {
        var execution = await FindAsync(runId, executionId, ct);
        var name = ReviewArtifactParts.CallRecord(callId);
        if (artifacts.Enabled
            && (await artifacts.ListAsync(execution.Location, ct)).Where(part => part.Part == name).Select(part => part.Attempt)
                .DefaultIfEmpty().Max() is > 0 and var attempt
            && ReviewModelCallRecord.Parse(await ReadStoredAsync(execution.Location, attempt, name, ct)) is { } record)
            return CallDto(execution, record);
        throw reads.NotFound("Review model call", callId.ToString());
    }

    private static ReviewModelCallDto CallDto(ReviewExecutionRef execution, ReviewModelCallRecord record)
    {
        string? Url(string? part) => part is null ? null : ReviewTraceMapper.ArtifactUrl(execution.RunId, execution.Id, part, record.Attempt);
        return new(record, Url(record.RequestPart), Url(record.ResponsePart),
            ReviewTraceMapper.TranscriptPageUrl(execution.RunId, execution.Id, record.Attempt));
    }

    /// <summary>
    /// GitHub #171: one model call's stored request and response for its trace span: the call's own record parts, else (a call
    /// kept before records existed) its attempt's <c>input</c> and <c>output</c>; with the artifact routes' exclusion rules.
    /// </summary>
    internal async Task<(string? Request, string? Response)> ReadCallContentAsync(ReviewExecutionRef execution, int attempt, Guid? callId,
        CancellationToken ct)
    {
        if (!artifacts.Enabled || attempt < 1)
            return (null, null);
        var location = execution.Location;
        if (callId is { } id)
        {
            var request = await ReadStoredAsync(location, attempt, ReviewArtifactParts.CallRequest(id), ct);
            var response = await ReadStoredAsync(location, attempt, ReviewArtifactParts.CallResponse(id), ct);
            if (request is not null || response is not null)
                return (request, response);
        }
        return (await ReadStoredAsync(location, attempt, Input, ct), await ReadStoredAsync(location, attempt, Output, ct));
    }

    /// <summary>GitHub #167: the largest structured output the output route returns whole.</summary>
    public const int MaxOutputBytes = 256 * 1024;

    /// <summary>
    /// GitHub #167: an execution's stored output, read through the viewer's scope like the other execution routes, redacted
    /// as the retained transcripts are (secret-named keys masked, secrets and paths in every string redacted) and bounded.
    /// </summary>
    public async Task<ReviewExecutionOutputDto> ReadOutputAsync(Guid runId, Guid executionId, CancellationToken ct) =>
        StoredOutput(await FindAsync(runId, executionId, ct), MaxOutputBytes);

    internal static ReviewExecutionOutputDto StoredOutput(ReviewExecutionRef execution, int maxBytes)
    {
        ReviewExecutionOutputDto Make(JsonElement? output, string? text, bool truncated, int bytes) =>
            new(execution.Id, execution.Kind, execution.Iteration, execution.ItemKey, output, text, truncated, bytes, maxBytes);

        if (string.IsNullOrEmpty(execution.OutputJson))
            return Make(null, null, false, 0);
        string redacted;
        var json = true;
        try
        {
            redacted = JsonNode.Parse(execution.OutputJson) is { } node ? ReviewCliTranscript.Redact(node).ToJsonString() : "null";
        }
        catch (JsonException)
        {
            redacted = Redactor.Redact(execution.OutputJson);
            json = false;
        }

        var bytes = Encoding.UTF8.GetByteCount(redacted);
        if (json && bytes <= maxBytes)
        {
            using var document = JsonDocument.Parse(redacted);
            return Make(document.RootElement.Clone(), null, false, bytes);
        }

        return bytes <= maxBytes ? Make(null, redacted, false, bytes) : Make(null, Cut(redacted, maxBytes), true, bytes);
    }

    /// <summary>The longest prefix of <paramref name="text"/> within <paramref name="maxBytes"/> UTF-8 bytes, cut between scalars.</summary>
    private static string Cut(string text, int maxBytes)
    {
        var used = 0;
        var end = 0;
        while (end < text.Length)
        {
            Rune.DecodeFromUtf16(text.AsSpan(end), out var rune, out var consumed);
            if (used + rune.Utf8SequenceLength > maxBytes)
                break;
            used += rune.Utf8SequenceLength;
            end += consumed;
        }

        return text[..end];
    }

    internal async Task<string?> ReadTemplateRenderAsync(Guid runId, Guid executionId, CancellationToken ct)
    {
        var execution = await FindAsync(runId, executionId, ct);
        return !Exclude && artifacts.Enabled
            ? await artifacts.ReadAsync(execution.Location, 1, ReviewArtifactParts.TemplateRender, ct)
            : null;
    }

    public async Task<ReviewExecutionSummaryPageDto> ReadPageAsync(Guid runId, Guid executionId, string part, int? attempt,
        int offset, int? limit, CancellationToken ct)
    {
        var pageBytes = ReviewExecutionSummaryReadService.PageBytes(offset, limit);
        var execution = await FindAsync(runId, executionId, ct);
        var text = await ReadTextAsync(execution, part, attempt, ct);
        return Page(text ?? throw reads.NotFound("Review execution artifact", $"{executionId}/{part}"), offset, pageBytes);
    }

    public async Task<Stream> ExportAsync(Guid runId, CancellationToken ct)
    {
        var run = await store.FindRunAsync(reads.ScopeFor(viewer), runId, ReviewRunGraph.Walk, tracked: false, ct)
            ?? throw reads.RunNotFound(runId);
        var path = Path.Combine(Path.GetTempPath(), $"review-artifacts-{Guid.NewGuid():N}.zip");
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var node in run.Nodes.OrderBy(node => node.Sequence))
                {
                    ct.ThrowIfCancellationRequested();
                    var execution = new ReviewExecutionRef(node.Id, runId, node.Iteration, node.Kind, node.ItemKey,
                        node.Transport, node.OutputJson, ReviewArtifactLocation.For(run, node));
                    var listing = await ListAsync(execution, ct);
                    foreach (var item in listing.Items.Where(item => item.Available))
                    {
                        var text = await ReadTextAsync(execution, item.Part, item.Attempt, ct);
                        if (text is null)
                            continue;
                        var name = item.Attempt is { } attempt ? $"{attempt}-{item.Part}" : item.Part;
                        var entry = zip.CreateEntry($"{node.Iteration}/{node.Id:N}/{name}.txt", CompressionLevel.Fastest);
                        if (item.Part == Pack)
                            text = Redactor.Redact(text);
                        await using var writer = new StreamWriter(entry.Open());
                        await writer.WriteAsync(text.AsMemory(), ct);
                    }
                }
            }
            file.Position = 0;
            return file;
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    private async Task<string?> ReadTextAsync(ReviewExecutionRef execution, string part, int? attempt, CancellationToken ct)
    {
        string? text = null;
        if (artifacts.Enabled && (part is Input or Output or Pack or ReviewArtifactParts.PromptSpans
            or ReviewArtifactParts.PackSpans || ReviewArtifactParts.IsTranscript(part) || ReviewArtifactParts.IsCall(part)))
        {
            var location = execution.Location;
            var selected = attempt ?? (await artifacts.ListAsync(location, ct))
                .Where(entry => entry.Part == part || part == Output && entry.Part == ReviewArtifactParts.OutputMetadata)
                .Select(entry => entry.Attempt).DefaultIfEmpty().Max();
            if (selected > 0)
                text = await ReadStoredAsync(location, selected, part, ct);
        }
        if (text is null && !Exclude && NoRawReason(execution) is null)
            text = await ReadAsync(execution, part, attempt, ct);
        return text;
    }

    private async Task<string?> ReadStoredAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct)
    {
        // GitHub #171: while pull request text is excluded only a call's record is kept (and read); never its request or response.
        if (ReviewArtifactParts.TryParseCall(part, out _, out var piece))
            return Exclude && piece != "record" ? null : await artifacts.ReadAsync(location, attempt, part, ct);

        if (part == Output)
        {
            var metadata = await artifacts.ReadAsync(location, attempt, ReviewArtifactParts.OutputMetadata, ct);
            if (metadata is not null || Exclude)
                return metadata;
        }

        if (!Exclude)
            return await artifacts.ReadAsync(location, attempt, part, ct);

        var pair = part switch
        {
            Input or ReviewArtifactParts.PromptSpans => (Input, ReviewArtifactParts.PromptSpans),
            Pack or ReviewArtifactParts.PackSpans => (Pack, ReviewArtifactParts.PackSpans),
            _ => default,
        };
        if (pair.Item1 is null) return null;
        var input = await artifacts.ReadAsync(location, attempt, pair.Item1, ct);
        var map = await artifacts.ReadAsync(location, attempt, pair.Item2, ct);
        return ReviewPromptArtifacts.IsExcluded(map, input) ? part == pair.Item1 ? input : map : null;
    }

    private async Task<string?> ReadAsync(ReviewExecutionRef execution, string part, int? attempt, CancellationToken ct)
    {
        if (part == Pack)
            return attempt is null ? await reads.GetContextPackAsync(viewer, execution.RunId, execution.Iteration, execution.ItemKey!, null, ct) : null;
        if (part is not (Input or Output))
            return null;

        var attempts = Attempts(execution);
        var selected = attempt ?? attempts[^1];
        if (!attempts.Contains(selected))
            return null;
        var taskId = TaskId(execution, selected);
        var task = await store.ReviewerTaskAsync(execution.RunId, execution.Id, taskId, ct);
        if (task is null)
            return null;
        var text = part == Input
            ? task.Goal
            : new ReviewTaskState(task.Id, task.Status, task.Result, task.ResultFilePath, FailureReason: null, Kind: default, Level: default,
                Model: null, InputTokens: 0, OutputTokens: 0, CostUsd: 0, CreatedAt: default, CompletedAt: null).ReportText();
        return text is null ? null : Redactor.Redact(text);
    }

    /// <summary>Pages in-memory text exactly as the summary read pages a stored summary.</summary>
    internal static ReviewExecutionSummaryPageDto Page(string text, int offset, int pageBytes)
    {
        // The summary read's window starts one Unicode scalar before a nonzero offset.
        var start = 0;
        for (var skipped = 0; skipped < offset - 1 && start < text.Length; skipped++)
            start += Rune.GetRuneAt(text, start).Utf16SequenceLength;
        return ReviewExecutionSummaryReadService.PageWindow(text[start..], offset, pageBytes);
    }

    private async Task<ReviewExecutionRef> FindAsync(Guid runId, Guid executionId, CancellationToken ct)
    {
        return await store.FindExecutionAsync(reads.ScopeFor(viewer), runId, executionId, ct)
            ?? throw reads.NotFound("Review execution", executionId);
    }

    private static string? NoRawReason(ReviewExecutionRef execution) => execution switch
    {
        { Kind: ReviewNodeKind.Agent, Transport: ReviewTransport.OneShot } =>
            "No one-shot CLI artifacts are available for this execution.",
        { Kind: ReviewNodeKind.Agent, ItemKey: not null } => null,
        { Kind: ReviewNodeKind.Decision or ReviewNodeKind.Completion or ReviewNodeKind.Prompt } =>
            "No model call artifacts are available for this execution.",
        _ => $"A {execution.Kind} step keeps no raw input or output.",
    };

    private static IReadOnlyList<int> Attempts(ReviewExecutionRef execution)
    {
        var last = execution.OutputJson is null ? 1 : JsonSerializer.Deserialize<ReviewerOutput>(execution.OutputJson, ReviewWalk.Json)?.Attempts ?? 1;
        return Enumerable.Range(1, Math.Clamp(last, 1, ReviewReviewSteps.MaxReviewerAttempts)).ToList();
    }

    private static Guid TaskId(ReviewExecutionRef execution, int attempt) =>
        ReviewPackTaskIdentity.ForAttempt(execution.RunId, execution.Iteration, execution.ItemKey!, execution.Id, attempt);
}
