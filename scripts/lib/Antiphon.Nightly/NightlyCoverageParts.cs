// Per-chunk pieces of the native suite verdict (nightly-coverage.ps1), compiled. Each returns what the named
// PowerShell code computed; the PowerShell copies were removed (the core is required, 2026-11-13).
using System;
using System.Collections.Generic;
using System.IO;

namespace Antiphon.Nightly
{
    public static class NightlyCoverageParts
    {
        /// <summary>
        /// Get-NightlyExpectedSkipRosterDigest: SHA-256 of the ordinally sorted "platform\ntest\nreasonClass\nreasonPrefix"
        /// lines, one per non-null entry. Null when an entry's reasonClass is invalid: the PowerShell body then
        /// raises its own error.
        /// </summary>
        public static string RosterDigest(object entries)
        {
            var lines = new List<string>();
            if (entries != null)
            {
                foreach (var entry in PsValue.AsArray(entries))
                {
                    if (entry == null) continue;
                    var reasonClass = ReasonClass(entry);
                    if (reasonClass == null) return null;
                    lines.Add(PsValue.Str(PsValue.Prop(entry, "platform")) + "\n" + PsValue.Str(PsValue.Prop(entry, "test")) + "\n"
                        + reasonClass + "\n" + PsValue.Str(PsValue.Prop(entry, "reasonPrefix")));
                }
            }
            var sorted = lines.ToArray();
            Array.Sort(sorted, StringComparer.Ordinal);
            return TestPhaseRecords.Sha256Text(sorted.Length > 0 ? string.Join("\n", sorted) : "");
        }

        // Get-NightlyExpectedSkipReasonClass, or null where it throws.
        private static string ReasonClass(object entry)
        {
            var value = "";
            var property = PsValue.Property(entry, "reasonClass", out var found);
            if (found) value = PsValue.Str(property);
            if (string.IsNullOrWhiteSpace(value)) return "platform";
            if (value != "platform" && value != "live-context") return null;
            return value;
        }

        /// <summary>@($rows | Where-Object { $null -ne $_ }).Count.</summary>
        public static int PresentCount(object[] rows)
        {
            if (rows == null) return 0;
            var count = 0;
            foreach (var row in rows) if (row != null) count++;
            return count;
        }

        /// <summary>
        /// Get-NightlyLatestDiagnosticLog for an existing directory: the test host's .diag file (TestHostDiagnosticLog),
        /// else the newest file, by LastWriteTimeUtc. Equal timestamps take the ordinally first full path. The removed
        /// body (95d43ee27da2 nightly-coverage.ps1) listed with Get-ChildItem, which on NTFS is name order and omits
        /// Hidden and System, then Sort-Object LastWriteTimeUtc -Descending, which keeps that order for equal
        /// times, so a.diag wins a tie with b.diag. Directory enumeration order is not that listing on Linux.
        /// "" when there is no such file or the directory cannot be listed (Get-ChildItem -ErrorAction
        /// SilentlyContinue listed nothing).
        /// </summary>
        public static string LatestDiagnosticLog(string directory)
        {
            try
            {
                var diag = TestHostDiagnosticLog(directory);
                if (diag.Length > 0) return diag;
                FileInfo newestAny = null;
                foreach (var file in Visible(directory))
                    if (PreferLatest(file, newestAny)) newestAny = file;
                return newestAny == null ? "" : newestAny.FullName;
            }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
        }

        /// <summary>The argument MTP 2.4+ adds to the test host it starts under a test-host controller.</summary>
        public const string TestHostControllerChildArgument = "--internal-testhostcontroller-pid";

        /// <summary>
        /// The .diag file the test host wrote: the one with the test framework line and the test node records. Since
        /// MTP 2.4 (TUnit 1.95), --report-trx runs the tests in a child process under a test-host controller, and both
        /// write a .diag file with the same prefix to the same directory. The controller's file has no records and
        /// usually finishes last. The child is the one whose logged command line carries
        /// --internal-testhostcontroller-pid. A run without a controller (discovery, no TRX) writes one file and no
        /// file carries the argument. So: the newest .diag that carries it, else the newest .diag. "" when there is
        /// none or the directory cannot be listed.
        /// </summary>
        public static string TestHostDiagnosticLog(string directory)
        {
            try
            {
                FileInfo newestChild = null, newestDiag = null;
                foreach (var file in Visible(directory))
                {
                    if (!string.Equals(file.Extension, ".diag", StringComparison.OrdinalIgnoreCase)) continue;
                    if (PreferLatest(file, newestDiag)) newestDiag = file;
                    if (IsControllerChild(file.FullName) && PreferLatest(file, newestChild)) newestChild = file;
                }
                var chosen = newestChild ?? newestDiag;
                return chosen == null ? "" : chosen.FullName;
            }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
        }

        /// <summary>
        /// The .diag files in a directory other than the test-host controller's own: every .diag when none of them was
        /// written by a controller child, else only the child logs. Ordinal name order.
        /// </summary>
        public static string[] TestHostDiagnosticLogs(string directory)
        {
            var diags = new List<string>();
            var children = new List<string>();
            foreach (var file in Visible(directory))
            {
                if (!string.Equals(file.Extension, ".diag", StringComparison.OrdinalIgnoreCase)) continue;
                diags.Add(file.FullName);
                if (IsControllerChild(file.FullName)) children.Add(file.FullName);
            }
            var chosen = (children.Count > 0 ? children : diags).ToArray();
            Array.Sort(chosen, StringComparer.Ordinal);
            return chosen;
        }

        // MTP logs the command line as about the tenth line ("Command line arguments: '...'"). A command line is at
        // most 32K UTF-16 characters on Windows, so the first 128 KiB always holds that whole line.
        private static bool IsControllerChild(string path)
        {
            string head;
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var buffer = new byte[(int)Math.Min(stream.Length, 128 * 1024)];
                    int read = 0, n;
                    while (read < buffer.Length && (n = stream.Read(buffer, read, buffer.Length - read)) > 0) read += n;
                    head = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
                }
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            const string label = "Command line arguments: ";
            int at = head.IndexOf(label, StringComparison.Ordinal);
            if (at < 0) return false;
            int end = head.IndexOf('\n', at);
            var line = end < 0 ? head.Substring(at) : head.Substring(at, end - at);
            return line.IndexOf(TestHostControllerChildArgument, StringComparison.Ordinal) >= 0;
        }

        private static IEnumerable<FileInfo> Visible(string directory)
        {
            foreach (var file in new DirectoryInfo(directory).GetFiles())
                if ((file.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0) yield return file;
        }

        // Equal LastWriteTimeUtc: the ordinally smaller full path. Same directory prefix, so this is name order.
        private static bool PreferLatest(FileInfo candidate, FileInfo current)
        {
            if (current == null) return true;
            var byTime = candidate.LastWriteTimeUtc.CompareTo(current.LastWriteTimeUtc);
            if (byTime != 0) return byTime > 0;
            return string.Compare(candidate.FullName, current.FullName, StringComparison.Ordinal) < 0;
        }
    }
}
