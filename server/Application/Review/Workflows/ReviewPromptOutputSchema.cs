using System.Diagnostics.CodeAnalysis;

namespace Antiphon.Server.Application.Review.Workflows;

internal sealed class ReviewPromptOutputSchema
{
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
        return false;
    }
}
