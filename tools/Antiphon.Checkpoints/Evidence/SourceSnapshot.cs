using System.Buffers.Binary;
using Antiphon.HostCleanup.Checkpoints;
using System.Security.Cryptography;
using System.Text;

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
    internal bool HasTrackedChanges => Start.DirtyFiles > 0 || End?.DirtyFiles > 0;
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
/// Source identity: HEAD, the tracked-file status and the hidden index flags, in one in-process reading that checks
/// itself for movement, or read twice through git; any difference is <c>capture_changed</c>. Head and strict modes read the same facts: untracked and ignored files are never listed
/// or read (operator, 2026-12-21: tracked files only; no hashing of files outside git).
/// </summary>
public static class SourceSnapshot
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static SourceObservation CaptureHead(string repository) => CaptureHead(repository, null);

    /// <summary>The source capture (both modes) through <paramref name="git"/>; null is the real adapter.</summary>
    internal static Func<string, SourceObservation> CaptureFor(ICheckpointGit? git) =>
        repository => CaptureHead(repository, git);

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
}
