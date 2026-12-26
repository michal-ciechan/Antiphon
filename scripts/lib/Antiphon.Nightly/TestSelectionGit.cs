// CARD-1313: the git reads of the test selection, the rc project planner and the live-lane fingerprint. The 2026-11-22
// plan (unit 3) ported them from scripts/lib/test-selection.ps1 (Invoke-TestSelectionGit, Read-TestSelectionBlobBatch,
// Add-TestSelectionBlobPrefetch, Get-TestSelectionBlob), which is deleted.
//
// Each read runs git with the hardened environment of CheckpointProcessRunner (no inherited repository, index or config
// variables, no system or global config, no replace objects, no optional locks) and its -c settings (no fsmonitor, hooks,
// external diff or attributes file, no automatic gc or maintenance), 30 s per read; stdout is strict UTF-8 (a byte order
// mark is read as the reader detects it). The reads made here never run a filter or textconv driver (cat-file blob
// without --filters, show --no-textconv, ls-tree, diff --name-status, rev-parse, rev-list, merge-base, grep without
// --textconv), so the runner's driver lookup is not repeated. Fixture repositories that git add or commit use the runner
// itself (Invoke-C487FixtureGit, scripts/lib/c487-harness.ps1).
//
// Answers fixed by full commit ids are kept for the process: an object's type, a path's bytes at a commit, a recursive
// tree listing, a tree id, a committer time, a merge base and ancestry (both answers). A key is admitted only when every
// object argument is a full 40-character id, so HEAD, a branch, or an abbreviation is never stored. A missing object or
// any refusal is asked of git every time. Plain C#. ASCII only.
#nullable disable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Antiphon.Nightly
{
    /// <summary>One git read: the exit code, stdout and stderr as text, and whether it ran out of time (exit 128 then).</summary>
    public sealed class TestSelectionGitResult
    {
        /// <summary>git's exit code; 128 when the read timed out.</summary>
        public int Exit { get; init; }

        /// <summary>Standard output as strict UTF-8 text.</summary>
        public string Stdout { get; init; } = "";

        /// <summary>Standard error.</summary>
        public string Stderr { get; init; } = "";

        /// <summary>True when the read was stopped after TimeoutMilliseconds.</summary>
        public bool TimedOut { get; init; }
    }

    /// <summary>Invoke-TestSelectionGit and the batched blob reads.</summary>
    public static class TestSelectionGit
    {
        /// <summary>The time one read may take.</summary>
        public const int TimeoutMilliseconds = 30000;

        private const int OutputLimit = 16777216;
        private const int KeptLimit = 4194304;
        private const int KeptCount = 1024;

        private static readonly Regex FullSha = new Regex("^[0-9a-f]{40}$", RegexOptions.CultureInvariant);
        private static readonly Regex AnyCaseSha = new Regex("^[0-9a-fA-F]{40}$", RegexOptions.CultureInvariant);
        private static readonly Regex BlobAtCommit = new Regex("^[0-9a-fA-F]{40}:[^:]", RegexOptions.CultureInvariant);
        private static readonly Regex TreeOfCommit = new Regex(@"^[0-9a-f]{40}\^\{tree\}$", RegexOptions.CultureInvariant);
        private static readonly Regex BatchEntry = new Regex("^100(?:644|755) blob [0-9a-f]{40} +([0-9]+)\t(.+)$", RegexOptions.CultureInvariant);
        private static readonly ConcurrentDictionary<string, TestSelectionGitResult> Kept = new ConcurrentDictionary<string, TestSelectionGitResult>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, string> Prefetched = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);

        /// <summary>A read that must exit 0.</summary>
        public static TestSelectionGitResult Run(string root, string[] arguments) => Run(root, arguments, new[] { 0 });

        /// <summary>
        /// Invoke-TestSelectionGit: git with the arguments in root. A timeout or an exit outside allowedExit is refused
        /// (git-read-failed:&lt;first argument&gt;:&lt;exit or timed-out&gt;; git stderr is never part of the reason). Git's own
        /// message stays on the result's Stderr when returned. On refusal any message goes to standard error as one bounded line. More than
        /// 16 MiB of output is git-output-too-large.
        /// </summary>
        public static TestSelectionGitResult Run(string root, string[] arguments, int[] allowedExit)
        {
            arguments ??= Array.Empty<string>();
            allowedExit ??= new[] { 0 };
            var directory = Path.GetFullPath(root);
            var ancestry = arguments.Length == 4 && arguments[0] == "merge-base" && arguments[1] == "--is-ancestor" && FullSha.IsMatch(arguments[2]) && FullSha.IsMatch(arguments[3]);
            string key = null;
            if (ancestry || Fixed(arguments))
            {
                key = directory + "\0" + string.Join("\0", arguments);
                if (Kept.TryGetValue(key, out var kept) && Array.IndexOf(allowedExit, kept.Exit) >= 0) return kept;
            }
            var (exit, bytes, error, timedOut) = Execute(directory, arguments);
            if (timedOut || Array.IndexOf(allowedExit, exit) < 0)
            {
                if (!string.IsNullOrWhiteSpace(error))
                    Console.Error.WriteLine(OneLine("git-read " + First(arguments) + " " + error));
                throw new TestSelectionRefusal(Refusal(arguments, exit, timedOut));
            }
            if (bytes.Length > OutputLimit) throw new TestSelectionRefusal("git-output-too-large");
            string text;
            try { text = Decode(bytes, 0, bytes.Length); }
            catch (DecoderFallbackException) { throw new TestSelectionRefusal("git-output-undecodable:" + First(arguments)); }
            var result = new TestSelectionGitResult { Exit = exit, Stdout = text, Stderr = error };
            if (key != null && (exit == 0 || ancestry && exit == 1) && text.Length <= KeptLimit) Keep(Kept, key, result);
            return result;
        }

        private static string First(string[] arguments) => arguments.Length > 0 ? arguments[0] : "";

        // CARD-2737: a 30 s kill and a real git 128 both used to read as :128; timed-out names the kill. The reason is a
        // fixed token (live-lane status, release journals), so stderr, which varies by git version and can carry local
        // paths, stays out of it.
        internal static string Refusal(string[] arguments, int exit, bool timedOut) =>
            "git-read-failed:" + First(arguments) + ":" + (timedOut ? "timed-out" : exit.ToString(System.Globalization.CultureInfo.InvariantCulture));

        private static string OneLine(string error)
        {
            var text = string.Join(" ", error.Split((char[])null, StringSplitOptions.RemoveEmptyEntries));
            return text.Length <= 240 ? text : text.Substring(0, 240);
        }

        // A full cache starts again empty, so reads made late in a long process are still kept.
        private static void Keep<T>(ConcurrentDictionary<string, T> cache, string key, T value)
        {
            if (cache.Count >= KeptCount) cache.Clear();
            cache[key] = value;
        }

        // Reads whose answer is fixed by the full object ids they name. Each object argument has to be 40 hex characters
        // (a commit id, a blob id, or commit:path / commit^{tree}). HEAD, a branch name, and an abbreviation fail that
        // match, so an answer about a moving ref is never kept. The same arguments in the same repository always print
        // the same bytes, so one answer is kept per process.
        private static bool Fixed(string[] a) =>
            (a.Length == 5 && a[0] == "ls-tree" && a[1] == "-r" && a[2] == "-z" && a[3] == "--full-tree" && FullSha.IsMatch(a[4]))
            || (a.Length == 5 && a[0] == "ls-tree" && a[1] == "-r" && a[2] == "-z" && FullSha.IsMatch(a[3]) && a[4] == "--")
            || (a.Length == 2 && a[0] == "rev-parse" && TreeOfCommit.IsMatch(a[1]))
            || (a.Length == 4 && a[0] == "rev-parse" && a[1] == "--verify" && a[2] == "--quiet" && BlobAtCommit.IsMatch(a[3]))
            || (a.Length == 3 && a[0] == "merge-base" && FullSha.IsMatch(a[1]) && FullSha.IsMatch(a[2]))
            || (a.Length == 4 && a[0] == "show" && a[1] == "-s" && a[2] == "--format=%ct" && FullSha.IsMatch(a[3]))
            || (a.Length == 3 && a[0] == "cat-file" && (a[1] == "-t" && AnyCaseSha.IsMatch(a[2]) || a[1] == "blob" && (AnyCaseSha.IsMatch(a[2]) || BlobAtCommit.IsMatch(a[2]))));
        // Diffs between two commits are not kept: a diff walks every tree object between them, and a missing object
        // must still refuse the selection (C1313_InputRefusal).

        /// <summary>
        /// Read-TestSelectionBlobBatch: the text of many paths at one full commit id, two git processes per hundred paths
        /// (ls-tree -l gives each blob's size, one show writes their bytes back to back). A chunk with any mismatch is left
        /// out whole, a blob that does not decode on its own; the caller reads a path left out by itself.
        /// </summary>
        public static Dictionary<string, string> ReadBlobBatch(string root, string sha, string[] paths)
        {
            var texts = new Dictionary<string, string>(StringComparer.Ordinal);
            if (sha == null || !FullSha.IsMatch(sha)) return texts;
            var directory = Path.GetFullPath(root);
            var prefix = directory + "\0" + sha + "\0";
            var all = new List<string>();
            foreach (var path in paths ?? Array.Empty<string>())
                if (Prefetched.TryGetValue(prefix + path, out var known)) texts[path] = known;
                else all.Add(path);
            for (var at = 0; at < all.Count; at += 100)
            {
                var chunk = all.Skip(at).Take(100).ToArray();
                try
                {
                    var listing = Run(root, new[] { "--literal-pathspecs", "ls-tree", "-l", "-z", "--full-tree", sha, "--" }.Concat(chunk).ToArray()).Stdout;
                    var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
                    foreach (var entry in listing.Split('\0'))
                    {
                        if (entry.Length == 0) continue;
                        var match = BatchEntry.Match(entry);
                        if (!match.Success) throw new InvalidDataException("batch-entry-shape");
                        sizes[match.Groups[2].Value] = long.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                    }
                    long total = 0;
                    foreach (var path in chunk)
                    {
                        if (!sizes.TryGetValue(path, out var size)) throw new InvalidDataException("batch-entry-missing");
                        total += size;
                    }
                    if (sizes.Count != chunk.Length || total > OutputLimit) throw new InvalidDataException("batch-entry-count");
                    var (exit, bytes, _, timedOut) = Execute(directory, new[] { "show", "--no-textconv", "--no-color" }.Concat(chunk.Select(path => sha + ":" + path)).ToArray());
                    if (timedOut || exit != 0 || bytes.LongLength != total) throw new InvalidDataException("batch-show-failed");
                    var offset = 0;
                    var read = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var path in chunk)
                    {
                        var length = (int)sizes[path];
                        try { read[path] = Decode(bytes, offset, length); }
                        catch (DecoderFallbackException) { }
                        offset += length;
                    }
                    foreach (var (path, text) in read)
                    {
                        texts[path] = text;
                        if (text.Length <= KeptLimit) Keep(Prefetched, prefix + path, text);
                    }
                }
                catch (Exception)
                {
                    // Any fault leaves the whole chunk to single reads, as the PowerShell catch did.
                    foreach (var path in chunk) texts.Remove(path);
                }
            }
            return texts;
        }

        /// <summary>
        /// Add-TestSelectionBlobPrefetch: reads the paths at a full commit id in one batch and keeps the answered texts
        /// (up to 4 MiB each, 1024 at a time) for Blob. Fewer than two paths not yet kept are left to Blob.
        /// </summary>
        public static void Prefetch(string root, string sha, string[] paths)
        {
            if (sha == null || !FullSha.IsMatch(sha)) return;
            var prefix = Path.GetFullPath(root) + "\0" + sha + "\0";
            var missing = (paths ?? Array.Empty<string>()).Where(path => !Prefetched.ContainsKey(prefix + path)).ToArray();
            if (missing.Length < 2) return;
            ReadBlobBatch(root, sha, missing); // keeps each text it reads
        }

        /// <summary>Get-TestSelectionBlob: the text of path at sha (a prefetched text, else cat-file blob, which must exit 0).</summary>
        public static string Blob(string root, string sha, string path)
        {
            if (Prefetched.TryGetValue(Path.GetFullPath(root) + "\0" + sha + "\0" + path, out var text)) return text;
            return Run(root, new[] { "cat-file", "blob", sha + ":" + path }).Stdout;
        }

        /// <summary>Strict UTF-8 as the process reader decodes it: a byte order mark is detected and dropped.</summary>
        private static string Decode(byte[] bytes, int offset, int length)
        {
            using var reader = new StreamReader(new MemoryStream(bytes, offset, length, false), new UTF8Encoding(false, true), true);
            return reader.ReadToEnd();
        }

        private static (int Exit, byte[] Stdout, string Stderr, bool TimedOut) Execute(string directory, string[] arguments)
        {
            var start = new ProcessStartInfo("git")
            {
                WorkingDirectory = directory, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            };
            var nullPath = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
            foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_CONFIG", "GIT_CONFIG_PARAMETERS", "GIT_CONFIG_COUNT" }) start.Environment.Remove(name);
            start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
            start.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = nullPath;
            foreach (var setting in new[] { "core.fsmonitor=false", "core.hooksPath=" + nullPath, "diff.external=", "core.attributesFile=" + nullPath, "gc.auto=0", "maintenance.auto=false" })
            {
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add(setting);
            }
            foreach (var argument in arguments) start.ArgumentList.Add(argument ?? "");
            using var process = new Process { StartInfo = start };
            process.Start();
            // A saturated test-host pool cannot drain these pipes: CopyToAsync waits for a pool thread, the pipe
            // fills (~64 KiB), git blocks, and WaitForExit then reports a timeout that looks like exit 128.
            var output = new MemoryStream();
            var stdout = Task.Factory.StartNew(() => process.StandardOutput.BaseStream.CopyTo(output),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            var stderr = Task.Factory.StartNew(process.StandardError.ReadToEnd,
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            if (!process.WaitForExit(TimeoutMilliseconds))
            {
                try { process.Kill(true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
                try { process.WaitForExit(1000); } catch (InvalidOperationException) { }
                try { Task.WaitAll(new Task[] { stdout, stderr }, 1000); }
                catch (AggregateException) { } // A broken pipe during teardown must preserve the timeout refusal.
                return (128, Array.Empty<byte>(), stderr.IsCompletedSuccessfully ? stderr.Result : "", true);
            }
            if (!Task.WaitAll(new Task[] { stdout, stderr }, TimeoutMilliseconds))
                return (128, Array.Empty<byte>(), "git exited but its output did not drain within 30 seconds", true);
            return (process.ExitCode, output.ToArray(), stderr.Result, false);
        }
    }
}
