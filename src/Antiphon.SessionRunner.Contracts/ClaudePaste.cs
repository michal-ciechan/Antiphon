using System.Diagnostics.CodeAnalysis;

namespace Antiphon.SessionRunner.Contracts;

/// <summary>
/// Claude Code 2.1.354 frames a pasted prompt with an id of four hexadecimal characters. A prompt sent during a turn is
/// the frame alone. The user record of an idle session adds an empty typed text: two line breaks before the frame, one after.
/// Only the recorded side can have this frame.
/// </summary>
public static class ClaudePaste
{
    private const string Opening = "<pasted_content id=\"";
    private const string IdleBefore = "\n\n";

    // Old rows can still include the frame. Only Claude emits a queued prompt, and only its idle user record has
    // the surrounding line breaks, so another literal user text stays as it is.
    [return: NotNullIfNotNull(nameof(text))]
    public static string? QueuedText(string kind, string? text, string? expected = null) =>
        kind == TranscriptKinds.QueuedUserPrompt
        || kind == TranscriptKinds.UserPrompt && text?.StartsWith(IdleBefore + Opening, StringComparison.Ordinal) == true
            ? Unwrap(text, expected) : text;

    /// <summary>The pasted text, or <paramref name="text"/> itself when it is not one whole frame. Keeps an exact literal
    /// match, including when the contents of a paste are themselves an example.</summary>
    [return: NotNullIfNotNull(nameof(text))]
    public static string? Unwrap(string? text, string? expected = null)
    {
        const string end = "\">\n";
        if (text is null || text == expected)
            return text;

        var frame = text.AsSpan();
        if (text.StartsWith(IdleBefore, StringComparison.Ordinal) && text.EndsWith('\n'))
            frame = frame[IdleBefore.Length..^1];
        var start = Opening.Length + 4 + end.Length;
        if (frame.Length < start || !frame.StartsWith(Opening, StringComparison.Ordinal))
            return text;

        var id = frame.Slice(Opening.Length, 4);
        if (id.ContainsAnyExcept("0123456789abcdef") || !frame[(Opening.Length + 4)..].StartsWith(end, StringComparison.Ordinal))
            return text;

        // Two consecutive pastes can reuse an id. Never turn the pair into one receipt.
        var body = frame[start..];
        var closing = $"\n</pasted_content id=\"{id}\">";
        var stop = body.IndexOf(closing, StringComparison.Ordinal);
        return stop >= 0 && stop + closing.Length == body.Length ? body[..stop].ToString() : text;
    }
}
