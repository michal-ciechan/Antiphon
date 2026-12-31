using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Antiphon.Checkpoints;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
// The verified reader's large-file digest and receipt bounds and the native IO's one-read shortcuts. The confinement
// ledger these stamps once served went with it (operator, 2026-12-21: no hashing of files outside git); the reader stays,
// for receipts, the output ledger and the tool copy. The class starts no child and carries no spawn limiter.
public sealed class CheckpointLargeStampTests : CheckpointTestBase
{
    private const long MiB = 1024 * 1024;

    [Test]
    public void plain_attribute_shortcut_still_sees_a_directory_link()
    {
        var root = TempDir();
        var real = Path.Combine(root, "real");
        Directory.CreateDirectory(real);
        var kept = Path.Combine(real, "keep.txt");
        File.WriteAllText(kept, "original");
        using var link = DirectoryLink.TryCreate(Path.Combine(root, "link"), real);
        if (link is null)
            Skip.Test("no directory link on this host");
        Antiphon.HostCleanup.Checkpoints.CheckpointNativeIo.PlainAttributes(link!.Path).ShouldBeNull();
        if (OperatingSystem.IsWindows())
            Antiphon.HostCleanup.Checkpoints.CheckpointNativeIo.PlainAttributes(real).ShouldNotBeNull();
        SafeWrite.Text(Path.Combine(link.Path, "keep.txt"), "changed", SafeWrite.Under(root)).ShouldBe("link-component");
        File.ReadAllText(kept).ShouldBe("original");
    }

    // Group-110 round 27: SafeDelete's owner walk asks Exists for `.git` at every ancestor, which the native IO answers
    // from one direct attribute read where it can. Every shape must get the pair's answer (DirectoryExists, then
    // FileExists), including names the one read declines (trailing separator, relative, long) and a directory link.
    [Test]
    public void one_read_existence_answers_what_the_directory_and_file_reads_answer()
    {
        var root = TempDir();
        Antiphon.HostCleanup.Checkpoints.ICheckpointCleanupIo seam = new Antiphon.HostCleanup.Checkpoints.CheckpointNativeIo();
        var directory = Path.Combine(root, "dir");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "file.txt");
        File.WriteAllText(file, "x");
        var gitFile = Path.Combine(root, ".git");
        File.WriteAllText(gitFile, "gitdir: elsewhere");
        var deep = root;
        while (deep.Length < 300) deep = Path.Combine(deep, "long-directory-segment");
        Directory.CreateDirectory(deep);
        var readOnly = Path.Combine(root, "readonly.txt");
        File.WriteAllText(readOnly, "r");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly | FileAttributes.Hidden);
        var shapes = new List<(string Path, bool? Expected)>
        {
            (directory, true), (file, true), (gitFile, true), (readOnly, true), (deep, true),
            (Path.Combine(deep, "missing"), false),
            (Path.Combine(root, "missing"), false), (Path.Combine(root, "missing", ".git"), false),
            (Path.Combine(file, ".git"), false), (directory + Path.DirectorySeparatorChar, true),
            (file + Path.DirectorySeparatorChar, false), (Path.Combine(root, "dir", "..", "dir", "file.txt"), true),
            ("", false),
        };
        // Links named .git, each in its own parent as FindOwner meets them: a live and a dangling directory link
        // (a junction on Windows), a live and a dangling file symlink. The one read must not follow any of them; the
        // pair's answer (whatever the BCL says for a link) is the expected one.
        var links = new List<IDisposable>();
        var missing = new List<string>();
        try
        {
            AddDirectoryLink("live-dir-link", dangling: false);
            AddDirectoryLink("dangling-dir-link", dangling: true);
            AddFileLink("live-file-link", dangling: false);
            AddFileLink("dangling-file-link", dangling: true);
            foreach (var (path, expected) in shapes)
            {
                var pair = Directory.Exists(path) || File.Exists(path);
                if (expected is { } known) pair.ShouldBe(known, path);
                seam.Exists(path).ShouldBe(pair, path);
            }
        }
        finally
        {
            foreach (var link in links) link.Dispose();
            File.SetAttributes(readOnly, FileAttributes.Normal);
        }
        if (missing.Count > 0)
            Skip.Test("compared every other shape; could not create " + string.Join(", ", missing)
                + (missing.Any(m => m.Contains("file-link")) ? " (" + FileLink.PrivilegeReason + ")" : ""));

        void AddDirectoryLink(string parentName, bool dangling)
        {
            var parent = Path.Combine(root, parentName);
            Directory.CreateDirectory(parent);
            var target = Path.Combine(parent, "target");
            Directory.CreateDirectory(target);
            var link = DirectoryLink.TryCreate(Path.Combine(parent, ".git"), target);
            if (link is null) { missing.Add(parentName); return; }
            links.Add(link);
            if (dangling) Directory.Delete(target);
            shapes.Add((link.Path, dangling ? null : true));
        }

        void AddFileLink(string parentName, bool dangling)
        {
            var parent = Path.Combine(root, parentName);
            Directory.CreateDirectory(parent);
            var target = Path.Combine(parent, "target.txt");
            File.WriteAllText(target, "gitdir: elsewhere");
            var link = FileLink.TryCreate(Path.Combine(parent, ".git"), target);
            if (link is null) { missing.Add(parentName); return; }
            links.Add(link);
            if (dangling) File.Delete(target);
            shapes.Add((link.Path, dangling ? null : true));
        }
    }

    // Group-110 round 29: the write and delete link checks (SafeWrite.IsLink, SafeDelete.IsReparse) stop at
    // PlainlyNotLinkOrAbsent, which the native IO answers from one direct read for a plain entry, a missing name and the
    // drive root. Wherever it says true, the full check it skips (LinkTarget, then the ReparsePoint attribute, with any
    // failure meaning "not a link") must say "not a link"; every link shape, live or dangling, must get false. The
    // missing names and the drive root must take the one read (true) on Windows: that is the cost it removes.
    // PlainlyNoLinkInPath answers the same for a path and all its ancestors from one open: true only where the walk finds
    // no link at any level, and on Windows it must be true for every ordinary or missing name.
    [Test]
    public void one_read_link_check_answers_what_the_link_reads_answer()
    {
        var root = TempDir();
        Antiphon.HostCleanup.Checkpoints.ICheckpointCleanupIo seam = new Antiphon.HostCleanup.Checkpoints.CheckpointNativeIo();
        var directory = Path.Combine(root, "dir");
        Directory.CreateDirectory(directory);
        var file = Path.Combine(directory, "file.txt");
        File.WriteAllText(file, "x");
        var readOnly = Path.Combine(root, "readonly.txt");
        File.WriteAllText(readOnly, "r");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly | FileAttributes.Hidden);
        var deep = root;
        while (deep.Length < 300) deep = Path.Combine(deep, "long-directory-segment");
        Directory.CreateDirectory(deep);
        var windows = OperatingSystem.IsWindows();
        // (path, one read expected on Windows: true = answered by the read, false = declined or a link, null = either)
        var shapes = new List<(string Path, bool? Taken)>
        {
            (directory, true), (file, true), (readOnly, true), (root, true),
            (Path.Combine(root, "missing"), true), (Path.Combine(root, "missing", "child.txt"), true),
            (Path.Combine(file, "child.txt"), null), (Path.GetPathRoot(root)!, true),
            (Path.Combine(root, "missing") + Path.DirectorySeparatorChar, false),
            (Path.Combine(deep, "missing"), false), (deep, null), ("", false),
        };
        // A cloud files placeholder folder is a reparse point no open is redirected by; the walk calls it a link. Only a
        // machine with OneDrive has one (its tag needs the cloud filter behind it), and it is only read here.
        if (windows && Environment.GetEnvironmentVariable("OneDrive") is { Length: > 3 } cloud && Directory.Exists(cloud))
        {
            shapes.Add((cloud, null));
            shapes.Add((Path.Combine(cloud, "antiphon-missing", "child.txt"), null));
        }
        var links = new List<IDisposable>();
        var missing = new List<string>();
        try
        {
            AddDirectoryLink("live-dir-link", dangling: false);
            AddDirectoryLink("dangling-dir-link", dangling: true);
            AddFileLink("live-file-link", dangling: false);
            AddFileLink("dangling-file-link", dangling: true);
            foreach (var (path, taken) in shapes)
            {
                var full = FullCheckSaysLink(seam, path);
                var one = seam.PlainlyNotLinkOrAbsent(path);
                if (one) full.ShouldBeFalse(path);
                if (windows && taken is { } expected) one.ShouldBe(expected, path);
                if (!windows) one.ShouldBeFalse(path);

                var whole = seam.PlainlyNoLinkInPath(path, out var exists);
                if (whole)
                {
                    for (var at = path; !string.IsNullOrEmpty(at); at = Path.GetDirectoryName(at))
                        FullCheckSaysLink(seam, at).ShouldBeFalse(path + " through " + at);
                    exists.ShouldBe(File.Exists(path) || Directory.Exists(path), path);
                }
                if (windows && taken == true && path != Path.GetPathRoot(root)) whole.ShouldBeTrue(path);
                if (!windows) whole.ShouldBeFalse(path);
            }
            // Spellings only Win32 normalizes are never opened as they are.
            foreach (var spelled in new[] { @"missing\..\dir", "dir/file.txt", @".\dir", @"dir\\file.txt", "dir.", "dir ", "dir:stream" })
                seam.PlainlyNoLinkInPath(root + Path.DirectorySeparatorChar + spelled, out _).ShouldBeFalse(spelled);
        }
        finally
        {
            foreach (var link in links) link.Dispose();
            File.SetAttributes(readOnly, FileAttributes.Normal);
        }
        if (missing.Count > 0)
            Skip.Test("compared every other shape; could not create " + string.Join(", ", missing)
                + (missing.Any(m => m.Contains("file-link")) ? " (" + FileLink.PrivilegeReason + ")" : ""));

        void AddDirectoryLink(string name, bool dangling)
        {
            var target = Path.Combine(root, name + "-target");
            Directory.CreateDirectory(target);
            var link = DirectoryLink.TryCreate(Path.Combine(root, name), target);
            if (link is null) { missing.Add(name); return; }
            links.Add(link);
            if (dangling) Directory.Delete(target);
            FullCheckSaysLink(seam, link.Path).ShouldBeTrue(link.Path);
            shapes.Add((link.Path, false));
            shapes.Add((Path.Combine(link.Path, "child.txt"), null));
        }

        void AddFileLink(string name, bool dangling)
        {
            var target = Path.Combine(root, name + "-target.txt");
            File.WriteAllText(target, "t");
            var link = FileLink.TryCreate(Path.Combine(root, name), target);
            if (link is null) { missing.Add(name); return; }
            links.Add(link);
            if (dangling) File.Delete(target);
            FullCheckSaysLink(seam, link.Path).ShouldBeTrue(link.Path);
            shapes.Add((link.Path, false));
        }
    }

    // SafeWrite.IsLink after its one-read step: a link target, else the ReparsePoint attribute; a failure is not a link.
    private static bool FullCheckSaysLink(Antiphon.HostCleanup.Checkpoints.ICheckpointCleanupIo io, string path)
    {
        try
        {
            if (!string.IsNullOrEmpty(io.LinkTarget(path))) return true;
            return (io.Attributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or NotSupportedException)
        {
            return false;
        }
    }

    [Test]
    public void C1532_content_and_receipt_limits_are_distinct()
    {
        var path = Path.Combine(TempDir(), "shape.bin");
        var f = new HostCleanupCheckpointFixture();
        var node = f.Io.Put(path, []);
        const long bound = 1L << 30;
        node.Stat = node.Stat with { Size = bound };
        var stream = new ZeroStream(bound);
        f.Io.StreamFactory = () => stream;
        // SHA-256 of 2^30 zero bytes, computed once outside the test (round 5: hashing a reference stream cost a
        // third of this test). The digest under test still streams and hashes all 2^30 bytes.
        const string expected = "49bc20df15e412a64472421e13fe86ff1c5165e18b2afccf160d4dc19fe68a14";
        ReceiptFile.Digest(f.Context, path).ShouldBe((bound, expected.ToUpperInvariant()));
        stream.Delivered.ShouldBe(bound);
        stream.LargestRequest.ShouldBeLessThanOrEqualTo(256 * 1024);
        f.Io.Count("open-read", path).ShouldBe(1);
        f.Io.Count("close-read", path).ShouldBe(1);

        f.Io.Events.Clear();
        node.Stat = node.Stat with { Size = bound + 1 };
        Should.Throw<IOException>(() => ReceiptFile.Digest(f.Context, path)).Message.ShouldContain("selected file exceeds size limit");
        f.Io.Count("stream").ShouldBe(0);
        node.Stat = node.Stat with { Size = bound };
        var growth = new ZeroStream(bound + 1);
        f.Io.StreamFactory = () => growth;
        Should.Throw<IOException>(() => ReceiptFile.Digest(f.Context, path)).Message.ShouldContain("selected file exceeds size limit");
        growth.Delivered.ShouldBe(bound + 1);
        growth.LargestRequest.ShouldBeLessThanOrEqualTo(256 * 1024);

        node.Stat = node.Stat with { Size = 64 * MiB };
        f.Io.StreamFactory = () => new ZeroStream(64 * MiB);
        var receipt = ReceiptFile.ReadBytes(f.Context, path);
        receipt.LongLength.ShouldBe(64 * MiB);
        receipt.All(b => b == 0).ShouldBeTrue();
        node.Stat = node.Stat with { Size = 64 * MiB + 1 };
        f.Io.Events.Clear();
        Should.Throw<IOException>(() => ReceiptFile.ReadBytes(f.Context, path)).Message.ShouldContain("selected file exceeds size limit");
        f.Io.Count("stream").ShouldBe(0);
        f.Io.Events.ShouldNotContain(e => e.Operation == "write" || e.Operation == "unlink" || e.Operation == "rmdir");
    }

    [Test]
    public void C1532_digest_preserves_verified_read_refusals()
    {
        foreach (var kind in new[] { "hardlink", "nonregular", "outside" })
        {
            var f = new HostCleanupCheckpointFixture();
            f.Io.HandleMetadata = m => kind switch
            {
                "hardlink" => m with { Links = 2 },
                "nonregular" => m with { Regular = false },
                _ => m with { Path = Path.Combine(f.Parent, "outside") },
            };
            var reason = kind switch { "hardlink" => "multiple links", "nonregular" => "not regular", _ => "outside root" };
            Should.Throw<IOException>(() => ReceiptFile.Digest(f.Context, f.Payload)).Message.ShouldContain(reason);
            f.Io.Count("stream").ShouldBe(0);
            f.Io.Count("open-read").ShouldBe(1);
            f.Io.Count("close-read").ShouldBe(1);
        }
        foreach (var mode in new[] { "progress", "stall", "cancel-before", "cancel-during", "eof", "grow", "shrink", "inspect" })
        {
            var f = new HostCleanupCheckpointFixture();
            var bytes = Enumerable.Range(0, 4 * 65536).Select(i => (byte)(i * 31)).ToArray();
            var node = f.Io.Put(f.Payload, bytes);
            using var caller = new CancellationTokenSource();
            if (mode == "cancel-before") caller.Cancel();
            var reads = 0;
            f.Io.StreamFactory = () => new PacedBytes(bytes, () =>
            {
                reads++;
                if (mode == "cancel-during" && reads == 2) caller.Cancel();
                if (reads == 5 && mode is "eof" or "grow" or "shrink" or "inspect")
                {
                    if (mode == "grow") node.Stat = node.Stat with { Size = bytes.Length + 1 };
                    if (mode == "shrink") node.Stat = node.Stat with { Size = bytes.Length - 1 };
                    if (mode == "inspect") f.Io.InspectFails = true;
                    f.Clock.Advance(CheckpointFileReader.StallDeadline);
                }
                else f.Clock.Advance(mode == "stall" && reads == 2 ? CheckpointFileReader.StallDeadline : TimeSpan.FromSeconds(1));
            });
            if (mode is "progress" or "eof")
            {
                var digest = ReceiptFile.Digest(f.Context, f.Payload, caller.Token);
                digest.Length.ShouldBe(bytes.Length);
                digest.Sha256.ShouldBe(Convert.ToHexString(SHA256.HashData(bytes)));
                reads.ShouldBe(5);
            }
            else
            {
                var error = Should.Throw<IOException>(() => ReceiptFile.Digest(f.Context, f.Payload, caller.Token));
                if (mode.StartsWith("cancel", StringComparison.Ordinal)) error.InnerException.ShouldBeAssignableTo<OperationCanceledException>();
                else error.Message.ShouldContain(mode == "inspect" ? "inspect failed" : "read-stalled");
            }
            f.Io.Count("open-read").ShouldBe(mode == "cancel-before" ? 0 : 1);
            f.Io.Count("close-read").ShouldBe(mode == "cancel-before" ? 0 : 1);
            f.Io.Count("inspect").ShouldBe(mode == "cancel-before" ? 0 : mode is "progress" or "eof" or "grow" or "shrink" or "inspect" ? 2 : 1);
            f.Io.Events.ShouldNotContain(e => e.Operation == "write" || e.Operation == "unlink" || e.Operation == "rmdir");
            node.Bytes.ShouldBe(bytes);
        }
    }

    // C1532 (the deleted large-stamp driver's last stamp case): a covered file deleted after the baseline is tampered and
    // named.
    private sealed class PacedBytes(byte[] bytes, Action beforeRead) : MemoryStream(bytes, false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            beforeRead();
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 65536)], cancellationToken);
        }
    }

    private sealed class ZeroStream(long length) : Stream
    {
        public long Delivered { get; private set; }
        public int LargestRequest { get; private set; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            LargestRequest = Math.Max(LargestRequest, count);
            var take = (int)Math.Min(count, length - Delivered);
            buffer.AsSpan(offset, take).Clear();
            Delivered += take;
            return take;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LargestRequest = Math.Max(LargestRequest, buffer.Length);
            var take = (int)Math.Min(buffer.Length, length - Delivered);
            buffer.Span[..take].Clear();
            Delivered += take;
            return ValueTask.FromResult(take);
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => Delivered; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
