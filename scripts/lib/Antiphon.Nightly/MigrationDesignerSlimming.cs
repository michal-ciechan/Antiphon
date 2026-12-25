// antiphon-scripts slim-migration-designers [--repo <dir>]: removes the target model copy (the BuildTargetModel override,
// about 750 KB and 19,000 lines in each designer, nearly all of what the migrations assembly compiled) from every EF
// migration in server/Migrations that does not need it (docs/database-migrations.md, "Add a migration"). A migration keeps
// its copy when:
// - it is one of the two newest: dotnet ef migrations remove rebuilds the snapshot from the second newest's model;
// - its Up has data operations (InsertData, UpdateData, DeleteData): EF reads their column types from the model;
// - the next migration's Down has them, because that Down runs on this migration's model.
// Without the copy EF builds an empty model, and every other migration's SQL is byte for byte the same (measured on all
// 109 migrations, 2026-12-23). MigrationTargetModelTests keeps the rule and checks the SQL of each migration while it
// still has its copy.
// The cut replaces the method, from its "/// <inheritdoc />" line to its closing brace, with one comment line. The
// attributes and the class stay, so EF still finds the migration, and the byte order mark and line endings are kept.
// Nothing is written unless every designer to change has the scaffolded shape. A designer that should keep its copy but
// has none is reported with the git command that restores it. Exit 0 done (changed or not), 1 a missing copy or an
// irregular designer (nothing written), 2 usage. Plain C#: no PowerShell types. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Antiphon.Nightly
{
    /// <summary>The slim-migration-designers command: which migrations keep their designer model copy, and the cut.</summary>
    public static class MigrationDesignerSlimming
    {
        /// <summary>The CLI's usage line.</summary>
        public const string Usage = "slim-migration-designers [--repo <dir>]";

        /// <summary>How many of the newest migrations always keep their copy.</summary>
        public const int KeepNewest = 2;

        /// <summary>The migrations folder, relative to the repository.</summary>
        public const string Folder = "server/Migrations";

        /// <summary>The scaffolded first line of the model copy.</summary>
        public const string Method = "        protected override void BuildTargetModel(ModelBuilder modelBuilder)";

        /// <summary>The line that replaces the copy. It does not name the method, so git log -S finds the commit that cut it.</summary>
        public const string Marker = "        // The target model copy was cut by slim-migration-designers (docs/database-migrations.md).";

        private const string Doc = "        /// <inheritdoc />";
        private const string Down = "protected override void Down(MigrationBuilder migrationBuilder)";
        private const string Suffix = ".Designer.cs";
        private static readonly Regex DataOperation = new Regex(@"\b(?:InsertData|UpdateData|DeleteData)\s*\(", RegexOptions.CultureInvariant);
        private static readonly byte[] Bom = { 0xEF, 0xBB, 0xBF };

        /// <summary>One migration's designer: whether it has a model copy, and why it keeps one (null: it does not need one).</summary>
        public sealed class Designer
        {
            /// <summary>The migration ID, the designer's file name without .Designer.cs.</summary>
            public string Id { get; init; }

            /// <summary>The designer's full path.</summary>
            public string Path { get; init; }

            /// <summary>Whether the designer has the model copy now.</summary>
            public bool HasModel { get; init; }

            /// <summary>Why the migration keeps its copy, or null when it does not need one.</summary>
            public string KeepReason { get; init; }
        }

        /// <summary>Runs the command: the arguments after its name, the CLI's checkout and current directory.</summary>
        public static int Run(IReadOnlyList<string> arguments, string checkout, string currentDirectory, IFileSystem files,
            TextWriter output, TextWriter error)
        {
            var flags = NightlyArgs.Parse(arguments, new[] { "--repo" }, Array.Empty<string>());
            var repo = flags.Value("--repo", "");
            var root = string.IsNullOrWhiteSpace(repo) ? checkout : Path.GetFullPath(repo, currentDirectory);
            var folder = Path.Combine(root, Folder.Replace('/', Path.DirectorySeparatorChar));
            if (!files.Directory.Exists(folder))
            {
                error.WriteLine("slim-migration-designers: " + folder + " does not exist");
                return 1;
            }

            var plan = Plan(files, folder);
            var failed = false;
            foreach (var designer in plan.Where(d => d.KeepReason != null && !d.HasModel))
            {
                var path = Folder + "/" + designer.Id + Suffix;
                error.WriteLine("slim-migration-designers: " + designer.Id + " needs its model copy (" + designer.KeepReason
                    + ") but has none. Restore it from the commit before the cut: git checkout \"$(git log -1 --format=%H -S BuildTargetModel -- "
                    + path + ")~1\" -- " + path);
                failed = true;
            }

            var cuts = new List<(Designer Designer, byte[] Before, byte[] After)>();
            foreach (var designer in plan.Where(d => d.KeepReason == null && d.HasModel))
            {
                var before = files.File.ReadAllBytes(designer.Path);
                var after = Cut(before);
                if (after == null)
                {
                    error.WriteLine("slim-migration-designers: " + designer.Id + Suffix + " is not in the scaffolded shape (one "
                        + Method.Trim() + " after its doc line, ending the class)");
                    failed = true;
                    continue;
                }
                cuts.Add((designer, before, after));
            }

            if (failed)
            {
                error.WriteLine("slim-migration-designers: nothing was written");
                return 1;
            }

            foreach (var (designer, before, after) in cuts)
            {
                files.File.WriteAllBytes(designer.Path, after);
                output.WriteLine("cut " + designer.Id + " (" + ((before.Length - after.Length) / 1024) + " KB)");
            }

            var kept = plan.Where(d => d.KeepReason != null).ToList();
            output.WriteLine("slim-migration-designers: " + kept.Count + " of " + plan.Count + " migrations keep a model copy ("
                + string.Join("; ", kept.Select(d => d.Id + ": " + d.KeepReason)) + "); cut " + cuts.Count + " now");
            return 0;
        }

        /// <summary>The folder's designers in ID order, each with whether it keeps its model copy.</summary>
        public static IReadOnlyList<Designer> Plan(IFileSystem files, string folder)
        {
            var paths = files.Directory.GetFiles(folder, "*" + Suffix)
                .OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal).ToList();
            var ids = paths.Select(p => Path.GetFileName(p).Substring(0, Path.GetFileName(p).Length - Suffix.Length)).ToList();
            var bodies = ids.Select(id => Split(files, Path.Combine(folder, id + ".cs"))).ToList();
            var designers = new List<Designer>();
            for (var i = 0; i < ids.Count; i++)
            {
                string reason = null;
                if (i >= ids.Count - KeepNewest)
                    reason = "one of the " + KeepNewest + " newest";
                else if (DataOperation.IsMatch(bodies[i].Up))
                    reason = "its Up has data operations";
                else if (DataOperation.IsMatch(bodies[i + 1].Down))
                    reason = "the Down of " + ids[i + 1] + " has data operations";
                var text = Encoding.UTF8.GetString(files.File.ReadAllBytes(paths[i]));
                designers.Add(new Designer
                {
                    Id = ids[i],
                    Path = paths[i],
                    HasModel = Lines(text).Contains(Method, StringComparer.Ordinal),
                    KeepReason = reason,
                });
            }
            return designers;
        }

        /// <summary>The designer without its model copy, or null when it is not in the scaffolded shape.</summary>
        public static byte[] Cut(byte[] designer)
        {
            var bom = designer.Length >= 3 && designer.Take(3).SequenceEqual(Bom);
            var text = Encoding.UTF8.GetString(designer, bom ? 3 : 0, designer.Length - (bom ? 3 : 0));
            var newline = text.Contains("\r\n") ? "\r\n" : "\n";
            var lines = text.Split(newline);
            var starts = Enumerable.Range(0, lines.Length).Where(i => lines[i] == Method).ToList();
            if (starts.Count != 1 || starts[0] < 1 || starts[0] + 1 >= lines.Length || lines[starts[0] - 1] != Doc || lines[starts[0] + 1] != "        {")
                return null;
            var end = lines.Length - 1;
            while (end > starts[0] && lines[end] != "        }") end--;
            var tail = lines.Skip(end + 1).ToList();
            while (tail.Count > 0 && tail[^1].Length == 0) tail.RemoveAt(tail.Count - 1);
            if (end <= starts[0] + 1 || !tail.SequenceEqual(new[] { "    }", "}" }, StringComparer.Ordinal))
                return null;
            var kept = lines.Take(starts[0] - 1).Append(Marker).Concat(lines.Skip(end + 1));
            var bytes = Encoding.UTF8.GetBytes(string.Join(newline, kept));
            return bom ? Bom.Concat(bytes).ToArray() : bytes;
        }

        private static (string Up, string Down) Split(IFileSystem files, string migration)
        {
            if (!files.File.Exists(migration)) return ("", "");
            var text = files.File.ReadAllText(migration);
            var down = text.IndexOf(Down, StringComparison.Ordinal);
            return down < 0 ? (text, "") : (text.Substring(0, down), text.Substring(down));
        }

        private static string[] Lines(string text) => text.Replace("\r\n", "\n").Split('\n');
    }
}
