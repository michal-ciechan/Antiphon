// Task 90a1d815: the diff-aware Antiphon.sln rule of the qualification selection (impacted-classes --release-uncapped, which
// qualification-plan-restart runs). Antiphon.sln is an allowlisted whole-impact path: it lists the projects a solution build
// compiles, so a change to it used to make every recut whole. Classify parses the solution at the old and the new SHA and
// compares the project sets and the solution configuration:
//   - a change that only ADDS projects (their Project blocks, their ProjectConfigurationPlatforms rows and their
//     NestedProjects rows) is not whole (rule sln-projects-added): the selection adds the test classes declared under each
//     added project's directory, and the hand table rows that glob Antiphon.sln keep selecting their guard classes;
//   - a REMOVED or MOVED project, a renamed project, a changed project type, GUID or project section, a changed or removed
//     configuration row of an existing project, a changed nesting of an existing project, a changed
//     SolutionConfigurationPlatforms, a changed or new solution-level section (SolutionProperties, ExtensibilityGlobals,
//     anything else) or a changed header is WHOLE, and the rule names what fired;
//   - text the parser cannot read (an unknown line, an unterminated block, a repeated GUID, key or section, no Global block)
//     is WHOLE (fail closed): sln-unparseable:<side>:<what>.
// Rule strings carry no comma and no whitespace (the restart summary joins reasons with commas). Plain C#. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Antiphon.Nightly
{
    /// <summary>One Project block of a solution: its type GUID, name, path (as written) and project GUID (upper case).</summary>
    public sealed class SolutionProject
    {
        public string Type { get; set; } = "";
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";
        public string Guid { get; set; } = "";

        /// <summary>The project's directory, forward slashes, no trailing slash ("" for a project at the root or a solution folder).</summary>
        public string Directory
        {
            get
            {
                var path = (Path ?? "").Replace('\\', '/');
                var slash = path.LastIndexOf('/');
                return slash <= 0 ? "" : path.Substring(0, slash);
            }
        }
    }

    /// <summary>The verdict for one solution change: whole or not, the rule that fired, and the added projects.</summary>
    public sealed class SolutionImpactResult
    {
        public bool Whole { get; set; }
        public string Rule { get; set; } = "";
        public IReadOnlyList<SolutionProject> Added { get; set; } = Array.Empty<SolutionProject>();

        public static SolutionImpactResult WholeBecause(string rule) => new SolutionImpactResult { Whole = true, Rule = rule };
    }

    public static class SolutionImpact
    {
        /// <summary>The solution file this rule classifies.</summary>
        public const string SolutionPath = "Antiphon.sln";

        public const string ProjectsAdded = "sln-projects-added";
        public const string NoProjectChange = "sln-no-project-change";

        private const string ProjectConfigurations = "ProjectConfigurationPlatforms";
        private const string Nested = "NestedProjects";

        private static readonly Regex ProjectLine = new Regex(
            "^Project\\(\"(?<type>\\{[0-9A-Fa-f-]{36}\\})\"\\)\\s*=\\s*\"(?<name>[^\"]*)\"\\s*,\\s*\"(?<path>[^\"]*)\"\\s*,\\s*\"(?<guid>\\{[0-9A-Fa-f-]{36}\\})\"$",
            RegexOptions.CultureInvariant);

        private static readonly Regex SectionLine = new Regex(@"^GlobalSection\((?<name>[^)]+)\)\s*=\s*(?<phase>\S+)$", RegexOptions.CultureInvariant);

        private static readonly Regex Unsafe = new Regex(@"[\s,]", RegexOptions.CultureInvariant);

        private sealed class Section
        {
            public string Phase = "";
            public Dictionary<string, string> Entries = new Dictionary<string, string>(StringComparer.Ordinal);
        }

        private sealed class Parsed
        {
            public List<string> Header = new List<string>();
            public Dictionary<string, SolutionProject> Projects = new Dictionary<string, SolutionProject>(StringComparer.Ordinal);
            public Dictionary<string, string> Bodies = new Dictionary<string, string>(StringComparer.Ordinal);
            public Dictionary<string, Section> Sections = new Dictionary<string, Section>(StringComparer.Ordinal);
        }

        private sealed class Unparseable : Exception
        {
            public Unparseable(string what) : base(what) { }
        }

        // A filtered Debug build keeps the solution's default Any CPU configuration and project mappings.
        internal const string DebugBuildPlatform = "Any CPU";

        internal static SolutionProject[] DebugBuildProjects(string text)
        {
            Parsed solution;
            try { solution = Parse(text); }
            catch (Unparseable) { return null; }
            const string configuration = "Debug|" + DebugBuildPlatform;
            if (!solution.Sections.TryGetValue("SolutionConfigurationPlatforms", out var configurations)
                || !configurations.Entries.ContainsKey(configuration)
                || !solution.Sections.TryGetValue(ProjectConfigurations, out var projects))
                return null;
            return solution.Projects.Values.Where(project =>
                projects.Entries.TryGetValue(project.Guid + "." + configuration + ".Build.0", out var build) && build == configuration
                && projects.Entries.TryGetValue(project.Guid + "." + configuration + ".ActiveCfg", out var active) && active == configuration).ToArray();
        }

        /// <summary>The verdict for the solution text at the old and the new SHA (null text: the file is missing there).</summary>
        public static SolutionImpactResult Classify(string oldText, string newText)
        {
            if (oldText == null) return SolutionImpactResult.WholeBecause("sln-unreadable:old");
            if (newText == null) return SolutionImpactResult.WholeBecause("sln-unreadable:new");
            Parsed before, after;
            try { before = Parse(oldText); }
            catch (Unparseable e) { return SolutionImpactResult.WholeBecause("sln-unparseable:old:" + e.Message); }
            try { after = Parse(newText); }
            catch (Unparseable e) { return SolutionImpactResult.WholeBecause("sln-unparseable:new:" + e.Message); }

            if (!before.Header.SequenceEqual(after.Header, StringComparer.Ordinal)) return SolutionImpactResult.WholeBecause("sln-header-changed");

            // Every existing project keeps its GUID, type, name, path and sections.
            foreach (var pair in before.Projects)
            {
                var old = pair.Value;
                if (!after.Projects.TryGetValue(pair.Key, out var now))
                {
                    var samePath = after.Projects.Values.FirstOrDefault(p => PathKey(p.Path) == PathKey(old.Path));
                    return SolutionImpactResult.WholeBecause((samePath != null ? "sln-project-guid-changed:" : "sln-project-removed:") + Safe(old.Name));
                }
                if (!string.Equals(old.Type, now.Type, StringComparison.Ordinal)) return SolutionImpactResult.WholeBecause("sln-project-type-changed:" + Safe(old.Name));
                if (PathKey(old.Path) != PathKey(now.Path)) return SolutionImpactResult.WholeBecause("sln-project-moved:" + Safe(old.Name));
                if (!string.Equals(old.Name, now.Name, StringComparison.Ordinal)) return SolutionImpactResult.WholeBecause("sln-project-renamed:" + Safe(old.Name));
                if (!string.Equals(before.Bodies[pair.Key], after.Bodies[pair.Key], StringComparison.Ordinal))
                    return SolutionImpactResult.WholeBecause("sln-project-section-changed:" + Safe(old.Name));
            }
            var added = after.Projects.Where(p => !before.Projects.ContainsKey(p.Key)).Select(p => p.Value).ToList();
            var addedGuids = new HashSet<string>(added.Select(p => p.Guid), StringComparer.Ordinal);
            // A new GUID at an existing project's path is that project re-identified, not an addition.
            foreach (var project in added)
                if (before.Projects.Values.Any(p => PathKey(p.Path) == PathKey(project.Path)))
                    return SolutionImpactResult.WholeBecause("sln-project-guid-changed:" + Safe(project.Name));

            foreach (var name in before.Sections.Keys.Union(after.Sections.Keys).OrderBy(n => n, StringComparer.Ordinal))
            {
                before.Sections.TryGetValue(name, out var was);
                after.Sections.TryGetValue(name, out var now);
                if (name == ProjectConfigurations || name == Nested)
                {
                    // A section the addition introduces starts empty; one the change drops loses rows of existing projects.
                    if (now == null) return SolutionImpactResult.WholeBecause(name == Nested ? "sln-nesting-changed" : "sln-project-configuration-changed");
                    if (was != null && was.Phase != now.Phase) return SolutionImpactResult.WholeBecause("sln-section-changed:" + name);
                    var rule = AddedRowsOnly(name, was, now, addedGuids);
                    if (rule != null) return SolutionImpactResult.WholeBecause(rule);
                    continue;
                }
                if (was == null || now == null || was.Phase != now.Phase || !SameEntries(was, now))
                    return SolutionImpactResult.WholeBecause((name == "SolutionConfigurationPlatforms" ? "sln-configuration-changed:" : "sln-property-changed:") + Safe(name));
            }
            return new SolutionImpactResult { Whole = false, Rule = added.Count > 0 ? ProjectsAdded : NoProjectChange, Added = added };
        }

        // Old rows stay exactly; a new row belongs to an added project (its key's GUID for a configuration row, its child
        // GUID for a nesting row). null when that holds, else the rule that fires.
        private static string AddedRowsOnly(string name, Section was, Section now, HashSet<string> addedGuids)
        {
            var fired = name == Nested ? "sln-nesting-changed" : "sln-project-configuration-changed";
            if (was != null)
                foreach (var row in was.Entries)
                    if (!now.Entries.TryGetValue(row.Key, out var value) || !string.Equals(value, row.Value, StringComparison.Ordinal))
                        return fired + ":" + Safe(row.Key);
            foreach (var row in now.Entries)
            {
                if (was != null && was.Entries.ContainsKey(row.Key)) continue;
                var guid = row.Key.Length >= 38 ? row.Key.Substring(0, 38).ToUpperInvariant() : "";
                var shaped = name == Nested ? row.Key.Length == 38 : row.Key.Length > 39 && row.Key[38] == '.';
                if (!shaped || !addedGuids.Contains(guid)) return fired + ":" + Safe(row.Key);
            }
            return null;
        }

        private static bool SameEntries(Section a, Section b) =>
            a.Entries.Count == b.Entries.Count && a.Entries.All(e => b.Entries.TryGetValue(e.Key, out var v) && string.Equals(v, e.Value, StringComparison.Ordinal));

        private static string PathKey(string path) => (path ?? "").Replace('\\', '/').Trim().ToLowerInvariant();

        private static string Safe(string text)
        {
            var value = Unsafe.Replace(text ?? "", "_");
            return value.Length == 0 ? "_" : value;
        }

        private static Parsed Parse(string text)
        {
            var parsed = new Parsed();
            var lines = text.TrimStart('\uFEFF').Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            var i = 0;
            // The header: everything before the first Project or Global line.
            while (i < lines.Count && !lines[i].StartsWith("Project(", StringComparison.Ordinal) && lines[i] != "Global")
            {
                if (lines[i].StartsWith("EndProject", StringComparison.Ordinal) || lines[i].StartsWith("GlobalSection", StringComparison.Ordinal)
                    || lines[i].StartsWith("End", StringComparison.Ordinal))
                    throw new Unparseable("line-" + (i + 1));
                parsed.Header.Add(lines[i]);
                i++;
            }
            if (parsed.Header.Count == 0 || !parsed.Header[0].StartsWith("Microsoft Visual Studio Solution File", StringComparison.Ordinal))
                throw new Unparseable("no-header");
            var globals = 0;
            while (i < lines.Count)
            {
                var line = lines[i];
                var project = ProjectLine.Match(line);
                if (project.Success)
                {
                    var entry = new SolutionProject
                    {
                        Type = project.Groups["type"].Value.ToUpperInvariant(), Name = project.Groups["name"].Value,
                        Path = project.Groups["path"].Value, Guid = project.Groups["guid"].Value.ToUpperInvariant(),
                    };
                    if (parsed.Projects.ContainsKey(entry.Guid)) throw new Unparseable("duplicate-guid");
                    var body = new StringBuilder();
                    i++;
                    while (i < lines.Count && lines[i] != "EndProject")
                    {
                        if (ProjectLine.IsMatch(lines[i]) || lines[i] == "Global") throw new Unparseable("unterminated-project");
                        body.Append(lines[i]).Append('\n');
                        i++;
                    }
                    if (i >= lines.Count) throw new Unparseable("unterminated-project");
                    parsed.Projects[entry.Guid] = entry;
                    parsed.Bodies[entry.Guid] = body.ToString();
                    i++;
                    continue;
                }
                if (line == "Global")
                {
                    if (++globals > 1) throw new Unparseable("duplicate-global");
                    i++;
                    while (i < lines.Count && lines[i] != "EndGlobal")
                    {
                        var section = SectionLine.Match(lines[i]);
                        if (!section.Success) throw new Unparseable("line-in-global");
                        var name = section.Groups["name"].Value.Trim();
                        if (parsed.Sections.ContainsKey(name)) throw new Unparseable("duplicate-section");
                        var rows = new Section { Phase = section.Groups["phase"].Value };
                        i++;
                        while (i < lines.Count && lines[i] != "EndGlobalSection")
                        {
                            var row = lines[i];
                            if (row == "EndGlobal" || row.StartsWith("GlobalSection(", StringComparison.Ordinal)) throw new Unparseable("unterminated-section");
                            var eq = row.IndexOf('=');
                            if (eq <= 0) throw new Unparseable("row-without-value");
                            var key = row.Substring(0, eq).Trim();
                            if (rows.Entries.ContainsKey(key)) throw new Unparseable("duplicate-key");
                            rows.Entries[key] = row.Substring(eq + 1).Trim();
                            i++;
                        }
                        if (i >= lines.Count) throw new Unparseable("unterminated-section");
                        parsed.Sections[name] = rows;
                        i++;
                    }
                    if (i >= lines.Count) throw new Unparseable("unterminated-global");
                    i++;
                    continue;
                }
                throw new Unparseable("line-" + (i + 1));
            }
            if (globals == 0) throw new Unparseable("no-global");
            return parsed;
        }
    }
}
