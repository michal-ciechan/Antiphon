using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Antiphon.Checkpoints;

public sealed record SourceObservation(
    string? Commit,
    int? DirtyFiles,
    string? Fingerprint,
    DateTimeOffset ObservedAtUtc,
    string CaptureStatus,
    string? ErrorCode = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? WorktreeRoot { get; init; }

    public static SourceObservation Unknown(string code) =>
        new(null, null, null, DateTimeOffset.UtcNow, "unknown", code);
}

public sealed class SourceEvidence
{
    internal const string HeadMode = "head";
    internal const string StrictMode = "strict";

    public int Version { get; set; } = 1;
    // Receipts and queued requests written before source modes used the strict reader.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceMode { get; set; }
    internal string Mode => SourceMode ?? StrictMode;
    internal bool UsesHead => Mode == HeadMode;
    internal bool HasTrackedChanges => UsesHead && (Start.DirtyFiles > 0 || End?.DirtyFiles > 0);
    public SourceObservation Start { get; set; } = SourceObservation.Unknown("not_observed");
    public SourceObservation? End { get; set; }
    public string State { get; set; } = "unknown";
    public string BuildSource { get; set; } = "unknown";
    // CleanSource and ExternalInputs were written only by the removed --strict-source detached mode. They stay so a
    // receipt from that mode still reads and validates.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CleanSource { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CleanExternalInputs? ExternalInputs { get; set; }

    public static string StateOf(SourceObservation start, SourceObservation? end)
    {
        if (start.CaptureStatus != "known" || end?.CaptureStatus != "known") return "unknown";
        if (start.Commit != end.Commit || start.Fingerprint != end.Fingerprint || start.DirtyFiles != end.DirtyFiles
            || start.WorktreeRoot != end.WorktreeRoot)
            return "changed";
        return start.DirtyFiles == 0 ? "clean" : "dirty";
    }

    public static string Token(SourceObservation observation)
    {
        if (observation.CaptureStatus != "known" || observation.Commit is null)
            return "unknown";
        return observation.DirtyFiles == 0
            ? observation.Commit
            : observation.Commit + "+dirty:" + observation.Fingerprint;
    }
}


/// <summary>
/// One record git status --porcelain=v2 prints (a tracked change, or an untracked file), with its HEAD and index
/// entries. A path can appear twice: `git rm --cached` leaves a staged deletion and an untracked file.
/// </summary>
public sealed record SourceReadEntry(string Path, string? HeadMode, string? HeadOid, string? IndexMode, string? IndexOid);

/// <summary>A reading of a checkout: its root, HEAD commit and the listed paths.</summary>
public sealed record SourceRead(string Root, string Commit, IReadOnlyList<SourceReadEntry> Entries);

/// <summary>A checkout the reader refuses, with the refusal code reported as the observation's error.</summary>
public sealed class SourceReadException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>
/// Source identity, fingerprint v2: SHA-256 over length-framed records, version 2, HEAD, then for each record git
/// status --porcelain=v2 prints (ignored files excluded) in git's byte order of paths, a path's tracked record
/// before its untracked one: the path, its HEAD mode and id, its index mode and id (empty when absent) and its
/// work-tree content (<see cref="WorkTreeToken"/>). The checkout is read with libgit2 in process (no git child),
/// or through git for a layout libgit2 declines, which reads the same facts from <c>git status --porcelain=v2</c>
/// and must produce the same identity. Captured twice; any difference is
/// <c>capture_changed</c>.
/// </summary>
public sealed class SourceSnapshot
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly Regex FullOid = new("^(?:[0-9a-f]{40}|[0-9a-f]{64})$", RegexOptions.Compiled);
    private readonly Func<string, SourceRead> _read;

    public SourceSnapshot(Func<string, SourceRead>? read = null)
    {
        _read = read ?? ReadWithLibGit2;
    }

    public SourceObservation Capture(string repository) => CaptureStable(repository, r => (CaptureOnce(r), CaptureOnce(r)));

    internal static SourceObservation CaptureHead(string repository) => CaptureStable(repository, ReadHeadTwice);

    private static SourceObservation CaptureStable(string repository,
        Func<string, (SourceObservation First, SourceObservation Second)> readTwice)
    {
        try
        {
            var (first, second) = readTwice(repository);
            if (first.Commit != second.Commit || first.DirtyFiles != second.DirtyFiles ||
                first.Fingerprint != second.Fingerprint || first.WorktreeRoot != second.WorktreeRoot)
                return SourceObservation.Unknown("capture_changed");
            return second with { ObservedAtUtc = DateTimeOffset.UtcNow };
        }
        catch (SourceReadException ex) { return SourceObservation.Unknown(ex.Code); }
        catch (IOException) { return SourceObservation.Unknown("file_io"); }
        catch (UnauthorizedAccessException) { return SourceObservation.Unknown("file_access"); }
        catch (DecoderFallbackException) { return SourceObservation.Unknown("path_encoding"); }
        catch (Exception) { return SourceObservation.Unknown("capture_failed"); }
    }

    /// <summary>
    /// The two passes of a head capture, both through the same reader: in process when the first pass is, else git.
    /// A second pass that declines (the checkout changed shape in between) reads both again through git, so the
    /// comparison never sets libgit2's reading against git's.
    /// </summary>
    private static (SourceObservation, SourceObservation) ReadHeadTwice(string repository)
    {
        var declines = new List<string>();
        var first = ReadHead(repository, inProcess: true, declines: declines);
        var local = declines.Count == 0;
        var second = ReadHead(repository, inProcess: local, declines: declines);
        if (local && declines.Count > 0)
            return (ReadHeadWithGit(repository), ReadHeadWithGit(repository));
        return (first, second);
    }

    /// <summary>
    /// One head-mode reading: the toplevel, HEAD, the index flags (<c>ls-files -v</c>), whether HEAD differs from the
    /// work tree (<c>diff --quiet</c>) and the tracked status. With <paramref name="inProcess"/> libgit2 reads them
    /// (<see cref="Antiphon.GitInProcess.WorkTreeHeadState"/>, as git's child would print them); a checkout it declines,
    /// or a process where libgit2 cannot be used, is read through git (<see cref="ReadHeadWithGit"/>), and the reason is
    /// added to <paramref name="declines"/>. Both readings produce the same observation. <paramref name="gitReads"/>
    /// (tests) collects the git commands that ran.
    /// </summary>
    internal static SourceObservation ReadHead(string repository, bool inProcess, ICollection<string>? gitReads = null,
        ICollection<string>? declines = null)
    {
        if (inProcess && HeadInProcess.Observe(repository, declines) is { } local) return local;
        return ReadHeadWithGit(repository, gitReads);
    }

    /// <summary>The git reading of <see cref="ReadHead"/>: five hardened git children, one driver lookup.</summary>
    internal static SourceObservation ReadHeadWithGit(string repository, ICollection<string>? gitReads = null)
    {
        using var drivers = CheckpointProcessRunner.DriverSettingsScope();
        byte[] Git(string directory, string[] args)
        {
            gitReads?.Add(string.Join(' ', args));
            return RunGit(directory, args);
        }
        var topLevel = StrictUtf8.GetString(Git(repository, ["rev-parse", "--show-toplevel"]));
        if (!topLevel.EndsWith('\n') || !Path.IsPathFullyQualified(topLevel[..^1]))
            throw new SourceReadException("root_invalid");
        var root = Path.GetFullPath(topLevel[..^1]);
        var commit = StrictUtf8.GetString(Git(root, ["rev-parse", "--verify", "HEAD^{commit}"])).Trim();
        if (!FullOid.IsMatch(commit)) throw new SourceReadException("head_invalid");
        if (Antiphon.SourceProof.GitIndexFlags.Error(Git(root, ["ls-files", "-v", "-z"]), 0) is { } indexError)
            return SourceObservation.Unknown(indexError) with { WorktreeRoot = root };

        string[] diffArgs = ["diff", "--quiet", "--no-ext-diff", "--no-textconv", "--ignore-submodules=untracked", commit, "--"];
        gitReads?.Add(string.Join(' ', diffArgs));
        var diff = RunGitCommand(root, diffArgs);
        if (diff.Exit is not (0 or 1)) throw new SourceReadException("git_exit");
        var status = Git(root, ["status", "--porcelain=v1", "-z", "--untracked-files=no",
            "--ignore-submodules=untracked", "--no-renames"]);
        return HeadObservation(root, commit, diff.Exit, status);
    }

    private static SourceObservation HeadObservation(string root, string commit, int diffExit, byte[] status)
    {
        var dirty = Math.Max(diffExit, status.Count(value => value == 0));
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add(hash, "head"u8);
        Add(hash, StrictUtf8.GetBytes(commit));
        Add(hash, status);
        return new(commit, dirty, Convert.ToHexStringLower(hash.GetHashAndReset()), DateTimeOffset.UtcNow, "known")
        {
            WorktreeRoot = root,
        };
    }

    private SourceObservation CaptureOnce(string repository)
    {
        var read = _read(repository);
        if (!FullOid.IsMatch(read.Commit)) throw new SourceReadException("head_invalid");
        if (string.IsNullOrWhiteSpace(read.Root) || !Path.IsPathRooted(read.Root))
            throw new SourceReadException("root_invalid");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Add(hash, [2]);
        Add(hash, StrictUtf8.GetBytes(read.Commit));
        // git's byte order of paths; a path's tracked record before its untracked one (`git rm --cached`).
        foreach (var entry in read.Entries.OrderBy(e => StrictUtf8.GetBytes(e.Path), ByteArrayComparer.Instance)
                     .ThenBy(e => string.IsNullOrEmpty(e.HeadMode) && string.IsNullOrEmpty(e.IndexMode) ? 1 : 0))
        {
            Add(hash, StrictUtf8.GetBytes(entry.Path));
            Add(hash, StrictUtf8.GetBytes(entry.HeadMode ?? ""));
            Add(hash, StrictUtf8.GetBytes(entry.HeadOid ?? ""));
            Add(hash, StrictUtf8.GetBytes(entry.IndexMode ?? ""));
            Add(hash, StrictUtf8.GetBytes(entry.IndexOid ?? ""));
            Add(hash, StrictUtf8.GetBytes(WorkTreeToken(read.Root, entry.Path)));
        }
        return new(read.Commit, read.Entries.Count, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(),
            DateTimeOffset.UtcNow, "known");
    }

    /// <summary>
    /// The work-tree side of a listed path: <c>file:&lt;sha256&gt;</c> (plus <c>:x</c> when executable off Windows),
    /// <c>link:&lt;target&gt;</c>, <c>directory</c> (a nested repository git lists as <c>dir/</c>) or <c>absent</c>.
    /// A file that changes while it is read is <c>file_changed</c>.
    /// </summary>
    internal static string WorkTreeToken(string root, string relative)
    {
        var full = Path.GetFullPath(Path.Combine(root, relative.TrimEnd('/')));
        var within = Path.GetRelativePath(Path.GetFullPath(root), full);
        if (within == ".." || within.StartsWith("../", StringComparison.Ordinal) ||
            within.StartsWith("..\\", StringComparison.Ordinal) || Path.IsPathRooted(within))
            throw new SourceReadException("path_escape");
        var info = new FileInfo(full);
        if (info.LinkTarget is string target) return "link:" + target;
        var directory = new DirectoryInfo(full);
        if (directory.LinkTarget is string directoryTarget) return "link:" + directoryTarget;
        if (directory.Exists) return "directory";
        if (!info.Exists) return "absent";
        var beforeLength = info.Length;
        var beforeWrite = info.LastWriteTimeUtc;
        var digest = Convert.ToHexString(SHA256.HashData(ReceiptFile.ReadBytes(full))).ToLowerInvariant();
        info.Refresh();
        if (info.Length != beforeLength || info.LastWriteTimeUtc != beforeWrite)
            throw new SourceReadException("file_changed");
        var executable = !OperatingSystem.IsWindows() && (info.UnixFileMode & UnixFileMode.UserExecute) != 0;
        return "file:" + digest + (executable ? ":x" : "");
    }

    /// <summary>
    /// libgit2 in process; git (<see cref="ReadWithGit"/>) for a layout libgit2 declines or when libgit2 cannot be
    /// used in this process at all. Both are properties of the checkout or the process, so both passes of a capture
    /// take the same reader. A libgit2 read error stays an error (<c>libgit2_failed</c>; I/O as <c>file_io</c>), never
    /// a quiet switch of reader.
    /// </summary>
    private static SourceRead ReadWithLibGit2(string repository)
    {
        if (!ToolLibGit2.Available) return ReadWithGit(repository);
        try
        {
            var reading = Antiphon.GitInProcess.WorkTreeIdentity.Read(repository);
            return new SourceRead(reading.Root, reading.Commit, reading.Entries
                .Select(e => new SourceReadEntry(e.Path, e.HeadMode, e.HeadOid, e.IndexMode, e.IndexOid)).ToList());
        }
        catch (Antiphon.GitInProcess.WorkTreeIdentityException ex) { throw new SourceReadException(ex.Code); }
        catch (Antiphon.GitInProcess.WorkTreeIdentityDeclinedException) { return ReadWithGit(repository); }
        catch (Exception ex) when (ToolLibGit2.IsNativeUnavailable(ex)) { return ReadWithGit(repository); }
        catch (LibGit2Sharp.LibGit2SharpException) { throw new SourceReadException("libgit2_failed"); }
    }

    /// <summary>
    /// The git reading (once also scripts/lib/checkpoint-source.ps1's, deleted in unit 20), through hardened git: toplevel, then
    /// <c>status --porcelain=v2 --branch</c> for HEAD and each record's modes and ids, and <c>ls-files -v</c> for
    /// index flags that hide edits. One filter/textconv driver lookup for the three reads.
    /// </summary>
    internal static SourceRead ReadWithGit(string repository)
    {
        using var drivers = CheckpointProcessRunner.DriverSettingsScope();
        var root = StrictUtf8.GetString(RunGit(repository, ["rev-parse", "--show-toplevel"])).Trim();
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathRooted(root))
            throw new SourceReadException("root_invalid");
        var status = RunGit(root, ["status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all",
            "--ignore-submodules=none", "--no-renames"]);
        if (Antiphon.SourceProof.GitIndexFlags.Error(RunGit(root, ["ls-files", "-v", "-z"]), 0) is { } indexError)
            throw new SourceReadException(indexError);
        string? commit = null;
        var entries = new List<SourceReadEntry>();
        var index = 0;
        while (index < status.Length)
        {
            var end = Array.IndexOf(status, (byte)0, index);
            if (end <= index) throw new SourceReadException("status_invalid");
            var record = StrictUtf8.GetString(status, index, end - index);
            index = end + 1;
            if (record.StartsWith("# ", StringComparison.Ordinal))
            {
                if (record.StartsWith("# branch.oid ", StringComparison.Ordinal)) commit = record[13..];
                continue;
            }
            if (record.StartsWith("1 ", StringComparison.Ordinal))
            {
                // 1 <XY> <sub> <mH> <mI> <mW> <hH> <hI> <path>
                var fields = record.Split(' ', 9);
                if (fields.Length != 9 || fields[8].Length == 0) throw new SourceReadException("status_invalid");
                if (fields[2] != "N...") throw new SourceReadException("submodule_unsupported");
                const string Absent = "000000";
                entries.Add(new SourceReadEntry(fields[8],
                    fields[3] == Absent ? null : fields[3], fields[3] == Absent ? null : fields[6],
                    fields[4] == Absent ? null : fields[4], fields[4] == Absent ? null : fields[7]));
            }
            else if (record.StartsWith("? ", StringComparison.Ordinal))
                entries.Add(new SourceReadEntry(record[2..], null, null, null, null));
            else if (record.StartsWith("u ", StringComparison.Ordinal))
                throw new SourceReadException("unmerged_index");
            else
                throw new SourceReadException("status_invalid");
        }
        if (commit is null || !FullOid.IsMatch(commit)) throw new SourceReadException("head_invalid");
        return new SourceRead(root, commit, entries);
    }

    private static byte[] RunGit(string repository, IReadOnlyList<string> args)
    {
        var result = RunGitCommand(repository, args);
        if (result.Exit != 0) throw new SourceReadException("git_exit");
        return result.Stdout;
    }

    private static CheckpointProcessRunner.BytesResult RunGitCommand(string repository, IReadOnlyList<string> args)
    {
        var start = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = repository };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        CheckpointProcessRunner.BytesResult result;
        try { result = CheckpointProcessRunner.RunBytes(start, 30_000, git: true); }
        catch (System.ComponentModel.Win32Exception) { throw new SourceReadException("git_start"); }
        if (result.TimedOut) throw new SourceReadException("git_timeout");
        return result;
    }

    private static void Add(IncrementalHash hash, ReadOnlySpan<byte> bytes)
    {
        Span<byte> length = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }

    /// <summary>
    /// The head reading in process (<see cref="Antiphon.GitInProcess.WorkTreeHeadState"/>), asked as the hardened git
    /// child (<see cref="CheckpointProcessRunner"/>'s HardenGit) would read the checkout: its environment and its
    /// command-level <c>-c</c> pairs. The filter and textconv drivers that child also switches off are moot: any
    /// <c>filter=</c> attribute declines. Null: read through git (libgit2 unusable here, or the checkout declined).
    /// <para>
    /// <c>git diff --quiet HEAD --</c> is not asked: git's tracked status lists HEAD against the index and the index
    /// against the work tree for every path in either, so an empty one means HEAD and the work tree agree for every
    /// tracked path, which is diff's exit 0. The ways the two could differ are all declined or refused before: an
    /// intent-to-add or skip-worktree entry (a version 3 index), an assume-unchanged entry (indexed_path_hidden), a
    /// gitlink. A non-empty status is at least one dirty path whatever diff says.
    /// </para>
    /// </summary>
    internal static class HeadInProcess
    {
        private static readonly string NullDevice = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

        /// <summary>The hardened git child's command-level config (CheckpointProcessRunner.HardenGit).</summary>
        private static readonly string[] ChildConfig =
        [
            "-c", "core.fsmonitor=false", "-c", "core.hooksPath=" + NullDevice, "-c", "diff.external=",
            "-c", "core.attributesFile=" + NullDevice, "-c", "gc.auto=0", "-c", "maintenance.auto=false",
        ];

        /// <summary>Tests only: changes the child environment the reading is judged against (a redirect variable).</summary>
        internal static readonly AsyncLocal<Action<Dictionary<string, string?>>?> EnvironmentProbe = new();

        /// <summary>Tests only: <see cref="Antiphon.GitInProcess.WorkTreeHeadState.Probe"/> for this flow.</summary>
        internal static void SetReadProbe(Action<string>? probe) => Antiphon.GitInProcess.WorkTreeHeadState.Probe.Value = probe;

        /// <summary>Tests only: read as if <c>ANTIPHON_GIT_INPROCESS=off</c> for this flow.</summary>
        internal static void SetSwitchedOff(bool off) => Antiphon.GitInProcess.WorkTreeHeadState.SwitchedOff.Value = off;

        /// <summary>
        /// The in-process observation, or null (with the reason added to <paramref name="declines"/>) to read through
        /// git. Anything unexpected on this path declines too: the refusal codes stay git's to give, except the index
        /// flags' own, which read the same bytes either way.
        /// </summary>
        public static SourceObservation? Observe(string repository, ICollection<string>? declines)
        {
            if (!ToolLibGit2.Available)
            {
                declines?.Add("libgit2-unavailable");
                return null;
            }
            try
            {
                var environment = ChildEnvironment();
                EnvironmentProbe.Value?.Invoke(environment);
                var local = Antiphon.GitInProcess.WorkTreeHeadState.Read(repository, ChildConfig, environment);
                if (!Path.IsPathFullyQualified(local.TopLevel)) throw new Antiphon.GitInProcess.WorkTreeIdentityDeclinedException("root");
                if (!FullOid.IsMatch(local.Commit)) throw new Antiphon.GitInProcess.WorkTreeIdentityDeclinedException("head-format");
                var root = Path.GetFullPath(local.TopLevel);
                if (Antiphon.SourceProof.GitIndexFlags.Error(StrictUtf8.GetBytes(local.IndexFlags), 0) is { } indexError)
                    return SourceObservation.Unknown(indexError) with { WorktreeRoot = root };
                if (local.TrackedStatus is not { } tracked)
                    throw new Antiphon.GitInProcess.WorkTreeIdentityDeclinedException("no-status");
                // An empty tracked status is diff's exit 0 (see above); a non-empty one outcounts diff's exit.
                return HeadObservation(root, local.Commit, 0, StrictUtf8.GetBytes(tracked));
            }
            catch (Antiphon.GitInProcess.WorkTreeIdentityDeclinedException ex)
            {
                declines?.Add(ex.Reason);
                return null;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or StackOverflowException))
            {
                declines?.Add("error " + ex.GetType().Name);
                return null;
            }
        }

        /// <summary>The hardened git child's environment: this process's, with HardenGit's removals and settings.</summary>
        private static Dictionary<string, string?> ChildEnvironment()
        {
            var environment = new Dictionary<string, string?>(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (System.Collections.DictionaryEntry pair in Environment.GetEnvironmentVariables())
                if (pair.Key is string key) environment[key] = pair.Value as string;
            foreach (var name in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_CONFIG", "GIT_CONFIG_PARAMETERS", "GIT_CONFIG_COUNT" })
                environment.Remove(name);
            environment["GIT_OPTIONAL_LOCKS"] = "0";
            environment["GIT_NO_REPLACE_OBJECTS"] = "1";
            environment["GIT_CONFIG_NOSYSTEM"] = "1";
            environment["GIT_CONFIG_GLOBAL"] = NullDevice;
            return environment;
        }
    }

    private sealed class ByteArrayComparer : IComparer<byte[]>
    {
        public static ByteArrayComparer Instance { get; } = new();
        public int Compare(byte[]? left, byte[]? right)
        {
            if (left is null || right is null) return left is null ? right is null ? 0 : -1 : 1;
            for (var i = 0; i < Math.Min(left.Length, right.Length); i++)
                if (left[i] != right[i]) return left[i].CompareTo(right[i]);
            return left.Length.CompareTo(right.Length);
        }
    }
}
