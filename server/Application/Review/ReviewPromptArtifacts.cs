using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Core;
using Antiphon.Server.Application.Services;

namespace Antiphon.Server.Application.Review;

internal static class ReviewPromptArtifacts
{
    private static readonly DiagnosticsRedactor Redactor = new(includePaths: true);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static bool Private(string source) => source is "pr-title" or "pr-description" or "pr-comment"
        or "template-context" or "unknown-context" or "decision-context" or "model-evidence"
        or "analyzer-output" or "extension-output" or "check-context";

    internal static async Task WriteAsync(IReviewArtifactStore store, ReviewArtifactLocation location, int attempt,
        string prompt, IReadOnlyList<ReviewPromptSpan> spans, bool exclude, string? credential, CancellationToken ct, string part = "input")
    {
        var text = new StringBuilder();
        var retained = new List<ReviewPromptSpan>();
        var cursor = 0;
        foreach (var span in spans)
        {
            Append("template", prompt[cursor..span.Start]);
            cursor = span.Start + span.Length;
            Append(span.Source, prompt[span.Start..cursor]);
        }
        Append("template", prompt[cursor..]);
        var input = text.ToString();
        var safe = Redact(input, credential);
        if (input != safe)
            retained = [new("redacted-prompt", 0, safe.Length)];
        safe = ReviewArtifactFormat.Truncate(safe, store.MaxBytes, out var count);
        if (count < safe.Length)
        {
            retained = retained.Where(span => span.Start < count)
                .Select(span => span with { Length = Math.Min(span.Length, count - span.Start) }).ToList();
            retained.Add(new("truncation-marker", count, safe.Length - count));
        }
        var map = JsonSerializer.Serialize(new PromptMap("utf-16", exclude, Digest(safe), retained), Json);

        await store.WriteAsync(location, attempt, part, safe, ct);
        if (Encoding.UTF8.GetByteCount(map) <= store.MaxBytes)
            await store.WriteAsync(location, attempt, part == ReviewArtifactParts.Pack ? ReviewArtifactParts.PackSpans : ReviewArtifactParts.PromptSpans, map, ct);

        void Append(string source, string value)
        {
            if (value.Length == 0) return;
            value = exclude && Private(source) ? "[excluded from retention]" : Redact(value, credential);
            retained.Add(new(source, text.Length, value.Length));
            text.Append(value);
        }
    }

    internal static bool IsExcluded(string? map, string? input)
    {
        if (map is null || input is null) return false;
        try { return JsonSerializer.Deserialize<PromptMap>(map, Json) is { Excluded: true } parsed && parsed.Digest == Digest(input); }
        catch (JsonException) { return false; }
    }

    internal static string Redact(string text, string? credential = null)
    {
        if (!string.IsNullOrWhiteSpace(credential))
            text = text.Replace(JsonSerializer.Serialize(credential)[1..^1], "***", StringComparison.Ordinal)
                .Replace(credential, "***", StringComparison.Ordinal);
        return Redactor.Redact(text);
    }

    internal static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private sealed record PromptMap(string OffsetEncoding, bool Excluded, string Digest, IReadOnlyList<ReviewPromptSpan> Spans);
}
