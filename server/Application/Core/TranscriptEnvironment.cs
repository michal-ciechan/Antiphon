using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

internal static partial class TranscriptEnvironment
{
    internal const string CutMarker = "…[truncated]";

    // These rows carry the typed body. SessionMessageQueueStore.ConfirmCandidates compares it in full.
    internal static SessionRunnerTranscriptEvent ForStorage(SessionRunnerTranscriptEvent source)
    {
        if (source.Kind is TranscriptKinds.UserPrompt or TranscriptKinds.QueuedUserPrompt)
            return source;

        var text = source.Kind == TranscriptKinds.ToolResult && GrokQuestionTool.IsConfirmingResult(source.ToolName, source.Text)
            ? source.Text : Mask(source.Text);
        var input = MaskToolInput(source.ToolInput);
        return text == source.Text && input == source.ToolInput ? source : source with { Text = text, ToolInput = input };
    }

    // Older rows have the original payload. Only project the runner side, never mask a stored mismatch.
    internal static bool MatchesPayload(SessionRunnerTranscriptEvent source, string? text, string? input)
    {
        if (source.Text == text && source.ToolInput == input) return true;
        var stored = ForStorage(source);
        return stored.Text == text && stored.ToolInput == input;
    }

    private const string Name = @"(?:[A-Z_][A-Z0-9_]*_(?:TOKEN|SECRET|PASSWORD|CREDENTIALS?)|(?:[A-Z_][A-Z0-9_]*_)?(?:API|PRIVATE|ACCESS)_KEY)";

    [GeneratedRegex(@"\A" + Name + @"\z")]
    private static partial Regex SecretName();

    internal static bool IsSecretName(string name) => SecretName().IsMatch(name);

    [GeneratedRegex(@"\A\$(?:[A-Za-z_]\w*|\{[A-Za-z_]\w*\})\z")]
    private static partial Regex VariableReference();

    // Keep quotes (even when the closing quote was cut off), references and printf placeholders.
    private const string Value = """(?!["']?\$[a-zA-Z_{]|%s\\n)(?:(")(?:[^"\\\r\n]|\\.)+|(')[^'\r\n]+|[^\s"'\\;,}\]]+)""";

    [GeneratedRegex("""(\b""" + Name + """(?:=|"\s*:\s*(?=")))""" + Value)]
    private static partial Regex Assignment();

    // Display also covers legacy rows, headers and PowerShell Name/Value tables.
    [GeneratedRegex("""(\b(?:""" + Name + """|X-Antiphon-Task-Token)(?:"\s*:\s*(?=")|[ \t]*[=:][ \t]*|[ \t]{2,}|\t))""" + Value,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DisplayAssignment();

    [return: NotNullIfNotNull(nameof(text))]
    internal static string? Mask(string? text, bool display = false)
    {
        if (text is null || (!text.Contains('_') && !text.Contains("X-Antiphon-", StringComparison.OrdinalIgnoreCase)))
            return text;

        var pattern = display ? DisplayAssignment() : Assignment();
        const string replacement = "$1$2$3***";
        return text.EndsWith(CutMarker, StringComparison.Ordinal)
            ? pattern.Replace(text[..^CutMarker.Length], replacement) + CutMarker
            : pattern.Replace(text, replacement);
    }

    private static string? MaskToolInput(string? input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        try
        {
            // Copy untouched JSON verbatim, including duplicate properties. Only decode and replace string values.
            var bytes = Encoding.UTF8.GetBytes(input);
            var reader = new Utf8JsonReader(bytes);
            using var output = new MemoryStream();
            var start = 0;
            var secret = false;
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.String)
                {
                    var value = ReadString(reader);
                    var masked = secret && !string.IsNullOrWhiteSpace(value) && !VariableReference().IsMatch(value)
                        ? "***" : Mask(value);
                    if (masked != value)
                    {
                        output.Write(bytes, start, (int)reader.TokenStartIndex - start);
                        JsonSerializer.Serialize(output, masked);
                        start = (int)reader.BytesConsumed;
                    }
                }
                secret = reader.TokenType == JsonTokenType.PropertyName && IsSecretName(ReadString(reader));
            }
            if (start == 0) return input;
            output.Write(bytes, start, bytes.Length - start);
            return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
        }
        catch (JsonException)
        {
            return Mask(input); // plain command or clipped JSON
        }
    }

    private static string ReadString(Utf8JsonReader reader)
    {
        try { return reader.GetString()!; }
        // A lone surrogate escape is a valid token but cannot be decoded. Keep the fallback inside that token.
        catch (InvalidOperationException) { return Encoding.UTF8.GetString(reader.ValueSpan); }
    }
}
