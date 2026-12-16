using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
// Group-110 round 14 (the git seam): git is answered by InMemoryCheckpointGit over the real fixture files, the graph by
// ScriptedGraphEvaluator and the rows by an in-process driver, so the class starts no child at all and carries no
// spawn limiter. The large-file hashing it exists for stays real. CheckpointGitFidelityTests keeps the fake equal to git.
public sealed class CheckpointLargeStampTests : CheckpointTestBase
{
    private readonly Dictionary<string, InMemoryCheckpointGit> _repos = new(StringComparer.Ordinal);

    private const long MiB = 1024 * 1024;
    private const long Large = 70 * MiB;
    private static string[] BuildArgs(string id = "next") => ["build", "App/App.csproj", "--property:OutputPath=bin-" + id + "/"];

    [Test]
    public void Small_stamp_reads_only_the_inspected_size_plus_growth_probe()
    {
        var path = Path.Combine(TempDir(), "small.props");
        File.WriteAllText(path, "data");
        var fixture = new HostCleanupCheckpointFixture();
        fixture.Io.Put(path, new byte[4]);
        var stream = new ZeroStream(4);
        fixture.Io.StreamFactory = () => stream;

        BuildConfinement.Stamp(path, file => ReceiptFile.Digest(fixture.Context, file))
            .ShouldBe("file|4|" + Convert.ToHexString(SHA256.HashData(new byte[4])).ToLowerInvariant());
        stream.LargestRequest.ShouldBe(5);
    }

    [Test]
    public void Changed_ignored_build_import_is_tampered_even_with_the_same_length_and_mtime()
    {
        var root = Repo("""<Project><Import Project="../obj/build.props" /></Project>""");
        const string relative = "obj/build.props";
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "<Project><PropertyGroup><DefineConstants>ALPHA</DefineConstants></PropertyGroup></Project>");
        var modified = File.GetLastWriteTimeUtc(path);
        var ledger = Capture(root);
        ledger.Files[relative].ShouldBe(Expected(path));

        File.WriteAllText(path, "<Project><PropertyGroup><DefineConstants>BRAVO</DefineConstants></PropertyGroup></Project>");
        File.SetLastWriteTimeUtc(path, modified);

        AssertTampered(BuildConfinement.VerifyLedger(ledger), relative);
    }

    [Test]
    public void C1532_regular_stamp_crosses_receipt_limit()
    {
        var path = Path.Combine(TempDir(), "payload.dll");
        foreach (var size in new[] { 64 * MiB, 64 * MiB + 1, Large })
        {
            WriteLarge(path, size);
            BuildConfinement.Stamp(path).ShouldBe(Shape(size), "full regular stamp must accept " + size + " bytes");
        }
    }

    [Test]
    public void C1532_large_ignored_paths_remain_covered()
    {
        var root = Repo();
        foreach (var relative in new[] { "App/bin-prior/large.dll", "App/obj/large.dll" }) WriteLarge(Path.Combine(root, relative), Large);
        var prior = Path.Combine(root, "App/bin-prior/large.dll");
        var obj = Path.Combine(root, "App/obj/large.dll");
        var expected = Shape(Large);
        var ledger = Capture(root);
        ledger.Files["App/bin-prior/large.dll"].ShouldBe(expected);
        ledger.Files.ShouldNotContainKey("App/obj/large.dll");
        var admission = BuildConfinement.AdmitLedger(ledger, strict: true);
        admission.Settlement.Kind.ShouldBeNull(admission.Settlement.Detail);
        var baseline = Prepare(root, ledger);
        baseline.Untracked["App/obj/large.dll"].ShouldBe(expected);
        BuildConfinement.Settle(baseline).Kind.ShouldBeNull();
        BuildConfinement.VerifyLedger(ledger).Kind.ShouldBeNull();
        Expected(prior).ShouldBe(expected);
        Expected(obj).ShouldBe(expected);
        SafeWrite.WasCreated(prior).ShouldBeFalse();
        SafeWrite.WasCreated(obj).ShouldBeFalse();
    }

    [Test]
    public void C1532_tail_edit_with_restored_mtime_is_tampered()
    {
        var root = Repo();
        foreach (var relative in new[] { "App/bin-prior/large.dll", "App/obj/large.dll" }) WriteLarge(Path.Combine(root, relative), Large);
        var ledger = Capture(root);
        ledger.Files["App/bin-prior/large.dll"].ShouldBe(Shape(Large));
        var baseline = Prepare(root, ledger);
        foreach (var relative in new[] { "App/bin-prior/large.dll", "App/obj/large.dll" })
        {
            var path = Path.Combine(root, relative);
            var before = BuildConfinement.Stamp(path);
            before.ShouldStartWith("file|73400320|");
            FlipTail(path);
            BuildConfinement.Stamp(path).ShouldNotBe(before);
        }
        AssertTampered(BuildConfinement.AdmitLedger(ledger, strict: true).Settlement, "App/bin-prior/large.dll");
        AssertTampered(BuildConfinement.VerifyLedger(ledger), "App/bin-prior/large.dll");
        AssertTampered(BuildConfinement.Settle(baseline), "App/obj/large.dll");
        foreach (var relative in new[] { "App/bin-prior/large.dll", "App/obj/large.dll" })
        {
            using var stream = File.OpenRead(Path.Combine(root, relative));
            stream.Position = 69 * MiB;
            stream.ReadByte().ShouldBe(1, "confinement must leave the changed byte in place");
        }
    }

    // R5 (CARD-1638): 2x the slowest measured sample, 68.9s on Windows rc run d47848cc
    // (Linux checkpoint receipts 11.2s and 12.5s). Provisional: n=3.
    [Test]
    [Timeout(138_000)]
    public async Task C1532_second_build_and_retry_admit_large_prior_output(CancellationToken cancellationToken)
    {
        var root = Repo();
        var driver = new LargeDriver(GitFor);
        var first = await Run(root, driver, ["a", "b"], cancellationToken);
        first.Exit.ShouldBe(0, string.Join("\n", first.Report.Builds.Select(b => b.SlotReason)));
        driver.Builds.ShouldBe(2);
        driver.Rows.ShouldBe(2);
        driver.Captures.ShouldBe(2);
        var retained = Path.Combine(root, "App/bin-a/large.dll");
        var expected = Shape(Large);
        driver.Ledgers.Last().Files["App/bin-a/large.dll"].ShouldBe(expected);
        // A fresh run/output id must traverse retained outputs; an existing id cannot acquire custody.
        var retryRoot = Repo();
        var old = Path.Combine(retryRoot, "App/bin-red/large.dll");
        WriteLarge(old, Large);
        var retry = await Run(retryRoot, driver, ["retry"], cancellationToken);
        retry.Exit.ShouldBe(0);
        driver.Builds.ShouldBe(3);
        driver.Rows.ShouldBe(3);
        var existing = await Run(root, driver, ["a"], cancellationToken);
        existing.Exit.ShouldNotBe(0);
        driver.Builds.ShouldBe(3);
        Expected(retained).ShouldBe(expected);
        Expected(old).ShouldBe(expected);
        SafeWrite.WasCreated(old).ShouldBeFalse();
        FlipTail(retained);
        AssertTampered(BuildConfinement.VerifyLedger(driver.Ledgers[1]), "App/bin-a/large.dll");
        File.Exists(retained).ShouldBeTrue();
    }

    // Group-110 round 18: the stamp, the source token and the write link check answer an ordinary entry from one direct
    // attribute read (CheckpointNativeIo.PlainAttributes). A directory link (a junction on Windows, made in process)
    // must still take the full link path: stamped as a link, tokened as a link, and a write through it refused.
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
        BuildConfinement.Stamp(link.Path).ShouldStartWith("symlink|");
        BuildConfinement.Stamp(real).ShouldBe("directory|0|");
        SourceSnapshot.WorkTreeToken(root, "link").ShouldStartWith("link:");
        SourceSnapshot.WorkTreeToken(root, "real").ShouldBe("directory");
        SourceSnapshot.WorkTreeToken(root, "real/keep.txt").ShouldStartWith("file:");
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
        BuildConfinement.Stamp(path).ShouldBe("absent|0|");
        File.WriteAllBytes(path, []);
        BuildConfinement.Stamp(path).ShouldBe("file|0|e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
        BuildConfinement.Stamp(Path.GetDirectoryName(path)!).ShouldBe("directory|0|");
        File.WriteAllText(path, "value");
        BuildConfinement.Stamp(path).ShouldBe(Expected(path));

        var f = new HostCleanupCheckpointFixture();
        var node = f.Io.Put(path, []);
        const long bound = 1L << 30;
        node.Stat = node.Stat with { Size = bound };
        var stream = new ZeroStream(bound);
        f.Io.StreamFactory = () => stream;
        // SHA-256 of 2^30 zero bytes, computed once outside the test (round 5: hashing a reference stream cost a
        // third of this test). The digest under test still streams and hashes all 2^30 bytes.
        const string expected = "49bc20df15e412a64472421e13fe86ff1c5165e18b2afccf160d4dc19fe68a14";
        BuildConfinement.Stamp(path, p => ReceiptFile.Digest(f.Context, p)).ShouldBe("file|1073741824|" + expected);
        stream.Delivered.ShouldBe(bound);
        stream.LargestRequest.ShouldBeLessThanOrEqualTo(256 * 1024);
        f.Io.Count("open-read", path).ShouldBe(1);
        f.Io.Count("close-read", path).ShouldBe(1);

        f.Io.Events.Clear();
        node.Stat = node.Stat with { Size = bound + 1 };
        BuildConfinement.Stamp(path, p => ReceiptFile.Digest(f.Context, p)).ShouldBe("unreadable|selected file exceeds size limit");
        f.Io.Count("stream").ShouldBe(0);
        node.Stat = node.Stat with { Size = bound };
        var growth = new ZeroStream(bound + 1);
        f.Io.StreamFactory = () => growth;
        BuildConfinement.Stamp(path, p => ReceiptFile.Digest(f.Context, p)).ShouldBe("unreadable|selected file exceeds size limit");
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
    [Test]
    public void C1532_deleted_covered_file_is_tampered()
    {
        var root = Repo();
        var empty = Path.Combine(root, "App/obj/empty.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(empty)!);
        File.WriteAllBytes(empty, []);
        var baseline = Prepare(root, Capture(root));
        baseline.Untracked["App/obj/empty.bin"].ShouldBe("file|0|e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
        BuildConfinement.Settle(baseline).Kind.ShouldBeNull();
        File.Delete(empty);
        AssertTampered(BuildConfinement.Settle(baseline), "App/obj/empty.bin");
    }

    // C1363 (the deleted reader-deadline driver's ledger modes): an entry the reader refuses after capture, its bytes
    // unchanged, is unreadable with no restore; beside a changed entry it is listed between the TAMPERED entries and the
    // restore line, and takes no command. A second hard link outside the repository makes it unprovable without changing
    // its bytes, privileges or sharing.
    [Test]
    [Arguments("unreadable")]
    [Arguments("tampered-beside-unreadable")]
    public void C1363_unprovable_entry_is_unreadable_apart_from_tampered(string mode)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
            Skip.Test("Hard-link ledger qualification requires Linux or Windows");
        var root = Repo();
        var keep = Path.Combine(root, "App/obj/keep.bin");
        var pinned = Path.Combine(root, "App/obj/pinned.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(keep)!);
        File.WriteAllText(keep, "KEEP-ORIGINAL");
        var pinnedBytes = Enumerable.Range(0, 4096).Select(i => (byte)((i * 31 + (i >> 10)) & 0xFF)).ToArray();
        File.WriteAllBytes(pinned, pinnedBytes);
        var index = GitFor(root).IndexListing();
        var baseline = Prepare(root, Capture(root));
        baseline.Untracked["App/obj/pinned.bin"].ShouldStartWith("file|4096|", Case.Sensitive, "readable at capture");
        BuildConfinement.Settle(baseline).Kind.ShouldBeNull("healthy control");
        var link = Path.Combine(Path.GetDirectoryName(root)!, "pinned-link.bin");
        if (OperatingSystem.IsWindows()) CreateHardLink(link, pinned, IntPtr.Zero).ShouldBeTrue(Marshal.GetLastPInvokeError().ToString());
        else HardLinkUnix(pinned, link).ShouldBe(0, Marshal.GetLastPInvokeError().ToString());
        try
        {
            if (mode == "tampered-beside-unreadable") File.WriteAllText(keep, "KEEP-CHANGED");
            var result = BuildConfinement.Settle(baseline);
            var lines = result.Detail.TrimEnd('\n').Split('\n');
            const string unreadable = "UNREADABLE App/obj/pinned.bin: selected file has multiple links";
            if (mode == "unreadable")
            {
                result.Kind.ShouldBe("unreadable", result.Detail);
                lines[0].ShouldBe("refused: unreadable");
                lines.ShouldContain(unreadable);
                result.Detail.ShouldNotContain("TAMPERED");
                result.Detail.ShouldNotContain("manual command");
                lines[^1].ShouldBe("no content difference was observed; nothing in the worktree or index was changed; no restore is needed; repeat the run.");
            }
            else
            {
                result.Kind.ShouldBe("tampered", result.Detail);
                lines[0].ShouldBe("refused: tampered");
                var tampered = Array.IndexOf(lines, "TAMPERED App/obj/keep.bin");
                tampered.ShouldBeGreaterThanOrEqualTo(0, result.Detail);
                lines[tampered + 1].ShouldContain("status --short -- ", Case.Sensitive, "the untracked entry's manual command");
                lines[tampered + 1].ShouldEndWith("; inspect and recover user bytes from your backup");
                var unprovable = Array.IndexOf(lines, unreadable);
                unprovable.ShouldBeGreaterThan(tampered, result.Detail);
                result.Detail.ShouldNotContain("TAMPERED App/obj/pinned.bin");
                result.Detail.ShouldNotContain("pinned.bin'", Case.Sensitive, "an unprovable entry takes no command");
                lines[^1].ShouldBe("manual restore required; Build-result bytes and index entries were left in place; no source recovery was attempted.");
            }
            GitFor(root).IndexListing().ShouldBe(index, "index unchanged");
            File.ReadAllBytes(pinned).ShouldBe(pinnedBytes, "settlement leaves the unprovable entry as it was");
        }
        finally { File.Delete(link); }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr security);

    [DllImport("libc", EntryPoint = "link", SetLastError = true)]
    private static extern int HardLinkUnix(string existing, string link);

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

    // The fixture files on disk and an in-memory repository over them: .gitignore and App/App.csproj committed on
    // branch fixture (round 14; formerly a git init/add/commit template clone).
    private string Repo(string project = "<Project />")
    {
        var root = Path.Combine(TempDir(), "repo");
        Directory.CreateDirectory(Path.Combine(root, "App"));
        File.WriteAllText(Path.Combine(root, ".gitignore"), "bin-*/\nobj/\n.antiphon/\n");
        File.WriteAllText(Path.Combine(root, "App/App.csproj"), project);
        var git = new InMemoryCheckpointGit(root, "fixture");
        git.AddAll();
        git.Commit();
        _repos[git.Root] = git;
        return root;
    }

    // The in-memory repository holding a path (a repository root or a working directory under it).
    private InMemoryCheckpointGit GitFor(string path)
    {
        var full = Path.GetFullPath(path);
        return _repos.Values.Single(git => full.Equals(git.Root, StringComparison.OrdinalIgnoreCase)
            || full.StartsWith(git.Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }

    private static void WriteLarge(string path, long size)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        stream.SetLength(size); // sparse bytes still all contribute to both independent digests
        stream.WriteByte(0x53);
        stream.Position = size - 1;
        stream.WriteByte(0xA7);
    }
    // The stamp of WriteLarge's bytes (0x53, zeros, 0xA7) at each size used, hashed once outside the test (group-110
    // round 18: re-hashing a reference copy of 64-70 MiB was a fifth of this class's CPU). Expected still re-reads a
    // file where a test proves its bytes were left in place.
    private static string Shape(long size) => "file|" + size + "|" + size switch
    {
        64 * MiB => "5f5895346e33ee474bf617c8403db225bf4aba6ce77bd22bffe2f180fd31c2d0",
        64 * MiB + 1 => "84ee0e126e4dcc0b6360573149a311a3e91551c79bfc4fe676b7e39e27d78b58",
        Large => "9036d728d7a12492d75a01f5db0d3204ea1a5247168986478b229c38babcfc38",
        _ => throw new ArgumentOutOfRangeException(nameof(size)),
    };
    private static string Expected(string path)
    {
        using var stream = File.OpenRead(path);
        return "file|" + stream.Length + "|" + Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }
    private static void FlipTail(string path)
    {
        var modified = File.GetLastWriteTimeUtc(path);
        using (var stream = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            stream.Position = 69 * MiB;
            var original = stream.ReadByte();
            stream.Position--;
            stream.WriteByte((byte)(original ^ 1));
        }
        File.SetLastWriteTimeUtc(path, modified);
        File.GetLastWriteTimeUtc(path).ShouldBe(modified);
        new FileInfo(path).Length.ShouldBe(Large);
    }
    private static void AssertTampered(BuildConfinement.Settlement settled, string path)
    {
        settled.Kind.ShouldBe("tampered", settled.Detail);
        settled.Paths.ShouldBe(new[] { path });
        settled.Detail.ShouldContain("TAMPERED " + path);
    }
    private BuildConfinement.Ledger Capture(string root)
    {
        var capture = BuildConfinement.CaptureLedger(root, BuildArgs(), git: GitFor(root));
        capture.Refusal.ShouldBeNull(capture.Detail);
        return capture.Value.ShouldNotBeNull();
    }
    private BuildConfinement.Baseline Prepare(string root, BuildConfinement.Ledger ledger)
    {
        // The graph answer is incidental here: scripted, no references (group-110).
        var prepared = BuildConfinement.Prepare(root, BuildArgs(), null, CancellationToken.None, ledger, graphEvaluator: new ScriptedGraphEvaluator(),
            git: GitFor(root));
        prepared.Refusal.ShouldBeNull(prepared.Detail);
        return prepared.Baseline.ShouldNotBeNull();
    }
    private static async Task<(int Exit, ReportModel Report)> Run(string root, LargeDriver driver, string[] ids, CancellationToken ct)
    {
        var source = CheckpointFixtures.CleanSource();
        var manifest = new CheckpointManifest
        {
            Build = new BuildDefaults { AdmissionHash = "strict" },
            Builds = ids.Select(id => new BuildSpec { Id = "bin-" + id, Project = "App/App.csproj", OutputPath = "bin-" + id + "/" }).ToList(),
            // CARD-2378 aliases same-project rows in one After group onto the first bin; one group per row keeps each build.
            Checkpoints = ids.Select((id, index) =>
            {
                var row = CheckpointFixtures.Row("CP-" + id, "bin-" + id, serial: true);
                row.After = ["S" + (index + 1)];
                return row;
            }).ToList(),
        };
        var run = CheckpointApp.CreateRun(manifest, new RunRequest { Commit = source.Commit!, Branch = "fixture", KeepOutputs = true, Slots = "off" }, root,
            new CheckpointApp.Runtime { SourceCapture = _ => source });
        var exit = await CheckpointApp.ExecuteAsync(run, ct, new CheckpointApp.Runtime
        {
            Driver = driver, Slots = new LocalSlots(), SourceCapture = _ => source, EnvironmentLookup = _ => null,
            // No host or git snapshot children (no test reads host.txt or git.txt).
            HostSnapshotText = "fixture", GitSnapshotText = "fixture",
        });
        return (exit, JsonSerializer.Deserialize<ReportModel>(File.ReadAllText(Path.Combine(run, "report.json")), ReportWriter.Json)!);
    }
    private sealed class LocalSlots : IBuildSlotClient
    {
        public Task<SlotSession> ProbeAsync(CancellationToken ct) => Task.FromResult(new SlotSession("granted", 1));
        public Task<SlotLease> AcquireAsync(SlotSession session, string label, CancellationToken ct) => Task.FromResult(new SlotLease { State = "granted", MaxCpuCount = 1 });
    }
    private sealed class LargeDriver(Func<string, InMemoryCheckpointGit> gitFor) : IConfinedDriver
    {
        public int Builds, Rows, Captures;
        public List<BuildConfinement.Ledger> Ledgers { get; } = [];
        public BuildConfinement.LedgerCapture CaptureLedger(DriverRequest request)
        {
            Captures++;
            var capture = BuildConfinement.CaptureLedger(request.WorkingDirectory, request.Arguments, git: gitFor(request.WorkingDirectory));
            if (capture.Value is not null) Ledgers.Add(capture.Value);
            return capture;
        }
        public Task<DriverResult> RunAsync(DriverRequest request, CancellationToken ct)
        {
            if (CheckpointFixtures.IsBuild(request))
            {
                Builds++;
                var prepared = BuildConfinement.Prepare(request.WorkingDirectory, request.Arguments, null, ct, (BuildConfinement.Ledger?)request.Ledger,
                    graphEvaluator: new ScriptedGraphEvaluator(), git: gitFor(request.WorkingDirectory));
                if (prepared.Refusal is not null) return Task.FromResult(new DriverResult(2, prepared.Detail, ""));
                var output = request.Arguments.Single(a => a.StartsWith("--property:OutputPath=", StringComparison.Ordinal)).Split('=', 2)[1];
                var payload = Path.Combine(request.WorkingDirectory, "App", output, "large.dll");
                WriteLarge(payload, Large);
                var exited = CheckpointFixtures.AfterFileClock(payload);
                var settled = BuildConfinement.Settle(prepared.Baseline!);
                return Task.FromResult(new DriverResult(settled.Kind is null ? 0 : 2, settled.Detail, "") { Exited = exited });
            }
            Rows++;
            var filter = request.Arguments[request.Arguments.ToList().IndexOf("--treenode-filter") + 1];
            var name = filter.Split('/')[3] + ".runs";
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), (name, "Passed"));
            return Task.FromResult(new DriverResult(0, "", ""));
        }
        public void Kill(bool entireProcessTree) { }
    }
}
