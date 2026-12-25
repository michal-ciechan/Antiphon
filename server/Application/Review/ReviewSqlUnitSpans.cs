using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Application.Review;

internal static class ReviewSqlUnitSpans
{
    public static IReadOnlyList<ReviewUnitSpan> Split(string text, CancellationToken ct)
    {
        var spans = new List<ReviewUnitSpan>();
        var start = 0;
        for (var index = 0; index < text.Length;)
        {
            ct.ThrowIfCancellationRequested();
            var current = text[index++];
            var next = index < text.Length ? text[index] : '\0';
            if (current == '-' && next == '-')
            {
                var newline = text.IndexOf('\n', index);
                index = newline < 0 ? text.Length : newline + 1;
            }
            else if (current == '/' && next == '*')
            {
                index++;
                var depth = 1;
                while (index < text.Length - 1 && depth > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    var pair = text.AsSpan(index, 2);
                    if (pair.SequenceEqual("/*"))
                    {
                        depth++;
                        index += 2;
                    }
                    else if (pair.SequenceEqual("*/"))
                    {
                        depth--;
                        index += 2;
                    }
                    else
                    {
                        index++;
                    }
                }
                if (depth != 0)
                    return [];
            }
            else if (current is '\'' or '"' or '`' or '[')
            {
                var close = current == '[' ? ']' : current;
                var escaped = current == '\'' && index >= 3 && text[index - 2] is 'E' or 'e'
                    && (index == 3 || !IsIdentifier(text[index - 3]));
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (index >= text.Length)
                        return [];
                    var value = text[index++];
                    if (escaped && value == '\\' && index < text.Length)
                        index++;
                    else if (value == close)
                    {
                        if (index == text.Length || text[index] != close)
                            break;
                        index++;
                    }
                }
            }
            else if (current == '$' && (index == 1 || !IsIdentifier(text[index - 2]))
                && (next == '$' || char.IsLetter(next) || next == '_'))
            {
                var tagEnd = index;
                while (tagEnd < text.Length && IsIdentifier(text[tagEnd]) && text[tagEnd] != '$')
                    tagEnd++;
                if (tagEnd < text.Length && text[tagEnd] == '$')
                {
                    var tag = text[(index - 1)..(tagEnd + 1)];
                    var close = text.IndexOf(tag, tagEnd + 1, StringComparison.Ordinal);
                    if (close < 0)
                        return [];
                    index = close + tag.Length;
                }
            }
            else if (current == ';')
            {
                Add(index);
            }
        }
        Add(text.Length);
        return spans;

        void Add(int end)
        {
            while (start < end && char.IsWhiteSpace(text[start]))
                start++;
            if (start < end)
                spans.Add(new("statement", $"statement {spans.Count + 1}", start, end));
            start = end;
        }
    }

    private static bool IsIdentifier(char value) => char.IsLetterOrDigit(value) || value is '_' or '$';
}
