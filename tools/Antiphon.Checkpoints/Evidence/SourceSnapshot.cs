using System.Buffers.Binary;
using Antiphon.HostCleanup.Checkpoints;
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
        _read = read ?? CheckpointGitAdapter.Instance.ReadSource;
    }

    /// <summary>The strict reader over <paramref name="git"/> (tests: the in-memory fake).</summary>
    internal SourceSnapshot(ICheckpointGit git) : this(git.ReadSource)
    {
    }

    public SourceObservation Capture(string repository) => CaptureStable(repository, r => (CaptureOnce(r), CaptureOnce(r)));

    internal static SourceObservation CaptureHead(string repository) => CaptureHead(repository, null);

    /// <summary>The source capture for a mode (head or strict) through <paramref name="git"/>; null is the real adapter.</summary>
    internal static Func<string, SourceObservation> CaptureFor(bool head, ICheckpointGit? git) =>
        head ? repository => CaptureHead(repository, git) : new SourceSnapshot(git ?? CheckpointGitAdapter.Instance).Capture;

    /// <summary>The head capture through <paramref name="git"/>; null is the real adapter.</summary>
    internal static SourceObservation CaptureHead(string repository, ICheckpointGit? git) =>
        CaptureStable(repository, r =>
        {
            var (first, second) = (git ?? CheckpointGitAdapter.Instance).ReadHeadTwice(r);
            return (Observe(first), Observe(second));
        });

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
    /// One head-mode reading as an observation (tests): in process with <paramref name="inProcess"/>, else, or when
    /// libgit2 declines the checkout, through git; see the adapter's SourceGitReads.ReadHead.
    /// </summary>
    internal static SourceObservation ReadHead(string repository, bool inProcess, ICollection<string>? gitReads = null,
        ICollection<string>? declines = null) =>
        Observe(SourceGitReads.ReadHead(repository, inProcess, gitReads, declines));

    /// <summary>A head reading as the observation: the hidden-flag refusal, or HEAD, the dirty count and the fingerprint.</summary>
    internal static SourceObservation Observe(HeadReading reading) =>
        reading.IndexError is { } indexError
            ? SourceObservation.Unknown(indexError) with { WorktreeRoot = reading.Root }
            : HeadObservation(reading.Root, reading.Commit, reading.DiffExit, reading.TrackedStatus);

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
        // One direct attribute read answers an ordinary entry; the two link-target reads below would each open it.
        if (CheckpointNativeIo.PlainAttributes(full) is { } plain)
        {
            if ((plain & FileAttributes.Directory) != 0) return "directory";
        }
        else
        {
            if (info.LinkTarget is string target) return "link:" + target;
            var directory = new DirectoryInfo(full);
            if (directory.LinkTarget is string directoryTarget) return "link:" + directoryTarget;
            if (directory.Exists) return "directory";
        }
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

    private static void Add(IncrementalHash hash, ReadOnlySpan<byte> bytes)
    {
        Span<byte> length = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(length, bytes.Length);
        hash.AppendData(length);
        hash.AppendData(bytes);
    }

    /// <summary>Tests only: the adapter's in-process head reader switches (SourceGitReads.HeadInProcess).</summary>
    internal static class HeadInProcess
    {
        /// <summary>Tests only: changes the child environment the reading is judged against (a redirect variable).</summary>
        internal static AsyncLocal<Action<Dictionary<string, string?>>?> EnvironmentProbe => SourceGitReads.HeadInProcess.EnvironmentProbe;

        /// <summary>Tests only: WorkTreeHeadState.Probe for this flow.</summary>
        internal static void SetReadProbe(Action<string>? probe) => SourceGitReads.HeadInProcess.SetReadProbe(probe);

        /// <summary>Tests only: read as if <c>ANTIPHON_GIT_INPROCESS=off</c> for this flow.</summary>
        internal static void SetSwitchedOff(bool off) => SourceGitReads.HeadInProcess.SetSwitchedOff(off);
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
