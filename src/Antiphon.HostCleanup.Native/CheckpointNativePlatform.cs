using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.HostCleanup.Checkpoints;

/// <summary>
/// One operating system's answers for <c>CheckpointNativeIo</c>. Every member that depends on the OS is declared here,
/// so an override in Antiphon.HostCleanup.Native.Linux, .Windows or .MacOS is the whole of that OS's behaviour. The
/// virtual defaults are the portable answers (the BCL only); abstract members have no portable answer.
/// Antiphon.HostCleanup chooses the implementation once per process (CheckpointNativePlatforms, docs/native-platforms.md).
/// </summary>
public abstract class CheckpointNativePlatform
{
    public abstract CheckpointPlatform Platform { get; }

    // Stable for the life of one boot. A change or clock correction can only prevent cleanup, never authorize it.
    public abstract string BootId();
    public abstract string PidNamespace();
    // The effective owner this process stamps and compares (euid on POSIX, a SID hash on Windows).
    public abstract uint Owner();

    // A byte-stable process start token and its scheduler state. The default reads Process.StartTime.
    public virtual (long Token, char State) StartToken(int pid, Process process) =>
        (process.StartTime.ToUniversalTime().Ticks, 'R');

    // ICheckpointCleanupIo.Exists: something exists at the name (not followed).
    public virtual bool Exists(string path) => Directory.Exists(path) || File.Exists(path);

    public virtual string? LinkTarget(string path) => new DirectoryInfo(path).LinkTarget ?? new FileInfo(path).LinkTarget;

    // The entry's own attributes from one direct no-follow read that showed no reparse point. Null: no such read here,
    // so the caller takes its full link checks. Security: only a real, direct, no-follow read may answer non-null.
    public virtual FileAttributes? PlainAttributes(string path) => null;

    // ICheckpointCleanupIo.PlainlyNotLinkOrAbsent. The same security rule as PlainAttributes applies.
    public virtual bool PlainlyNotLinkOrAbsent(string path) => false;

    // ICheckpointCleanupIo.PlainlyNoLinkInPath, under the same rule.
    public virtual bool PlainlyNoLinkInPath(string path, out bool exists)
    {
        exists = false;
        return false;
    }

    // ICheckpointCleanupIo.IsTrustedSystemLink: false unless the OS provably owns and protects the link.
    public virtual bool IsTrustedSystemLink(string path) => false;

    public virtual WrittenFile WriteBytesStamped(ICheckpointCleanupIo io, string path, ReadOnlySpan<byte> bytes) =>
        new(WriteBytesAndIdentity(io, path, bytes), bytes.Length, 0);
    public virtual bool HoldsWritten(string path, WrittenFile file, out FilesystemIdentity identity)
    {
        identity = default;
        return false;
    }

    // ICheckpointCleanupIo.WriteBytesAndIdentity. io is the facade, so the default reads back through it.
    public virtual FilesystemIdentity WriteBytesAndIdentity(ICheckpointCleanupIo io, string path, ReadOnlySpan<byte> bytes)
    {
        io.WriteBytes(path, bytes);
        return FilesystemIdentityReader.Read(io, path);
    }

    public virtual void Move(string source, string destination, bool overwrite) => File.Move(source, destination, overwrite);

    // ICheckpointCleanupIo.ReplaceKeeping: rename has no form that keeps the replaced file, so it is copied first.
    public virtual void ReplaceKeeping(string source, string destination, string backup)
    {
        File.Copy(destination, backup, overwrite: false);
        Move(source, destination, overwrite: true);
    }

    // portable: true asks for the BCL answer even where a native one exists.
    public virtual CheckpointStat Stat(string path, bool portable = false) => PortableStat(path);

    // Seal custody. POSIX returns Stat; Windows reads an opened handle.
    public virtual CheckpointStat CustodyStat(string path) => Stat(path);

    // 0 on success, otherwise the native error. The directory must be owner-only (0700 or an owner-only DACL).
    public abstract int CreateExclusiveDirectory(string path);

    // The name of another process holding the path open, when one is known cheaply. Null leaves stall text unchanged.
    public virtual string? Holder(string path) => null;

    public abstract ICheckpointReadHandle OpenRead(string path, CheckpointReadOpen request);

    public abstract void DeleteAnchored(string path, FilesystemIdentity expectedEntry, bool directory);
    public abstract IReadOnlyList<AnchoredChild> ListAnchored(string directory);
    public virtual IEnumerable<AnchoredChild> EnumerateAnchored(string directory) => ListAnchored(directory);
    public abstract void UnlinkAnchored(string directory, string name, bool directoryEntry, ulong device, ulong inode);
    public abstract void TruncateAnchored(string directory, string name, long length);

    // fstat of a handle the caller already opened: null when it is a regular, single-link file this user owns.
    public abstract string? Untrusted(SafeFileHandle handle, out FilesystemIdentity identity);

    // Both paths are confined siblings. Never a copy on cross-volume failure.
    public abstract void ReplaceSameVolumeFile(string source, string destination);

    // Anchor an owned tree at an existing authority and delete it through retained handles. Platforms without it refuse.
    internal virtual (long Entries, long Bytes) DeleteOwnedTree(string authority, FilesystemIdentity authorityIdentity,
        string? container, string name, FilesystemIdentity expected, CheckpointTreeProof? proof,
        Action<string>? verified, Func<string, ulong, ulong>? mountId) =>
        throw new IOException("anchored-delete-unavailable");

    // The BCL answer: kind, size and last write only. Directories and links carry no identity.
    public static CheckpointStat PortableStat(string path)
    {
        try
        {
            var file = new FileInfo(path);
            var kind = file.LinkTarget is not null ? "symlink" : file.Exists ? "file" : Directory.Exists(path) ? "directory" : "absent";
            if (kind == "absent") return new(kind, 0, 0, 0, 0, 0);
            var written = kind == "directory" ? Directory.GetLastWriteTimeUtc(path) : file.LastWriteTimeUtc;
            return new(kind, 0, 0, kind == "file" ? file.Length : 0, (written.Ticks - DateTime.UnixEpoch.Ticks) * 100, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        { return new("unknown", 0, 0, 0, 0, 0); }
    }
}

internal sealed record CheckpointTreeProof(string Name, FilesystemIdentity Identity, string Text, bool AllowAbsent);

// Windows custody reads retry a sharing violation this many times (first open plus waits). 20 * 50 ms keeps a share-none
// holder that drops inside the bound adoptable, and one that never drops unknown so cleanup still refuses.
internal static class CheckpointCustodyRetry
{
    internal const int Attempts = 21;
    internal const int DelayMilliseconds = 50;

    // Test seam: observes each sharing-violation retry (path, attempt) before its wait, on the calling
    // flow only. A test releases its share-none holder from here instead of racing a wall-clock sleep.
    internal static readonly AsyncLocal<Action<string, int>?> Observer = new();
}

/// <summary>
/// An OS with no project of its own, or one this build left out (AntiphonNativePlatforms). Exactly the answers the
/// combined CheckpointNativeIo gave such an OS before the split: portable reads, and every native operation refused.
/// </summary>
public sealed class UnsupportedCheckpointNativePlatform : CheckpointNativePlatform
{
    private const string BootFormat = "yyyyMMddHHmm";

    public override CheckpointPlatform Platform => CheckpointPlatform.Other;

    public override string BootId() =>
        (DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64))
            .UtcDateTime.ToString(BootFormat, CultureInfo.InvariantCulture);

    public override string PidNamespace() => "windows-local";
    public override uint Owner() => uint.MaxValue;

    public override int CreateExclusiveDirectory(string path)
    {
        if (OperatingSystem.IsWindows()) return 1; // A Windows build without the Windows project cannot seal a DACL.
        return MakeUnix(path, 448) == 0 ? 0 : Marshal.GetLastPInvokeError();
    }

    public override ICheckpointReadHandle OpenRead(string path, CheckpointReadOpen request) =>
        throw new InvalidDataException("opened-handle verification unsupported on this platform");

    public override void DeleteAnchored(string path, FilesystemIdentity expectedEntry, bool directory) =>
        throw new IOException("anchored-delete-unavailable");
    public override IReadOnlyList<AnchoredChild> ListAnchored(string directory) =>
        throw new IOException("anchored-delete-unavailable");
    public override void UnlinkAnchored(string directory, string name, bool directoryEntry, ulong device, ulong inode) =>
        throw new IOException("anchored-delete-unavailable");
    public override void TruncateAnchored(string directory, string name, long length) =>
        throw new IOException("anchored-delete-unavailable");

    public override string? Untrusted(SafeFileHandle handle, out FilesystemIdentity identity)
    {
        identity = default;
        return "unreadable-link-count";
    }

    public override void ReplaceSameVolumeFile(string source, string destination) =>
        throw new IOException("atomic cache replacement unsupported");

    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    private static extern int MakeUnix(string path, uint mode);
}
