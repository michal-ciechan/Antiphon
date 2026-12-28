// CARD-2810: the release report names test classes with no Passed or Failed result in the last 14 days.
// The warning is advisory. A missing or unreadable TRX is evidence that is not there, and it never refuses publication.
// ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace Antiphon.Nightly
{
    /// <summary>The advisory list of test classes the release evidence did not actually run.</summary>
    public static class UnrunClassWarning
    {
        public const int WindowDays = 14;

        public const string LinuxOnly = "excluded on Windows as Linux-only";
        public const string OptInCanary = "opt-in canary";
        public const string Other = "other";
        public const string NotSelected = "not excluded, not selected or carried";

        public const string Heading = "Warning: test classes with no Passed or Failed result in the last 14 days. This does not block publication.";

        public sealed class ClassRow
        {
            public string Name;
            public int Methods;
            public string Reason;
        }

        /// <summary>Linux-only wording wins, then a canary or headed opt-in, then everything else.</summary>
        public static string Bucket(string reason)
        {
            reason = reason ?? "";
            if (reason.IndexOf("Linux-only", StringComparison.Ordinal) >= 0
                || reason.IndexOf("remains required on Linux", StringComparison.Ordinal) >= 0)
                return LinuxOnly;
            if (reason.IndexOf("canary", StringComparison.Ordinal) >= 0
                || reason.IndexOf("opt-in", StringComparison.Ordinal) >= 0
                || reason.IndexOf("OptIn", StringComparison.Ordinal) >= 0
                || reason.IndexOf("headed", StringComparison.Ordinal) >= 0)
                return OptInCanary;
            return Other;
        }

        /// <summary>One block per reason that has a class. A class with a real result is omitted. Empty buckets are omitted.</summary>
        public static string Render(IEnumerable<ClassRow> classes, ISet<string> resulted)
        {
            var groups = new Dictionary<string, List<ClassRow>>(StringComparer.Ordinal);
            if (classes != null)
            {
                foreach (var row in classes)
                {
                    if (row == null || string.IsNullOrEmpty(row.Name)) continue;
                    if (resulted != null && resulted.Contains(row.Name)) continue;
                    var bucket = Bucket(row.Reason);
                    if (!groups.TryGetValue(bucket, out var list)) groups[bucket] = list = new List<ClassRow>();
                    list.Add(row);
                }
            }
            if (groups.Count == 0) return "";
            var sb = new StringBuilder();
            sb.AppendLine(Heading);
            foreach (var bucket in new[] { LinuxOnly, OptInCanary, Other })
            {
                if (!groups.TryGetValue(bucket, out var list) || list.Count == 0) continue;
                list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                sb.AppendLine(bucket);
                foreach (var row in list)
                {
                    var word = row.Methods == 1 ? "method" : "methods";
                    sb.Append("- ").Append(row.Name).Append(" (").Append(row.Methods).Append(' ').Append(word).Append(')').AppendLine();
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// Classes the release excludes and that no in-window TRX recorded as Passed or Failed.
        /// No in-window TRX means there is nothing to warn about. Method counts come from the exclusion's method list,
        /// otherwise from in-window discovery nodes, otherwise zero.
        /// </summary>
        public static string FromRelease(string releaseRoot, IEnumerable<AuthorityExclusion> exclusions, DateTimeOffset now)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(releaseRoot) || !Directory.Exists(releaseRoot)) return "";
                var trx = new List<string>();
                var discovery = new List<string>();
                Collect(releaseRoot, trx, discovery);
                var open = new List<string>();
                foreach (var path in trx)
                    if (InWindow(path, now)) open.Add(path);
                if (open.Count == 0) return "";
                var resulted = new HashSet<string>(StringComparer.Ordinal);
                var defined = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                foreach (var path in open) ReadTrx(path, resulted);
                foreach (var path in discovery)
                    if (InWindow(path, now)) ReadDiscovery(path, defined);
                return Render(Rows(exclusions, resulted, defined), resulted);
            }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
        }

        static IEnumerable<ClassRow> Rows(IEnumerable<AuthorityExclusion> exclusions, HashSet<string> resulted, Dictionary<string, HashSet<string>> defined)
        {
            var byName = new Dictionary<string, Acc>(StringComparer.Ordinal);
            if (exclusions != null)
            {
                foreach (var row in exclusions)
                {
                    if (row == null) continue;
                    var name = SimpleName(row.Class);
                    if (name.Length == 0 || resulted.Contains(name)) continue;
                    if (!byName.TryGetValue(name, out var acc))
                        byName[name] = acc = new Acc { Name = name, Bucket = Other, Rank = 2 };
                    var bucket = Bucket(row.Reason);
                    var rank = bucket == LinuxOnly ? 0 : bucket == OptInCanary ? 1 : 2;
                    if (rank < acc.Rank) { acc.Rank = rank; acc.Bucket = bucket; }
                    var methods = row.Methods;
                    if (methods == null || methods.Length == 0) acc.Whole = true;
                    else
                        foreach (var method in methods)
                            if (!string.IsNullOrEmpty(method)) acc.Listed.Add(method);
                }
            }
            foreach (var acc in byName.Values)
            {
                int count;
                if (!acc.Whole && acc.Listed.Count > 0) count = acc.Listed.Count;
                else if (defined.TryGetValue(acc.Name, out var found) && found.Count > 0) count = found.Count;
                else count = acc.Listed.Count;
                yield return new ClassRow { Name = acc.Name, Methods = count, Reason = acc.Bucket };
            }
        }

        static void ReadTrx(string path, HashSet<string> resulted)
        {
            XDocument doc;
            try { doc = XDocument.Load(path); }
            catch (Exception) { return; }
            var methods = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var test in Named(doc, "UnitTest"))
            {
                var id = Attr(test, "id");
                var method = Child(test, "TestMethod");
                if (method == null || id.Length == 0) continue;
                var cls = SimpleName(Attr(method, "className"));
                if (cls.Length > 0) methods[id] = cls;
            }
            foreach (var result in Named(doc, "UnitTestResult"))
            {
                var outcome = Attr(result, "outcome");
                if (outcome != "Passed" && outcome != "Failed") continue;
                var id = Attr(result, "testId");
                if (methods.TryGetValue(id, out var cls)) resulted.Add(cls);
            }
        }

        static void ReadDiscovery(string path, Dictionary<string, HashSet<string>> defined)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (!doc.RootElement.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array) return;
                foreach (var node in nodes.EnumerateArray())
                {
                    if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty("type", out var type)) continue;
                    var cls = SimpleName(type.GetString());
                    var method = node.TryGetProperty("method", out var methodElement) ? methodElement.GetString() ?? "" : "";
                    if (cls.Length == 0 || method.Length == 0) continue;
                    if (!defined.TryGetValue(cls, out var set)) defined[cls] = set = new HashSet<string>(StringComparer.Ordinal);
                    set.Add(method);
                }
            }
            catch (Exception) { }
        }

        static void Collect(string dir, List<string> trx, List<string> discovery)
        {
            string[] files;
            string[] subs;
            try
            {
                files = Directory.GetFiles(dir);
                subs = Directory.GetDirectories(dir);
            }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                if (name.EndsWith(".trx", StringComparison.OrdinalIgnoreCase)) trx.Add(file);
                else if (name.EndsWith(".discovery.json", StringComparison.OrdinalIgnoreCase)) discovery.Add(file);
            }
            foreach (var sub in subs) Collect(sub, trx, discovery);
        }

        static bool InWindow(string path, DateTimeOffset now)
        {
            DateTime written;
            try { written = File.GetLastWriteTimeUtc(path); }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            var at = now.UtcDateTime;
            return written >= at.AddDays(-WindowDays) && written <= at.AddDays(1);
        }

        static string SimpleName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var text = raw.Trim();
            var comma = text.IndexOf(',');
            if (comma >= 0) text = text.Substring(0, comma).Trim();
            var paren = text.IndexOf('(');
            if (paren >= 0) text = text.Substring(0, paren).Trim();
            var dot = text.LastIndexOf('.');
            if (dot >= 0 && dot + 1 < text.Length) text = text.Substring(dot + 1).Trim();
            return text;
        }

        static IEnumerable<XElement> Named(XContainer parent, string name)
        {
            foreach (var element in parent.Descendants())
                if (element.Name.LocalName == name) yield return element;
        }

        static XElement Child(XElement parent, string name)
        {
            foreach (var element in parent.Elements())
                if (element.Name.LocalName == name) return element;
            return null;
        }

        static string Attr(XElement element, string name)
        {
            foreach (var attribute in element.Attributes())
                if (attribute.Name.LocalName == name) return attribute.Value ?? "";
            return "";
        }

        sealed class Acc
        {
            public string Name;
            public string Bucket;
            public int Rank;
            public bool Whole;
            public HashSet<string> Listed = new HashSet<string>(StringComparer.Ordinal);
        }
    }
}
