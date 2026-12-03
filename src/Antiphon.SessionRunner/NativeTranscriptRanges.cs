using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>Reads only the file and bounds recorded by the owning runner.</summary>
internal static class NativeTranscriptRanges
{
    internal const int PageBytes = 64 * 1024;

    internal static long? Length(string? path)
    {
        if (path is null) return null;
        try { return new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static RunnerTranscriptRangePage? Read(TranscriptSidecar? sidecar, RunnerTranscriptRangeRequest request)
    {
        var range = sidecar?.TaskConversations?.SingleOrDefault(row => row.RangeId == request.RangeId
            && row.TaskId == request.TaskId && row.Attempt == request.Attempt);
        if (range is not { TranscriptPath: { } path, StartOffset: { } start }
            || request.Offset < 0 || start < 0)
            return null;

        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return null;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var end = Math.Min(file.Length, range.EndOffset ?? file.Length);
            var offset = Math.Max(start, request.Offset);
            if (offset > end) return new([], offset, true, range.EndOffset is not null, end);

            // Prevent either task from seeing a line that straddles the handoff.
            if (start > 0 && start < end && offset - start < PageBytes)
            {
                file.Position = start - 1;
                if (file.ReadByte() != '\n')
                {
                    var aligned = start;
                    while (aligned < end && aligned - start < PageBytes)
                    {
                        aligned++;
                        if (file.ReadByte() == '\n') break;
                    }
                    if (aligned == end || aligned - start == PageBytes)
                        return new([], aligned, true, range.EndOffset is not null, end);
                    offset = Math.Max(offset, aligned);
                }
            }

            file.Position = offset;
            var data = new byte[(int)Math.Min(PageBytes, end - offset)];
            var read = file.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
            return new(read == data.Length ? data : data[..read], offset + read,
                offset + read >= end || read == 0, range.EndOffset is not null, end);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
