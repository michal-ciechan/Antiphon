using System.Text;

namespace Antiphon.Server.Application.Core;

/// <summary>
/// GitHub #182: a line diff of two texts (a card's description before and after a proposed change), shown to the owner who
/// accepts, edits or rejects it. Longest-common-subsequence on lines; unchanged lines are kept with a space, removed with '-',
/// added with '+'. Long inputs fall back to "everything removed, everything added" rather than an O(n*m) table.
/// </summary>
public static class CardTextDiff
{
    private const int MaxCells = 4_000_000;

    public static (string Text, int Added, int Removed) Lines(string before, string after)
    {
        var a = Split(before);
        var b = Split(after);
        var output = new StringBuilder();
        var added = 0;
        var removed = 0;
        if ((long)a.Length * b.Length > MaxCells)
        {
            foreach (var line in a)
                output.Append('-').Append(line).Append('\n');
            foreach (var line in b)
                output.Append('+').Append(line).Append('\n');
            return (output.ToString(), b.Length, a.Length);
        }

        var lcs = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
            for (var j = b.Length - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        int x = 0, y = 0;
        while (x < a.Length || y < b.Length)
        {
            if (x < a.Length && y < b.Length && a[x] == b[y])
            {
                output.Append(' ').Append(a[x]).Append('\n');
                x++;
                y++;
            }
            else if (y < b.Length && (x == a.Length || lcs[x, y + 1] >= lcs[x + 1, y]))
            {
                output.Append('+').Append(b[y]).Append('\n');
                added++;
                y++;
            }
            else
            {
                output.Append('-').Append(a[x]).Append('\n');
                removed++;
                x++;
            }
        }

        return (output.ToString(), added, removed);
    }

    private static string[] Split(string text) =>
        text.Length == 0 ? [] : text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n');
}
