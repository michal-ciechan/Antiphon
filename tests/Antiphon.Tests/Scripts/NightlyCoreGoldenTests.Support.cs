using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Nightly;
using Antiphon.Tests.TestHelpers;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// What NightlyCoreGoldenTests compares with: the goldens in scripts/fixtures/nightly/core-golden, which are the text
/// PowerShell 7's <c>ConvertTo-Json -Depth 14 -Compress</c> wrote for each area's result (a golden over 64 KB is kept
/// as its SHA-256 and length). <see cref="PsJson"/> writes that text for the plain values the core returns to a plain
/// caller (PlainObject where PowerShell got a PSObject), so the goldens are compared unchanged.
/// </summary>
internal static class NightlyCoreGolden
{
    public static string Repo { get; } = C1514Support.RepoRoot();

    public static string GoldenPath(string name) => Path.Combine(Repo, "scripts", "fixtures", "nightly", "core-golden", name + ".json");

    public static string Read(string name) => File.ReadAllText(GoldenPath(name), Encoding.UTF8);

    public static string Sha256Text(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// The golden comparison: <paramref name="actual"/> (the JSON text) equals the golden text, or, for a digest golden,
    /// has its SHA-256 and length. Each witness must appear in the golden text.
    /// </summary>
    public static (bool Ok, string Detail) Compare(string name, string actual, params string[] witnesses)
    {
        var expected = Read(name);
        var missing = witnesses.Where(w => !expected.Contains(w, StringComparison.Ordinal)).ToArray();
        bool same;
        if (expected.StartsWith("sha256:", StringComparison.Ordinal))
            same = string.Equals(expected, "sha256:" + Sha256Text(actual) + " chars:" + actual.Length, StringComparison.Ordinal);
        else same = string.Equals(expected, actual, StringComparison.Ordinal);
        var detail = $"{name}: " + (same ? "same" : "differs") + (missing.Length > 0 ? "; golden lacks " + string.Join(", ", missing) : "")
            + $"\nactual   ({actual.Length}) {Head(actual)}\nexpected ({expected.Length}) {Head(expected)}" + (same ? "" : "\n" + FirstDifference(actual, expected));
        return (same && missing.Length == 0, detail);
    }

    private static string Head(string text) => text.Length <= 400 ? text : text[..400] + "...";

    private static string FirstDifference(string a, string b)
    {
        var i = 0;
        while (i < a.Length && i < b.Length && a[i] == b[i]) i++;
        var from = Math.Max(0, i - 80);
        return $"first difference at {i}: actual ...{a.Substring(from, Math.Min(160, a.Length - from))} | expected ...{(b.StartsWith("sha256:", StringComparison.Ordinal) ? "(digest)" : b.Substring(from, Math.Min(160, Math.Max(0, b.Length - from))))}";
    }

    /// <summary>A run-specific directory written as &lt;root&gt; (the JSON-escaped form first), as the goldens hold it.</summary>
    public static string Normalize(string text, string root) =>
        text.Replace(root.Replace("\\", "\\\\"), "<root>", StringComparison.Ordinal).Replace(root, "<root>", StringComparison.Ordinal);

    /// <summary>
    /// Get-NCFixtureNodes: discovery nodes of scripts/fixtures/nightly/c1410-antiphon-listing.txt, as the
    /// [pscustomobject]s the driver built ({ ClassName, Namespace, Type, Method, Uid, Categories, Excluded }).
    /// </summary>
    public static List<PlainObject> FixtureNodes(int take)
    {
        var nodes = new List<PlainObject>();
        foreach (var line in File.ReadAllLines(Path.Combine(Repo, "scripts", "fixtures", "nightly", "c1410-antiphon-listing.txt")))
        {
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var fields = line.Split('|');
            var i = 0;
            foreach (var entry in fields[2].Split(','))
            {
                var eq = entry.IndexOf('=');
                string method;
                int count;
                if (eq >= 0) { method = entry[..eq]; count = int.Parse(entry[(eq + 1)..], CultureInfo.InvariantCulture); }
                else { method = "M" + i.ToString("0000", CultureInfo.InvariantCulture); count = int.Parse(entry, CultureInfo.InvariantCulture); }
                i++;
                for (var k = 0; k < count; k++)
                {
                    var cls = fields[0];
                    var bare = NightlyCensus.BareClassIdentity(cls);
                    var dot = bare.LastIndexOf('.');
                    object[] categories = fields[1] == "S" ? ["Slow"] : [];
                    nodes.Add(new PlainObject(("ClassName", cls), ("Namespace", bare[..dot]), ("Type", cls[(dot + 1)..]), ("Method", method),
                        ("Uid", cls + "." + method + "." + k.ToString(CultureInfo.InvariantCulture)), ("Categories", categories), ("Excluded", false)));
                    if (nodes.Count >= take) return nodes;
                }
            }
        }
        return nodes;
    }

    /// <summary>A fresh owned results directory under the temp directory (the C487 root the driver wrote into).</summary>
    public static string NewRoot() => OwnedTempRoot.CreateOwned();

    /// <summary>Releases a results directory, clearing the read-only and hidden attributes a case set.</summary>
    public static void DeleteRoot(string root)
    {
        if (Directory.Exists(root))
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true };
            foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos("*", options))
            {
                try { if ((entry.Attributes & (FileAttributes.ReadOnly | FileAttributes.Hidden)) != 0) entry.Attributes &= ~(FileAttributes.ReadOnly | FileAttributes.Hidden); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        OwnedTempRoot.Release(root);
    }

    /// <summary>[ordered]@{} (OrderedDictionary, case-insensitive keys).</summary>
    public static System.Collections.Specialized.OrderedDictionary Ordered(params (string Key, object? Value)[] entries)
    {
        var d = new System.Collections.Specialized.OrderedDictionary(StringComparer.CurrentCultureIgnoreCase);
        foreach (var (key, value) in entries) d.Add(key, value);
        return d;
    }

    /// <summary>@{} (Hashtable, case-insensitive keys).</summary>
    public static Hashtable Table(params (object Key, object? Value)[] entries)
    {
        var h = new Hashtable(StringComparer.CurrentCultureIgnoreCase);
        foreach (var (key, value) in entries) h.Add(key, value);
        return h;
    }

    public static PlainObject Obj(params (string Name, object? Value)[] entries) => new(entries.Select(e => (e.Name, (object)e.Value!)).ToArray());
}
