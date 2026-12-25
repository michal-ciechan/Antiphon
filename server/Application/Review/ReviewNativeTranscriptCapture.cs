using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Review;

internal sealed record RetainedTranscriptHeader(
    string? Status, DateTimeOffset? CapturedAt, long? ByteOffset, Guid? TaskId, Guid? RunnerSessionId,
    string? NativeConversationId, bool Truncated)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static RetainedTranscriptHeader? Parse(string? text)
    {
        if (text is null) return null;
        var end = text.IndexOf('\n');
        if (end < 0) return null;
        try { return JsonSerializer.Deserialize<RetainedTranscriptHeader>(text.AsSpan(0, end), Json); }
        catch (JsonException) { return null; }
    }
}

/// <summary>Builds a redacted snapshot from runner-checked pages, keeping a bounded opening and tail.</summary>
internal sealed class ReviewNativeTranscriptCapture(IReviewArtifactStore artifacts, IRunnerTaskTranscriptReader runner, TimeProvider time)
{
    internal async Task<bool> SaveAsync(ReviewArtifactLocation location, int attempt, Guid sessionId,
        RunnerTaskConversation range, bool taskFinished, CancellationToken ct)
    {
        if (range.RangeId is not { } id || range.StartOffset is not { } start) return false;
        var part = ReviewArtifactParts.TranscriptRange(id);
        var existing = RetainedTranscriptHeader.Parse(await artifacts.ReadAsync(location, attempt, part, ct));
        if (existing?.Status == "final") return false;

        var request = new RunnerTranscriptRangeRequest(range.TaskId, range.Attempt, id, start, Seal: taskFinished);
        var first = await runner.ReadTaskTranscriptRangeAsync(sessionId, request, ct);
        if (first is null) return false;
        var final = first.Final || taskFinished;
        var end = first.EndOffset;
        if (existing?.ByteOffset == end && !final) return false;

        var capture = new ReviewCliTranscript(artifacts, location, attempt, time, part, range.TaskId, sessionId,
            Guid.TryParse(range.NativeConversationId, out var nativeId) ? nativeId.ToString("D") : null, publishFirst: false);
        var budget = Math.Max(64 * 1024L, artifacts.MaxBytes);
        if (await ReadWindowAsync(first, start, Math.Min(end, start + budget), skipFirstLine: false) is not { } readEnd)
            return false;
        if (readEnd < end)
        {
            capture.MarkTruncated();
            var tailStart = Math.Max(readEnd, end - budget);
            var tail = await runner.ReadTaskTranscriptRangeAsync(sessionId, request with { Offset = Math.Max(start, tailStart - 1), Seal = false }, ct);
            if (tail is null || await ReadWindowAsync(tail, tailStart, end, skipFirstLine: true) is null)
                return false;
        }

        if (!capture.HasEvents) return false;
        var saved = await capture.SaveNativeAsync(final, end, ct);
        return saved && !final;

        async Task<long?> ReadWindowAsync(RunnerTranscriptRangePage page, long offset, long endOffset, bool skipFirstLine)
        {
            using var line = new MemoryStream();
            var dropping = skipFirstLine;
            while (true)
            {
                var pageStart = page.NextOffset - page.Data.Length;
                var count = (int)Math.Clamp(endOffset - pageStart, 0, page.Data.Length);
                for (var i = 0; i < count; i++)
                {
                    var value = page.Data[i];
                    if (value == '\n')
                    {
                        if (!dropping && line.Length != 0)
                            await capture.CaptureAsync(Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length));
                        line.SetLength(0);
                        dropping = false;
                    }
                    else if (!dropping && line.Length < budget)
                        line.WriteByte(value);
                    else if (!dropping)
                    {
                        dropping = true;
                        capture.MarkTruncated();
                    }
                }

                if (page.NextOffset >= endOffset) return endOffset;
                if (page.AtEnd || page.NextOffset <= offset) return page.NextOffset;
                offset = page.NextOffset;
                var next = await runner.ReadTaskTranscriptRangeAsync(sessionId, request with { Offset = offset, Seal = false }, ct);
                if (next is null) return null;
                page = next;
            }
        }
    }
}
