using System.Text.Json;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

internal readonly record struct TranscriptPageFormat(DateTime? Generation, string? Stream, bool PhoneHome);

/// <summary>CARD-1764. The rows of a tailer's sequence-ordered entry list after a cursor.</summary>
internal static class TranscriptEntries
{
    /// <summary>
    /// Entries whose sequence is greater than <paramref name="since"/>, in order. Tailers append with a
    /// strictly increasing sequence, so the first such entry is found by binary search. A cursor at or
    /// below zero returns every entry.
    /// </summary>
    public static RunnerTranscriptEvent[] After(IReadOnlyList<RunnerTranscriptEvent> entries, long since)
    {
        var start = FirstAfter(entries, since);
        var result = new RunnerTranscriptEvent[entries.Count - start];
        for (var i = 0; i < result.Length; i++)
            result[i] = entries[start + i];
        return result;
    }

    public static RunnerTranscriptDto Page(RunnerTranscriptDto metadata, IReadOnlyList<RunnerTranscriptEvent> entries,
        long since, TranscriptPageFormat format = default)
    {
        metadata = metadata with { Entries = [], PageStart = since, AcceptedStartedAt = format.Generation, Stream = format.Stream };
        var json = format.PhoneHome ? RunnerReadJson.Phone : RunnerReadJson.Http;
        var rows = new List<RunnerTranscriptEvent>();
        // Empty-array brackets are already included. Account for a comma before each later row.
        var remaining = TranscriptPage.MaxBytes - JsonSerializer.SerializeToUtf8Bytes(metadata, json.RunnerTranscriptDto).Length;
        for (var i = FirstAfter(entries, since); i < entries.Count && rows.Count < TranscriptPage.MaxRows; i++)
        {
            var entry = entries[i];
            if (rows.Count > 0)
                remaining--;
            var chars = JsonStringCharacters(entry);
            // Six bytes per UTF-16 code unit covers any JSON escape. The fixed part
            // covers field names, numbers, booleans, timestamp and session id.
            var size = 1024 + 6 * chars;
            if (size > remaining && chars <= remaining)
                size = MeasureRow(entry, json, remaining);
            if (size > remaining)
            {
                if (rows.Count == 0)
                    return metadata with { PageRefusal = TranscriptPage.TooLarge };
                break;
            }
            remaining -= (int)size;
            rows.Add(entry);
        }
        return metadata with { Entries = rows };
    }

    private static long JsonStringCharacters(RunnerTranscriptEvent entry)
    {
        static long Length(string? value) => value?.Length ?? 0;
        return Length(entry.Kind) + Length(entry.Uuid) + Length(entry.ParentUuid)
            + Length(entry.Role) + Length(entry.Text) + Length(entry.ToolName) + Length(entry.ToolInput)
            + Length(entry.ToolUseId) + Length(entry.StopReason) + Length(entry.ApiCallId)
            + Length(entry.ApiErrorClass) + Length(entry.Model) + Length(entry.ApiErrorTimeZoneId)
            + Length(entry.SourceStream);
    }

    private static int MeasureRow(RunnerTranscriptEvent entry, RunnerReadJsonContext json, int limit)
    {
        // The character lower bound checked by Page also bounds the serializer's
        // temporary escape buffers. The stream counts bytes without retaining the row.
        using var count = new BoundedJsonSize(limit);
        try
        {
            JsonSerializer.Serialize(count, entry, json.RunnerTranscriptEvent);
            return (int)count.Length;
        }
        catch (JsonSizeExceededException) { return limit + 1; }
    }

    private sealed class JsonSizeExceededException : IOException { }

    private sealed class BoundedJsonSize(int limit) : Stream
    {
        private int _length;

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.Length > limit - _length)
                throw new JsonSizeExceededException();
            _length += buffer.Length;
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override long Length => _length;
        public override bool CanWrite => true;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override void Flush() { }
        public override long Position { get => _length; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static int FirstAfter(IReadOnlyList<RunnerTranscriptEvent> entries, long since)
    {
        var low = 0;
        if (since > 0)
        {
            var high = entries.Count;
            while (low < high)
            {
                var mid = low + (high - low) / 2;
                if (entries[mid].Sequence <= since)
                    low = mid + 1;
                else
                    high = mid;
            }
        }

        return low;
    }
}
