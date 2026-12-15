using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.Tests.TestHelpers;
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
    [Test]
    public void rewrites_read_a_recorded_destination_once()
    {
        var root = TempDir();
        var path = Path.Combine(root, "state.json");
        var io = new CustodyCountingIo(path);
        var context = new CheckpointCleanupContext(io, CheckpointCleanupDefaults.Context.Git);
        var write = new CheckpointWrite(context);

        write.Text(path, "first", write.Under(root)).ShouldBeNull();
        var identity = context.Registry.Identity(path).ShouldNotBeNull();
        var content = write.CreationRecord(path).ShouldNotBeNull();
        io.PathProbes.ShouldBe(1);
        var reads = io.PathReads; // the publication's verification read and the content record's hash

        write.Text(path, "second", write.Under(root)).ShouldBeNull();
        write.Append(path, " third", write.Under(root)).ShouldBeNull();

        io.PathProbes.ShouldBe(1, "a recorded identity is not read again");
        io.PathReads.ShouldBe(reads + 1, "only the second publication's verification reads it; a recorded content is not hashed again");
        context.Registry.Identity(path).ShouldBe(identity);
        write.CreationRecord(path).ShouldBe(content);
        File.ReadAllText(path).ShouldBe("second third");
    }

    private sealed class CustodyCountingIo(string path) : ForwardingNativeIo, ICheckpointCleanupIo
    {
        internal int PathProbes { get; private set; }
        internal int PathReads { get; private set; }
        CheckpointStat ICheckpointCleanupIo.CustodyStat(string target)
        {
            if (target == path) PathProbes++;
            return base.CustodyStat(target);
        }
        CheckpointStat ICheckpointCleanupIo.Stat(string target, bool portable)
        {
            if (target == path && !OperatingSystem.IsWindows()) PathProbes++;
            return base.Stat(target, portable);
        }
        public override ICheckpointReadHandle OpenRead(string target, CheckpointReadOpen request)
        {
            if (target == path) PathReads++;
            return base.OpenRead(target, request);
        }
    }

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
