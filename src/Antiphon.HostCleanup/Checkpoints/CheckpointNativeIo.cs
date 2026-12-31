using System.Diagnostics;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.HostCleanup.Checkpoints;

/// <summary>
/// The real file system for checkpoint cleanup. Portable answers live here; every OS-specific answer comes from
/// <see cref="CheckpointNativePlatform"/>, implemented once per OS in Antiphon.HostCleanup.Native.Linux, .Windows and
/// .MacOS and chosen once per process by <see cref="CheckpointNativePlatforms"/> (docs/native-platforms.md).
/// </summary>
public sealed class CheckpointNativeIo : ICheckpointCleanupIo, ICheckpointReadHolders
{
    private static CheckpointNativePlatform Native => CheckpointNativePlatforms.Current;

    public int CurrentProcessId => Environment.ProcessId;
    public string MachineName => Environment.MachineName;
    public string BootId => Native.BootId();
    public string PidNamespace => Native.PidNamespace();
    public string ImageDirectory => AppContext.BaseDirectory;
    public string CurrentDirectory => Environment.CurrentDirectory;
    public DateTime CreationTimeUtc(string path) => Directory.GetCreationTimeUtc(path);
    public DateTime LastWriteTimeUtc(string path) => Directory.GetLastWriteTimeUtc(path);
    public string StreamPath(Stream stream) => ((FileStream)stream).Name;

    public CheckpointProcessSnapshot Process(int pid)
    {
        using var process = System.Diagnostics.Process.GetProcessById(pid);
        var (start, state) = Native.StartToken(pid, process);
        return new(start, state, process.HasExited);
    }

    public CheckpointPlatform Platform => Native.Platform;
    public uint Owner => Native.Owner();
    public bool FileExists(string path) => File.Exists(path);
    public bool DirectoryExists(string path) => Directory.Exists(path);
    public bool Exists(string path) => Native.Exists(path);
    public FileAttributes Attributes(string path) => File.GetAttributes(path);
    public string? LinkTarget(string path) => Native.LinkTarget(path);
    public bool PlainlyNotReparsePoint(string path) => PlainAttributes(path) is not null;
    public bool PlainlyNotLinkOrAbsent(string path) => Native.PlainlyNotLinkOrAbsent(path);
    public bool PlainlyNoLinkInPath(string path, out bool exists) => Native.PlainlyNoLinkInPath(path, out exists);
    public bool IsTrustedSystemLink(string path) => Native.IsTrustedSystemLink(path);

    /// <summary>
    /// The entry's own attributes from one direct read that does not follow the entry (Windows: GetFileAttributesExW,
    /// with no FindFirstFile fallback), when that read succeeds and shows no reparse point. Null where no such read
    /// exists, for a trailing separator, on any failure and for a reparse point: the caller then takes its full link
    /// checks. A non-null answer is what LinkTarget (null) and Attributes would have said.
    /// </summary>
    public static FileAttributes? PlainAttributes(string path) => Native.PlainAttributes(path);

    public long Length(string path) => new FileInfo(path).Length;
    public IEnumerable<string> Enumerate(string path) => Directory.EnumerateFileSystemEntries(path);
    public void CreateDirectory(string path) => Directory.CreateDirectory(path);
    public Stream Open(string path, FileMode mode, FileAccess access, FileShare share) => new FileStream(path, mode, access, share);
    public void WriteBytes(string path, ReadOnlySpan<byte> bytes) => File.WriteAllBytes(path, bytes.ToArray());
    public FilesystemIdentity WriteBytesAndIdentity(string path, ReadOnlySpan<byte> bytes) => Native.WriteBytesAndIdentity(this, path, bytes);
    public WrittenFile WriteBytesStamped(string path, ReadOnlySpan<byte> bytes) => Native.WriteBytesStamped(this, path, bytes);
    public bool HoldsWritten(string path, WrittenFile file, out FilesystemIdentity identity) => Native.HoldsWritten(path, file, out identity);
    public void AppendText(string path, string text) => File.AppendAllText(path, text);
    public void Copy(string source, string destination, bool overwrite) => File.Copy(source, destination, overwrite);
    public void Move(string source, string destination, bool overwrite) => Native.Move(source, destination, overwrite);
    public void ReplaceKeeping(string source, string destination, string backup) => Native.ReplaceKeeping(source, destination, backup);
    public void Unlink(string path) => File.Delete(path);
    public void RemoveDirectory(string path, bool recursive) => Directory.Delete(path, recursive);
    public void DeleteAnchored(string path, FilesystemIdentity expectedEntry, bool directory) =>
        Native.DeleteAnchored(path, expectedEntry, directory);
    public IEnumerable<AnchoredChild> EnumerateAnchored(string directory) => Native.EnumerateAnchored(directory);
    public IReadOnlyList<AnchoredChild> ListAnchored(string directory) => Native.ListAnchored(directory);
    public void UnlinkAnchored(string directory, string name, bool directoryEntry, ulong device = 0, ulong inode = 0) =>
        Native.UnlinkAnchored(directory, name, directoryEntry, device, inode);
    public void TruncateAnchored(string directory, string name, long length) => Native.TruncateAnchored(directory, name, length);
    public string? EnvironmentVariable(string name) => Environment.GetEnvironmentVariable(name);
    public bool ReadsRealFileSystem => true;
    public int CreateExclusiveDirectory(string path) => Native.CreateExclusiveDirectory(path);

    // Windows custody reads retry a sharing violation (CheckpointCustodyRetry); tests observe each retry here.
    internal const int CustodySharingViolationAttempts = CheckpointCustodyRetry.Attempts;
    internal const int CustodySharingViolationDelayMilliseconds = CheckpointCustodyRetry.DelayMilliseconds;
    internal static AsyncLocal<Action<string, int>?> SharingViolationRetryObserver => CheckpointCustodyRetry.Observer;

    public CheckpointStat CustodyStat(string path) => Native.CustodyStat(path);
    public CheckpointStat Stat(string path, bool portable = false) => Native.Stat(path, portable);
    public string? Holder(string path) => Native.Holder(path);
    public ICheckpointReadHandle OpenRead(string path, CheckpointReadOpen request) => Native.OpenRead(path, request);

    internal (long Entries, long Bytes) DeleteOwnedTree(string authority, FilesystemIdentity authorityIdentity,
        string? container, string name, FilesystemIdentity expected, CheckpointTreeProof? proof = null,
        Action<string>? verified = null, Func<string, ulong, ulong>? mountId = null) =>
        Native.DeleteOwnedTree(authority, authorityIdentity, container, name, expected, proof, verified, mountId);

    // fstat of a handle the caller already opened. Never disposes that handle and never replaces the path.
    public static string? Untrusted(SafeFileHandle handle) => Untrusted(handle, out _);

    public static string? Untrusted(SafeFileHandle handle, out FilesystemIdentity identity)
    {
        identity = default;
        if (handle.IsClosed || handle.IsInvalid)
            return "unreadable-link-count";
        return Native.Untrusted(handle, out identity);
    }

    // Both paths are confined siblings. Neither syscall requests a copy on cross-volume failure.
    public static void ReplaceSameVolumeFile(string source, string destination) => Native.ReplaceSameVolumeFile(source, destination);
}
