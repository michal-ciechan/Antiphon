using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #160 follow-up: writes a policy layer into a bundle's <c>policy.yaml</c> for the policy editor's pull request. Only the
/// top-level <c>policy:</c> block is replaced (or added); every other section (<c>policyPaths</c>, <c>riskTiers</c>, <c>triggers</c>)
/// and its comments are kept as written. The result is read back and must give exactly the new policy and the same path and risk tier
/// entries, else it is refused.
/// </summary>
public static partial class ReviewPolicyBundleFile
{
    private static readonly JsonSerializerOptions Scalars = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary><paramref name="current"/> (null or empty: a new file) with its <c>policy:</c> section set to <paramref name="policy"/>.</summary>
    /// <param name="header">The comment a new file starts with (without <c>#</c>).</param>
    /// <exception cref="FormatException">The current file does not read, or the written file would not read back as the policy.</exception>
    public static string WithPolicy(string? current, JsonObject policy, string? header = null)
    {
        var before = ReviewTriggerRepoFile.ParsePolicy(current);
        if (before.Problem is { } problem)
            throw new FormatException($"The bundle's policy.yaml does not read ({problem}); fix it in the bundle repo first.");

        var block = Block(policy);
        string text;
        if (string.IsNullOrWhiteSpace(current))
        {
            text = (header is { Length: > 0 } ? $"# {header.ReplaceLineEndings(" ")}\n" : "") + block;
        }
        else
        {
            var lines = current.ReplaceLineEndings("\n").TrimEnd('\n').Split('\n').ToList();
            var start = lines.FindIndex(l => PolicyKey().IsMatch(l));
            if (start < 0)
            {
                text = string.Join('\n', lines) + "\n\n" + block;
            }
            else
            {
                // The block runs to the next top-level line that is not a comment; comments and blank lines just before it stay with it.
                var end = start + 1;
                while (end < lines.Count && (lines[end].Length == 0 || lines[end][0] is ' ' or '\t' or '#'))
                    end++;
                while (end - 1 > start && (lines[end - 1].Trim().Length == 0 || lines[end - 1].StartsWith('#')))
                    end--;
                lines.RemoveRange(start, end - start);
                lines.InsertRange(start, block.TrimEnd('\n').Split('\n'));
                text = string.Join('\n', lines) + "\n";
            }
        }

        var after = ReviewTriggerRepoFile.ParsePolicy(text);
        if (after.Problem is { } written)
            throw new FormatException($"The rewritten policy.yaml does not read ({written}); edit it in the bundle repo.");
        if (!JsonNode.DeepEquals(after.Policy ?? new JsonObject(), policy) || after.Paths.Count != before.Paths.Count
            || after.RiskTiers.Count != before.RiskTiers.Count)
            throw new FormatException("The policy section of the bundle's policy.yaml could not be rewritten on its own; edit it in the bundle repo.");
        return text;
    }

    /// <summary>The <c>policy:</c> block in block-style YAML (strings double-quoted, numbers and flags plain), ending in a newline.</summary>
    public static string Block(JsonObject policy)
    {
        var text = new StringBuilder();
        Emit(text, "policy:", policy, 0);
        return text.ToString();
    }

    /// <summary>Writes <paramref name="prefix"/> (<c>key:</c> or <c>- key:</c> at its column) and <paramref name="value"/>; children of a key at <paramref name="column"/> sit at <c>column + 2</c>.</summary>
    private static void Emit(StringBuilder text, string prefix, JsonNode? value, int column)
    {
        switch (value)
        {
            case JsonObject { Count: > 0 } mapping:
                text.Append(prefix).Append('\n');
                foreach (var (key, child) in mapping)
                    Emit(text, new string(' ', column + 2) + Key(key) + ":", child, column + 2);
                break;
            case JsonArray { Count: > 0 } list:
                text.Append(prefix).Append('\n');
                var pad = new string(' ', column + 2);
                foreach (var item in list)
                {
                    if (item is JsonObject { Count: > 0 } row)
                    {
                        var first = true;
                        foreach (var (key, child) in row)
                        {
                            Emit(text, pad + (first ? "- " : "  ") + Key(key) + ":", child, column + 4);
                            first = false;
                        }
                    }
                    else
                    {
                        text.Append(pad).Append("- ").Append(Flow(item)).Append('\n');
                    }
                }

                break;
            default:
                text.Append(prefix).Append(' ').Append(Flow(value)).Append('\n');
                break;
        }
    }

    /// <summary>A value on one line: JSON is YAML flow style, and a JSON string is a YAML double-quoted scalar.</summary>
    private static string Flow(JsonNode? value) => value switch
    {
        null => "null",
        JsonObject { Count: 0 } => "{}",
        JsonArray { Count: 0 } => "[]",
        _ => value.ToJsonString(Scalars),
    };

    private static string Key(string key) => PlainKey().IsMatch(key) ? key : JsonSerializer.Serialize(key, Scalars);

    [GeneratedRegex(@"^policy\s*:(\s|$)")]
    private static partial Regex PolicyKey();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_-]*$")]
    private static partial Regex PlainKey();
}
