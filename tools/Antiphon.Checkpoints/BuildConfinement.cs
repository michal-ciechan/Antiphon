using Antiphon.HostCleanup.Checkpoints;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Antiphon.Checkpoints;

// Builds have a clean tracked baseline. Settlement detects changes and never
// writes to the worktree or index. Output redirection reduces accidental writes;
// arbitrary MSBuild targets remain capable of changing source and are reported.
public static class BuildConfinement
{
    public const int WalkCap = 500;
    private static readonly HashSet<string> IsolationKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "OutputPath", "OutDir", "BaseOutputPath", "BaseIntermediateOutputPath",
        "MSBuildProjectExtensionsPath", "ArtifactsPath", "UseArtifactsOutput",
    };

    // Covered holds the ledger stamps taken before the build slot; those paths are checked at admission
    // and after release, so Settle does not re-stamp them or report them as new.
    public sealed record Baseline(
        string Head,
        string Repository,
        Dictionary<string, string> Entries,
        Dictionary<string, string> Untracked,
        Dictionary<string, string> Content,
        IReadOnlyDictionary<string, string>? Covered = null);

    // CARD-1241: tracked, untracked and ignored files outside the row's write roots, stamped before
    // the build slot is taken, re-checked by AdmitLedger once it is granted and verified by VerifyLedger
    // after it is released. Stats holds each entry's LedgerStat, read before its hash; RacyFrom is the
    // capture start minus RacyWindow, in LedgerStat.Now() units. Stat reads the stamps at capture and at admission;
    // Stamp reads an entry's content stamp at capture, admission and verification (CARD-1358 seam).
    public sealed record Ledger(
        string Repository,
        string Head,
        IReadOnlyList<string> Roots,
        IReadOnlySet<string> Tracked,
        Dictionary<string, string> Files,
        Dictionary<string, LedgerStat> Stats,
        long RacyFrom,
        Func<string, LedgerStat> Stat,
        Func<string, string> Stamp) : IBuildLedger;

    public sealed record Admission(Settlement Settlement, int Hashed);

    // A second write inside one file-system timestamp tick can leave the stat stamp equal, so an entry
    // whose mtime or ctime is this close to the capture is hashed at admission whatever its stat says.
    public const long RacyWindow = 2_000_000_000;

    public sealed record LedgerCapture(Ledger? Value, string? Refusal, string Detail)
    {
        public static LedgerCapture None { get; } = new(null, null, "");
    }

    public sealed record Settlement(string? Kind, string Detail, IReadOnlyList<string> Paths);

    public readonly record struct OutputLayout(string Owned, string Artifacts);

    public sealed record Prepared(
        string? Refusal,
        string Detail,
        IReadOnlyList<string> Arguments,
        Baseline? Baseline)
    {
        // The full paths of every project the graph walk evaluated, the entry project first; empty unless the walk
        // ran and succeeded. Test-facing only: the build does not read it.
        internal IReadOnlyList<string> EvaluatedProjects { get; init; } = [];
    }

    public static string? ReportedRefusal(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.StartsWith("refused:", StringComparison.Ordinal))
                return line;
        }

        return null;
    }

    public static OutputLayout LayoutFor(string workingDirectory, string project, string relativeOutput)
    {
        var projectFull = Path.GetFullPath(Path.IsPathRooted(project) ? project : Path.Combine(workingDirectory, project));
        var projectDir = ProjectWriteRoots.DirectoryOf(projectFull);
        if (string.IsNullOrEmpty(projectDir))
            projectDir = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory;
        var owned = AbsoluteOutput(projectDir, relativeOutput);
        return new OutputLayout(owned, owned.TrimEnd('/') + "/artifacts");
    }

    public static LedgerCapture CaptureLedger(string workingDirectory, IReadOnlyList<string> arguments, Func<string, LedgerStat>? stat = null,
        Func<string, string>? stamp = null)
    {
        stat ??= LedgerStat.Of;
        stamp ??= Stamp;
        if (!TryFindOutput(arguments, out var outputValue) || !TryFindProject(arguments, out var project))
            return LedgerCapture.None;
        // Only git reads and file stamps run here: one driver lookup for all of them (DriverSettingsScope).
        using var drivers = CheckpointProcessRunner.DriverSettingsScope();
        var repo = Git(workingDirectory, ["rev-parse", "--show-toplevel"]);
        if (repo.Error is not null || repo.Exit != 0 || string.IsNullOrWhiteSpace(repo.Stdout))
            return RefuseLedger(repo.Error ?? "git-toplevel");
        var repository = repo.Stdout.Trim();
        var head = Git(repository, ["rev-parse", "HEAD"]);
        if (head.Error is not null || head.Exit != 0 || string.IsNullOrWhiteSpace(head.Stdout))
            return RefuseLedger(head.Error ?? "git-head");
        var racyFrom = LedgerStat.Now() - RacyWindow;
        var listed = Git(repository, ["ls-files", "-z", "-s"]);
        if (listed.Error is not null || listed.Exit != 0)
            return RefuseLedger(listed.Error ?? "git-ls-files");
        var entries = ParseIndex(listed.Stdout);
        if (entries.Error is not null || entries.Value is null)
            return RefuseLedger(entries.Error ?? "index-record");
        var untracked = ListUntracked(repository);
        if (untracked.Error is not null || untracked.Value is null)
            return RefuseLedger(untracked.Error ?? "git-ls-files");

        var roots = WriteRoots(repository, workingDirectory, project, outputValue);
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var stats = new Dictionary<string, LedgerStat>(StringComparer.Ordinal);
        foreach (var path in entries.Value.Keys)
        {
            if (UnderRoots(path, roots)) continue;
            stats[path] = stat(Combine(repository, path));
            var value = stamp(Combine(repository, path));
            if (IsUnreadable(value)) return RefuseLedger("tracked-unreadable\n" + UnreadableLine(path, ReasonOf(value)));
            files[path] = value;
        }

        foreach (var path in untracked.Value)
        {
            if (UnderRoots(path, roots)) continue;
            stats[path] = stat(Combine(repository, path));
            files[path] = stamp(Combine(repository, path));
            // Stop when the first read deadline expires. A partial ledger cannot admit a build.
            if (ReadDeadlineExpired(files[path]))
                return new LedgerCapture(null, "unreadable", CapturedUnreadable(repository, head.Stdout.Trim(), files).Detail);
        }
        var tracked = new HashSet<string>(entries.Value.Keys, StringComparer.Ordinal);
        return new LedgerCapture(new Ledger(repository, head.Stdout.Trim(), roots, tracked, files, stats, racyFrom, stat, stamp), null, "");
    }

    // Review 06ff09f8 D1: the scheduler calls this once the build slot is granted, before the build starts.
    // Default (stat) mode skips an entry's hash when its recorded stamp has a file identity and a change time
    // (stat_without_a_change_time_hashes_each_entry_at_admission), its mtime and ctime are older than RacyWindow
    // (entry_modified_just_before_the_ledger_is_hashed_when_the_slot_is_granted,
    // entry_with_a_change_time_inside_the_racy_window_is_hashed_at_admission) and the stamp is unchanged
    // (unchanged_ledger_entries_are_not_hashed_when_the_slot_is_granted). The portable stamp has neither identity nor
    // change time, so it is hashed (entry_modified_just_before_the_ledger_is_hashed_when_the_slot_is_granted).
    // A change that moves the stamp is refused before launch
    // (file_changed_during_the_slot_wait_and_restored_by_the_build_is_refused_before_launch,
    // rewrite_keeping_size_and_mtime_on_the_real_file_system_is_refused_before_launch).
    // Limit (Review 9f1c8a2e D1): in default mode a non-output file changed during the slot wait through a shared
    // memory mapping, or by any writer that does not update the ctime, is not detected here; if the build then writes
    // the old bytes back, VerifyLedger after release sees no difference. VerifyLedger reports a difference still
    // present after release. Strict mode hashes each entry whatever its stat, the in-slot cost the stat rule avoids
    // (shared_mapping_style_change_with_an_unchanged_stat_is_refused_at_admission_only_in_strict_mode,
    // strict_admission_hash_in_the_manifest_refuses_the_build_before_launch).
    // CARD-1358 D-3: an entry whose recorded stamp is unreadable is unprovable whatever its stat says, so it is
    // reported without a hash; the others compare as before.
    public static Admission AdmitLedger(Ledger ledger, bool strict = false)
    {
        var changed = new List<string>();
        var unreadable = new Dictionary<string, string>(StringComparer.Ordinal);
        var hashed = 0;
        foreach (var pair in ledger.Files)
        {
            if (IsUnreadable(pair.Value))
            {
                unreadable[pair.Key] = ReasonOf(pair.Value);
                continue;
            }
            var full = Combine(ledger.Repository, pair.Key);
            if (!strict && ledger.Stats.TryGetValue(pair.Key, out var recorded) && recorded.HasIdentityAndChangeTime
                && recorded.Modified < ledger.RacyFrom && recorded.Changed < ledger.RacyFrom
                && recorded.Matches(ledger.Stat(full)))
                continue;
            hashed++;
            Compare(pair.Key, pair.Value, ledger.Stamp(full), changed, unreadable);
        }
        return new Admission(Classify(ledger.Repository, ledger.Head, changed, unreadable, ledger.Tracked.Contains, _ => false), hashed);
    }

    public static Settlement VerifyLedger(Ledger ledger, int parallelism = 1)
    {
        var entries = ledger.Files.ToArray();
        var after = new string?[entries.Length];
        void Read(int index)
        {
            var entry = entries[index];
            if (!IsUnreadable(entry.Value))
                after[index] = ledger.Stamp(Combine(ledger.Repository, entry.Key));
        }

        // Keep the complete content check after slot release. A warm compiler leaves
        // enough time for this scan to dominate, especially with retained build products.
        if (parallelism > 1)
            Parallel.For(0, entries.Length, new ParallelOptions { MaxDegreeOfParallelism = parallelism }, Read);
        else
            for (var index = 0; index < entries.Length; index++) Read(index);

        var changed = new List<string>();
        var unreadable = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < entries.Length; index++)
        {
            var pair = entries[index];
            if (after[index] is not { } current)
                unreadable[pair.Key] = ReasonOf(pair.Value);
            else
                Compare(pair.Key, pair.Value, current, changed, unreadable);
        }
        return Classify(ledger.Repository, ledger.Head, changed, unreadable, ledger.Tracked.Contains, _ => false);
    }

    // CARD-1358 D-3: a current stamp the reader refused is unprovable, not a change; a readable stamp that differs is a change.
    private static void Compare(string path, string recorded, string current, ICollection<string> changed, Dictionary<string, string> unreadable)
    {
        if (IsUnreadable(current))
            unreadable[path] = ReasonOf(current);
        else if (!string.Equals(current, recorded, StringComparison.Ordinal))
            changed.Add(path);
    }

    private static LedgerCapture RefuseLedger(string detail) =>
        new(null, "tracked-snapshot", "refused: tracked-snapshot\n" + detail + "\n");

    // The owned layout plus bin-<id>/ and obj/ beside each statically visible project, as
    // repository-relative prefixes. A root outside the repository adds no prefix.
    private static List<string> WriteRoots(string repository, string workingDirectory, string project, string outputValue)
    {
        var directories = new List<string> { LayoutFor(workingDirectory, project, outputValue).Owned };
        if (ProjectWriteRoots.TryCollect(workingDirectory, project, outputValue, out var collected) is null)
            directories.AddRange(collected);
        var top = Path.GetFullPath(repository).Replace('\\', '/').TrimEnd('/') + "/";
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var prefixes = new List<string>();
        foreach (var directory in directories)
        {
            var slash = Path.GetFullPath(directory).Replace('\\', '/').TrimEnd('/') + "/";
            if (slash.Length > top.Length && slash.StartsWith(top, comparison))
                prefixes.Add(slash[top.Length..]);
        }

        return prefixes;
    }

    private static bool UnderRoots(string relative, IReadOnlyList<string> roots)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var root in roots)
            if (relative.StartsWith(root, comparison))
                return true;
        return false;
    }

    public static Prepared Prepare(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken,
        Ledger? ledger = null,
        int graphEvaluationParallelism = 1,
        Func<string, string>? stamp = null,
        CheckpointCleanupContext? outputContext = null,
        IProjectGraphEvaluator? graphEvaluator = null) =>
        Prepare(workingDirectory, arguments, environment, cancellationToken, ledger, graphEvaluationParallelism, stamp, outputContext,
            headSource: false, graphEvaluator);

    internal static Prepared Prepare(string workingDirectory, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken, Ledger? ledger,
        int graphEvaluationParallelism, Func<string, string>? stamp, CheckpointCleanupContext? outputContext,
        bool headSource, IProjectGraphEvaluator? graphEvaluator = null)
    {
        if (!TryFindOutput(arguments, out var outputValue))
            return new Prepared(null, "", arguments, null);
        if (!TryFindProject(arguments, out var project))
            return Refuse("graph-unevaluated", "build command has no project path");

        var projectFull = Path.GetFullPath(Path.IsPathRooted(project) ? project : Path.Combine(workingDirectory, project));
        var projectDir = ProjectWriteRoots.DirectoryOf(projectFull);
        if (string.IsNullOrEmpty(projectDir))
            return Refuse("graph-unevaluated", "project directory missing");

        Baseline? baseline = null;
        if (!headSource)
        {
            var proof = PrepareStrictSource(workingDirectory, ledger, stamp ?? Stamp);
            if (proof.Refusal is not null) return proof;
            baseline = proof.Baseline;
        }

        var layout = LayoutFor(workingDirectory, project, outputValue);
        var outputWrite = new CheckpointWrite(outputContext ?? CheckpointCleanupDefaults.Context);
        var fresh = outputWrite.WasCreated(layout.Owned) ? null : outputWrite.CreateFreshDirectory(layout.Owned, outputWrite.Under(layout.Owned));
        if (fresh is not null) return Refuse(fresh, layout.Owned);
        var rewritten = Rewrite(arguments, layout.Owned, layout.Artifacts);
        var forwarded = Forwarded(arguments);
        WalkResult walked;
        try
        {
            walked = Walk(projectFull, layout.Owned, layout.Artifacts, forwarded, workingDirectory, environment,
                cancellationToken, Math.Max(1, graphEvaluationParallelism), graphEvaluator ?? MsBuildGraphEvaluator.Instance);
        }
        catch (OperationCanceledException)
        {
            var settled = baseline is null ? null : Settle(baseline);
            if (settled?.Kind is not null)
                return new Prepared(settled.Kind, settled.Detail, [], baseline);
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException)
        {
            return PreferSettlement(baseline, Refuse("graph-unevaluated", ex.GetType().Name));
        }

        if (walked.Error is not null)
            return PreferSettlement(baseline, Refuse("graph-unevaluated", walked.Error));
        return new Prepared(null, "", rewritten, baseline) { EvaluatedProjects = walked.Projects };
    }

    private static Prepared PrepareStrictSource(string workingDirectory, Ledger? ledger, Func<string, string> stamp)
    {
        // Scope the Git driver lookup to the proof, before graph evaluation starts MSBuild.
        using var drivers = CheckpointProcessRunner.DriverSettingsScope();
        var repo = Git(workingDirectory, ["rev-parse", "--show-toplevel"]);
        if (repo.Error is not null || repo.Exit != 0 || string.IsNullOrWhiteSpace(repo.Stdout))
            return Refuse("tracked-snapshot", repo.Error ?? "git-toplevel");
        var repository = repo.Stdout.Trim();
        var status = ReadStatus(repository);
        if (status.Error is not null)
            return Refuse("tracked-snapshot", status.Error);
        if (status.Paths.Count > 0)
            return new Prepared("dirty-tracked", DirtyText(status.Paths), [], null);

        var captured = Capture(repository, ledger, stamp);
        if (captured.Refusal is { } readRefusal)
            return new Prepared(readRefusal.Kind, readRefusal.Detail, [], null);
        if (captured.Error is not null || captured.Value is not { } baseline)
            return Refuse("tracked-snapshot", captured.Error ?? "git-ls-files");
        if (baseline.Untracked.Values.Any(IsUnreadable))
        {
            var refusal = CapturedUnreadable(repository, baseline.Head, baseline.Untracked);
            return new Prepared(refusal.Kind, refusal.Detail, [], null);
        }
        return new Prepared(null, "", [], baseline);
    }

    // stamp reads each baseline entry's content stamp at settlement; Prepare's own callers keep the real reader (CARD-1358 seam).
    public static Settlement Settle(Baseline baseline, Func<string, string>? stamp = null)
    {
        stamp ??= Stamp;
        // Only git reads and file stamps run here: one driver lookup for all of them (DriverSettingsScope).
        using var drivers = CheckpointProcessRunner.DriverSettingsScope();
        var status = ReadStatus(baseline.Repository);
        if (status.Error is not null)
            return new Settlement("tracked-snapshot", "refused: tracked-snapshot\n" + status.Error + "\nBuild-result bytes and index entries were left in place; no source recovery was attempted.\n", []);
        var paths = new HashSet<string>(status.Paths, StringComparer.Ordinal);
        var unreadable = new Dictionary<string, string>(StringComparer.Ordinal);
        var staged = new HashSet<string>(StringComparer.Ordinal);
        foreach (var pair in baseline.Content.Concat(baseline.Untracked))
        {
            if (IsUnreadable(pair.Value))
                unreadable[pair.Key] = ReasonOf(pair.Value);
            else
                Compare(pair.Key, pair.Value, stamp(Combine(baseline.Repository, pair.Key)), paths, unreadable);
        }
        if (!IndexMatches(baseline, out var error))
        {
            if (error is not null)
                return new Settlement("tracked-snapshot", "refused: tracked-snapshot\n" + error + "\n", []);
            var listed = Git(baseline.Repository, ["ls-files", "-z", "-s"]);
            if (listed.Error is not null) return new Settlement("tracked-snapshot", "refused: " + listed.Error, []);
            var current = ParseIndex(listed.Stdout);
            if (current.Value is null) return new Settlement("tracked-snapshot", "refused: index-record", []);
            foreach (var key in current.Value.Keys) if (!baseline.Entries.ContainsKey(key)) staged.Add(key);
            foreach (var key in baseline.Entries.Keys.Union(current.Value.Keys))
                if (!baseline.Entries.TryGetValue(key, out var old) || !current.Value.TryGetValue(key, out var now) || old != now)
                    paths.Add(key);
        }
        var ordinary = Git(baseline.Repository, ["ls-files", "-z", "--others", "--exclude-standard"]);
        if (ordinary.Error is not null) return new Settlement("tracked-snapshot", "refused: " + ordinary.Error, []);
        foreach (var path in ordinary.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            if (!path.StartsWith(".antiphon/", StringComparison.Ordinal) && !baseline.Untracked.ContainsKey(path)
                && baseline.Covered?.ContainsKey(path) != true) paths.Add(path);
        return Classify(baseline.Repository, baseline.Head, paths, unreadable, baseline.Entries.ContainsKey, staged.Contains);
    }

    // CARD-1358 D-3: any changed path makes the kind tampered, with the unreadable entries listed beside it before the
    // restore line; only unreadable entries make the kind unreadable, which names no restore because no content
    // difference was observed. Paths lists every refusing path either way.
    private static Settlement Classify(string repository, string head, IEnumerable<string> found,
        IReadOnlyDictionary<string, string> unreadable, Func<string, bool> tracked, Func<string, bool> staged)
    {
        var changed = found.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var unprovable = unreadable.Keys.Where(path => !changed.Contains(path)).Order(StringComparer.Ordinal).ToList();
        if (changed.Count == 0 && unprovable.Count == 0)
            return new Settlement(null, "", []);
        var paths = changed.Concat(unprovable).Order(StringComparer.Ordinal).ToList();
        var text = new StringBuilder();
        if (changed.Count > 0)
        {
            text.Append("refused: tampered\n");
            foreach (var path in changed)
            {
                text.Append("TAMPERED ").Append(path).Append('\n');
                if (tracked(path))
                    text.Append("manual command: git -C ").Append(Quote(repository)).Append(" restore --source=").Append(head).Append(" --staged --worktree -- ").Append(Quote(path)).Append('\n');
                else if (staged(path))
                    text.Append("manual command: git -C ").Append(Quote(repository)).Append(" restore --staged -- ").Append(Quote(path)).Append('\n');
                else
                    text.Append("manual command: git -C ").Append(Quote(repository)).Append(" status --short -- ").Append(Quote(path)).Append("; inspect and recover user bytes from your backup\n");
            }
            AppendUnreadable(text, unprovable, unreadable);
            text.Append("manual restore required; Build-result bytes and index entries were left in place; no source recovery was attempted.\n");
            return new Settlement("tampered", text.ToString(), paths);
        }

        text.Append("refused: unreadable\n");
        AppendUnreadable(text, unprovable, unreadable);
        text.Append("no content difference was observed; nothing in the worktree or index was changed; no restore is needed; repeat the run.\n");
        return new Settlement("unreadable", text.ToString(), paths);
    }

    private static Settlement CapturedUnreadable(string repository, string head, Dictionary<string, string> stamps)
    {
        var unreadable = stamps.Where(entry => IsUnreadable(entry.Value))
            .ToDictionary(entry => entry.Key, entry => ReasonOf(entry.Value), StringComparer.Ordinal);
        return Classify(repository, head, [], unreadable, _ => false, _ => false);
    }

    private static void AppendUnreadable(StringBuilder text, IReadOnlyList<string> paths, IReadOnlyDictionary<string, string> unreadable)
    {
        foreach (var path in paths)
        {
            var reason = unreadable[path];
            var code = reason == "selected file has multiple links" ? "hard-linked-source" : "source-read-skipped";
            text.Append(UnreadableLine(path, reason)).Append('\n');
            text.Append("SOURCE SKIPPED ").Append(DisplayPath(path)).Append(" reason=").Append(code).Append('\n');
        }
        if (paths.Count > 0)
            text.Append("remedy: use the assigned worktree and default HEAD and tracked-file checks for task checkpoints. Resolve the listed paths if Merge or rc needs strict source proof.\n");
    }

    private static string DisplayPath(string path) => path.Any(char.IsControl) ? JsonSerializer.Serialize(path) : path;

    private static string UnreadableLine(string path, string reason) => "UNREADABLE " + DisplayPath(path) + ": " + reason;

    private static bool ReadDeadlineExpired(string stamp) => IsUnreadable(stamp) && IsReadDeadline(ReasonOf(stamp));

    private static bool IsReadDeadline(string reason) =>
        reason.Contains("read-stalled:", StringComparison.Ordinal) || reason.Contains("read-deadline-exceeded:", StringComparison.Ordinal);

    private static string Combine(string repository, string relative) => Path.Combine(repository, relative.Replace('/', Path.DirectorySeparatorChar));

    private readonly record struct ManifestResult(Dictionary<string, string>? Value, string? Error);

    private readonly record struct ListResult(List<string>? Value, string? Error);

    private static ListResult ListUntracked(string repository)
    {
        var ordinary = Git(repository, ["ls-files", "-z", "--others", "--exclude-standard"]);
        if (ordinary.Error is not null) return new ListResult(null, ordinary.Error);
        var listed = Git(repository, ["ls-files", "-z", "--others", "--ignored", "--exclude-standard"]);
        if (listed.Error is not null || listed.Exit != 0)
            return new ListResult(null, listed.Error ?? "git-ls-files");
        var paths = new List<string>();
        foreach (var relative in (ordinary.Stdout + listed.Stdout).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            // Evidence is written by the checkpoint process while the build is observed.
            if (!relative.StartsWith(".antiphon/", StringComparison.Ordinal))
                paths.Add(relative);
        }
        return new ListResult(paths, null);
    }

    // Paths the ledger covers were stamped before the slot; the other listed paths are stamped here.
    private static ManifestResult CaptureUntracked(string repository, IReadOnlyDictionary<string, string>? covered,
        Func<string, string> stamp)
    {
        var listed = ListUntracked(repository);
        if (listed.Error is not null || listed.Value is null) return new ManifestResult(null, listed.Error ?? "git-ls-files");
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var relative in listed.Value)
        {
            if (covered?.ContainsKey(relative) == true) continue;
            files[relative] = stamp(Combine(repository, relative));
            if (ReadDeadlineExpired(files[relative])) break;
        }
        return new ManifestResult(files, null);
    }

    // CARD-1358 D-4: a refused read stamps "unreadable|<reason>", the innermost message on one line, at most 200 characters.
    private const string UnreadablePrefix = "unreadable|";

    internal static bool IsUnreadable(string stamp) => stamp.StartsWith("unreadable", StringComparison.Ordinal);

    internal static string ReasonOf(string stamp) =>
        stamp.Length > UnreadablePrefix.Length && stamp.StartsWith(UnreadablePrefix, StringComparison.Ordinal)
            ? stamp[UnreadablePrefix.Length..]
            : "read refused";

    private static string Reason(Exception ex)
    {
        var inner = ex;
        while (inner.InnerException is not null)
            inner = inner.InnerException;
        var text = inner.Message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (text.Length == 0)
            text = inner.GetType().Name;
        return text.Length > 200 ? text[..200] : text;
    }

    internal static string Stamp(string full) => Stamp(full, path => ReceiptFile.Digest(CheckpointCleanupDefaults.Context, path));

    internal static string Stamp(string full, Func<string, (long Length, string Sha256)> digest)
    {
        try
        {
            var file = new FileInfo(full);
            if (file.LinkTarget is not null)
                return StampLink(file.LinkTarget);
            var directory = new DirectoryInfo(full);
            if (directory.LinkTarget is not null)
                return StampLink(directory.LinkTarget);
            if (directory.Exists)
                return "directory|0|";
            if (!file.Exists)
                return "absent|0|";
            var content = digest(full);
            return "file|" + content.Length + "|" + content.Sha256.ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return UnreadablePrefix + Reason(ex);
        }
    }

    private static string StampLink(string target)
    {
        var bytes = Encoding.UTF8.GetBytes(target);
        return "symlink|" + bytes.Length + "|" + Hash(bytes);
    }

    private static string Hash(byte[] bytes) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();

    private static Prepared PreferSettlement(Baseline? baseline, Prepared graphRefusal)
    {
        if (baseline is null) return graphRefusal;
        var settled = Settle(baseline);
        if (settled.Kind is not null)
            return new Prepared(settled.Kind, settled.Detail, [], baseline);
        if (settled.Kind == "tampered")
            return new Prepared("tampered", settled.Detail, [], baseline);
        return graphRefusal;
    }

    private static Prepared Refuse(string reason, string detail) =>
        new(reason, "refused: " + reason + "\n" + detail + "\n", [], null);

    private static string DirtyText(IReadOnlyList<string> paths) => "refused: dirty-tracked\n" + string.Join("\n", paths.Select(path => "DIRTY " + path)) + "\n";

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static bool TryFindProject(IReadOnlyList<string> arguments, out string project)
    {
        project = "";
        for (var i = 1; i < arguments.Count; i++)
        {
            var token = arguments[i];
            if (token.StartsWith('-') || token.StartsWith("/p:", StringComparison.OrdinalIgnoreCase)
                || token.StartsWith("/property:", StringComparison.OrdinalIgnoreCase))
                continue;
            project = token;
            return true;
        }

        return false;
    }

    private static bool TryFindOutput(IReadOnlyList<string> arguments, out string value)
    {
        value = "";
        foreach (var token in arguments)
        {
            if (TryReadProperty(token, out var key, out var property) && key.Equals("OutputPath", StringComparison.OrdinalIgnoreCase))
            {
                value = property;
                return true;
            }
        }

        return false;
    }

    private static List<string> Rewrite(IReadOnlyList<string> arguments, string owned, string artifacts)
    {
        var result = new List<string>(arguments.Count + 3);
        var artifactsSeen = false;
        var useSeen = false;
        var hostSeen = false;
        foreach (var token in arguments)
        {
            if (TryReadProperty(token, out var key, out _))
            {
                if (key.Equals("OutputPath", StringComparison.OrdinalIgnoreCase))
                {
                    result.Add("--property:OutputPath=" + owned);
                    continue;
                }

                if (key.Equals("ArtifactsPath", StringComparison.OrdinalIgnoreCase))
                    artifactsSeen = true;
                else if (key.Equals("UseArtifactsOutput", StringComparison.OrdinalIgnoreCase))
                    useSeen = true;
                else if (key.Equals("UseAppHost", StringComparison.OrdinalIgnoreCase))
                    hostSeen = true;
            }

            result.Add(token);
        }

        if (!artifactsSeen)
            result.Add("--property:ArtifactsPath=" + artifacts);
        if (!useSeen)
            result.Add("--property:UseArtifactsOutput=true");
        AddConfinedUseAppHost(result, hostSeen);
        return result;
    }

    // CARD-0671: off Windows the extensionless fakeclaude apphost collides with the fakeclaude directory.
    private static void AddConfinedUseAppHost(List<string> args, bool hostSeen)
    {
        if (!hostSeen && !OperatingSystem.IsWindows())
            args.Add("--property:UseAppHost=false");
    }

    private static List<string> Forwarded(IReadOnlyList<string> arguments)
    {
        var forwarded = new List<string>();
        foreach (var token in arguments)
        {
            if (!TryReadProperty(token, out var key, out var value) || IsolationKeys.Contains(key))
                continue;
            forwarded.Add("--property:" + key + "=" + value);
        }

        return forwarded;
    }

    private static string AbsoluteOutput(string projectDir, string outputValue)
    {
        var full = Path.IsPathRooted(outputValue)
            ? Path.GetFullPath(outputValue)
            : Path.GetFullPath(Path.Combine(projectDir, outputValue));
        var slash = full.Replace('\\', '/');
        return slash.EndsWith('/') ? slash : slash + "/";
    }

    private readonly record struct WalkResult(List<string> Projects, string? Error);

    private static WalkResult Walk(
        string projectFull,
        string owned,
        string artifacts,
        IReadOnlyList<string> forwarded,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken,
        int parallelism,
        IProjectGraphEvaluator evaluator)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var seen = new HashSet<string>(comparer);
        var queue = new Queue<string>();
        var projects = new List<string>();
        queue.Enqueue(projectFull);
        while (queue.Count > 0)
        {
            var batch = new List<string>();
            while (batch.Count < parallelism && queue.TryDequeue(out var path))
            {
                var current = Path.GetFullPath(path);
                if (!seen.Add(current))
                    continue;
                if (projects.Count >= WalkCap)
                    return new WalkResult([], "walk cap exceeded");
                projects.Add(current);
                batch.Add(current);
            }
            // These probes evaluate projects without running targets. Keep them within the
            // slot's CPU grant and join every probe before the actual build can start.
            ProjectGraphEvaluation Probe(string project) =>
                evaluator.Evaluate(new ProjectGraphEvaluationRequest(project, owned, artifacts, forwarded, workingDirectory, environment),
                    cancellationToken);
            var evaluated = batch.Count == 1
                ? [Probe(batch[0])]
                : Task.WhenAll(batch.Select(project => Task.Run(() => Probe(project), cancellationToken)))
                    .GetAwaiter().GetResult();
            foreach (var eval in evaluated)
            {
                if (eval.Error is not null)
                    return new WalkResult([], eval.Error);
                foreach (var reference in eval.References)
                {
                    if (!File.Exists(reference))
                        return new WalkResult([], "referenced project missing: " + reference);
                    queue.Enqueue(reference);
                }
            }
        }

        return new WalkResult(projects, null);
    }

    // The real graph evaluator: one `dotnet msbuild -getItem:ProjectReference` child per project, run by
    // CheckpointProcessRunner (not the driver's process handles) with a 120 s bound. The default for Prepare
    // and ProcessDriver; a test passes its own IProjectGraphEvaluator instead.
    public sealed class MsBuildGraphEvaluator : IProjectGraphEvaluator
    {
        public static MsBuildGraphEvaluator Instance { get; } = new();

        private MsBuildGraphEvaluator()
        {
        }

        public ProjectGraphEvaluation Evaluate(ProjectGraphEvaluationRequest request, CancellationToken cancellationToken) =>
            BuildConfinement.Evaluate(request.Project, request.OwnedOutput, request.ArtifactsPath, request.ForwardedProperties,
                request.WorkingDirectory, request.Environment, cancellationToken);
    }

    private static ProjectGraphEvaluation Evaluate(
        string project,
        string owned,
        string artifacts,
        IReadOnlyList<string> forwarded,
        string workingDirectory,
        IReadOnlyDictionary<string, string>? environment,
        CancellationToken cancellationToken)
    {
        var args = new List<string>
        {
            "msbuild", project, "-getItem:ProjectReference", "-nologo", "-nodeReuse:false",
            "--property:OutputPath=" + owned,
            "--property:ArtifactsPath=" + artifacts,
            "--property:UseArtifactsOutput=true",
        };
        args.AddRange(forwarded);
        AddConfinedUseAppHost(args, forwarded.Any(token => token.StartsWith("--property:UseAppHost=", StringComparison.OrdinalIgnoreCase)));

        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        if (environment is not null)
            foreach (var (name, value) in environment)
                psi.Environment[name] = value;
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        psi.Environment["DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER"] = "1";
        new Antiphon.Build.BuildDriverEnvironment().Apply(psi);
        foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE" })
            psi.Environment.Remove(name);

        CheckpointProcessRunner.Result result;
        try { result = CheckpointProcessRunner.Run(psi, 120_000, false, cancellationToken); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        { return new ProjectGraphEvaluation([], ex.GetType().Name); }
        if (result.TimedOut) return new ProjectGraphEvaluation([], "msbuild evaluation timed out");
        if (result.Exit != 0) return new ProjectGraphEvaluation([], "msbuild exit " + result.Exit);
        return ParseReferences(result.Stdout, result.Stderr);
    }

    private static ProjectGraphEvaluation ParseReferences(string stdout, string stderr)
    {
        var start = stdout.IndexOf('{');
        if (start < 0)
            return new ProjectGraphEvaluation([], "msbuild json missing");
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(stdout[start..]);
        }
        catch (JsonException)
        {
            return new ProjectGraphEvaluation([], "msbuild json unusable");
        }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("Items", out var items) || items.ValueKind != JsonValueKind.Object)
                return new ProjectGraphEvaluation([], "msbuild items missing");
            if (!items.TryGetProperty("ProjectReference", out var references))
                return new ProjectGraphEvaluation([], null);
            var paths = new List<string>();
            if (references.ValueKind == JsonValueKind.Object)
            {
                if (!TryFullPath(references, paths))
                    return new ProjectGraphEvaluation([], "project reference FullPath missing");
            }
            else if (references.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in references.EnumerateArray())
                {
                    if (!TryFullPath(item, paths))
                        return new ProjectGraphEvaluation([], "project reference FullPath missing");
                }
            }
            else
                return new ProjectGraphEvaluation([], "project reference json unusable");

            _ = stderr;
            return new ProjectGraphEvaluation(paths, null);
        }
    }

    private static bool TryFullPath(JsonElement item, List<string> paths)
    {
        if (!item.TryGetProperty("FullPath", out var full) || full.ValueKind != JsonValueKind.String)
            return false;
        var path = full.GetString();
        if (string.IsNullOrWhiteSpace(path))
            return false;
        paths.Add(path);
        return true;
    }

    private readonly record struct CaptureResult(Baseline? Value, string? Error, Settlement? Refusal = null);

    private static CaptureResult Capture(string repository, Ledger? ledger, Func<string, string> stamp)
    {
        var covered = ledger is not null && SameRepository(ledger.Repository, repository) ? ledger.Files : null;
        var head = Git(repository, ["rev-parse", "HEAD"]);
        if (head.Error is not null || head.Exit != 0 || string.IsNullOrWhiteSpace(head.Stdout))
            return new CaptureResult(null, head.Error ?? "git-head");
        var listed = Git(repository, ["ls-files", "-z", "-s"]);
        if (listed.Error is not null || listed.Exit != 0)
            return new CaptureResult(null, listed.Error ?? "git-ls-files");
        var entries = ParseIndex(listed.Stdout);
        if (entries.Error is not null || entries.Value is null)
            return new CaptureResult(null, entries.Error ?? "index-record");
        var untracked = CaptureUntracked(repository, covered, stamp);
        if (untracked.Error is not null || untracked.Value is null)
            return new CaptureResult(null, untracked.Error ?? "git-ls-files");
        if (untracked.Value.Values.Any(ReadDeadlineExpired))
            return new CaptureResult(null, null, CapturedUnreadable(repository, head.Stdout.Trim(), untracked.Value));
        var content = entries.Value.Keys.Where(path => covered?.ContainsKey(path) != true)
            .ToDictionary(path => path, path => stamp(Combine(repository, path)), StringComparer.Ordinal);
        var unreadable = content.Where(pair => IsUnreadable(pair.Value)).OrderBy(pair => pair.Key, StringComparer.Ordinal).ToList();
        if (unreadable.Count > 0)
            return new CaptureResult(null, "tracked-unreadable\n" + string.Join("\n", unreadable.Select(pair => UnreadableLine(pair.Key, ReasonOf(pair.Value)))));
        return new CaptureResult(new Baseline(head.Stdout.Trim(), repository, entries.Value, untracked.Value, content, covered), null);
    }

    private static bool SameRepository(string left, string right) =>
        string.Equals(Path.GetFullPath(left).Replace('\\', '/').TrimEnd('/'), Path.GetFullPath(right).Replace('\\', '/').TrimEnd('/'),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private readonly record struct IndexResult(Dictionary<string, string>? Value, string? Error);

    private static IndexResult ParseIndex(string text)
    {
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var record in text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = record.IndexOf('\t');
            if (tab < 1 || tab >= record.Length - 1)
                return new IndexResult(null, "index-record");
            entries[record[(tab + 1)..]] = record[..tab];
        }

        return new IndexResult(entries, null);
    }

    private static bool IndexMatches(Baseline baseline, out string? error)
    {
        var listed = Git(baseline.Repository, ["ls-files", "-z", "-s"]);
        if (listed.Error is not null || listed.Exit != 0)
        {
            error = listed.Error ?? "git-ls-files";
            return false;
        }

        var parsed = ParseIndex(listed.Stdout);
        if (parsed.Error is not null || parsed.Value is null)
        {
            error = parsed.Error ?? "index-record";
            return false;
        }

        error = null;
        if (parsed.Value.Count != baseline.Entries.Count)
            return false;
        foreach (var pair in baseline.Entries)
        {
            if (!parsed.Value.TryGetValue(pair.Key, out var right) || !string.Equals(pair.Value, right, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private readonly record struct StatusResult(List<string> Paths, string? Error);

    private static List<string>? InProcessStatus(string repository)
    {
        // The tracked paths status lists (renames as both paths, conflicts included), read in process; null for a
        // layout GitInProcess declines.
        if (!ToolLibGit2.Available) return null;
        try
        {
            return Antiphon.GitInProcess.InProcessGitStatus.StatusPaths(repository, untracked: false, agrees: AgreesWithGitChild)
                is { } dirty && !AnyLossyName(dirty) ? dirty.Order(StringComparer.Ordinal).ToList() : null;
        }
        catch (Exception ex) when (ex is LibGit2Sharp.LibGit2SharpException or IOException or UnauthorizedAccessException || ToolLibGit2.IsNativeUnavailable(ex))
        {
            return null;
        }
    }

    private static StatusResult ReadStatus(string repository)
    {
        // In process, or git for a layout GitInProcess declines.
        if (InProcessStatus(repository) is { } dirty)
            return new StatusResult(dirty, null);
        var status = Git(repository, ["status", "--porcelain=v2", "-z", "--untracked-files=no"]);
        if (status.Error is not null || status.Exit != 0)
            return new StatusResult([], status.Error ?? "git-status");
        return ParseStatus(status.Stdout);
    }

    private static StatusResult ParseStatus(string text)
    {
        var parts = text.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var paths = new List<string>();
        for (var i = 0; i < parts.Length; i++)
        {
            var entry = parts[i];
            var count = entry[0] switch { '1' => 9, '2' => 10, 'u' => 11, _ => 0 };
            if (count == 0) return new StatusResult([], "status-record");
            var fields = entry.Split(' ', count);
            if (fields.Length != count || fields[^1].Length == 0) return new StatusResult([], "status-record");
            paths.Add(fields[^1]);
            if (entry[0] == '2')
            {
                if (++i >= parts.Length) return new StatusResult([], "status-rename");
                paths.Add(parts[i]);
            }
        }
        // Ordinal order, as the in-process answer lists them.
        return new StatusResult(paths.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(), null);
    }

    private readonly record struct GitResult(int Exit, string Stdout, string? Error);

    private static GitResult Git(string workingDirectory, IReadOnlyList<string> args)
    {
        if (InProcessRead(workingDirectory, args) is { } answered)
            return answered;
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE" })
            psi.Environment.Remove(name);
        CheckpointProcessRunner.BytesResult result;
        try { result = CheckpointProcessRunner.RunBytes(psi, 30_000, true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        { return new GitResult(128, "", "git-unavailable"); }
        if (result.TimedOut) return new GitResult(128, "", "git-timeout");
        if (result.Exit != 0) return new GitResult(result.Exit, "", "git-failed");
        // CARD-1608: -z paths are raw UTF-8 bytes, read whatever the console code page. A replacement character would
        // rename a path and its content stamp would miss it, so invalid bytes fail closed (run-checkpoint.ps1's wording).
        try { return new GitResult(0, StrictUtf8.GetString(result.Stdout), null); }
        catch (System.Text.DecoderFallbackException)
        {
            return new GitResult(128, "", args.Count > 0 && args[0] == "ls-files"
                ? "git-ls-files git output is not valid UTF-8 (a non-UTF-8 file name?)" : "git-encoding");
        }
    }

    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    /// The confinement's git reads answered in process by libgit2 (GitInProcess), so a confined build starts no
    /// git child for them: toplevel and HEAD as git prints them, the stage listing byte for byte, and the
    /// untracked and ignored path sets (each pinned against git by the LibGit2VsGit verdict tests; callers parse
    /// them into sets). Null for a layout GitInProcess declines (shallow, sparse, gitlinks, a split or version 3+
    /// index, per-worktree config, a subdirectory for toplevel), or when the user's default ignore file applies
    /// (<see cref="AgreesWithGitChild"/>): git answers those.
    /// </summary>
    private static GitResult? InProcessRead(string workingDirectory, IReadOnlyList<string> args)
    {
        if (string.IsNullOrWhiteSpace(workingDirectory)) return null;
        if (!ToolLibGit2.Available) return null;
        try
        {
            switch (args)
            {
                case ["rev-parse", "--show-toplevel"] or ["rev-parse", "HEAD"]:
                    return Antiphon.GitInProcess.InProcessGitReads.TryAnswer(workingDirectory, args) is { ExitCode: 0 } exact
                        ? new GitResult(0, exact.Output, null) : null;
                case ["ls-files", "-z", "-s"]:
                    return Antiphon.GitInProcess.InProcessGitStatus.IndexListing(workingDirectory, stage: true) is { } listing
                        ? new GitResult(0, listing, null) : null;
                case ["ls-files", "-z", "--others", "--exclude-standard"]:
                case ["ls-files", "-z", "--others", "--ignored", "--exclude-standard"]:
                    return Antiphon.GitInProcess.InProcessGitStatus.OtherPaths(workingDirectory, ignored: args.Count == 5, agrees: AgreesWithGitChild) is { } paths
                        && !AnyLossyName(paths)
                        ? new GitResult(0, string.Concat(paths.Order(StringComparer.Ordinal).Select(path => path + "\0")), null) : null;
                default:
                    return null;
            }
        }
        catch (Exception ex) when (ex is LibGit2Sharp.LibGit2SharpException or IOException or UnauthorizedAccessException || ToolLibGit2.IsNativeUnavailable(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// libgit2's status names a path its bytes do not decode as UTF-8 with U+FFFD in it (CARD-1608): such a listing
    /// is not read in process, so git answers and its strict decode fails closed (git-encoding) instead of a renamed
    /// path being stamped absent. A real name containing U+FFFD goes to git too, which reads it correctly.
    /// </summary>
    private static bool AnyLossyName(IEnumerable<string> paths) => paths.Any(path => path.Contains((char)0xFFFD));

    /// <summary>
    /// The untracked, ignored and tracked-dirty path sets depend on ignore rules. libgit2 here reads only the
    /// repository's config, as the hardened git child does, but the child also reads the user's default ignore
    /// file: when that applies, git answers instead.
    /// </summary>
    private static bool AgreesWithGitChild(LibGit2Sharp.Configuration repositoryConfig) =>
        !Antiphon.GitInProcess.WorkTreeIdentity.UserDefaultIgnoreApplies(repositoryConfig);

    private static bool TryReadProperty(string token, out string key, out string value)
    {
        key = "";
        value = "";
        string? body = null;
        if (token.StartsWith("--property:", StringComparison.OrdinalIgnoreCase))
            body = token["--property:".Length..];
        else if (token.StartsWith("-p:", StringComparison.OrdinalIgnoreCase))
            body = token["-p:".Length..];
        else if (token.StartsWith("/p:", StringComparison.OrdinalIgnoreCase))
            body = token["/p:".Length..];
        if (body is null)
            return false;
        var eq = body.IndexOf('=');
        if (eq <= 0)
            return false;
        key = body[..eq];
        value = body[(eq + 1)..];
        return true;
    }
}
