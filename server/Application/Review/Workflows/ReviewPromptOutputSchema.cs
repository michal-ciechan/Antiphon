using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;

namespace Antiphon.Server.Application.Review.Workflows;

internal sealed class ReviewPromptOutputSchema
{
    public const int MaxFieldCharacters = 2_000;
    public const int MaxOutputBytes = 8 * 1024;

    private const int MaxFields = 8;
    private const int MaxFieldNameLength = 64;

    private ReviewPromptOutputSchema(string[] fields)
    {
        Fields = Array.AsReadOnly(fields);
    }

    public IReadOnlyList<string> Fields { get; }

    public static bool TryRead(object? value, [NotNullWhen(true)] out ReviewPromptOutputSchema? schema)
    {
        schema = null;
        if (value is not IReadOnlyDictionary<string, object?> fields || fields.Count is < 1 or > MaxFields)
            return false;

        foreach (var (name, type) in fields)
        {
            if (name.Length is < 1 or > MaxFieldNameLength || !char.IsAsciiLetter(name[0])
                || !name.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_')
                || type is not "string")
                return false;
        }

        schema = new(fields.Keys.ToArray());
        return true;
    }

    public bool TryParse(string? json, [NotNullWhen(true)] out IReadOnlyDictionary<string, string>? values)
    {
        values = null;
        if (json is null || json.Length > MaxOutputBytes)
            return false;

        try
        {
            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetBytes(json);
            if (utf8.Length > MaxOutputBytes)
                return false;

            using var document = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 1 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            var parsed = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var name = property.Name;
                if (!Fields.Contains(name, StringComparer.Ordinal) || property.Value.ValueKind != JsonValueKind.String)
                    return false;

                var text = property.Value.GetString();
                if (string.IsNullOrWhiteSpace(text) || text.EnumerateRunes().Count() > MaxFieldCharacters
                    || !parsed.TryAdd(name, text.ReplaceLineEndings("\n")))
                    return false;
            }

            if (parsed.Count != Fields.Count)
                return false;

            var ordered = Fields.ToDictionary(name => name, name => parsed[name], StringComparer.Ordinal);
            if (JsonSerializer.SerializeToUtf8Bytes(ordered).Length > MaxOutputBytes)
                return false;

            values = new ReadOnlyDictionary<string, string>(ordered);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or EncoderFallbackException or InvalidOperationException)
        {
            // System.Text.Json can defer decoding invalid escaped surrogates until a name or value is read.
            return false;
        }
    }
}
