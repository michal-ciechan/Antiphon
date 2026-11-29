using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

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

    public static RunnerTranscriptDto Page(RunnerTranscriptDto metadata, IReadOnlyList<RunnerTranscriptEvent> entries, long since)
    {
        var rows = new List<RunnerTranscriptEvent>();
        var remaining = TranscriptPage.MaxBytes - 2048L; // Envelope with generated stream and binding ids.
        for (var i = FirstAfter(entries, since); i < entries.Count && rows.Count < TranscriptPage.MaxRows; i++)
        {
            var entry = entries[i];
            var size = MaxJsonBytes(entry);
            if (size > remaining)
            {
                if (rows.Count == 0)
                    return metadata with { PageStart = since, PageRefusal = TranscriptPage.TooLarge };
                break;
            }
            remaining -= size;
            rows.Add(entry);
        }
        return metadata with { Entries = rows, PageStart = since };
    }

    private static long MaxJsonBytes(RunnerTranscriptEvent entry)
    {
        // Six bytes per UTF-16 code unit covers any JSON escape. Fixed overhead covers
        // property names, separators, numbers, booleans, timestamp and session id.
        static long Length(string? value) => value?.Length ?? 0;
        var chars = Length(entry.Kind) + Length(entry.Uuid) + Length(entry.ParentUuid)
            + Length(entry.Role) + Length(entry.Text) + Length(entry.ToolName) + Length(entry.ToolInput)
            + Length(entry.ToolUseId) + Length(entry.StopReason) + Length(entry.ApiCallId)
            + Length(entry.ApiErrorClass) + Length(entry.Model) + Length(entry.ApiErrorTimeZoneId);
        return 1024 + 6 * chars;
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
