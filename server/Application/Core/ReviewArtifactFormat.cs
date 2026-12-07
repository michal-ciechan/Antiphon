using System.Globalization;
using System.IO.Compression;
using System.Text;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Core;

public static class ReviewArtifactFormat
{
    // GZipStream emits no member for an empty write. Store a valid empty gzip member.
    private static readonly byte[] EmptyGzip =
        [0x1f, 0x8b, 0x08, 0, 0, 0, 0, 0, 0, 0xff, 0x03, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    public static string? DirectoryKey(ReviewArtifactLocation location)
    {
        if ((location.RunStartedAt ?? location.StartedAt) is not { } date)
            return null;
        var day = date.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture);
        var run = location.RunId.ToString("N");
        var iteration = location.Iteration.ToString(CultureInfo.InvariantCulture);
        var execution = location.ExecutionId.ToString("N");
        if (location.RunStartedAt is null)
            return $"{day}/{run}/{iteration}/{execution}";

        var repo = Slug(location.Repo ?? "unknown");
        var pr = location.PrNumber?.ToString(CultureInfo.InvariantCulture) ?? "local";
        var node = Slug(location.NodeId ?? "node");
        var item = location.ItemKey is { Length: > 0 } key ? "-" + Slug(key) : "";
        return $"{day}/{repo}/{pr}/{run}/{iteration}/{node}{item}-{execution}";
    }

    private static string Slug(string value) =>
        "_" + new string(value.Take(48).Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());

    public static bool ValidPart(string part) => part is "input" or "output" or ReviewArtifactParts.PromptSpans
        or ReviewArtifactParts.Pack or ReviewArtifactParts.PackSpans or ReviewArtifactParts.OutputMetadata
        or ReviewArtifactParts.TemplateRender or ReviewArtifactParts.EvalState || ReviewArtifactParts.IsTranscript(part) || ReviewArtifactParts.IsEvalChunk(part)
        || ReviewArtifactParts.IsCall(part);

    public static string FileName(int attempt, string part) =>
        $"{attempt.ToString(CultureInfo.InvariantCulture)}-{part}.txt.gz";

    public static ReviewArtifactPart? ParseFileName(string name)
    {
        var dash = name.IndexOf('-');
        const string suffix = ".txt.gz";
        if (dash <= 0 || !name.EndsWith(suffix, StringComparison.Ordinal)
            || dash + 1 > name.Length - suffix.Length
            || !int.TryParse(name.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            || number < 1)
            return null;
        var part = name[(dash + 1)..^suffix.Length];
        return ValidPart(part) && name == FileName(number, part) ? new(number, part) : null;
    }

    public static bool IsArtifactKey(string key)
    {
        var segments = key.Split('/');
        if (segments.Length is not (7 or 9)
            || !DateOnly.TryParseExact(string.Join('/', segments.Take(3)), "yyyy/MM/dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            || !Guid.TryParseExact(segments[^4], "N", out _)
            || !int.TryParse(segments[^3], NumberStyles.None, CultureInfo.InvariantCulture, out _)
            || ParseFileName(segments[^1]) is null)
            return false;
        var execution = segments[^2];
        return segments.Length == 7 ? Guid.TryParseExact(execution, "N", out _)
            : execution.Length > 33 && execution[^33] == '-' && Guid.TryParseExact(execution[^32..], "N", out _)
                && execution[0] == '_' && segments[3].StartsWith('_')
                && (segments[4] == "local" || int.TryParse(segments[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out _));
    }

    public static async Task WriteGzipAsync(Stream destination, string text, int maxBytes, CancellationToken ct)
    {
        if (text.Length == 0)
        {
            await destination.WriteAsync(EmptyGzip, ct);
            return;
        }

        await using var gzip = new GZipStream(destination, CompressionLevel.Fastest, leaveOpen: true);
        await gzip.WriteAsync(Encoding.UTF8.GetBytes(Truncate(text, maxBytes, out _)), ct);
    }

    public static string Truncate(string text, int maxBytes, out int retainedChars)
    {
        retainedChars = text.Length;
        if (Encoding.UTF8.GetByteCount(text) <= maxBytes)
            return text;

        const string marker = "\n[artifact truncated]";
        var remaining = maxBytes - marker.Length;
        retainedChars = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            remaining -= rune.Utf8SequenceLength;
            if (remaining < 0) break;
            retainedChars += rune.Utf16SequenceLength;
        }

        return text[..retainedChars] + marker;
    }

    public static async Task<string> ReadGzipAsync(Stream source, CancellationToken ct)
    {
        await using var gzip = new GZipStream(source, CompressionMode.Decompress, leaveOpen: true);
        using var reader = new StreamReader(gzip);
        return await reader.ReadToEndAsync(ct);
    }
}
