#nullable enable

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Text.RegularExpressions;
using Antiphon.Nightly;

namespace Antiphon.Scripts
{
    /// <summary>
    /// CARD-2687 hotfix-check: read-only source equality of a reviewed fix commit F and a candidate H picked onto the
    /// running build R. It reads each commit's raw diff-tree once and compares them; it never restarts, snapshots,
    /// pushes, tags or changes a ref. Success proves source equality only, not review, compatibility or activation.
    /// Exit 0 one "hotfix-check: ok" line on stdout; 1 refused (one stderr line with a stable reason); 2 usage.
    /// </summary>
    internal static class HotfixCheckCommand
    {
        internal const string Name = "hotfix-check";
        internal const string Usage = "hotfix-check --repository <local-repo> --running <sha> --fix <sha> --candidate <sha>";

        private static readonly Regex FullSha = new("^[0-9a-f]{40}\\z", RegexOptions.CultureInvariant);
        private static readonly Regex RawRecord = new("^:([0-7]{6}) ([0-7]{6}) ([0-9a-f]{40}) ([0-9a-f]{40}) ([A-Z][0-9]*)\\z", RegexOptions.CultureInvariant);
        private static readonly Regex Identifier = new("^[A-Za-z][A-Za-z0-9_]*\\z", RegexOptions.CultureInvariant);

        internal static int Run(string[] args) => Execute(args[1..], Console.Out, Console.Error, ReadCommit);

        /// <summary>The raw diff-tree output of one commit: "&lt;id&gt; &lt;parents&gt;" LF, then NUL-framed raw records.</summary>
        internal static string ReadCommit(string repository, string commit) =>
            TestSelectionGit.Run(repository, new[]
            {
                "diff-tree", "-r", "-z", "--raw", "--no-abbrev", "--no-renames", "--no-ext-diff", "--no-textconv",
                "--ignore-submodules=none", "--pretty=format:%H%x20%P", commit, "--",
            }).Stdout;

        internal static int Execute(string[] args, TextWriter output, TextWriter error, Func<string, string, string> read)
        {
            string repository, running, fix, candidate;
            try
            {
                var parsed = NightlyArgs.Parse(args, new[] { "--repository", "--running", "--fix", "--candidate" }, Array.Empty<string>());
                repository = parsed.Required("--repository");
                running = parsed.Required("--running");
                fix = parsed.Required("--fix");
                candidate = parsed.Required("--candidate");
            }
            catch (NightlyUsageException)
            {
                return Refuse(error, "usage");
            }
            if (!FullSha.IsMatch(running) || !FullSha.IsMatch(fix) || !FullSha.IsMatch(candidate))
                return Refuse(error, "usage");

            // Check order: read F, F header, read H, H header, body equality, framing, edit shape, scope.
            var fixReason = Observe(read, repository, fix, out var fixParents, out var fixBody);
            if (fixReason != null) return Refuse(error, fixReason);
            if (!FullSha.IsMatch(fixParents)) return Refuse(error, "fix-parent");

            var candidateReason = Observe(read, repository, candidate, out var candidateParents, out var candidateBody);
            if (candidateReason != null) return Refuse(error, candidateReason);
            if (candidateParents != running) return Refuse(error, "candidate-parent");

            if (!string.Equals(fixBody, candidateBody, StringComparison.Ordinal)) return Refuse(error, "difference");

            // The bodies are equal, so the common body is validated once.
            var records = new List<(Match Raw, string Path)>();
            for (var at = 0; at < fixBody.Length;)
            {
                var headerEnd = fixBody.IndexOf('\0', at);
                if (headerEnd < 0) return Refuse(error, "framing");
                var pathEnd = fixBody.IndexOf('\0', headerEnd + 1);
                if (pathEnd < 0) return Refuse(error, "framing");
                var raw = RawRecord.Match(fixBody.Substring(at, headerEnd - at));
                var path = fixBody.Substring(headerEnd + 1, pathEnd - headerEnd - 1);
                if (!raw.Success || path.Length == 0) return Refuse(error, "framing");
                records.Add((raw, path));
                at = pathEnd + 1;
            }
            if (records.Count == 0) return Refuse(error, "framing");

            foreach (var (raw, _) in records)
                if (raw.Groups[5].Value != "M" || raw.Groups[1].Value != "100644" || raw.Groups[2].Value != "100644"
                    || raw.Groups[3].Value == raw.Groups[4].Value)
                    return Refuse(error, "edit");

            var paths = new List<string>();
            foreach (var (_, path) in records)
            {
                if (!Admitted(path)) return Refuse(error, "scope");
                paths.Add(path);
            }

            output.WriteLine("hotfix-check: ok running=" + running + " fix=" + fix + " fix-parent=" + fixParents + " candidate=" + candidate
                + " count=" + paths.Count + " scope=source-equality paths=" + string.Join(";", paths));
            return 0;
        }

        private static int Refuse(TextWriter error, string reason)
        {
            error.WriteLine("hotfix-check: refused reason=" + reason);
            return reason == "usage" ? 2 : 1;
        }

        // One read of one commit. The first line is "<id> <parents>" and must name the requested commit; the body is
        // everything after it. A failed, timed-out or unstartable read, or output without that line, is never proof
        // (its stderr is not printed). Returns the refusal reason, or null.
        private static string? Observe(Func<string, string, string> read, string repository, string commit, out string parents, out string body)
        {
            parents = body = "";
            string text;
            try { text = read(repository, commit); }
            catch (Exception e) when (e is TestSelectionRefusal or Win32Exception or IOException or ArgumentException) { return "git-unverifiable"; }
            var lf = text.IndexOf('\n');
            var space = lf < 0 ? -1 : text.IndexOf(' ', 0, lf);
            if (space < 0) return "git-unverifiable";
            if (text.Substring(0, space) != commit) return "identity";
            parents = text.Substring(space + 1, lf - space - 1);
            body = text.Substring(lf + 1);
            return null;
        }

        // Direct C# files of the service and interface directories, or direct *Store.cs files of the data directory.
        private static bool Admitted(string path) =>
            Direct(path, "server/Application/Services/", ".cs")
            || Direct(path, "server/Application/Interfaces/", ".cs")
            || Direct(path, "server/Infrastructure/Data/", "Store.cs");

        private static bool Direct(string path, string directory, string suffix) =>
            path.StartsWith(directory, StringComparison.Ordinal) && path.EndsWith(suffix, StringComparison.Ordinal)
            && path.Length > directory.Length + suffix.Length
            && Identifier.IsMatch(path.Substring(directory.Length, path.Length - directory.Length - suffix.Length));
    }
}
