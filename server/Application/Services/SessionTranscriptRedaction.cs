using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.TranscriptTrace;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Hides keys and passwords in a session's transcript on its way out (the transcript route and the live push), by the same key and
/// pattern rules as the transcript trace. Prompt receipts keep their original text in storage. Best effort, like
/// <see cref="DiagnosticsRedactor"/>: a secret of an unknown shape still shows.
/// </summary>
public static partial class SessionTranscriptRedaction
{
    /// <summary>The runner ends a text it cut with this. The page looks for it, so a mask must not swallow it.</summary>
    private const string CutMarker = TranscriptEnvironment.CutMarker;

    public static TranscriptEntryDto Mask(TranscriptEntryDto entry) =>
        entry with { Text = Mask(entry.Text), ToolInput = Mask(entry.ToolInput) };

    public static string? Mask(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return text;
        if (text.EndsWith(CutMarker, StringComparison.Ordinal))
            return MaskText(text[..^CutMarker.Length]) + CutMarker;
        return MaskJson(text) ?? MaskText(text);
    }

    /// <summary>Whole JSON is masked value by value, so it stays JSON. Null when it is not JSON; the same string when nothing was hidden.</summary>
    private static string? MaskJson(string text)
    {
        if (text.AsSpan().TrimStart() is not ['{' or '[', ..])
            return null;
        try
        {
            if (JsonNode.Parse(text) is not { } node)
                return null;
            var masked = ReviewCliTranscript.Redact(node);
            return JsonNode.DeepEquals(node, masked) ? text : TranscriptContent.RedactJson(masked);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null; // cut short, a log line in brackets, or a repeated key
        }
    }

    private static string MaskText(string text) =>
        TranscriptContent.Redact(SecretFieldRegex().Replace(TranscriptEnvironment.Mask(text, display: true), "$1\"***\""));

    // A secret's JSON field in text that is not whole JSON; the closing quote may be cut off.
    [GeneratedRegex("""("(?:authorization|password|api_key|token|access_token|refresh_token)"\s*:\s*)"(?:[^"\\]|\\.)*"?""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretFieldRegex();
}
