// CARD-2810: the results of one test-linux group on disk. A group's result.json is written once, in one piece, when the
// group ends. Its source is the group's TRX, or, when the host was stopped before it wrote one, the host's own diagnostic
// log. A method has its result when every case of it ended in one launch, or when a case failed (LinuxTestsSummary.Done).
// Plain C#. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;

namespace Antiphon.Nightly
{
    /// <summary>One case's result.</summary>
    public sealed class LinuxTestResult
    {
        /// <summary>The class as the host names it, constructor arguments included.</summary>
        public string Class { get; set; } = "";
        public string Method { get; set; } = "";

        /// <summary>Passed, Failed, NotExecuted, or another word the host gave.</summary>
        public string Outcome { get; set; } = "";

        /// <summary>The skip line of the host ("Skipped: ...").</summary>
        public string Skip { get; set; } = "";

        /// <summary>The first line of the failure.</summary>
        public string Message { get; set; } = "";

        /// <summary>0 when it is unknown.</summary>
        public double Seconds { get; set; }
    }

    /// <summary>How a launch ended.</summary>
    public static class LinuxGroupEnd
    {
        public const string Ended = "ended";
        public const string OutOfTime = "out of time";
        public const string Interrupted = "interrupted";
        public const string NoSlot = "no build slot";

        /// <summary>The command itself died during the group: a later part read what the group left.</summary>
        public const string Killed = "killed";
    }

    /// <summary>One launch and its results: result.json in the group's folder.</summary>
    public sealed class LinuxGroupResult
    {
        public int Part { get; set; }
        public string Group { get; set; } = "";
        public string Suite { get; set; } = "";
        public string Assembly { get; set; } = "";
        public string[] Classes { get; set; } = Array.Empty<string>();

        /// <summary>Its classes, or its only method.</summary>
        public string What { get; set; } = "";
        public double EstimatedSeconds { get; set; }
        public double LimitSeconds { get; set; }

        /// <summary>From the host's start to its end, without the wait for a slot.</summary>
        public double Seconds { get; set; }
        public string Ended { get; set; } = "";

        /// <summary>The host's exit code; null when the host did not end by itself.</summary>
        public int? Exit { get; set; }

        /// <summary>The host wrote its whole result file.</summary>
        public bool WholeFile { get; set; }

        /// <summary>One test alone after the lanes (LinuxTestGroup.SecondTry).</summary>
        public bool SecondTry { get; set; }

        /// <summary>How many of its tests lack a case's result here, and which ("Namespace.Class.Method").</summary>
        public int Unfinished { get; set; }
        public string[] WithoutResult { get; set; } = Array.Empty<string>();
        public LinuxTestResult[] Results { get; set; } = Array.Empty<LinuxTestResult>();
    }

    /// <summary>A test-linux run folder: its paths and its files.</summary>
    public static class LinuxTestsFolder
    {
        public const string ResultName = "result.json";
        public const string GroupName = "group.json";
        public const string TrxName = "tests.trx";
        public const string DiagnosticsName = "diagnostics";
        public const string OutputName = "output.log";

        // The host's own measure in a case's last record.
        private static readonly Regex Duration = new Regex(@"GlobalTiming = TimingInfo \{[^{}]*Duration = (?<time>[0-9.:]+) \}", RegexOptions.CultureInvariant);

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        public static string Part(string run, int part) => Path.Combine(run, "parts", part.ToString(System.Globalization.CultureInfo.InvariantCulture));
        public static string Group(string run, int part, string group) => Path.Combine(Part(run, part), "groups", group);

        /// <summary>The parts on disk, in order.</summary>
        public static int[] Parts(string run)
        {
            var parts = Path.Combine(run, "parts");
            if (!Directory.Exists(parts)) return Array.Empty<int>();
            return Directory.GetDirectories(parts).Select(path => int.TryParse(Path.GetFileName(path), out var number) ? number : 0)
                .Where(number => number > 0).OrderBy(number => number).ToArray();
        }

        /// <summary>
        /// Writes the whole file to disk beside its place and then moves it there, so a kill leaves the old file, the new
        /// file, or a .tmp that nothing reads.
        /// </summary>
        public static void Write(string path, object value) => WriteText(path, JsonSerializer.Serialize(value, Json));

        public static void WriteText(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temporary = path + ".tmp";
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(new UTF8Encoding(false).GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }

        /// <summary>The file's value, or null when there is none. A file that does not parse is a refusal.</summary>
        public static T Read<T>(string path) where T : class
        {
            if (!File.Exists(path)) return null;
            try { return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json); }
            catch (JsonException e) { throw new NightlyRefusal("unreadable " + path + ": " + e.Message); }
        }

        /// <summary>
        /// Every launch of every part. A launch that has group.json and no result.json was cut off with its command: what it
        /// left is read now and written as its result. Nobody saw the checkout at its end, so only its failures count.
        /// </summary>
        public static LinuxGroupResult[] Results(string run)
        {
            var all = new List<LinuxGroupResult>();
            foreach (var part in Parts(run))
            {
                var groups = Path.Combine(Part(run, part), "groups");
                if (!Directory.Exists(groups)) continue;
                foreach (var folder in Directory.GetDirectories(groups).OrderBy(path => path, StringComparer.Ordinal))
                {
                    LinuxGroupResult result;
                    try { result = Read<LinuxGroupResult>(Path.Combine(folder, ResultName)); }
                    catch (NightlyRefusal) { result = null; } // Not this command's write: the group's own files decide.
                    if (result == null)
                    {
                        var group = Read<LinuxTestGroup>(Path.Combine(folder, GroupName));
                        if (group == null) continue; // Cut off before the launch was written: it never started.
                        result = Collect(group, part, folder, LinuxGroupEnd.Killed, null, 0);
                    }
                    all.Add(result);
                }
            }
            return all.ToArray();
        }

        /// <summary>Reads what a launch left in its folder and writes it as the launch's result.json.</summary>
        public static LinuxGroupResult Collect(LinuxTestGroup group, int part, string folder, string ended, int? exit, double seconds)
        {
            var result = new LinuxGroupResult
            {
                Part = part, Group = group.Id, Suite = group.Suite, Assembly = group.Assembly, Classes = group.Classes,
                What = group.Tests.Length == 1 ? group.Tests[0].Class + "." + group.Tests[0].Method : string.Join(", ", group.Classes.Select(NightlyClassNames.Simple)),
                SecondTry = group.SecondTry, EstimatedSeconds = group.EstimatedSeconds, LimitSeconds = group.LimitSeconds, Seconds = Math.Round(seconds, 1), Ended = ended, Exit = exit,
            };
            var whole = FromTrx(Path.Combine(folder, TrxName));
            result.WholeFile = whole != null;
            result.Results = whole ?? FromLog(Path.Combine(folder, DiagnosticsName));
            var given = result.Results.ToLookup(row => NightlyClassNames.Bare(row.Class) + "." + row.Method, StringComparer.Ordinal);
            if (ended == LinuxGroupEnd.Killed) result.Results = result.Results.Where(row => row.Outcome == "Failed").ToArray();
            result.WithoutResult = group.Tests.Where(test => given[test.Class + "." + test.Method].Count() < test.Cases).Select(test => test.Class + "." + test.Method).ToArray();
            result.Unfinished = result.WithoutResult.Length;
            Write(Path.Combine(folder, ResultName), result);
            return result;
        }

        // The host writes the TRX when it ends. A missing or cut file answers null.
        private static LinuxTestResult[] FromTrx(string path)
        {
            if (!File.Exists(path)) return null;
            TrxIdentity[] rows;
            XmlDocument doc;
            try { rows = NightlyTrx.ReadIdentities(path, out doc); }
            catch (NightlyRefusal) { return null; }
            var details = doc.SelectNodes("//*[local-name()='UnitTestResult']").OfType<XmlElement>()
                .GroupBy(element => element.GetAttribute("testId"), StringComparer.OrdinalIgnoreCase).ToDictionary(same => same.Key, same => same.First(), StringComparer.OrdinalIgnoreCase);
            return rows.Select(row =>
            {
                var outcome = NightlyClassNames.NormalizedOutcome(row.Outcome);
                var element = details[row.TestId];
                return new LinuxTestResult
                {
                    Class = row.ClassName, Method = row.MethodName, Outcome = outcome,
                    Skip = outcome == "NotExecuted" ? row.DebugTrace : "",
                    Message = outcome == "Failed" ? FirstLine(element.SelectSingleNode(".//*[local-name()='ErrorInfo']/*[local-name()='Message']")?.InnerText) : "",
                    Seconds = Seconds(element.GetAttribute("duration")),
                };
            }).ToArray();
        }

        // The log of a host that was stopped. Its last record may be cut, but a record names its state only after its test, so
        // a state that can be read is one the host reported. A skipped case is not kept: its reason is not in every record.
        private static LinuxTestResult[] FromLog(string folder)
        {
            var path = Directory.Exists(folder) ? NightlyDiagnosticLog.Latest(folder) : null;
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return Array.Empty<LinuxTestResult>();
            var cases = new Dictionary<string, LinuxTestResult>(StringComparer.Ordinal);
            foreach (var record in NightlyDiagnostics.Records(File.ReadAllText(path)))
            {
                var property = NightlyDiagnostics.StateProperty(record);
                var state = NightlyDiagnostics.StateName(PsValue.Str(PsValue.Prop(property, "Name")));
                if (state != "Passed" && state != "Failed") continue;
                var node = PsValue.Prop(NightlyDiagnostics.ConvertRecord(record, state), "Node");
                if (node == null) continue;
                var uid = PsValue.Str(PsValue.Prop(node, "Uid"));
                if (cases.TryGetValue(uid, out var known) && known.Outcome == "Failed") continue;
                cases[uid] = new LinuxTestResult
                {
                    Class = PsValue.Str(PsValue.Prop(node, "ClassName")), Method = PsValue.Str(PsValue.Prop(node, "Method")), Outcome = state,
                    Message = state == "Failed" ? FirstLine(NightlyDiagnosticLog.FailureMessage(record, property) ?? Explanation(record, property)) : "",
                    Seconds = Seconds(Duration.Match(record).Groups["time"].Value),
                };
            }
            return cases.Values.ToArray();
        }

        private static double Seconds(string duration) =>
            TimeSpan.TryParse(duration, System.Globalization.CultureInfo.InvariantCulture, out var time) ? time.TotalSeconds : 0;

        // Where a cut record gives no exact message: the text from the explanation's start.
        private static string Explanation(string record, object property)
        {
            var text = record.Substring(Convert.ToInt32(PsValue.Prop(property, "ExplanationStart"), System.Globalization.CultureInfo.InvariantCulture));
            var end = text.IndexOf(", Exception = ", StringComparison.Ordinal);
            return end < 0 ? text : text.Substring(0, end);
        }

        private static string FirstLine(string text)
        {
            var line = (text ?? "").Split('\n').Select(part => part.Trim()).FirstOrDefault(part => part.Length > 0) ?? "";
            return line.Length > 300 ? line.Substring(0, 300) + "..." : line;
        }
    }
}
