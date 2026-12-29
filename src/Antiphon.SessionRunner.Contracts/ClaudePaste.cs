using System.Diagnostics.CodeAnalysis;

namespace Antiphon.SessionRunner.Contracts;

/// <summary>Claude Code 2.1.354 frames a paste sent during a turn. Only the recorded side can have this frame.</summary>
public static class ClaudePaste
{
    // Only Claude emits this kind. Old rows can still include the frame. Keep an exact
    // literal match, including when the contents of a paste are themselves an example.
    [return: NotNullIfNotNull(nameof(text))]
    public static string? QueuedText(string kind, string? text, string? expected = null) =>
        kind == TranscriptKinds.QueuedUserPrompt ? Unwrap(text, expected) : text;

    [return: NotNullIfNotNull(nameof(text))]
    public static string? Unwrap(string? text, string? expected = null)
    {
        const string opening = "<pasted_content id=\"";
        const string end = "\">\n";
        if (text is null || !text.StartsWith(opening, StringComparison.Ordinal) || text == expected)
            return text;

        var quote = text.IndexOf(end, opening.Length, StringComparison.Ordinal);
        if (quote <= opening.Length || text.AsSpan(opening.Length, quote - opening.Length).ContainsAnyExceptInRange('0', '9'))
            return text;

        var closing = $"\n</pasted_content id=\"{text[opening.Length..quote]}\">";
        var start = quote + end.Length;
        // Two consecutive pastes can reuse an id. Never turn the pair into one receipt.
        var stop = text.IndexOf(closing, start, StringComparison.Ordinal);
        return stop >= 0 && stop + closing.Length == text.Length ? text[start..stop] : text;
    }
}
