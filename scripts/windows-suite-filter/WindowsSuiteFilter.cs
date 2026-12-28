using System.Text.Json;

namespace Antiphon.Ci;

/// <summary>
/// The Windows CI selection for one suite: the rc profile's exclusions, as one treenode filter.
/// The policy file stays the only list.
/// </summary>
public static class WindowsSuiteFilter
{
    private static readonly char[] Meta = ['(', ')', '[', ']', '|', '&', '!', '/', '*'];

    public readonly record struct Row(string Class, IReadOnlyList<string> Methods);

    /// <summary>
    /// Rows the profile excludes for this suite and platform. Every row is checked first: a missing
    /// reason or owner, or a platform other than windows or linux, throws even when the row is filtered out.
    /// </summary>
    public static Row[] Read(string json, string suite, string platform, string profile = "rc")
    {
        if (platform != "windows" && platform != "linux")
            throw new InvalidOperationException("unsupported exclusion platform " + platform);
        if (profile != "nightly" && profile != "rc")
            throw new InvalidOperationException("unknown profile " + profile);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("profiles", out var profiles)
            || profiles.ValueKind != JsonValueKind.Object
            || !TryProfile(profiles, profile, out var body)
            || body.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("profile " + profile + " is not defined");

        var parsed = new List<Parsed>();
        if (body.TryGetProperty("exclusions", out var exclusions))
        {
            var rows = exclusions.ValueKind == JsonValueKind.Array
                ? exclusions.EnumerateArray()
                : new[] { exclusions }.AsEnumerable();
            foreach (var row in rows)
            {
                if (row.ValueKind != JsonValueKind.Object) continue;
                var parsedRow = Parse(row);
                if (string.IsNullOrWhiteSpace(parsedRow.Reason) || string.IsNullOrWhiteSpace(parsedRow.Owner))
                    throw new InvalidOperationException("profile " + profile + " exclusion for " + parsedRow.Class + " needs reason and owner");
                if (parsedRow.PlatformInvalid)
                    throw new InvalidOperationException("profile " + profile + " exclusion for " + parsedRow.Class + " has invalid platform");
                parsed.Add(parsedRow);
            }
        }

        return parsed
            .Where(row => string.IsNullOrWhiteSpace(suite) || string.Equals(row.Suite, suite, StringComparison.OrdinalIgnoreCase))
            .Where(row => row.Platform is null || row.Platform == platform)
            .Select(row => new Row(row.Class, row.Methods))
            .ToArray();
    }

    /// <summary>
    /// One filter. A whole class is an exact <c>(!Class)</c> term. A method is <c>(!Method*)</c>,
    /// which also matches <c>Method(arg)</c>, and it applies to every class. Partial classes stay
    /// out of the class list. Each used segment is <c>(*&amp;...)</c>: TUnit 1.44 treated a segment
    /// with no <c>*</c> as one literal name and discovered no tests; 1.95.10 selects the same tests either way.
    /// </summary>
    public static string TreeNode(string json, string suite, string platform, string profile = "rc")
    {
        var rows = Read(json, suite, platform, profile);
        var whole = new HashSet<string>(StringComparer.Ordinal);
        var methods = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows)
            if (row.Methods.Count == 0) whole.Add(row.Class);
        foreach (var row in rows)
        {
            if (row.Methods.Count == 0 || whole.Contains(row.Class)) continue;
            foreach (var method in row.Methods) methods.Add(method);
        }

        var classes = whole.ToArray();
        var names = methods.ToArray();
        Array.Sort(classes, StringComparer.Ordinal);
        Array.Sort(names, StringComparer.Ordinal);
        foreach (var name in classes) Token(name);
        foreach (var name in names) Token(name);

        var classSegment = classes.Length == 0 ? "*" : Exclude(classes, false);
        var methodSegment = names.Length == 0 ? "*" : Exclude(names, true);
        return "/*/*/" + classSegment + "/" + methodSegment;
    }

    /// <summary><c>(*&amp;(!Name))</c>, or <c>(*&amp;(!Name*))</c> for a method. The leading star is the discovery wildcard.</summary>
    private static string Exclude(string[] names, bool method)
    {
        var terms = new string[names.Length];
        for (var i = 0; i < names.Length; i++)
            terms[i] = method ? "(!" + names[i] + "*)" : "(!" + names[i] + ")";
        return "(*&" + string.Join("&", terms) + ")";
    }

    private static bool TryProfile(JsonElement profiles, string profile, out JsonElement body)
    {
        foreach (var entry in profiles.EnumerateObject())
        {
            if (!string.Equals(entry.Name, profile, StringComparison.Ordinal)) continue;
            body = entry.Value;
            return true;
        }

        body = default;
        return false;
    }

    private static Parsed Parse(JsonElement row)
    {
        string? rowPlatform = null;
        var invalid = false;
        if (row.TryGetProperty("platform", out var platform))
        {
            if (platform.ValueKind == JsonValueKind.String && platform.GetString() is "windows" or "linux")
                rowPlatform = platform.GetString();
            else
                invalid = true;
        }

        return new Parsed(Text(row, "suite"), Text(row, "class"), MethodNames(row), Text(row, "reason"), Text(row, "owner"), rowPlatform, invalid);
    }

    private static string[] MethodNames(JsonElement row)
    {
        if (!row.TryGetProperty("methods", out var value) || value.ValueKind == JsonValueKind.Null)
            return [];
        var items = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().ToArray() : new[] { value };
        var names = new List<string>();
        foreach (var item in items)
        {
            var text = item.ValueKind switch
            {
                JsonValueKind.String => item.GetString() ?? "",
                JsonValueKind.Null => "",
                _ => item.GetRawText(),
            };
            if (!string.IsNullOrWhiteSpace(text)) names.Add(text);
        }

        return names.ToArray();
    }

    private static string Text(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null) return "";
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.GetRawText();
    }

    private static void Token(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Meta) >= 0)
            throw new InvalidOperationException("filter name is not a single token: " + name);
    }

    private sealed record Parsed(string Suite, string Class, string[] Methods, string Reason, string Owner, string? Platform, bool PlatformInvalid);
}
