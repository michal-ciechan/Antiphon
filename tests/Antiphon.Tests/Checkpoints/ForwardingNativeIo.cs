using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Tests.Checkpoints;

// A native ICheckpointCleanupIo whose members subclasses can override one at a time. Shared by the Checkpoints classes
// and the contracts suite (moved out of AnchoredPathDeleteWitnessTests.cs, group-110 round 16).
internal class ForwardingNativeIo : ICheckpointCleanupIo
{
    private readonly ICheckpointCleanupIo _inner = new CheckpointNativeIo();
    public int CurrentProcessId => _inner.CurrentProcessId;
    public string MachineName => _inner.MachineName;
    public string BootId => _inner.BootId;
    public string PidNamespace => _inner.PidNamespace;
    public string ImageDirectory => _inner.ImageDirectory;
    public string CurrentDirectory => _inner.CurrentDirectory;
    public CheckpointPlatform Platform => _inner.Platform;
    public uint Owner => _inner.Owner;
    public CheckpointProcessSnapshot Process(int pid) => _inner.Process(pid);
    public DateTime CreationTimeUtc(string path) => _inner.CreationTimeUtc(path);
    public DateTime LastWriteTimeUtc(string path) => _inner.LastWriteTimeUtc(path);
    public string StreamPath(Stream stream) => _inner.StreamPath(stream);
    public virtual bool FileExists(string path) => _inner.FileExists(path);
    public virtual bool DirectoryExists(string path) => _inner.DirectoryExists(path);
    public FileAttributes Attributes(string path) => _inner.Attributes(path);
    public string? LinkTarget(string path) => _inner.LinkTarget(path);
    public long Length(string path) => _inner.Length(path);
    public virtual IEnumerable<string> Enumerate(string path) => _inner.Enumerate(path);
    public CheckpointStat Stat(string path, bool portable = false) => _inner.Stat(path, portable);
    public CheckpointStat CustodyStat(string path) => _inner.CustodyStat(path);
    public int CreateExclusiveDirectory(string path) => _inner.CreateExclusiveDirectory(path);
    public void CreateDirectory(string path) => _inner.CreateDirectory(path);
    public virtual Stream Open(string path, FileMode mode, FileAccess access, FileShare share) => _inner.Open(path, mode, access, share);
    public virtual ICheckpointReadHandle OpenRead(string path, CheckpointReadOpen request) => _inner.OpenRead(path, request);
    public void WriteBytes(string path, ReadOnlySpan<byte> bytes) => _inner.WriteBytes(path, bytes);
    public WrittenFile WriteBytesStamped(string path, ReadOnlySpan<byte> bytes) => _inner.WriteBytesStamped(path, bytes);
    public virtual bool HoldsWritten(string path, WrittenFile file, out FilesystemIdentity identity) => _inner.HoldsWritten(path, file, out identity);
    public void AppendText(string path, string text) => _inner.AppendText(path, text);
    public void Copy(string source, string destination, bool overwrite) => _inner.Copy(source, destination, overwrite);
    public virtual void Move(string source, string destination, bool overwrite) => _inner.Move(source, destination, overwrite);
    public virtual void Unlink(string path) => _inner.Unlink(path);
    public virtual void RemoveDirectory(string path, bool recursive) => _inner.RemoveDirectory(path, recursive);
    public virtual void DeleteAnchored(string path, FilesystemIdentity expectedEntry, bool directory) =>
        _inner.DeleteAnchored(path, expectedEntry, directory);
    public virtual IReadOnlyList<AnchoredChild> ListAnchored(string directory) => _inner.ListAnchored(directory);
    public virtual void UnlinkAnchored(string directory, string name, bool directoryEntry, ulong device = 0, ulong inode = 0) =>
        _inner.UnlinkAnchored(directory, name, directoryEntry, device, inode);
    public virtual void TruncateAnchored(string directory, string name, long length) =>
        _inner.TruncateAnchored(directory, name, length);
    public virtual string? EnvironmentVariable(string name) => _inner.EnvironmentVariable(name);
    // Subclasses may model paths, so tracked-path checks stay with git unless one opts in.
    public virtual bool ReadsRealFileSystem => false;
}

// A Windows-shaped IO that records the stream it opened exclusively on one path and counts the custody probes of that
// path while the stream is held. Used by CheckpointHeldHandleTests (contracts suite, group-110 round 21).
internal sealed class ExclusiveOpenIo(string protectedPath) : ForwardingNativeIo, ICheckpointCleanupIo
{
    private Stream? _exclusive;
    internal int ExclusivePathProbes { get; private set; }
    CheckpointPlatform ICheckpointCleanupIo.Platform => CheckpointPlatform.Windows;
    public override Stream Open(string path, FileMode mode, FileAccess access, FileShare share)
    {
        var opened = CheckpointCleanupDefaults.Context.Io.Open(path, mode, access, share);
        if (path == protectedPath && share == FileShare.None)
            _exclusive = opened;
        return opened;
    }
    CheckpointStat ICheckpointCleanupIo.CustodyStat(string path)
    {
        if (path != protectedPath || _exclusive?.CanWrite != true)
            return base.CustodyStat(path);
        ExclusivePathProbes++;
        return new CheckpointStat("unknown", 0, 0, 0, 0, 0);
    }
}
