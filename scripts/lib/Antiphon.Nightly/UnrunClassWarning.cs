// CARD-2810: the release report names test classes with no Passed or Failed result in the last 14 days.
// The class list is the in-window profile discovery plus the exclusions. A method excluded on its own is
// named when the class otherwise has a result. An empty, missing or unreadable window says it could not
// judge, and no class is listed because a file could not be read. The warning is advisory.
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
            public int Missing;
            public int Total;
            public string Reason;
            public string Platform;
            public DateTime LastResult;
        }

        /// <summary>A windows exclusion is Linux-owed. Otherwise Linux-only wording wins, then a canary, then everything else.</summary>
        public static string Bucket(string reason) => Bucket(reason, null);

        public static string Bucket(string reason, string platform)
        {
            if (string.Equals(platform, "windows", StringComparison.Ordinal))
                return LinuxOnly;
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

        /// <summary>One block per reason that has a class. A long block names its count and the twenty oldest. Empty blocks are omitted.</summary>
        public static string Render(IEnumerable<ClassRow> classes, ISet<string> resulted)
        {
            var groups = new Dictionary<string, List<ClassRow>>(StringComparer.Ordinal);
            if (classes != null)
            {
                foreach (var row in classes)
                {
                    if (row == null || string.IsNullOrEmpty(row.Name)) continue;
                    if (row.Missing == 0 && resulted != null && resulted.Contains(row.Name)) continue;
                    var bucket = Known(row.Reason) ? row.Reason : Bucket(row.Reason, row.Platform);
                    if (!groups.TryGetValue(bucket, out var list)) groups[bucket] = list = new List<ClassRow>();
                    list.Add(row);
                }
            }
            if (groups.Count == 0) return "";
            var sb = new StringBuilder();
            sb.AppendLine(Heading);
            foreach (var bucket in new[] { LinuxOnly, OptInCanary, Other, NotSelected })
            {
                if (!groups.TryGetValue(bucket, out var list) || list.Count == 0) continue;
                list.Sort(CompareAge);
                sb.AppendLine(bucket);
                if (list.Count > 20)
                    sb.Append(list.Count).AppendLine(" classes");
                var shown = list.Count > 20 ? 20 : list.Count;
                for (var i = 0; i < shown; i++) AppendRow(sb, list[i]);
            }
            return sb.ToString();
        }

        /// <summary>
        /// Classes with no Passed or Failed result in the last 14 days. The census is the in-window
        /// profile discovery plus the exclusions. An empty, missing or unreadable window says it could not judge.
        /// </summary>
        public static string FromRelease(string releaseRoot, IEnumerable<AuthorityExclusion> exclusions, DateTimeOffset now)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(releaseRoot) || !Directory.Exists(releaseRoot))
                    return CouldNot("the release root is missing", 0, 0);
                var walk = new Walk();
                Collect(releaseRoot, walk);
                if (walk.UnreadableFiles > 0 || walk.UnreadableFolders > 0)
                    return CouldNot("the evidence could not be read", walk.UnreadableFiles, walk.UnreadableFolders);

                var resulted = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                var last = new Dictionary<string, DateTime>(StringComparer.Ordinal);
                var defined = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
                var profile = new HashSet<string>(StringComparer.Ordinal);
                var bad = 0;
                var open = 0;
                foreach (var path in walk.Trx)
                {
                    if (!TryWriteTime(path, out var written)) { bad++; continue; }
                    var inWindow = InWindow(written, now);
                    if (inWindow) open++;
                    if (!ReadTrx(path, inWindow ? resulted : null, last, written) && inWindow) bad++;
                }
                foreach (var path in walk.Discovery)
                {
                    if (!TryWriteTime(path, out var written) || !InWindow(written, now)) continue;
                    var census = path.EndsWith("-profile.discovery.json", StringComparison.OrdinalIgnoreCase) ? profile : null;
                    if (!ReadDiscovery(path, defined, census)) bad++;
                }
                if (bad > 0) return CouldNot("the evidence could not be read", bad, 0);
                if (open == 0) return CouldNot("no TRX in the last 14 days", 0, 0);
                var ran = new HashSet<string>(resulted.Keys, StringComparer.Ordinal);
                return Render(Rows(exclusions, resulted, defined, profile, last), ran);
            }
            catch (IOException) { return CouldNot("the evidence could not be read", 0, 0); }
            catch (UnauthorizedAccessException) { return CouldNot("the evidence could not be read", 0, 0); }
        }

        static string CouldNot(string reason, int files, int folders)
        {
            var fileWord = files == 1 ? "file" : "files";
            var folderWord = folders == 1 ? "folder" : "folders";
            return "could not judge: " + reason + " (" + files + " " + fileWord + ", " + folders + " " + folderWord + " unreadable)" + Environment.NewLine;
        }

        static IEnumerable<ClassRow> Rows(
            IEnumerable<AuthorityExclusion> exclusions,
            Dictionary<string, HashSet<string>> resulted,
            Dictionary<string, HashSet<string>> defined,
            HashSet<string> profile,
            Dictionary<string, DateTime> last)
        {
            var byName = new Dictionary<string, Acc>(StringComparer.Ordinal);
            if (exclusions != null)
            {
                foreach (var row in exclusions)
                {
                    if (row == null) continue;
                    var name = SimpleName(row.Class);
                    if (name.Length == 0) continue;
                    if (!byName.TryGetValue(name, out var acc))
                        byName[name] = acc = new Acc { Name = name, Bucket = Other, Rank = 2 };
                    var bucket = Bucket(row.Reason, row.Platform);
                    var rank = bucket == LinuxOnly ? 0 : bucket == OptInCanary ? 1 : 2;
                    if (rank < acc.Rank) { acc.Rank = rank; acc.Bucket = bucket; }
                    var methods = row.Methods;
                    if (methods == null || methods.Length == 0) acc.Whole = true;
                    else
                        foreach (var method in methods)
                            if (!string.IsNullOrEmpty(method)) acc.Listed.Add(method);
                }
            }
            foreach (var name in profile)
            {
                if (name.Length == 0 || byName.ContainsKey(name)) continue;
                if (resulted.ContainsKey(name)) continue;
                byName[name] = new Acc { Name = name, Bucket = NotSelected, Rank = 3, Whole = true };
            }
            foreach (var acc in byName.Values)
            {
                resulted.TryGetValue(acc.Name, out var ran);
                ran ??= Empty;
                defined.TryGetValue(acc.Name, out var found);
                found ??= Empty;
                last.TryGetValue(acc.Name, out var when);
                if (acc.Bucket == NotSelected)
                {
                    yield return new ClassRow { Name = acc.Name, Methods = found.Count, Reason = NotSelected, LastResult = when };
                    continue;
                }
                if (acc.Whole)
                {
                    if (ran.Count > 0) continue;
                    var count = found.Count > 0 ? found.Count : acc.Listed.Count;
                    yield return new ClassRow { Name = acc.Name, Methods = count, Reason = acc.Bucket, LastResult = when };
                    continue;
                }
                var missing = 0;
                foreach (var method in acc.Listed)
                    if (!ran.Contains(method)) missing++;
                if (missing == 0) continue;
                if (ran.Count == 0)
                {
                    var count = found.Count > 0 ? found.Count : acc.Listed.Count;
                    yield return new ClassRow { Name = acc.Name, Methods = count, Reason = acc.Bucket, LastResult = when };
                    continue;
                }
                var universe = new HashSet<string>(found, StringComparer.Ordinal);
                foreach (var method in acc.Listed) universe.Add(method);
                foreach (var method in ran) universe.Add(method);
                yield return new ClassRow
                {
                    Name = acc.Name, Missing = missing, Total = universe.Count, Reason = acc.Bucket, LastResult = when,
                };
            }
        }

        static bool ReadTrx(string path, Dictionary<string, HashSet<string>> resulted, Dictionary<string, DateTime> last, DateTime written)
        {
            XDocument doc;
            try { doc = XDocument.Load(path); }
            catch (Exception) { return false; }
            var methods = new Dictionary<string, (string Class, string Method)>(StringComparer.Ordinal);
            foreach (var test in Named(doc, "UnitTest"))
            {
                var id = Attr(test, "id");
                var method = Child(test, "TestMethod");
                if (method == null || id.Length == 0) continue;
                var cls = SimpleName(Attr(method, "className"));
                var name = Attr(method, "name");
                if (cls.Length > 0 && name.Length > 0) methods[id] = (cls, name);
            }
            foreach (var result in Named(doc, "UnitTestResult"))
            {
                var outcome = Attr(result, "outcome");
                if (outcome != "Passed" && outcome != "Failed") continue;
                var id = Attr(result, "testId");
                if (!methods.TryGetValue(id, out var hit)) continue;
                if (!last.TryGetValue(hit.Class, out var prior) || written > prior) last[hit.Class] = written;
                if (resulted == null) continue;
                if (!resulted.TryGetValue(hit.Class, out var set)) resulted[hit.Class] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(hit.Method);
            }
            return true;
        }

        static bool ReadDiscovery(string path, Dictionary<string, HashSet<string>> defined, HashSet<string> profile)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (!doc.RootElement.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array) return true;
                foreach (var node in nodes.EnumerateArray())
                {
                    if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty("type", out var type)) continue;
                    var cls = SimpleName(type.GetString());
                    var method = node.TryGetProperty("method", out var methodElement) ? methodElement.GetString() ?? "" : "";
                    if (cls.Length == 0 || method.Length == 0) continue;
                    if (!defined.TryGetValue(cls, out var set)) defined[cls] = set = new HashSet<string>(StringComparer.Ordinal);
                    set.Add(method);
                    if (profile != null) profile.Add(cls);
                }
                return true;
            }
            catch (Exception) { return false; }
        }

        static void Collect(string dir, Walk walk)
        {
            string[] files;
            string[] subs;
            try
            {
                files = Directory.GetFiles(dir);
                subs = Directory.GetDirectories(dir);
            }
            catch (IOException) { walk.UnreadableFolders++; return; }
            catch (UnauthorizedAccessException) { walk.UnreadableFolders++; return; }
            foreach (var file in files)
            {
                if (!TryWriteTime(file, out _)) { walk.UnreadableFiles++; continue; }
                var name = Path.GetFileName(file);
                if (name.EndsWith(".trx", StringComparison.OrdinalIgnoreCase)) walk.Trx.Add(file);
                else if (name.EndsWith(".discovery.json", StringComparison.OrdinalIgnoreCase)) walk.Discovery.Add(file);
            }
            foreach (var sub in subs) Collect(sub, walk);
        }

        static bool InWindow(DateTime written, DateTimeOffset now)
        {
            var at = now.UtcDateTime;
            return written >= at.AddDays(-WindowDays) && written <= at.AddDays(1);
        }

        static bool TryWriteTime(string path, out DateTime written)
        {
            try { written = File.GetLastWriteTimeUtc(path); return true; }
            catch (IOException) { written = default; return false; }
            catch (UnauthorizedAccessException) { written = default; return false; }
        }

        static void AppendRow(StringBuilder sb, ClassRow row)
        {
            if (row.Missing > 0)
            {
                sb.Append("- ").Append(row.Name).Append(": ").Append(row.Missing).Append(" of ").Append(row.Total).AppendLine(" methods without a result");
                return;
            }
            var word = row.Methods == 1 ? "method" : "methods";
            sb.Append("- ").Append(row.Name).Append(" (").Append(row.Methods).Append(' ').Append(word).Append(')').AppendLine();
        }

        static int CompareAge(ClassRow a, ClassRow b)
        {
            var time = a.LastResult.CompareTo(b.LastResult);
            return time != 0 ? time : string.CompareOrdinal(a.Name, b.Name);
        }

        static bool Known(string reason) =>
            reason == LinuxOnly || reason == OptInCanary || reason == Other || reason == NotSelected;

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

        static readonly HashSet<string> Empty = new HashSet<string>(StringComparer.Ordinal);

        sealed class Acc
        {
            public string Name;
            public string Bucket;
            public int Rank;
            public bool Whole;
            public HashSet<string> Listed = new HashSet<string>(StringComparer.Ordinal);
        }

        sealed class Walk
        {
            public List<string> Trx = new List<string>();
            public List<string> Discovery = new List<string>();
            public int UnreadableFiles;
            public int UnreadableFolders;
        }
    }
}
