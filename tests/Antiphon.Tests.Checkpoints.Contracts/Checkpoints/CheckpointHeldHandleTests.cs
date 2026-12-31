using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.Tests.TestHelpers;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointHeldHandleTests : CheckpointTestBase
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void gate_and_append_record_identity_without_reopening(bool gate)
    {
        var root = TempDir();
        var path = Path.Combine(root, gate ? "publication.lock" : "usage.jsonl");
        File.WriteAllBytes(path, [1]);
        var io = new ExclusiveOpenIo(path);
        var context = new CheckpointCleanupContext(io, CheckpointCleanupDefaults.Context.Git);
        var write = new CheckpointWrite(context);
        var expected = FilesystemIdentityReader.Read(io, path);
        expected.IsBound.ShouldBeTrue();

        var refusal = gate
            ? write.OpenGate(path, write.Under(root), out var stream)
            : write.OpenAppend(path, write.Under(root), out stream, FileShare.None);
        using (stream)
        {
            refusal.ShouldBeNull();
            var file = stream.ShouldBeOfType<FileStream>();
            io.ExclusivePathProbes.ShouldBe(0, "identity must come from the retained handle");
            write.WasCreated(path).ShouldBeTrue();
            context.Registry.Identity(path).ShouldBe(expected);
            if (OperatingSystem.IsWindows())
            {
                var conflict = Should.Throw<IOException>(() =>
                {
                    using var contender = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                });
                (conflict.HResult & 0xffff).ShouldBe(32);
            }
            if (!gate)
                file.WriteByte(2);
        }

        File.ReadAllBytes(path).ShouldBe(gate ? new byte[] { 1 } : new byte[] { 1, 2 });
    }

    [Test]
    public void open_create_disposes_the_stream_when_recording_identity_throws()
    {
        var root = TempDir();
        var path = Path.Combine(root, "staged.seal");
        var io = new ThrowingHandleIo(path);
        var context = new CheckpointCleanupContext(io, CheckpointCleanupDefaults.Context.Git);
        var write = new CheckpointWrite(context);
        Stream? returned = null;
        try
        {
            var fault = Should.Throw<IOException>(() => write.OpenCreate(path, write.Under(root), out returned));
            fault.ShouldBeSameAs(io.Fault);
            io.OpenedHandle.ShouldNotBeNull().IsClosed.ShouldBeTrue("the failed handoff must release the exclusive handle");
            returned.ShouldBeNull();
            write.WasCreated(path).ShouldBeFalse();
            using var reopened = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
        }
        finally
        {
            io.Opened?.Dispose();
        }
    }

    // The native bound write (group-110 round 24): the identity it answers from the handle it wrote through is the one a
    // custody read of the path gives afterwards, for a new entry and for the fallback over an existing one.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void native_write_answers_the_identity_a_custody_read_gives(bool existing)
    {
        var root = TempDir();
        var path = Path.Combine(root, "state.json.tmp");
        if (existing)
            File.WriteAllBytes(path, [9, 9, 9, 9]);
        var io = new CheckpointNativeIo();

        var identity = io.WriteBytesAndIdentity(path, [1, 2, 3]);

        identity.IsBound.ShouldBeTrue();
        identity.ShouldBe(FilesystemIdentityReader.Read(io, path));
        File.ReadAllBytes(path).ShouldBe(new byte[] { 1, 2, 3 });
    }

    // First record wins (CheckpointCreationRegistry): a rewrite keeps the first identity and content record, so the
    // write path reads the destination's identity once and hashes it once, not on every rewrite (group-110 round 24).
    // recognised: the platform may prove a publication without its content (ICheckpointCleanupIo.HoldsWritten, Windows).
    // Then nothing is read at all, and the records are still what the reads would have given.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void rewrites_read_a_recorded_destination_once(bool recognised)
    {
        var root = TempDir();
        var path = Path.Combine(root, "state.json");
        var io = new CustodyCountingIo(path, recognised);
        var context = new CheckpointCleanupContext(io, CheckpointCleanupDefaults.Context.Git);
        var write = new CheckpointWrite(context);
        var unread = recognised && OperatingSystem.IsWindows();

        write.Text(path, "first", write.Under(root)).ShouldBeNull();
        var identity = context.Registry.Identity(path).ShouldNotBeNull();
        var content = write.CreationRecord(path).ShouldNotBeNull();
        identity.ShouldBe(FilesystemIdentityReader.Read(new CheckpointNativeIo(), path));
        content.ShouldBe("5:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData("first"u8)));
        // Identity read of the published file; zero only when it was recognised. (A content read's own pre-open Stat on
        // Linux is not counted.)
        var probes = io.PathProbes;
        if (unread) probes.ShouldBe(0);
        else probes.ShouldBeGreaterThan(0);
        var reads = io.PathReads; // content streams: the publication's verification read and the content record's hash

        write.Text(path, "second", write.Under(root)).ShouldBeNull();
        write.Append(path, " third", write.Under(root)).ShouldBeNull();

        io.PathProbes.ShouldBe(probes, "a recorded identity is not read again");
        if (unread) io.PathReads.ShouldBe(0, "a recognised publication is not read");
        else io.PathReads.ShouldBe(reads + 1, "only the second publication's verification reads it; a recorded content is not hashed again");
        io.PathOpens.ShouldBeGreaterThan(io.PathReads, "the recorded content is still verified on an opened handle");
        context.Registry.Identity(path).ShouldBe(identity);
        write.CreationRecord(path).ShouldBe(content);
        File.ReadAllText(path).ShouldBe("second third");
    }

    private sealed class CustodyCountingIo(string path, bool recognised) : ForwardingNativeIo, ICheckpointCleanupIo
    {
        public override bool HoldsWritten(string target, WrittenFile file, out FilesystemIdentity identity)
        {
            identity = default;
            return recognised && base.HoldsWritten(target, file, out identity);
        }
        internal int PathProbes { get; private set; }
        internal int PathReads { get; private set; }
        internal int PathOpens { get; private set; }
        CheckpointStat ICheckpointCleanupIo.CustodyStat(string target)
        {
            if (target == path) { PathProbes++; _statBeforeOpen = false; }
            return base.CustodyStat(target);
        }
        // On Linux a Stat is an identity probe unless the next call on the path is the content read's open: Consume
        // stats the path just before opening it, and that check belongs to the read (counted in PathOpens), not to an
        // identity re-read.
        private bool _statBeforeOpen;
        CheckpointStat ICheckpointCleanupIo.Stat(string target, bool portable)
        {
            if (target == path && !OperatingSystem.IsWindows()) { PathProbes++; _statBeforeOpen = true; }
            return base.Stat(target, portable);
        }
        public override ICheckpointReadHandle OpenRead(string target, CheckpointReadOpen request)
        {
            var handle = base.OpenRead(target, request);
            if (target != path) return handle;
            if (_statBeforeOpen) PathProbes--;
            _statBeforeOpen = false;
            PathOpens++;
            return new StreamCountingHandle(handle, () => PathReads++);
        }
    }

    private sealed class StreamCountingHandle(ICheckpointReadHandle inner, Action streamed) : ICheckpointReadHandle
    {
        public CheckpointHandleStat Inspect() => inner.Inspect();
        public Stream OpenStream() { streamed(); return inner.OpenStream(); }
        public void Dispose() => inner.Dispose();
    }

    // The recorded-content check is the content read's own verification (round 24 review round 2): a parent directory
    // swapped to a link after the write's link checks leaves the opened file outside the destination's parent, and the
    // append or overwrite is refused as the hash would have refused it.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void recorded_destination_whose_parent_is_swapped_to_a_link_is_refused(bool copy)
    {
        var root = TempDir();
        var outside = TempDir();
        var parent = Path.Combine(root, "run");
        var name = copy ? "report.md" : "state.history.jsonl";
        var path = Path.Combine(parent, name);
        File.WriteAllText(Path.Combine(outside, name), "foreign");
        var source = Path.Combine(root, "source.md");
        File.WriteAllText(source, "copied");
        var io = new ParentLinkAfterWriteIo(parent, Path.Combine(root, "run.moved"), outside);
        var context = new CheckpointCleanupContext(io, CheckpointCleanupDefaults.Context.Git);
        var write = new CheckpointWrite(context);
        write.Text(path, "first\n", write.Under(root)).ShouldBeNull();
        write.CreationRecord(path).ShouldNotBeNull();

        io.Armed = true;
        try
        {
            var refused = Should.Throw<IOException>(() => copy
                ? write.CopyOverwrite(source, path, write.Under(root))
                : write.Append(path, "second\n", write.Under(root)));
            io.Swapped.ShouldBeTrue("the parent was swapped after the write");
            refused.Message.ShouldBe("receipt-read-refused: " + path + ": opened file is outside root");
        }
        finally
        {
            if (io.Swapped) Directory.Delete(parent);
        }
    }

    private sealed class ParentLinkAfterWriteIo(string parent, string moved, string target) : ForwardingNativeIo, ICheckpointCleanupIo
    {
        internal bool Armed;
        internal bool Swapped;
        void ICheckpointCleanupIo.AppendText(string path, string text) { base.AppendText(path, text); Swap(); }
        void ICheckpointCleanupIo.Copy(string source, string destination, bool overwrite)
        {
            base.Copy(source, destination, overwrite);
            Swap();
        }
        private void Swap()
        {
            if (!Armed) return;
            Armed = false;
            Directory.Move(parent, moved);
            DirectoryLinkHelper.Create(parent, target);
            Swapped = true;
        }
    }

    // The skipped hash of a recorded destination still refuses a destination that is no longer a single-link regular
    // file: an append onto a journal swapped to a hard link to a foreign file, and an overwrite that wrote through a
    // hard-linked destination (group-110 round 24 review B1).
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void recorded_destination_swapped_to_a_hard_link_is_refused(bool copy)
    {
        var root = TempDir();
        var outside = TempDir();
        var foreign = Path.Combine(outside, "foreign.txt");
        File.WriteAllText(foreign, "foreign");
        var path = Path.Combine(root, copy ? "report.md" : "state.history.jsonl");
        var source = Path.Combine(root, "source.md");
        File.WriteAllText(source, "copied");
        var context = new CheckpointCleanupContext(new CheckpointNativeIo(), CheckpointCleanupDefaults.Context.Git);
        var write = new CheckpointWrite(context);
        write.Text(path, "first\n", write.Under(root)).ShouldBeNull();
        write.CreationRecord(path).ShouldNotBeNull();

        File.Delete(path);
        if (OperatingSystem.IsWindows()) CreateHardLink(path, foreign, IntPtr.Zero).ShouldBeTrue(Marshal.GetLastPInvokeError().ToString());
        else HardLinkUnix(foreign, path).ShouldBe(0, Marshal.GetLastPInvokeError().ToString());

        if (copy && OperatingSystem.IsMacOS())
        {
            // .NET's macOS File.Copy(overwrite) unlinks the destination and clones a new file (APFS clonefile) instead of
            // writing through it, so the foreign bytes are never reachable and no multi-link file remains to refuse.
            Should.NotThrow(() => write.CopyOverwrite(source, path, write.Under(root))).ShouldBeNull();
            File.ReadAllText(foreign).ShouldBe("foreign");
            File.ReadAllText(path).ShouldBe("copied");
            return;
        }
        var refused = Should.Throw<IOException>(() => copy
            ? write.CopyOverwrite(source, path, write.Under(root))
            : write.Append(path, "second\n", write.Under(root)));
        refused.Message.ShouldBe("receipt-read-refused: " + path + ": selected file has multiple links");
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr security);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int HardLinkUnix(string existing, string link);

    private sealed class ThrowingHandleIo(string path) : ForwardingNativeIo
    {
        internal IOException Fault { get; } = new("injected handle inspection failure");
        internal ThrowingHandleFile? Opened { get; private set; }
        internal SafeFileHandle? OpenedHandle { get; private set; }

        public override Stream Open(string target, FileMode mode, FileAccess access, FileShare share)
        {
            if (target != path)
                return base.Open(target, mode, access, share);
            var file = new ThrowingHandleFile(target, mode, access, share, Fault);
            Opened = file;
            OpenedHandle = file.NativeHandle;
            return file;
        }
    }

    private sealed class ThrowingHandleFile(string path, FileMode mode, FileAccess access, FileShare share, IOException fault)
        : FileStream(path, mode, access, share)
    {
        internal SafeFileHandle NativeHandle => base.SafeFileHandle;
        public override SafeFileHandle SafeFileHandle => throw fault;
    }
}
