// The content of a build this cache keeps between tasks: one line per file, "<SHA-256>  ./<path>", ordinal by path, '/'
// separators, '\n' (the format sha256sum -c reads, so scripts/antiphon checks it without starting any kept code).
//
// A workspace slot's warm reset keeps bin-launcher/ (WorkspaceSlotResetPolicy), so a build outlives the task that made it.
// CliPublisher writes the list of a published folder (cli-content, inside it) and of the shared build (build.content,
// beside it); the first use after a reset compares the bytes with it (CliCache.Verified) and builds again on any
// difference: a changed, missing, added or half-written file. It finds damage and stray edits. It is no signature: every
// task of a runner has the same user, who can write the list too, as it can the kept bin/ and obj/. ASCII only.
#nullable disable
using System;
using System.IO;
using System.Linq;
using System.Text;

namespace Antiphon.CliLauncher
{
    /// <summary>The recorded content of a folder.</summary>
    public static class CliContent
    {
        /// <summary>The list of every file under a folder except the named ones at its top.</summary>
        public static string List(string folder, params string[] except)
        {
            var text = new StringBuilder();
            foreach (var (name, path) in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 })
                .Select(path => (Name: Path.GetRelativePath(folder, path).Replace('\\', '/'), Path: path))
                .Where(file => !except.Contains(file.Name, StringComparer.Ordinal))
                .OrderBy(file => file.Name, StringComparer.Ordinal))
                text.Append(CliIdentity.HashFile(path)).Append("  ./").Append(name).Append('\n');
            return text.ToString();
        }

        /// <summary>Records a folder's list at a path.</summary>
        public static void Write(string folder, string listPath, params string[] except) =>
            File.WriteAllText(listPath, List(folder, except), new UTF8Encoding(false));

        /// <summary>Whether a folder holds exactly the files and bytes the list at a path records. Without a list: no.</summary>
        public static bool Matches(string folder, string listPath, params string[] except)
        {
            try { return string.Equals(File.ReadAllText(listPath), List(folder, except), StringComparison.Ordinal); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return false; }
        }
    }
}
